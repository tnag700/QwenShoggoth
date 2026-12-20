using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Projects;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Tools;

namespace Shoggoth.Host;

public sealed record EfficiencyFinding(string Title, string Detail, string Advice,
    EfficiencyPoint Target, bool Hypothesis = false, IReadOnlyList<EfficiencyPoint>? Outputs = null);

/// <summary>Один сеанс и только доступная часть истории. Очередь и итоги ходов считаются отдельно.</summary>
public sealed record AgentEfficiencyReport(string Sample, bool Measured, IReadOnlyList<EfficiencyFinding> Findings)
{
    public const int LargeChars = 50_000;
    public const long SlowMs = 10_000;
    public const int Repetitions = 3;

    public static string? CheckPolicy(EfficiencyPoint target, AgentProfile? profile)
    {
        if (target.Evidence.Outcome != CallOutcome.Denied || target.Tool is not { } name || profile is null)
            return null;
        var allowed = TerminalTools.IsTerminal(name)
            ? ToolPolicy.IsTerminalAllowed(profile, name)
            : ToolPolicy.IsRegistryAllowed(profile, name);
        return allowed
            ? "Сейчас профиль разрешает вызов. Сверьте дату отказа с изменениями профиля."
            : "Сейчас профиль запрещает вызов. Выберите разрешённый инструмент для этой роли.";
    }

    public static string? Wait(SlotWait? queue, bool retry, bool active = true, bool otherActive = false)
    {
        if (active && !otherActive && queue?.Loading is { } loading) return loading;
        var slot = active && !otherActive && queue is { Position: > 0 }
            ? $"{queue.Label}. Проверьте доступность совместимого слота." : null;
        const string pause = "Пауза перед повтором. Дождитесь следующей попытки.";
        return retry ? slot is null ? pause : $"{slot} {pause}" : slot;
    }

    public static (string ServerId, string Slot, string DotClass, string Title)? WarmSlot(AgentSupervisor active, AgentSession session, IReadOnlyList<SlotLease> usage)
    {
        if (session.Running || session.Compacting || session.HeldSlotLease is not { IsHeld: true } held
            || active.FindSession(session.Agent.Id) != session)
            return null;
        var matches = usage.Where(l => l.AgentId == session.Agent.Id.Value && l.ServerId == held.ServerId).ToArray();
        var slot = matches is [{ Capacity: > 1, SlotIndex: >= 0 } lease] ? $"[{lease.SlotIndex}] ⏸" : "⏸";
        return (held.ServerId, slot, "off", $"Ответ завершён. Между ходами хост удерживает для агента локальный слот сервера {held.ServerId}.");
    }

    // SlotManager общий. Pause только запросил отмену, и у предыдущего
    // проекта ещё может оставаться позиция или аренда с тем же коротким ID.
    public static bool OwnsSlot(ProjectRegistry projects, AgentSession session)
    {
        var id = session.Agent.Id;
        var owner = projects.Active;
        return (session.Running || session.Compacting) && owner?.Supervisor.FindSession(id) == session &&
            !projects.Containers.Any(project => project != owner &&
                project.Supervisor.FindSession(id) is { } other && (other.Running || other.Compacting));
    }

    public static SlotWait? QueueFor(ProjectRegistry projects, SlotManager slots, AgentSession session) =>
        slots.QueueFor(session.Agent.Id.Value) is { } wait && OwnsSlot(projects, session) ? wait : null;

    public static (string DotClass, string Title) ServerPriority(SlotManager slots, string head)
    {
        var prefix = $"Первый в списке — {head}.";
        var endpoint = slots.RoutedEndpoints.FirstOrDefault(e => e.Id == head);
        if (endpoint is null)
            return ("off", $"{prefix} Сейчас недоступен для выбора.");
        if (!endpoint.Enabled)
            return ("off", $"{prefix} Выбор сервера отключён в настройках.");
        return slots.GetState(head) == EndpointState.Up
            ? ("ok", $"{prefix} По данным хоста сервер доступен. Свободный слот не гарантирован.")
            : ("err", $"{prefix} По данным хоста сервер недоступен.");
    }

    public static AgentEfficiencyReport Build(EfficiencyHistory history, bool hypotheses = false)
    {
        var calls = history.Points.Where(p => p.Position > 0).ToArray();
        var answers = history.Points.Where(p => p.Position == 0).ToArray();
        var sample = $"История · последние {history.Window} из {history.Total} сообщений " +
            $"(до {EfficiencyHistory.Limit}) · измерены вызовы {calls.Length}/{history.Tools}, " +
            $"длительность {calls.Count(p => p.DurationMs.HasValue)}/{history.Tools}, " +
            $"ответы {answers.Length}/{history.Answers}";
        var rows = new List<EfficiencyFinding>();
        AddOutcomes(calls, rows);
        AddAnswers(answers, rows);
        AddVolume(calls, rows, hypotheses);
        return new(sample, history.Points.Count > 0, rows.OrderByDescending(row => row.Target.Id).ToArray());
    }

    private static void AddOutcomes(EfficiencyPoint[] calls, List<EfficiencyFinding> rows)
    {
        var groups = new Dictionary<(CallOutcome Outcome, string? Tool),
            (int Count, int Skipped, int LastSkipped, bool Incomplete, EfficiencyPoint Last)>();
        for (var i = 0; i < calls.Length; i++)
        {
            var call = calls[i];
            var outcome = call.Evidence.Outcome;
            if (outcome is CallOutcome.None or CallOutcome.Canceled or CallOutcome.Routed
                or CallOutcome.SkippedFailure or CallOutcome.SkippedLimit or CallOutcome.SkippedTerminal)
                continue;
            var skipped = 0;
            while (i + skipped + 1 < calls.Length &&
                   calls[i + skipped + 1] is { Evidence.Outcome: CallOutcome.SkippedFailure } tail &&
                   tail.AssistantId == call.AssistantId && tail.Position > call.Position)
                skipped++;
            var next = i + skipped + 1;
            var incomplete = call.Position + skipped < call.BatchSize &&
                (skipped > 0 || next == calls.Length || calls[next].AssistantId != call.AssistantId);
            var key = (outcome, call.Tool);
            var previous = groups.GetValueOrDefault(key);
            groups[key] = (previous.Count + 1, previous.Skipped + skipped, skipped, previous.Incomplete || incomplete, call);
        }

        foreach (var (key, group) in groups)
        {
            var (title, advice) = key.Outcome switch
            {
                CallOutcome.Denied => ("Запрет профиля", "Проверьте роль и разрешения профиля."),
                CallOutcome.InactiveShelf => ("Группа неактивна", "Сверьте активные полки инструментов."),
                CallOutcome.Timeout => ("Тайм-аут", "Сверьте объём операции и лимит времени."),
                CallOutcome.ExitCode => ("Неожиданный код выхода", "Сверьте команду и допустимый код выхода."),
                CallOutcome.Operation => ("Ошибка операции", "Проверьте входные условия операции."),
                CallOutcome.MissingRegistry => ("Реестр недоступен", "Проверьте подключение инструментов."),
                CallOutcome.InvalidArguments => ("Отклонены аргументы", "Проверьте структуру запроса."),
                CallOutcome.UnknownTool => ("Имя вне реестра", "Сверьте список доступных инструментов."),
                _ => ("", "")
            };
            if (title.Length == 0) continue;

            var call = group.Last;
            var time = call.DurationMs is { } ms ? $"{ms} мс" : "—";
            var detail = $"{group.Count} из {calls.Length} · последний вызов №{call.Position} · {time}";
            if (group.Incomplete)
                detail += group.Skipped > 0
                    ? $" · пропущено не менее {group.Skipped} (неполные данные)"
                    : " · число пропусков неизвестно (неполные данные)";
            else if (group.Skipped > 0)
            {
                detail += $" · пропущено {group.Skipped}";
                if (group.Count > 1) detail += $" (в последнем пакете {group.LastSkipped})";
            }
            rows.Add(new($"{title} · {call.Tool ?? "инструмент"}", detail, advice, call));
        }
    }

    private static void AddAnswers(EfficiencyPoint[] answers, List<EfficiencyFinding> rows)
    {
        var duplicates = answers.Where(a => a.Evidence.RemovedDuplicates > 0).ToArray();
        if (duplicates.Length > 0)
            rows.Add(new("Дубли внутри ответа",
                $"Удалено {duplicates.Sum(a => (long)a.Evidence.RemovedDuplicates!.Value)} · " +
                $"в {duplicates.Length} из {answers.Length} ответов",
                "Сверьте аргументы вызовов в последнем таком ответе.", duplicates[^1]));
        var lengths = answers.Where(a => a.Evidence.LengthLimit == true).ToArray();
        if (lengths.Length > 0)
            rows.Add(new("Лимит длины", $"Признак length в {lengths.Length} из {answers.Length} ответов",
                "Проверьте, завершён ли последний такой ответ.", lengths[^1]));
    }

    private static void AddVolume(EfficiencyPoint[] calls, List<EfficiencyFinding> rows, bool hypotheses)
    {
        foreach (var group in calls.GroupBy(c => c.Tool))
        {
            var capped = group.Where(c => c.Output is not null ||
                c.SizeVerified && c.Evidence.OriginalChars > c.Evidence.SavedChars).ToArray();
            if (capped.Length > 0)
            {
                var last = capped[^1];
                var outputs = capped.Where(c => c.Output is not null).Reverse().ToArray();
                var detail = $"Превью для {capped.Length} из {group.Count()} · " +
                    $"последний результат {last.Evidence.OriginalChars} → {last.Evidence.SavedChars} симв.";
                var advice = outputs.Length == 0 ? "Нет данных для проверки файла. Сверьте превью в чате." :
                    "Проверьте сохранённый вывод. Для поиска укажите фразу из интересующей строки.";
                if (group.Key is not null && last.Output?.Sha256 is { } hash)
                {
                    var same = outputs.Count(c => c.Output?.Sha256 == hash);
                    if (same > 1)
                    {
                        detail += $" · SHA-256 очищенного вывода совпадает у {same} записей";
                        advice = "Сверьте одно вложение. Если нужны изменения, сравните входные данные вызовов.";
                    }
                }
                rows.Add(new($"AutoCap · {group.Key ?? "инструмент"}", detail, advice, last, Outputs: outputs));
            }
            if (group.Key is null) continue;
            var executed = group.Where(c => c.Evidence.Outcome is CallOutcome.None or CallOutcome.Operation
                or CallOutcome.Timeout or CallOutcome.ExitCode).ToArray();
            var large = executed.Where(c => c.SizeVerified && c.Evidence.SavedChars >= LargeChars).ToArray();
            if (large.Length >= Repetitions)
                rows.Add(new($"Крупный вывод · {group.Key}",
                    $"{large.Length} из {executed.Count(c => c.SizeVerified)} от {LargeChars} симв. · " +
                    $"сохранено {large.Sum(c => (long)c.Evidence.SavedChars!.Value)} симв.",
                    hypotheses ? "Возможно, часть вывода лишняя. Попробуйте фильтр." :
                        group.Key == ToolNames.ReadFile ? "Для read_file задайте начало и число строк через offset и limit." :
                        "Выберите нужные строки или ограничьте объём результата на стороне инструмента.",
                    large[^1], hypotheses));
            var slow = executed.Where(c => c.DurationMs >= SlowMs).ToArray();
            if (slow.Length >= Repetitions)
                rows.Add(new($"Длительные вызовы · {group.Key}",
                    $"{slow.Length} из {executed.Count(c => c.DurationMs.HasValue)} от {SlowMs} мс · " +
                    $"последний {slow[^1].DurationMs} мс",
                    hypotheses ? "Возможна задержка в инструменте. Проверьте этапы операции." :
                        "Сверьте с обычной длительностью этой операции, например сборки.",
                    slow[^1], hypotheses));
        }
    }
}
