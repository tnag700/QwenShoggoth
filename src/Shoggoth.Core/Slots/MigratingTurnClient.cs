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
    private readonly Func<ServerSelection> _selectionProvider;
    private readonly int _slotPriority;
    private readonly string? _agentId;
    private SlotManager.TurnSlotLease _lease;

    public MigratingTurnClient(
        SlotManager slots,
        SlotManager.TurnSlotLease initialLease,
        Func<IReadOnlyList<string>?> preferenceProvider,
        int slotPriority,
        string? agentId,
        Func<bool>? softProvider = null)
        : this(slots, initialLease, () =>
        {
            var listed = preferenceProvider();
            // Старый API AcquireTurnLease(pin) уже выбрал допустимую замену для недоступного пина.
            // Это отдельный контракт от явного списка, передаваемого супервайзером.
            if (listed is [var pin] && pin == initialLease.RequestedPin && pin != initialLease.ServerId)
                listed = [pin, initialLease.ServerId];
            return new ServerSelection(ServerListSource.Node, listed, softProvider?.Invoke() ?? false, true);
        }, slotPriority, agentId) { }

    internal MigratingTurnClient(SlotManager slots, SlotManager.TurnSlotLease initialLease,
        Func<ServerSelection> selectionProvider, int slotPriority, string? agentId)
    {
        _slots = slots;
        _lease = initialLease;
        _selectionProvider = selectionProvider;
        _slotPriority = slotPriority;
        _agentId = agentId;
        initialLease.SetRetryBudget(Retries);
        // Компакция может обратиться к клиенту аренды до первого шага генерации.
        initialLease.SelectionProvider = selectionProvider;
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
    internal Action<string>? ReportRoute { get; init; }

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
        var selection = _selectionProvider();
        selection.EnsureAllowed();
        var reasons = new List<string>();
        var lease = MigrateIfNeeded(selection, reasons);
        lease.ReportRoute = route =>
        {
            var reason = selection.Listed is null ? "автовыбор из доступного пула"
                : reasons.Count == 0 ? "сохранён разрешённый сервер хода" : string.Join(" · ", reasons);
            ReportRoute?.Invoke($"{route} — {reason}");
        };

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
    /// Если цель приоритетов сменилась (юзер поправил список в UI) ИЛИ текущий
    /// endpoint выпал из списка/выключен вручную (SERVER_TOGGLE) — мигрировать:
    /// взять новую аренду слота на целевом endpoint'е, освободить старую.
    /// Оставаться на старой аренде можно лишь пока она разрешена.
    /// </summary>
    private SlotManager.TurnSlotLease MigrateIfNeeded(ServerSelection selection, List<string> reasons)
    {
        var preference = selection.Listed;

        // AUTO (пусто) — не мигрируем (см. класс): текущий endpoint действителен
        // для хода, занятость переоценивается при разрешении следующего хода.
        if (preference is null || preference.Count == 0)
        {
            return _lease;
        }

        var old = _lease;
        try
        {
            _lease = old.ForPreference(preference, _slotPriority, _agentId, selection.ExpandList, reasons);
            if (_lease == old) return old;
            _lease.SetRetryBudget(Retries);
            _lease.SelectionProvider = _selectionProvider;
        }
        catch (InvalidOperationException) when (selection.ExpandList || preference.Contains(old.ServerId))
        {
            reasons.Add("новый клиент недоступен, сохранён разрешённый сервер");
            return old;
        }

        old.Release();
        OnMigrated?.Invoke(_lease.Endpoint);
        return _lease;
    }
}
