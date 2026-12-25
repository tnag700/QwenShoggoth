using Shoggoth.Core.Agents;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Events;

namespace Shoggoth.Core.Tools;

internal enum ToolFailure
{
    None,
    Denied,
    Operation,
    ExitCode,
    Timeout,
}

/// <summary>
/// Контекст исполнения тулзы (аналог ToolContext в QP, DESIGN.md §16.6):
/// агент, рабочая директория, задача. WorkDir — worktree агента
/// (git-сегрегация, Phase 2); null — не настроен.
/// </summary>
public sealed class ToolContext
{
    public required AgentId AgentId { get; init; }

    internal WorkerTurnChecks? WorkerChecks { get; init; }

    /// <summary>
    /// Профиль агента хода (ROLE_TOOL_ACCESS): тулзы, чьи описания/каталоги
    /// они рендерят (activate_shelf, индекс полок), фильтруют список тулз по
    /// <see cref="Tools.ToolPolicy"/>, чтобы обещание в промпте не расходилось
    /// с фактическим доступом (issue #135). Null — тесты/прямой запуск: без
    /// фильтрации (прежнее поведение).
    /// </summary>
    public AgentProfile? Profile { get; init; }

    /// <summary>
    /// #123: живой резолвер корня проекта. Если задан, <see cref="WorkDir"/>
    /// читает текущий корень при каждом обращении — смена корня посреди хода
    /// действует немедленно у всех агентов (без снапшота на ход). Не задан —
    /// WorkDir отдаёт значение, переданное через init (тесты/прямой запуск).
    /// </summary>
    public Func<string?>? WorkDirResolver { get; init; }

    private string? _workDir;

    /// <summary>
    /// Рабочая директория агента = корень проекта. Живая, если задан
    /// <see cref="WorkDirResolver"/> (#123), иначе снапшот из init.
    /// </summary>
    public string? WorkDir
    {
        get => WorkDirResolver is not null ? WorkDirResolver() : _workDir;
        init => _workDir = value;
    }

    /// <summary>
    /// #123: снимок корня проекта на старте вызова тулзы. ФС-тулзы берут снимок
    /// в начале вызова, работают от него и сверяются через <see cref="RootMismatch"/>
    /// перед побочным эффектом (запись/старт команды) либо перед возвратом
    /// результата: корень уехал — честный отказ «корень сменился, повтори».
    /// Агент всегда работает от актуальной правды, а не от устаревшего кеша.
    /// (Против «снапшота на весь ход»: тот прячет смену от агента, и он «молча
    /// молодец» дописывает не туда — сломанная модель мира вместо самокоррекции.)
    /// </summary>
    public string? CaptureRoot() => WorkDir;

    /// <summary>
    /// #123: проверка «корень не уехал ли за время вызова». null — корень не
    /// менялся (или не задан и не задан); иначе — текст честного отказа для
    /// модели. Сравнение ординальное: пути нормализованы резолвером.
    /// </summary>
    public string? RootMismatch(string? capturedRoot) =>
        string.Equals(WorkDir, capturedRoot, StringComparison.Ordinal)
            ? null
            : $"Error: ничего не сделано — корень проекта сменился с {capturedRoot ?? "(нет)"} " +
              $"на {WorkDir ?? "(нет)"} во время вызова. Повтори операцию от нового корня.";

    // Как и ReportOutput, состояние относится к одному последовательному вызову.
    internal ToolFailure Failure { get; set; }
    internal bool AllowEditHint { get; set; }

    internal string Fail(string message, ToolFailure failure = ToolFailure.Operation)
    {
        Failure = failure;
        return message;
    }

    /// <summary>
    /// Сохранить артефакт (полный вывод тулзы) вне контекста модели: контент →
    /// абсолютный путь файла. Реализует супервайзер (data/agents/&lt;id&gt;/attachments/,
    /// IAgentStore.SaveAttachment). Null — сохранение недоступно (тесты/прямой запуск).
    /// </summary>
    public Func<string, string>? SaveAttachment { get; init; }

    /// <summary>
    /// Путь внутри каталога данных агента (data/agents/&lt;id&gt;/&lt;relative&gt;):
    /// логи detach-процессов и т.п. Null — недоступен (тесты/прямой запуск).
    /// </summary>
    public Func<string, string>? ResolveAgentPath { get; init; }

    /// <summary>
    /// Донести фрагмент вывода тулзы до живой видимости (TOOL_VISIBILITY
    /// волна 3): shell стримит сюда чанки stdout/stderr. AgentLoop привязывает
    /// колбэк на каждом вызове (с callId из AgentLoopRequest.ToolOutputSink);
    /// вызовы последовательны, мутация между ними безопасна.
    /// Null — стрим не привязан (тесты/прямой запуск цикла).
    /// </summary>
    public Action<string>? ReportOutput { get; set; }

    /// <summary>
    /// Стейджинг картинки для «глаз модели» (TOOL_EXPANSION волна E, MULTIMODAL
    /// волна 3): тулза валидирует путь и зовёт StageImage(абсолютный путь) —
    /// провайдер (супервайзер) копирует байты в agents/&lt;id&gt;/uploads/ и
    /// добавляет ChatAttachment в <see cref="StagedImages"/>. AgentLoop после
    /// ВСЕГО батча tool-ответов инжектит user-сообщение с вложениями (картинки
    /// только в user-роли — MULTIMODAL правило 3 wire-формата; tool-роль
    /// картинку нести не может). Null — стейджинг недоступен (тесты).
    /// </summary>
    public Func<string, ChatAttachment?>? StageImage { get; set; }

    /// <summary>
    /// Картинки, стейдженые тулзами за этот ход (контекст per-turn — создаётся
    /// на каждый ход в BuildLoopRequest). AgentLoop инжектит их user-сообщением
    /// после батча tool-ответов и очищает список.
    /// </summary>
    public List<ChatAttachment> StagedImages { get; } = [];

    /// <summary>
    /// .cs-правки текущего батча (ROSLYN.md волна 1): WriteFileTool/EditFileTool
    /// помечают их через <see cref="MarkCsEdit"/> после успешной записи. AgentLoop
    /// очищает список на старте каждой итерации и читает после батча — диагностика
    /// гоняется один раз на батч и приклеивается к результату последнего .cs-эдитора.
    /// Пути абсолютные. Скоуп («только домашний солюшен», ROSLYN.md) применяет
    /// AgentLoop: правки вне солюшена (worktree внешнего проекта) в список
    /// попадают, но диагностику не триггерят.
    /// </summary>
    public List<string> CsEditsInBatch { get; } = [];

    /// <summary>Пометить .cs-правку (no-op для не-.cs файлов).</summary>
    public void MarkCsEdit(string fullPath)
    {
        if (Path.GetExtension(fullPath).Equals(".cs", StringComparison.OrdinalIgnoreCase))
        {
            CsEditsInBatch.Add(fullPath);
        }
    }

    /// <summary>Актор для событий: "agent:&lt;id&gt;".</summary>
    public string Actor => Actors.Agent(AgentId.Value);
}
