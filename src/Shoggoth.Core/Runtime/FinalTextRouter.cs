using System.Text.Json;
using System.Text.RegularExpressions;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Runtime;

/// <summary>
/// Куда ушёл финальный текст хода (SLOT_LIFETIME): от этого зависит, освобождать
/// ли серверный слот или держать его за сессией до следующего хода.
/// </summary>
public enum FinalTextRoute
{
    /// <summary>Отчёт ушёл спавнеру в inbox (автономный ход / тогл выкл) → слот свободен.</summary>
    ToSpawner,

    /// <summary>
    /// Текст остался в чате как ответ ЧЕЛОВЕКУ, у агента есть живой спавнер
    /// (воркер/менеджер) → слот ДЕРЖИМ: человек может продолжить, следующий ход
    /// переиспользует тёплый слот (иначе — пересчёт KV с нуля).
    /// </summary>
    AnsweredHuman,

    /// <summary>
    /// Текст остался в чате, но отчитываться некому (директор без спавнера /
    /// сирота / сам себе спавнер) → слот свободен: вышестоящего нет, держать нечего.
    /// </summary>
    DirectorChat,
}

/// <summary>
/// Маршрутизация финального текста хода начальству (DIRECTOR_PROTOCOL §2-3),
/// вынесена из <see cref="AgentSupervisor"/> (CONSOLIDATION, фронт
/// AgentSupervisor). Чистовой текст = отчёт спавнеру: адрес — <c>Agent.SpawnedBy</c>;
/// если живой агент — EnqueueToAgent + Wake. Спавнера нет / это сам директор —
/// текст остаётся в чате, пуша нет. LastReport и домен-событие пишутся всегда
/// (list_agents/agent_status не слепнут). Реатач сироты (спавнер мёртв) делает
/// Kill — к моменту вызова SpawnedBy уже обновлён.
///
/// Зависимости — только через делегаты и сервисы: словарь сессий и пробуждение
/// остаются собственностью супервайзера, а <c>Attention</c> читается через
/// провайдер — хост ставит его после конструирования супервайзера.
/// </summary>
public sealed class FinalTextRouter
{
    private readonly Func<AgentId, AgentSession?> _findSession;
    private readonly Func<IReadOnlyCollection<AgentSession>> _allSessions;
    private readonly IEventLog _events;
    private readonly AgentInbox _inbox;
    private readonly Action<AgentId> _wake;
    private readonly AgentLinkTracker _links;
    private readonly Func<AttentionService?> _attention;

    public FinalTextRouter(
        Func<AgentId, AgentSession?> findSession,
        Func<IReadOnlyCollection<AgentSession>> allSessions,
        IEventLog events,
        AgentInbox inbox,
        Action<AgentId> wake,
        AgentLinkTracker links,
        Func<AttentionService?> attention)
    {
        _findSession = findSession;
        _allSessions = allSessions;
        _events = events;
        _inbox = inbox;
        _wake = wake;
        _links = links;
        _attention = attention;
    }

    /// <summary>
    /// Маршрутизирует финальный текст хода начальству.
    /// <paramref name="isUserTurn"/> — юзер-ход (весь батч human или пустой):
    /// тогда тогл «Юзер» оставляет текст в чате; автономный ход — всегда
    /// спавнеру (тогл игнорируется, DIRECTOR_PROTOCOL волна 2).
    /// <paramref name="senderDiagnostic"/> — результат ТЕКУЩЕГО хода отправителя
    /// (его ошибка/предупреждение). Блок статуса подчинённых собирается до того,
    /// как супервайзер запишет его в <c>session.LastError</c> (в finally), поэтому
    /// для строки отправителя берём этот аргумент, а не устаревший <c>LastError</c>
    /// (аудит #136: иначе новый успешный отчёт нёс бы ОШИБКУ прошлого хода).
    /// </summary>
    /// <returns>Куда ушёл текст — для решения об удержании/освобождении слота
    /// (SLOT_LIFETIME): только <see cref="FinalTextRoute.AnsweredHuman"/> держит слот.</returns>
    public FinalTextRoute Route(
        AgentSession session,
        string text,
        bool isUserTurn,
        string? senderDiagnostic = null) =>
        Route(session, text, isUserTurn, senderDiagnostic, workerChecks: null);

    internal FinalTextRoute Route(
        AgentSession session,
        string text,
        bool isUserTurn,
        string? senderDiagnostic,
        WorkerTurnChecks? workerChecks)
    {
        session.LastReport = text;
        var actor = Actors.Agent(session.Agent.Id.Value);
        // USER_ATTENTION: сигнал «посмотри на меня» — только когда отчёт truly
        // финальный: ни один потомок не в ходу (не держит слот и не ждёт его в
        // очереди), т.е. больше никто не сможет отчитаться. Пока хоть один
        // подчинённый активен, «финал» ложен (решение владельца 2026-12-13).
        // Решение сохраняется в самом событии (issue #51): restore из журнала не
        // может вычислить его заново — состояние потомков к тому моменту другое.
        // Пишем до маршрутных веток: нужно и для suppressed (отчёт ушёл в
        // результат тула).
        var showSignal = !HasActiveDescendant(session.Agent.Id);
        var finalReport = new DomainEvent
        {
            Type = DomainEventTypes.AgentFinalReport,
            PayloadJson = JsonSerializer.Serialize(
                new { agent = session.Agent.Id.Value, report = text, signal = showSignal }, DomainJson.Options),
            Actor = actor,
        };
        _events.Append(finalReport);
        if (showSignal)
        {
            _attention()?.Record(session.Agent.Id.Value, AttentionSignalKind.FinalReport, text, finalReport.Timestamp);
        }

        // Тогл «кому уходит ответ» (DIRECTOR_PROTOCOL, волна 2): на юзер-ходе
        // (весь батч human или пустой) с включённым «Юзер» финальный текст
        // остаётся в чате — юзер принял роль принимающего на свой риск.
        // Автономный ход (isUserTurn=false, есть не-human источник) тогл
        // игнорирует: отчёт обязан дойти до начальства.
        if (isUserTurn && session.FinalAnswerToUser)
        {
            // Ответ ушёл человеку. Держим слот, только если есть живому кому
            // докладывать (воркер/менеджер); директору (спавнера нет) — нечем
            // отчитаться, слот освобождаем.
            return HasLiveSpawner(session)
                ? FinalTextRoute.AnsweredHuman
                : FinalTextRoute.DirectorChat;
        }

        var spawnerId = session.Agent.SpawnedBy;
        if (spawnerId is null)
        {
            return FinalTextRoute.DirectorChat; // Спавнера нет (директор на бутстрапе).
        }

        var spawner = spawnerId.Value;
        if (spawner == session.Agent.Id)
        {
            return FinalTextRoute.DirectorChat; // Это сам директор.
        }

        if (_findSession(spawner) is not { } recipient)
        {
            return FinalTextRoute.DirectorChat; // Спавнер мёртв (сирота), реатач делает Kill.
        }

        // Статус подчинённых — в конец отчёта (DIRECTOR_PROTOCOL): получатель
        // (директор/менеджер) видит состояние всей команды и может переиспользовать
        // или убить лишнего, не вызывая list_agents на каждый отчёт.
        var statusBlock = BuildSubordinateStatus(spawner, session.Agent.Id, senderDiagnostic);
        var reportText = statusBlock.Length == 0 ? text : text + "\n\n" + statusBlock;
        if (workerChecks is not null && recipient.Profile.EffectiveRole is AgentRole.Manager or AgentRole.Director)
        {
            reportText += "\n\n" + workerChecks.Summary();
        }

        // CHAT_STYLE_EDGES: отчёт наверх — связь «подчиненный → директор» для
        // восходящего импульса щупальца в /workspace. Нисходящие (сообщение
        // директору) уже пишутся в AgentInbox.Send.
        _links.Record(session.Agent.Id.Value, spawner.Value, DateTimeOffset.UtcNow);

        _inbox.EnqueueToAgent(
            spawner,
            new InboxMessage(reportText, actor, DateTimeOffset.UtcNow));
        _wake(spawner);
        return FinalTextRoute.ToSpawner; // Отчёт ушёл наверх — слот свободен.
    }

    /// <summary>
    /// Есть ли у агента АКТИВНЫЙ потомок — тот, кто сейчас в ходу
    /// (<see cref="AgentSession.Running"/>). Ход держит серверный слот на всё
    /// своё время (SLOT_LIFETIME) и ждёт слот в очереди внутри хода — так что
    /// Running == «занят слот или стоит в очереди на него». Убитые удалены из
    /// словаря сессий; простоящий потомок (Idle, слот не держит) активным не
    /// считается — он сам по себе никому не напишет.
    ///
    /// Обход: у каждой сессии поднимаемся вверх по цепочке <c>SpawnedBy</c>, пока
    /// не найдём <paramref name="id"/> (дерево подчинённых любой глубины); guard
    /// — защита от циклов в данных. Нужен для USER_ATTENTION: «финальный отчёт»
    /// пишем, только когда ни один подчинённый не сможет отчитаться позже.
    /// </summary>
    private bool HasActiveDescendant(AgentId id)
    {
        foreach (var session in _allSessions())
        {
            var cur = session.Agent.SpawnedBy;
            for (var guard = 0; cur is not null && guard < 64; guard++)
            {
                if (cur.Value.Equals(id))
                {
                    // session — потомок id. Активен ли он (в ходу)?
                    if (session.Running)
                    {
                        return true;
                    }
                    break; // потомок найден, но простоял — смотрим остальных
                }
                if (_findSession(cur.Value) is not { } parent)
                {
                    break; // родитель мёртв/неизвестен — цепочка обрывается
                }
                cur = parent.Agent.SpawnedBy;
            }
        }
        return false;
    }

    /// <summary>
    /// Есть ли у агента живой вышестоящий (спавнер ≠ сам агент, найден в сессиях)?
    /// От этого зависит, держим ли слот после ответа человеку (SLOT_LIFETIME):
    /// воркеру/менеджеру есть кому докладывать позже — слот тёплый; директору
    /// некому — слот свободен.
    /// </summary>
    private bool HasLiveSpawner(AgentSession session)
    {
        var spawnerId = session.Agent.SpawnedBy;
        if (spawnerId is null)
        {
            return false;
        }

        var spawner = spawnerId.Value;
        return spawner != session.Agent.Id && _findSession(spawner) is not null;
    }

    /// <summary>
    /// Статус подчинённых получателя отчёта: все живые агенты в его поддереве
    /// (цепочка <see cref="Agent.SpawnedBy"/>). Прилипает к концу отчёта, уходящего
    /// начальству: директор/менеджер видит, кого нанял, кто чем занят, последний
    /// отчёт и ошибки — и может переиспользовать или убить лишнего. Пустая строка —
    /// подчинённых нет.
    /// </summary>
    /// <param name="senderId">Отправитель отчёта: его строка статуса берётся из
    /// результата текущего хода (<paramref name="senderDiagnostic"/>), а не из
    /// устаревшего <c>LastError</c> сессии (аудит #136).</param>
    private string BuildSubordinateStatus(AgentId recipient, AgentId senderId, string? senderDiagnostic)
    {
        // BFS по поддереву SpawnedBy (иерархия вкладывается: директор →
        // менеджер → воркеры). visited страхует от цикла.
        var queue = new Queue<AgentId>();
        queue.Enqueue(recipient);
        var visited = new HashSet<AgentId> { recipient };
        var lines = new List<string>();

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var session in _allSessions())
            {
                if (session.Agent.SpawnedBy == current && visited.Add(session.Agent.Id))
                {
                    var error = session.Agent.Id == senderId ? senderDiagnostic : session.LastError;
                    lines.Add(FormatSubordinateLine(session, error));
                    queue.Enqueue(session.Agent.Id);
                }
            }
        }

        if (lines.Count == 0)
        {
            return string.Empty;
        }

        return $"[Статус подчинённых — {lines.Count} {AgentCountNoun(lines.Count)}:]\n"
            + string.Join("\n", lines);
    }

    /// <summary>Строка статуса одного подчинённого: имя, id, состояние, отчёт, ошибка.</summary>
    private static string FormatSubordinateLine(AgentSession session, string? error)
    {
        var agent = session.Agent;
        var line = $"- {agent.Name} ({agent.Id.Value}): {agent.State}";
        if (session.LastReport is { } report)
        {
            line += $", отчёт: {TruncateText(OneLine(report), 80)}";
        }

        if (error is { } err)
        {
            line += $", ОШИБКА: {TruncateText(OneLine(err), 80)}";
        }

        return line;
    }

    /// <summary>
    /// Схлопывает многострочный текст в одну строку (любые пробелы/табы/переносы
    /// → одиночный пробел). Отчёт подчинённого — markdown с заголовками и
    /// списками: если обрезать его «как есть», срез сохраняет переносы строк, и
    /// в чате «## Заголовок» рендерится заголовком (обрывая список подчинённых),
    /// а «**жирный» остаётся висячим — сообщение выглядит обрезанным на полуслове.
    /// Один подчинённый = одна строка статуса.
    /// </summary>
    private static string OneLine(string text) =>
        Regex.Replace(text, @"\s+", " ").Trim();

    /// <summary>Склонение существительного «агент» по числу (1 агент / 2 агента / 5 агентов).</summary>
    internal static string AgentCountNoun(int count)
    {
        var mod100 = count % 100;
        if (mod100 is >= 11 and <= 14)
        {
            return "агентов";
        }

        return (count % 10) switch
        {
            1 => "агент",
            2 or 3 or 4 => "агента",
            _ => "агентов",
        };
    }

    internal static string TruncateText(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
