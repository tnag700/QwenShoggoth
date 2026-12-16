using System.Runtime.CompilerServices;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;

namespace Shoggoth.Core.Slots;

/// <summary>
/// Клиент хода с горячей сменой сервера (CHAT_SLOTS, волна 4 — горячая смена
/// пиннинга): перед КАЖДЫМ шагом генерации перечитывает пиннинг чата. Если
/// пиннинг уехал на другой endpoint — освобождает старую аренду слота и берёт
/// новую (SLOT_LIFETIME: новая аренда держит слот до конца хода). Идущий
/// стрим не прерывается: смена действует со СЛЕДУЮЩЕГО шага генерации —
/// ручная остановка/продолжение хода не нужны.
///
/// Пиннутый сервер, выключенный вручную (SERVER_TOGGLE), тоже мигрирует:
/// со следующего шага генерации ход уходит на доступный endpoint'а.
///
/// AUTO (пин null) посредине хода НЕ мигрирует: текущий endpoint действителен
/// для хода, занятость переоценивается при разрешении следующего хода
/// (иначе агент дёргался бы между серверами на каждом шаге).
///
/// Модель/зрение в запросе следуют за endpoint'ом: после миграции запрос
/// несёт модель НОВОГО сервера (старая — чужая модель/400), а подписи
/// сообщений хода обновляются через <see cref="OnMigrated"/>.
/// </summary>
public sealed class MigratingTurnClient : ILlmClient
{
    private readonly SlotManager _slots;
    private readonly Func<string?> _pinProvider;
    private readonly int _slotPriority;
    private readonly string? _agentId;
    private SlotManager.TurnSlotLease _lease;

    public MigratingTurnClient(
        SlotManager slots,
        SlotManager.TurnSlotLease initialLease,
        Func<string?> pinProvider,
        int slotPriority,
        string? agentId)
    {
        _slots = slots;
        _lease = initialLease;
        _pinProvider = pinProvider;
        _slotPriority = slotPriority;
        _agentId = agentId;
        initialLease.SetRetryBudget(Retries);
    }

    internal TurnRetryBudget Retries { get; } = new();
    internal RetryPolicySnapshot RetryPolicy { get => Retries.Policy; set => Retries.Policy = value; }

    /// <summary>
    /// Колбэк супервайзера после миграции: обновить подписи сообщений хода
    /// (модель/слот), LastServerId, событие slot.fallback, перерисовку UI.
    /// </summary>
    public Action<ServerEndpoint>? OnMigrated { get; set; }

    public string? SessionReasoningEffort { get; init; }
    internal Func<GenerationObservation>? BeginGeneration { get; init; }

    /// <summary>
    /// Аренда, которую ход держит СЕЙЧАС (после миграции — новая). Ход
    /// освобождает/удерживает в finally именно её, а не исходную аренду.
    /// </summary>
    public SlotManager.TurnSlotLease CurrentLease => _lease;

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var observation = BeginGeneration?.Invoke();
        var lease = MigrateIfNeeded();

        // Модель/зрение — из endpoint'а аренды: до миграции они совпадают с
        // исходными (пересоздавать запрос незачем), после — подменяем.
        var model = string.IsNullOrWhiteSpace(lease.Endpoint.Model) ? null : lease.Endpoint.Model;
        if (!string.Equals(request.Model, model, StringComparison.Ordinal)
            || request.AllowImages != lease.Endpoint.Vision)
        {
            request = request with { Model = model, AllowImages = lease.Endpoint.Vision };
        }

        // Только теперь известна фактическая модель. Повторный выбор не наследует семплер старой.
        var profile = _slots.ModelProfiles.Find(lease.Endpoint);
        if (profile is not null) request = profile.Apply(request, lease.Endpoint, SessionReasoningEffort);
        if (observation is not null)
            request = request with { Observation = observation, ReportDispatch = observation.Addressed };
        await foreach (var chunk in lease.Client.StreamAsync(request, cancellationToken))
        {
            observation?.Observe(chunk);
            yield return chunk;
        }
    }

    /// <summary>
    /// Если пиннинг уехал с endpoint'а текущей аренды ИЛИ пиннутый сервер
    /// выключен вручную (SERVER_TOGGLE) — мигрировать: взять новую аренду слота
    /// на целевом endpoint'е, освободить старую. Гонка «пиннинг сменился между
    /// проверкой и арендой» не критична: аренда берётся по тому же пиннингу,
    /// что и проверка.
    /// </summary>
    private SlotManager.TurnSlotLease MigrateIfNeeded()
    {
        var pin = _pinProvider();

        // AUTO — не мигрируем (см. класс); пиннинг не изменился и сервер не
        // выключен — не мигрируем.
        if (pin is null
            || (string.Equals(pin, _lease.Endpoint.Id, StringComparison.Ordinal)
                && (!_slots.IsEndpointDisabled(pin) || _lease.Endpoint.ExactRouting && !_slots.HasFreshCapacity)))
        {
            return _lease;
        }

        ServerEndpoint desired;
        try
        {
            desired = _slots.PreviewPinnedOrFallback(pin, _lease);
        }
        catch (InvalidOperationException)
        {
            // Ничего доступного нет — остаёмся на текущем: стрим сам
            // сообщит отказ, супервайзер отработает ретрай/фолбэк хода.
            return _lease;
        }

        if (string.Equals(desired.Id, _lease.Endpoint.Id, StringComparison.Ordinal))
        {
            return _lease;
        }

        var old = _lease;
        try
        {
            _lease = _slots.AcquireTurnLease(pin, _slotPriority, _agentId, old.Requirements);
            _lease.SetRetryBudget(Retries);
        }
        catch (InvalidOperationException)
        {
            // Endpoint удалён между выбором и арендой — остаёмся на старом.
            return _lease;
        }

        // Старую аренду освобождаем после успешной замены: если новая не
        // взялась — ход продолжает работать на старом endpoint'е.
        old.Release();
        OnMigrated?.Invoke(_lease.Endpoint);
        return _lease;
    }
}
