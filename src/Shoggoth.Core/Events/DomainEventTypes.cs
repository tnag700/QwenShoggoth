namespace Shoggoth.Core.Events;

/// <summary>
/// Типы записей журнала событий (DESIGN.md §6.2). Единственный источник строк
/// для <see cref="DomainEvent.Type"/>: вместо магических литералов по сервисам —
/// именованная константа. Значения — wire-формат (events.jsonl), стабильны.
/// </summary>
public static class DomainEventTypes
{
    public const string DecisionAsked = "decision.asked";
    public const string DecisionAnswered = "decision.answered";

    // ── task.* (канбан, DESIGN.md §6.1) ──────────────────────────────────────
    public const string TaskCreated = "task.created";
    public const string TaskStatusChanged = "task.status_changed";
    public const string TaskAssigned = "task.assigned";
    public const string TaskUpdated = "task.updated";
    public const string TaskDecisionLinked = "task.decision_linked";
    public const string TaskDecisionRevoked = "task.decision_revoked";
    public const string TaskDeleted = "task.deleted";
    public const string TaskDescriptionVersioned = "task.description_versioned";
    public const string TaskDescriptionVersionHidden = "task.description_version_hidden";
    public const string TaskCleanupFailed = "task.cleanup_failed";

    /// <summary>Префикс событий задачи (для фильтрации журнала при восстановлении).</summary>
    public const string TaskPrefix = "task.";

    // ── agent.* (жизненный цикл агентов, DESIGN.md §4) ───────────────────────
    public const string AgentSpawned = "agent.spawned";
    public const string AgentKilled = "agent.killed";
    public const string AgentRestoreSkipped = "agent.restore_skipped";
    public const string AgentServerPinned = "agent.server_pinned";
    public const string AgentWorkDirSet = "agent.workdir_set";
    public const string AgentFinalAnswerTarget = "agent.final_answer_target";
    // agent.report_done / agent.asked_director / agent.needs_human удалены
    // вместе с тулзами report_done/ask_director и баннером внимания человеку
    // (DIRECTOR_PROTOCOL, волна 1): их заменяет agent.final_report. Старые
    // записи журнала этих типов читаются как есть (Type — строка wire-формата).
    public const string AgentFinalReport = "agent.final_report";
    public const string AgentReattached = "agent.reattached";
    public const string AgentSentMessage = "agent.sent_message";

    /// <summary>
    /// send_message не доставлен (SEND_ADDRESSING): получатель не найден или
    /// тулза вызвана без to/text. Раньше такой вызов молча глотался — модель
    /// считала сообщение отправленным, адресат не получал ничего (инцидент:
    /// ответ директору через to: «agent:{id}» — префикс не резолвился). Теперь
    /// каждый дроп виден в журнале, а отправитель получает уведомление в inbox.
    /// </summary>
    public const string AgentMessageDropped = "agent.message_dropped";

    /// <summary>
    /// Ход завершился ошибкой (FAILURE_NOTIFICATION): рантайм уведомил спавнера
    /// (inbox + wake). Ошибка больше не глотается молча внутри сессии — директор
    /// видит, кто и на чём упал, и решает: разбудить / переделывать / убить.
    /// </summary>
    public const string AgentTurnFailed = "agent.turn_failed";

    // TEAM_SETUP: ручное редактирование графа (сборка команды до работы).
    public const string AgentRenamed = "agent.renamed";
    public const string AgentReparented = "agent.reparented";
    public const string AgentLockToggled = "agent.lock_toggled";
    public const string AgentPromptOverridden = "agent.prompt_overridden";
    public const string WorkflowApplied = "workflow.applied";

    /// <summary>
    /// Ход агента упал в wake-цикле с необработанным исключением (аудит: раньше
    /// ошибка молча глоталась — баг в ходе был невидим; состояние персистентно,
    /// следующее событие снова разбудит агента, но след в журнале обязателен).
    /// </summary>
    public const string AgentWakeFailed = "agent.wake_failed";

    // ── review.* (ревью и мердж, DESIGN.md §9.2) ─────────────────────────────
    public const string ReviewMergeStarted = "review.merge_started";
    public const string ReviewApproved = "review.approved";
    public const string RegressionChecked = "review.regression_checked";
    public const string MergeCheckStarted = "review.merge_check_started";
    public const string MergeChecked = "review.merge_checked";
    public const string ReviewRejected = "review.rejected";
    public const string ReviewMergedManually = "review.merged_manually";
    public const string ReviewApprovedAwaitingHuman = "review.approved_awaiting_human";
    public const string ReviewRejectedAssigneeGone = "review.rejected_assignee_gone";

    // ── message.* (маршрутизация, DESIGN.md §7) ──────────────────────────────
    public const string MessageEnqueued = "message.enqueued";

    // ── slot.* (слоты/фолбэк, DESIGN.md §5.2) ────────────────────────────────
    public const string SlotFallback = "slot.fallback";

    // ── context.* (компакция, DESIGN.md §16.5) ───────────────────────────────
    public const string ContextCompacted = "context.compacted";

    // ── worktree.* (git-сегрегация, DESIGN.md §9.1) ──────────────────────────
    public const string WorktreeCleanupSkipped = "worktree.cleanup_skipped";
    public const string WorktreeReady = "worktree.ready";
    public const string WorktreeFailed = "worktree.failed";
    public const string WorktreeRemoved = "worktree.removed";
    public const string WorktreeRemoveFailed = "worktree.remove_failed";

    // ── job.* (фоновые джобы, BACKGROUND_JOBS.md волна 1) ─────────────────────
    public const string JobQueued = "job.queued";
    public const string JobStarted = "job.started";
    public const string JobStepDone = "job.step_done";
    public const string JobDone = "job.done";
    public const string JobFailed = "job.failed";

    // ── todo.* (TODO-план агента, DESIGN.md §19) ─────────────────────────────
    public const string TodoUpdated = "todo.updated";

    // ── browser.* (вкладки агентов, BROWSER.md §7.3) ─────────────────────────
    /// <summary>Вкладка создана (ленивый спавн при первом browser-вызове).</summary>
    public const string BrowserSpawned = "browser.spawned";

    /// <summary>Вкладка закрыта (kill агента / пауза проекта / shutdown).</summary>
    public const string BrowserClosed = "browser.closed";

    /// <summary>Навигация вкладки (url/title изменились).</summary>
    public const string BrowserNavigated = "browser.navigated";

    /// <summary>Не удалось закрыть вкладку при kill агента (best-effort, не фатально).</summary>
    public const string BrowserCloseFailed = "browser.close_failed";

    /// <summary>
    /// Скачивания агента заархивированы при его удалении (BROWSER.md §4.4):
    /// директор мог забыть, что агент что-то скачал — файлы переезжают в
    /// archive/agents/&lt;id&gt;/downloads/ проекта под айдишником агента.
    /// </summary>
    public const string AgentDownloadsArchived = "agent.downloads_archived";

    // ── system.* (служебные) ─────────────────────────────────────────────────
    public const string SystemEventError = "system.event_error";
}
