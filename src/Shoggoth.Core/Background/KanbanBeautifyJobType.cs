using System.Text;
using System.Text.Json;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Serialization;

namespace Shoggoth.Core.Background;

/// <summary>
/// Бьютифай описания карточки канбана (BACKGROUND_JOBS.md волна 2): «я постучал
/// хуем по клавиатуре, нейросеть, разбери что я написал». Читает текущее описание
/// карточки, прогоняет через LLM с инструкцией пользователя (+ выделенный фрагмент
/// как контекст реролла), результат сохраняет новой версией описания (оригинал и
/// все предыдущие варианты остаются в сторе версий).
/// </summary>
public sealed class KanbanBeautifyJobType : IBackgroundJobType
{
    public const string TypeId = "kanban-beautify";

    private readonly KanbanService _kanban;
    private readonly TaskDescriptionService _descriptions;

    public KanbanBeautifyJobType(KanbanService kanban, TaskDescriptionService descriptions)
    {
        _kanban = kanban;
        _descriptions = descriptions;
    }

    public string Id => TypeId;
    public bool CanReplayApply => true; // TaskDescriptionService проверяет jobId и исходную ревизию.

    public string DisplayName => "Бьютифай карточки";

    public string BuildPrompt(
        BackgroundJob job,
        int stepIndex,
        BackgroundJobStep step,
        string previousOutput,
        BackgroundJobTypeOptions options)
    {
        var payload = Parse(job.PayloadJson);
        var card = _kanban.Find(payload.TaskId)
            ?? throw new InvalidOperationException($"Карточка {payload.TaskId} не найдена");

        // Шаг 0 — база: версия из baseVersionId (реролл «этого варианта»,
        // BACKGROUND_JOBS волна 2) или текущее описание карточки; шаги дальше —
        // выход предыдущего.
        var baseText = previousOutput;
        if (stepIndex == 0)
        {
            var source = payload.BaseVersionId is { } id ? _descriptions.Find(card.Id, id) : null;
            job.DescriptionRevision = card.Revision;
            job.DescriptionSourceId = source?.Id ?? card.DescriptionVersionId;
            baseText = source?.Text ?? card.Description;
        }

        var sb = new StringBuilder();
        var instruction = !string.IsNullOrWhiteSpace(step.Instruction)
            ? step.Instruction
            : payload.Instruction;
        if (!string.IsNullOrWhiteSpace(instruction))
        {
            sb.AppendLine("Инструкция:");
            sb.AppendLine(instruction.Trim());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(payload.Selection))
        {
            sb.AppendLine("Сохрани этот фрагмент, остальное переработай вокруг него:");
            sb.AppendLine("<<<");
            sb.AppendLine(payload.Selection.Trim());
            sb.AppendLine(">>>");
            sb.AppendLine();
        }

        sb.AppendLine("Текст для переработки:");
        sb.AppendLine(baseText);
        sb.AppendLine();
        sb.AppendLine("Выведи только переработанный текст — без пояснений, кавычек и префиксов.");
        return sb.ToString();
    }

    public Task ApplyAsync(
        BackgroundJob job,
        string output,
        string? endpointId = null,
        CancellationToken cancellationToken = default)
    {
        var payload = Parse(job.PayloadJson);
        var source = payload.Reroll
            ? DescriptionVersionSource.Reroll
            : DescriptionVersionSource.Beautify;
        // Автор версии — endpoint (слот), сгенерировавший текст (скетч карточки:
        // «имя_автора (слот)»); без endpoint'а — фоновый актор.
        _descriptions.Add(
            payload.TaskId,
            output.Trim(),
            source,
            job.Id,
            Actors.Background,
            author: endpointId,
            expectedRevision: job.DescriptionRevision,
            sourceVersionId: job.DescriptionSourceId);
        return Task.CompletedTask;
    }

    /// <summary>Идентификатор карточки для канбана и списка фоновых задач, если он известен.</summary>
    public static string? TaskIdFor(BackgroundJob job)
    {
        if (job.Type != TypeId || string.IsNullOrWhiteSpace(job.PayloadJson)) return null;
        var id = Parse(job.PayloadJson).TaskId;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static BeautifyPayload Parse(string payloadJson)
    {
        try
        {
            return JsonSerializer.Deserialize<BeautifyPayload>(payloadJson, DomainJson.Options)
                   ?? new BeautifyPayload();
        }
        catch (JsonException)
        {
            return new BeautifyPayload();
        }
    }

    /// <summary>Полезная нагрузка бьютифай-джобы.</summary>
    private sealed class BeautifyPayload
    {
        public string TaskId { get; set; } = "";

        /// <summary>Инструкция (дубль step.Instruction — на случай создания без шагов).</summary>
        public string Instruction { get; set; } = "";

        /// <summary>Выделенный фрагмент (контекст реролла «оставь это, остальное — иначе»).</summary>
        public string? Selection { get; set; }

        /// <summary>
        /// Id версии описания — база генерации (реролл «этого варианта»,
        /// BACKGROUND_JOBS волна 2). Null — база текущее описание карточки.
        /// </summary>
        public string? BaseVersionId { get; set; }

        /// <summary>Реролл (повторная генерация) вместо первой бьютифая.</summary>
        public bool Reroll { get; set; }
    }
}