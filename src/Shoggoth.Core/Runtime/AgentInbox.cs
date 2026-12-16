using System.Collections.Concurrent;
using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Inbox агентов (DESIGN.md §7) — вынесен из AgentSupervisor (аудит, разрез
/// бог-класса): постановка сообщений (Send/EnqueueToAgent), слив в разговор
/// (DrainInbox), поиск агента (FindAgent) и персистентность очереди.
///
/// Границы с супервайзером: очередь и её персистентность меняются атомарно под
/// <c>InboxGate</c> сессии (иначе гонка со сливом хода: потеря/дубль сообщения);
/// мутация разговора — под <c>ConversationGate</c> (порядок локов: InboxGate →
/// ConversationGate). Пробуждение (<c>wake</c>) и raise SessionsChanged —
/// колбэки супервайзера: wake-канал и live-событие остаются его собственностью.
/// </summary>
public sealed class AgentInbox
{
    private readonly ConcurrentDictionary<AgentId, AgentSession> _sessions;
    private readonly IAgentStore? _store;
    private readonly IEventLog _events;
    private readonly AgentLinkTracker _links;
    private readonly Action<AgentId> _wake;
    private readonly Action _raiseSessionsChanged;

    /// <summary>
    /// Закреплённые файлы проекта (WORKSPACE_V2): список уходит ПЕРВОМУ
    /// сообщению каждого агента (директор и субагенты знают документацию,
    /// не пересказывая её в каждом задании). Null — фича выключена.
    /// </summary>
    private readonly PinnedFilesService? _pinned;

    public AgentInbox(
        ConcurrentDictionary<AgentId, AgentSession> sessions,
        IAgentStore? store,
        IEventLog events,
        AgentLinkTracker links,
        Action<AgentId> wake,
        Action raiseSessionsChanged,
        PinnedFilesService? pinned = null)
    {
        _sessions = sessions;
        _store = store;
        _events = events;
        _links = links;
        _wake = wake;
        _raiseSessionsChanged = raiseSessionsChanged;
        _pinned = pinned;
    }

    /// <summary>Сессия по id или исключение (гонка «убили между проверкой и Send»).</summary>
    private AgentSession GetSession(AgentId id) =>
        _sessions.TryGetValue(id, out var session)
            ? session
            : throw new InvalidOperationException($"Агент {id} не найден");

    /// <summary>
    /// Положить сообщение в inbox агента (DESIGN.md §7). Сначала файл (источник
    /// истины), потом зеркало в сессии — при крахе сообщение не потеряется.
    /// Разбуживание — явным ходом.
    /// </summary>
    /// <param name="wake">
    /// Ставить ли агента в очередь пробуждения. false — когда вызывающий сразу
    /// сам исполняет ход (DelegateTaskTool/Diagnostics): иначе wake-цикл гонится
    /// с прямым ходом, и проигравший гонку убивает агента посреди обработки
    /// (волна 3, W3-4).
    /// </param>
    public void Send(
        AgentId id,
        string text,
        string from = Actors.Human,
        bool wake = true,
        IReadOnlyList<ChatAttachment>? attachments = null)
    {
        var entry = EnqueueMessage(id, text, from, attachments);
        _raiseSessionsChanged();
        _events.Append(entry);
        if (wake) _wake(id);
    }

    // При назначении задачи супервайзер сам уведомляет слушателей и будит
    // агента, когда сообщение уже сохранено и агент снова доступен.
    internal DomainEvent EnqueueMessage(
        AgentId id, string text, string from, IReadOnlyList<ChatAttachment>? attachments = null)
    {
        var session = GetSession(id);

        // CHAT_STYLE_EDGES (волна 4): ребро-поток в графе, если отправитель —
        // агент. Формат «agent:{id}» задаёт ToolContext.Actor; «human»/
        // «runtime» ребра не рисуют (человек — не нода графа).
        var senderAgentId = Actors.ParseAgentId(from);
        if (senderAgentId is not null)
        {
            _links.Record(senderAgentId, id.Value, DateTimeOffset.UtcNow);
        }

        // Очередь и её персистентность меняются атомарно (иначе гонка с dequeue
        // хода: сообщение могло бы потеряться или продублироваться). Проверка
        // «первое ли сообщение» — под тем же локом (иначе два конкурентных
        // Send оба увидели бы пустой inbox и оба приклеили бы блок).
        InboxMessage message;
        lock (session.InboxGate)
        {
            if (_pinned is not null && IsFirstMessage(session))
            {
                text = AppendPinnedFiles(text);
            }

            message = new InboxMessage(text, from, DateTimeOffset.UtcNow)
            {
                DeliveryId = Guid.NewGuid(),
                Attachments = attachments is { Count: > 0 } ? [.. attachments] : null,
            };

            // Ошибка записи допускает ручную повторную отправку без скрытой копии в памяти.
            _store?.SaveInbox(id.Value, [.. session.Inbox, message]);
            session.Inbox.Enqueue(message);
        }

        // Waiting (DESIGN §4.4): сообщение в inbox, ход ещё не стартовал — UI
        // показывает «ждёт». Ход под тем же lock(session) ставит Running, конец
        // хода — Idle; из Running/Dead не трогаем (гонки нет: переход только из
        // Idle, а TryBeginTurn+Running идут под тем же локом).
        lock (session)
        {
            if (session.Agent.State == AgentState.Idle)
            {
                session.Agent.State = AgentState.Waiting;
            }
        }

        return new DomainEvent
        {
            Type = DomainEventTypes.MessageEnqueued,
            PayloadJson = JsonSerializer.Serialize(
                new
                {
                    to = id.Value,
                    from,
                    text,
                    // MULTIMODAL (волна 2): пути вложений в payload (для
                    // observability; сами байты в событии не дублируем).
                    attachments = attachments is { Count: > 0 }
                        ? attachments.Select(a => a.Path).ToArray()
                        : null,
                },
                DomainJson.Options),
            Actor = from,
        };
    }

    /// <summary>
    /// Первое ли это сообщение агенту (WORKSPACE_V2, закреплённые файлы):
    /// inbox пуст И в разговоре ещё нет user-сообщений (system-промпт при
    /// спавне — не сообщение). Вызывается под InboxGate; чтение разговора —
    /// под ConversationGate (порядок локов: InboxGate → ConversationGate).
    /// </summary>
    private bool IsFirstMessage(AgentSession session)
    {
        if (session.Inbox.Count > 0)
        {
            return false;
        }

        lock (session.ConversationGate)
        {
            return !session.Conversation.Any(m => m.Role == ChatRole.User);
        }
    }

    /// <summary>
    /// Приклеить к ПЕРВОМУ сообщению список закреплённых файлов проекта:
    /// директор и субагенты получают документацию сразу, не пересказывая её
    /// в каждом задании. Пустой список — текст без изменений.
    /// </summary>
    private string AppendPinnedFiles(string text)
    {
        var pins = _pinned!.List();
        if (pins.Count == 0)
        {
            return text;
        }

        var lines = pins.Select(pin => $"- {ResolvePinPath(pin)}");
        return string.Concat(
            text,
            "\n\n[Закреплённые файлы проекта — документация. ",
            "Прочитай перед работой (read_file):]\n",
            string.Join("\n", lines));
    }

    /// <summary>
    /// Путь пина для списка: абсолютный — как есть; относительный (пин_file
    /// директора) — через WorkDir владельца пина, если сессия жива.
    /// </summary>
    private string ResolvePinPath(PinnedFile pin)
    {
        if (Path.IsPathRooted(pin.Path))
        {
            return pin.Path;
        }

        if (pin.AgentId is { } ownerId
            && _sessions.TryGetValue(new AgentId(ownerId), out var owner)
            && owner.WorkDir is { } workDir)
        {
            try
            {
                return Path.GetFullPath(Path.Combine(workDir, pin.Path));
            }
            catch (Exception)
            {
                // Некорректный путь — отдаём как есть.
            }
        }

        return pin.Path;
    }

    /// <summary>
    /// Положить сообщение в inbox цели: под InboxGate (гонка с Send/dequeue),
    /// с персистентностью (иначе сообщение теряется при рестарте — в отличие
    /// от Send) и с пробуждением цели. ПЕРВОЕ сообщение цели — со списком
    /// закреплённых файлов (та же семантика, что у <see cref="Send"/>).
    /// </summary>
    public void EnqueueToAgent(AgentId target, InboxMessage message)
    {
        if (!_sessions.TryGetValue(target, out var session))
        {
            return; // получатель убит — сообщению некуда
        }

        lock (session.InboxGate)
        {
            if (_pinned is not null && IsFirstMessage(session))
            {
                message = message with { Text = AppendPinnedFiles(message.Text) };
            }

            session.Inbox.Enqueue(message with { DeliveryId = Guid.NewGuid() });
            PersistInbox(session);
        }

        _raiseSessionsChanged();
        _wake(target);
    }

    /// <summary>
    /// Слить ВЕСЬ inbox в разговор как user-сообщения (вход хода: супервайзер
    /// зовёт перед стартом цикла). Под InboxGate; мутация разговора — под
    /// ConversationGate (порядок локов: InboxGate → ConversationGate).
    /// </summary>
    /// <returns>
    /// Был ли в батче не-human источник (agent/runtime/system). true — ход
    /// автономный (триггер — задача/директор), финальный текст идёт спавнеру;
    /// false — весь батч human (или inbox пуст) — юзер-ход, маршрутизацию
    /// решает тогл «кому уходит ответ» (DIRECTOR_PROTOCOL, волна 2).
    /// </returns>
    public bool DrainInbox(AgentSession session, Action<AgentSession> persistHistory)
    {
        lock (session.InboxGate)
        {
            if (session.Inbox.Count == 0) return false;

            var hasNonHumanSource = session.Inbox.Any(m => m.From != Actors.Human);
            lock (session.ConversationGate)
            {
                var start = session.Conversation.Count;
                foreach (var message in session.Inbox)
                    session.Conversation.Add(ToUserChatMessage(session, message));

                // Пока история не записана, очередь остаётся источником истины.
                // При сбое между двумя записями RestoreSessions сверит DeliveryId.
                try
                {
                    if (_store is not null) persistHistory(session);
                }
                catch
                {
                    session.Conversation.RemoveRange(start, session.Conversation.Count - start);
                    throw;
                }
            }

            session.Inbox.Clear();
            PersistInbox(session);
            return hasNonHumanSource;
        }
    }

    /// <summary>
    /// Поиск агента по id (точному или префиксу) либо по имени. Принимает и
    /// канонный формат актора «agent:{id}» (SEND_ADDRESSING): префикс
    /// используется повсеместно («[сообщение от agent:{id}]», события, промпты
    /// источников) — модель естественно передаёт его в to/agent тулз доставки,
    /// а без снятия префикса адрес не резолвился и сообщение терялось.
    /// </summary>
    public AgentSession? FindAgent(string reference)
    {
        // Пустой reference — никого: StartsWith("") истина для всех, и находился
        // бы первый попавшийся агент (урок M-11 в TerminalRouter — теперь guard
        // внутри метода, а не в каждом вызывающем).
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        // «agent:{id}» → id. Для «human»/«runtime»/«system» и голого «agent:»
        // ParseAgentId возвращает null — остаётся исходная строка (никого не
        // найдёт, но и не сломает сопоставление).
        var normalized = Actors.ParseAgentId(reference) ?? reference;

        foreach (var session in _sessions.Values)
        {
            if (string.Equals(session.Agent.Id.Value, normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(session.Agent.Name, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return session;
            }
        }

        foreach (var session in _sessions.Values)
        {
            if (session.Agent.Id.Value.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return session;
            }
        }

        return null;
    }

    /// <summary>Записать очередь inbox в стор (вызывается под InboxGate).</summary>
    private void PersistInbox(AgentSession session)
    {
        if (_store is not null)
        {
            _store.SaveInbox(session.Agent.Id.Value, session.Inbox.ToList());
        }
    }

    /// <summary>
    /// Конвертация inbox-сообщения в user-сообщение разговора (вызывается под
    /// InboxGate; добавление в разговор — под ConversationGate у вызывающего).
    /// </summary>
    private static ChatMessage ToUserChatMessage(AgentSession session, InboxMessage message) => new()
    {
        Id = session.MessageIds.Next++,
        DeliveryId = message.DeliveryId,
        Role = ChatRole.User,
        // Префикс в контенте остаётся: его видит МОДЕЛЬ (кто написал).
        // CHAT_STYLE_EDGES (волна 2): From дублируется структурно — для UI
        // (подпись «user» / «от {имя}» вместо парсинга текста).
        Content = $"[сообщение от {message.From}] {message.Text}",
        From = message.From,
        Timestamp = DateTimeOffset.UtcNow,
        // MULTIMODAL (волна 2): вложения из inbox → в разговор (ссылки, не
        // base64). Клиент инлайнит их в запрос, если у endpoint'а есть зрение.
        Attachments = message.Attachments is { Count: > 0 } ? [.. message.Attachments] : null,
    };
}
