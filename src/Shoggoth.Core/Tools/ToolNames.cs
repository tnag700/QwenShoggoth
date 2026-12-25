namespace Shoggoth.Core.Tools;

/// <summary>
/// Реестр имён тулз (wire-идентификаторы для модели и UI). Единственный источник
/// строк для <c>ToolDefinition.Name</c> и их потребителей (AgentLoop, ToolCallSummary,
/// политика профиля). Имена стабильны — на них ссылаются профили (AllowedTools/
/// DeniedTools в JSON) и UI.
/// </summary>
public static class ToolNames
{
    // ── Файлы ────────────────────────────────────────────────────────────────
    public const string ReadFile = "read_file";
    public const string WriteFile = "write_file";
    public const string EditFile = "edit_file";
    public const string Grep = "grep";
    public const string SearchOutput = "search_output";

    // ── Shell / PTY ──────────────────────────────────────────────────────────
    public const string Shell = "shell";
    public const string PtyStart = "pty_start";
    public const string PtySend = "pty_send";
    public const string PtyRead = "pty_read";

    // ── Менеджмент (директор) ────────────────────────────────────────────────
    public const string SpawnAgent = "spawn_agent";
    public const string KillAgent = "kill_agent";
    public const string ClearAgentHistory = "clear_agent_history";
    public const string SendToAgent = "send_to_agent";
    public const string ListAgents = "list_agents";
    public const string SetSlotPriority = "set_slot_priority";
    public const string SetAgentSampling = "set_agent_sampling";
    public const string SetProjectWorkDir = "set_project_workdir";
    public const string AgentStatus = "agent_status";
    public const string ReadAgent = "read_agent";
    public const string PinFile = "pin_file";
    public const string UnpinFile = "unpin_file";

    // ── Менеджмент канбана (KANBAN_V2.md) ────────────────────────────────────
    // Канбан V2 — единственный канбан проекта (V1 снесён 2026-12-22). Суффикс
    // `_v2` убран из имён тулз; «V2» оставлен как пометка в коде и доках.
    public const string CreateTask = "create_task";
    public const string ListTasks = "list_tasks";
    public const string MoveTask = "move_task";
    public const string AssignTask = "assign_task";
    public const string TaskHistory = "task_history";
    public const string MyTask = "my_task";
    public const string TaskTodo = "task_todo";

    // ── Самосборка ───────────────────────────────────────────────────────────
    public const string RebuildHarness = "rebuild_harness";

    // ── TODO-план ────────────────────────────────────────────────────────────
    public const string TodoWrite = "todo_write";

    // ── Изображения (TOOL_EXPANSION волна E) ─────────────────────────────────
    public const string LoadImage = "load_image";

    // ── Web (TOOL_EXPANSION волна W) ─────────────────────────────────────────
    public const string WebFetch = "webfetch";

    // ── MCP (волна 2; динамические тулзы серверов — {server}_{tool}) ────────
    public const string McpStatus = "mcp_status";
    public const string McpReload = "mcp_reload";

    // ── Полки (TOOL_SHELVES) ─────────────────────────────────────────────────
    public const string ActivateShelf = "activate_shelf";
    public const string DeactivateShelf = "deactivate_shelf";

    // ── Браузер (BROWSER.md волна 1; полка ToolGroup.Browser) ────────────────
    public const string BrowserNavigate = "browser_navigate";
    public const string BrowserScreenshot = "browser_screenshot";
    public const string BrowserExtract = "browser_extract";
    public const string BrowserClick = "browser_click";
    public const string BrowserType = "browser_type";
    public const string BrowserWait = "browser_wait";

    // ── Браузер (BROWSER.md волна 2) ─────────────────────────────────────────
    public const string BrowserKey = "browser_key";
    public const string BrowserSelect = "browser_select";
    public const string BrowserScroll = "browser_scroll";
    public const string BrowserFind = "browser_find";
    public const string BrowserEvaluate = "browser_evaluate";
    public const string BrowserFetch = "browser_fetch";
    public const string BrowserDownload = "browser_download";
    public const string BrowserUpload = "browser_upload";
    public const string BrowserTabs = "browser_tabs";
    public const string BrowserConsole = "browser_console";
    public const string BrowserNetwork = "browser_network";
    public const string BrowserConfig = "browser_config";

    // ── Roslyn (ROSLYN.md волны 2-3; полка ToolGroup.Roslyn) ────────────────
    public const string RoslynDiagnostics = "roslyn_diagnostics";
    public const string RoslynTrack = "roslyn_track";
    public const string RoslynUntrack = "roslyn_untrack";
    public const string RoslynProjects = "roslyn_projects";
    public const string RoslynSymbol = "roslyn_symbol";
    public const string RoslynDefinition = "roslyn_definition";
    public const string RoslynOutline = "roslyn_outline";
    public const string RoslynClassMap = "roslyn_class_map";
    public const string RoslynReferences = "roslyn_references";
    public const string RoslynCallers = "roslyn_callers";
    public const string RoslynUnusedUsings = "roslyn_unused_usings";
    public const string RoslynRename = "roslyn_rename";
    public const string RoslynMoveType = "roslyn_move_type";
    public const string RoslynReferenceReport = "roslyn_reference_report";

    // ── Скрипты (SCRIPT_BUNDLES: домейн-API V2 + генерация тулз) ──────────────
    public const string AgentsApi = "agents_api";
    public const string DescribeApi = "describe_api";
    public const string CreateTool = "create_tool";
    public const string RemoveTool = "remove_tool";
    public const string BundleStatus = "bundle_status";
    public const string BundleLoad = "bundle_load";
    public const string BundleUnload = "bundle_unload";
    public const string BundleReload = "bundle_reload";

    // ── Терминальные (завершают ход, DESIGN.md §4.3) ─────────────────────────
    // report_done/ask_director удалены (DIRECTOR_PROTOCOL, волна 1): чистовой
    // текст хода маршрутизирует начальству RouteFinalText.
    public const string SendMessage = "send_message";
    public const string YieldUntilMessage = "yield_until_message";

}
