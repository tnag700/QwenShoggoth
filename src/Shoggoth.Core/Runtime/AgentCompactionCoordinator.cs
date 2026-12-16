using System.Text;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Координатор компакции контекста (DESIGN §16.5) — вынесен из AgentSupervisor
/// (аудит, разрез бог-класса): порог/принудительная/ручная компакция, слоистый
/// конвейер L1/L2/L3, живое превью стрима и сервисная суммаризация.
///
/// Порог авто-компакции — бюджет-гвард QP (ContextMaintenance.EnsureBudgetAsync):
/// сжимаем, когда свободного контекста не хватает на генерацию (MaxTokens профиля)
/// плюс резерв на служебные вызовы; окно — ContextLimit endpoint'а, точный размер
/// следующего промпта — серверный счётчик (/tokenize), фолбэк chars/4. Окно
/// неизвестно (ContextLimit=0) — прежний фиксированный порог MaxEstimatedTokens.
///
/// Границы с супервайзером: сессию ищет через <c>findSession</c>, LLM для
/// суммаризации резолвит через <c>resolveLlm</c> (тот же резолв, что и у хода —
/// слот/фолбэк/подпись), оповещение UI — колбэком <c>onCompactionChanged</c>
/// (безопасный raise события CompactionChanged супервайзера). Мутации разговора —
/// под <c>ConversationGate</c> сессии; ручной компакции занимает слот хода
/// (TryBeginTurn), чтобы цикл не мутировал разговор по снимку.
/// </summary>
public sealed class AgentCompactionCoordinator
{
    internal const string UnknownSummary =
        "Исход отправки сводки на шлюз неизвестен. История сохранена, автоматический повтор отключён.";

    private readonly IAgentStore? _store;
    private readonly ModelProfiles? _modelProfiles;
    private readonly CompactionOptions? _compaction;
    private readonly MultimodalOptions? _multimodal;
    private readonly IEventLog _events;
    private readonly Func<AgentId, AgentSession?> _findSession;
    private readonly Func<AgentSession, (ServerEndpoint Endpoint, ILlmClient Client)> _resolveLlm;
    private readonly Action<AgentId> _onCompactionChanged;

    /// <summary>
    /// TOOL_SHELVES: хук успешной компакции — естественная смена промпта, с которой
    /// батчатся staged-деактивации полок и снимаются неиспользуемые (бесплатно:
    /// rebuild и так неизбежен). Вызывается ПОСЛЕ замены разговора и его сейва.
    /// </summary>
    private readonly Action<AgentSession>? _onCompacted;
    private readonly ContextCompactor _compactor = new();

    /// <summary>
    /// Троттлинг живого превью компакции в UI: чаще ~10 раз в секунду
    /// поднимать событие незачем — circuit и так грузится стримом.
    /// </summary>
    private static readonly TimeSpan CompactionPreviewThrottle = TimeSpan.FromMilliseconds(100);

    public AgentCompactionCoordinator(
        IAgentStore? store,
        CompactionOptions? compaction,
        MultimodalOptions? multimodal,
        IEventLog events,
        Func<AgentId, AgentSession?> findSession,
        Func<AgentSession, (ServerEndpoint Endpoint, ILlmClient Client)> resolveLlm,
        Action<AgentId> onCompactionChanged,
        Action<AgentSession>? onCompacted = null,
        ModelProfiles? modelProfiles = null)
    {
        _modelProfiles = modelProfiles;
        _store = store;
        _compaction = compaction;
        _multimodal = multimodal;
        _events = events;
        _findSession = findSession;
        _resolveLlm = resolveLlm;
        _onCompactionChanged = onCompactionChanged;
        _onCompacted = onCompacted;
    }

    /// <summary>
    /// Минимальная компакция L1/L2/L3 (§16.5): бэкап → слоистый конвейер →
    /// перезапись разговора. Ошибки наружу не бросаются — компакция не ломает ход.
    /// </summary>
    /// <param name="turnClient">
    /// Клиент хода с уже занятым слотом (SLOT_LIFETIME). Компакция после хода
    /// вызывается ДО освобождения аренды хода — на сервере с MaxParallel=1
    /// отдельный клиент компакции встал бы в очередь за слотом, который
    /// освободится только после её завершения (дедлок до SlotWaitTimeout).
    /// QP-паттерн: сервисные вызовы своего слота НЕ имеют — идут на слоте
    /// суммаризируемой сессии. Null — компакция вне хода (ручная), слот
    /// арендуется отдельно.
    /// </param>
    public Task MaybeCompactAsync(
        AgentSession session,
        CancellationToken cancellationToken,
        ILlmClient? turnClient = null) =>
        MaybeCompactWithOutcomeAsync(session, cancellationToken, turnClient);

    internal async Task<CompactionOutcome> MaybeCompactWithOutcomeAsync(
        AgentSession session, CancellationToken cancellationToken, ILlmClient? turnClient)
    {
        if (_store is null || _compaction is null)
        {
            return CompactionOutcome.NotConfigured;
        }

        var snapshot = session.ConversationSnapshot();

        // Бюджет-гварду нужны endpoint (окно) и клиент (/tokenize). Резолв может
        // упасть, если все endpoint'ы упали — компакция не ломает ход (инвариант
        // §16.5): при неудаче деградируем к фиксированному порогу chars/4.
        ServerEndpoint? endpoint = null;
        ILlmClient? client = null;
        try
        {
            (endpoint, client) = ResolveForCompaction(session, turnClient);
        }
        catch (InvalidOperationException)
        {
            // нет доступных endpoint'ов
        }

        if (!await NeedsCompactionAsync(session, snapshot, endpoint, client, cancellationToken))
        {
            return CompactionOutcome.NothingToCompact;
        }

        return await CompactCoreAsync(session, cancellationToken, turnClient: turnClient);
    }

    /// <summary>
    /// Бюджет-гвард QP (ContextMaintenance.EnsureBudgetAsync): компакция нужна,
    /// когда свободного контекста не хватает на генерацию (MaxTokens профиля)
    /// плюс резерв на служебные вызовы (суммаризация/слияние слоёв).
    ///
    /// Окно — ContextLimit endpoint'а (servers.json; реальный n_ctx сервера —
    /// его нет в OpenAI-совместимом API, конфиг владельца честнее фиксированной
    /// константы). Точный размер следующего промпта — серверный /tokenize
    /// (ITokenCounter); без счётчика — chars/4 (для кириллицы занижает —
    /// страховку несёт overflow-retry: 400 → принудительная компакция).
    /// Окно неизвестно (ContextLimit=0 / endpoint не разрешён) — прежний
    /// фиксированный порог MaxEstimatedTokens.
    /// </summary>
    private async Task<bool> NeedsCompactionAsync(
        AgentSession session,
        IReadOnlyList<ChatMessage> snapshot,
        ServerEndpoint? endpoint,
        ILlmClient? client,
        CancellationToken cancellationToken)
    {
        var imageTokens = _multimodal?.ImageTokenEstimate ?? MultimodalOptions.DefaultImageTokenEstimate;
        var profile = endpoint is null ? null : _modelProfiles?.Find(endpoint);
        var context = endpoint is null ? 0 : profile?.ContextFor(endpoint) ?? endpoint.ContextLimit;
        if (endpoint is null || context <= 0)
        {
            return ContextCompactor.EstimateTokens(snapshot, imageTokens)
                >= _compaction!.MaxEstimatedTokens;
        }

        var used = await EstimatePromptTokensAsync(snapshot, client, imageTokens, cancellationToken);
        var output = profile?.OutputFor(endpoint, session.Profile.Limits.MaxTokens) ?? session.Profile.Limits.MaxTokens;
        return context - used < output + _compaction!.ReserveTokens;
    }

    /// <summary>
    /// Размер следующего промпта: точный счёт сервера (/tokenize) по тексту,
    /// который реально уходит в запрос (content + tool_calls; reasoning — нет),
    /// плюс оценка на вложения-картинки (сервер заменит маркеры image-токенами).
    /// Фолбэк — chars/4 (EstimateTokens): нет счётчика или клиента.
    /// </summary>
    private async Task<int> EstimatePromptTokensAsync(
        IReadOnlyList<ChatMessage> snapshot,
        ILlmClient? client,
        int imageTokenEstimate,
        CancellationToken cancellationToken)
    {
        var images = snapshot.Sum(message => message.Attachments?.Count ?? 0);
        if (client is ITokenCounter counter)
        {
            var exact = await counter.CountTokensAsync(
                ContextCompactor.BuildCountText(snapshot), cancellationToken);
            if (exact is { } tokens)
            {
                return tokens + images * imageTokenEstimate;
            }
        }

        return ContextCompactor.EstimateTokens(snapshot, imageTokenEstimate);
    }

    /// <summary>
    /// Принудительная компакция для overflow-retry (DESIGN §16.1, волна 2, P2-5):
    /// сервер отказал с «context exceeded» — сжимаем разговор и повторяем ход.
    /// </summary>
    /// <param name="turnClient">Клиент хода с занятым слотом (см. <see cref="MaybeCompactAsync"/>).</param>
    public Task<CompactionOutcome> ForceCompactAsync(
        AgentSession session,
        CancellationToken cancellationToken,
        ILlmClient? turnClient = null) =>
        _store is null || _compaction is null
            ? Task.FromResult(CompactionOutcome.NotConfigured)
            : CompactCoreAsync(session, cancellationToken, turnClient: turnClient);

    /// <summary>
    /// Ручная компакция из UI («Сжать контекст»). Занимает слот хода
    /// (TryBeginTurn): пока идёт компакция, RunTurnAsync вернёт Busy — цикл
    /// не мутирует разговор, пока сводка строится по снимку. Автоматическая
    /// компакция после хода (MaybeCompactAsync) от этого не зависит: она
    /// вызывается изнутри хода, когда слот уже занят этим же ходом.
    /// </summary>
    public Task<(bool Ok, string Message)> CompactNowAsync(AgentId agentId) =>
        CompactManualAsync(agentId, full: false);

    /// <summary>
    /// Ручная «суммаризовать весь контекст» из UI (QP-паттерн): тот же слоистый
    /// конвейер, но граница — конец разговора: вся история после system уходит
    /// в слои, в чате остаётся только system-промпт с блоком слоёв.
    /// MinMessagesToCompact не применяется — режим явный.
    /// </summary>
    public Task<(bool Ok, string Message)> CompactAllNowAsync(AgentId agentId) =>
        CompactManualAsync(agentId, full: true);

    private async Task<(bool Ok, string Message)> CompactManualAsync(AgentId agentId, bool full)
    {
        if (_store is null || _compaction is null)
        {
            return (false, "Компакция не настроена");
        }

        var session = _findSession(agentId);
        if (session is null)
        {
            return (false, "Агент не найден");
        }

        if (!session.TryBeginTurn())
        {
            return (false, "Агент занят: компакция возможна в простое (иначе — автоматически после хода)");
        }

        var warm = session.TakeHeldSlot();
        try
        {
            // Тёплая аренда прошлого хода держит слот сервера — компакция
            // переиспользует его клиент (QP-паттерн: сервисные вызовы идут
            // на слоте суммаризируемой сессии). Иначе на MaxParallel=1 она
            // встала бы в очередь за слотом, освободимым только после хода.
            var pin = session.Agent.ServerId ?? session.Profile.ServerId;
            var warmClient = warm is { IsHeld: true } && (pin is null || pin == warm.ServerId)
                && warm.CanReuse(pin: pin) ? warm.Client : null;
            if (warmClient is null) warm?.Release();
            else warm!.SetRetryBudget(new TurnRetryBudget());
            var outcome = await CompactCoreAsync(
                session, CancellationToken.None, turnClient: warmClient, full: full);
            return outcome switch
            {
                CompactionOutcome.Compacted => (true, full
                    ? "Весь контекст суммаризован: сводка сохранена в слои памяти"
                    : "Разговор сжат: сводка сохранена в слои памяти"),
                CompactionOutcome.NothingToCompact => (false, full
                    ? "Сжимать нечего: в разговоре нет сообщений после system"
                    : "Сжимать нечего: разговор короче порога"),
                CompactionOutcome.Failed => (false, "Компакция не удалась: история цела, см. журнал"),
                CompactionOutcome.Unknown => (false, UnknownSummary),
                _ => (false, "Компакция не настроена"),
            };
        }
        finally
        {
            warm?.Release();
            session.EndTurn();
        }
    }

    private async Task<CompactionOutcome> CompactCoreAsync(
        AgentSession session,
        CancellationToken cancellationToken,
        ILlmClient? turnClient = null,
        bool full = false)
    {
        if (_store is null || _compaction is null)
        {
            return CompactionOutcome.NotConfigured;
        }

        var agentId = session.Agent.Id.Value;
        session.SetCompacting(true);
        session.CompactionStage = full ? "Суммаризация всего контекста" : "Суммаризация";
        session.CompactionPreview = "";
        _onCompactionChanged(session.Agent.Id);

        // Превью стрима (паттерн QP CompactionPreview): сводка сегмента печатается
        // в UI по мере генерации; троттлинг, чтобы не топить circuit.
        var lastRaise = DateTime.MinValue;
        void OnSummaryDelta(string? delta)
        {
            session.CompactionPreview = (session.CompactionPreview ?? "") + delta;
            var now = DateTime.UtcNow;
            if (now - lastRaise < CompactionPreviewThrottle)
            {
                return;
            }

            lastRaise = now;
            _onCompactionChanged(session.Agent.Id);
        }

        // Конвейер делает до двух LLM-вызовов: сводка сегмента, затем слияние
        // старых слоёв. Превью стримим только сводку — слияние короткое и
        // служебное; для него достаточно стадии.
        var summarizeCall = 0;
        try
        {
            var layers = _store.LoadLayers(agentId) ?? new AgentLayers();
            var result = await _compactor.CompactAsync(
                session.ConversationSnapshot().ToList(),
                layers,
                session.Profile.SystemPrompt,
                (prompt, ct) =>
                {
                    summarizeCall++;
                    if (summarizeCall == 1)
                    {
                        return SummarizeAsync(session, prompt, ct, OnSummaryDelta, turnClient);
                    }

                    session.CompactionStage = "Объединение слоёв";
                    session.CompactionPreview = null;
                    _onCompactionChanged(session.Agent.Id);
                    return SummarizeAsync(session, prompt, ct, turnClient: turnClient);
                },
                _compaction,
                full,
                cancellationToken);
            if (result is null)
            {
                return CompactionOutcome.NothingToCompact;
            }

            // Без бэкапа не сжимаем (§16.5).
            _store.BackupHistory(agentId);
            _store.SaveLayers(agentId, result.Layers);

            // In-place замена разговора (ссылки на список остаются валидными) —
            // под ConversationGate: читатели берут снимки (волна 2, P1-3).
            lock (session.ConversationGate)
            {
                session.Conversation.Clear();
                foreach (var message in result.Conversation)
                {
                    session.Conversation.Add(message);
                }
            }

            _store.SaveHistory(agentId, session.ConversationSnapshot());

            // Разговор заменён целиком, файл выровнен полным SaveHistory —
            // счётчик append-only персиста синхронизирован с новой длиной.
            session.HistoryPersistedCount = session.Conversation.Count;
            session.LastCompactedAt = DateTimeOffset.UtcNow;
            session.CompactionCount++;
            _events.Append(new DomainEvent
            {
                Type = DomainEventTypes.ContextCompacted,
                PayloadJson = JsonSerializer.Serialize(new { agent = agentId }, DomainJson.Options),
                Actor = Actors.System,
            });

            // TOOL_SHELVES: компакция = естественная смена промпта — батчим staged-
            // деактивации полок и снимаем неиспользуемые (бесплатно: rebuild уже
            // случился). Разговор заменён и записан — хук видит итоговое состояние.
            _onCompacted?.Invoke(session);
            return CompactionOutcome.Compacted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (UnknownGenerationException) { return CompactionOutcome.Unknown; }
        catch (Exception)
        {
            // Ошибка компакции — не ломаем ход (бэкап/история целы, §16.5).
            return CompactionOutcome.Failed;
        }
        finally
        {
            session.SetCompacting(false);
            session.CompactionStage = null;
            session.CompactionPreview = null;
            _onCompactionChanged(session.Agent.Id);
        }
    }

    // Во время хода и при тёплой аренде окно, счётчик и генерация берутся из одной аренды.
    private (ServerEndpoint Endpoint, ILlmClient Client) ResolveForCompaction(
        AgentSession session, ILlmClient? turnClient)
    {
        if (turnClient is MigratingTurnClient active)
            return (active.CurrentLease.Endpoint, active.CurrentLease.Client);
        if (turnClient is SlotManager.SlotLeaseLlmClient warm) return (warm.Endpoint, warm);
        var resolved = _resolveLlm(session);
        return (resolved.Endpoint, turnClient ?? resolved.Client);
    }

    private async Task<string> SummarizeAsync(
        AgentSession session,
        string prompt,
        CancellationToken cancellationToken,
        Action<string?>? onDelta = null,
        ILlmClient? turnClient = null)
    {
        var (endpoint, client) = ResolveForCompaction(session, turnClient);
        var model = string.IsNullOrWhiteSpace(endpoint.Model) ? null : endpoint.Model;
        var request = new LlmRequest
        {
            IsCompaction = true,
            Messages = [new ChatMessage { Role = ChatRole.User, Content = prompt }],
            Model = model,
            ReasoningEffort = session.ReasoningEffortOverride,
            Temperature = session.Profile.Limits.Temperature,
            MaxTokens = 2048,
        };

        if (_modelProfiles?.Find(endpoint) is { } profile)
            request = profile.Apply(request, endpoint, session.ReasoningEffortOverride);
        var text = new StringBuilder();
        await foreach (var chunk in client.StreamAsync(request, cancellationToken))
        {
            if (chunk.Kind == LlmChunkKind.ContentDelta)
            {
                text.Append(chunk.Text);
                onDelta?.Invoke(chunk.Text);
            }
        }

        return text.ToString();
    }
}
