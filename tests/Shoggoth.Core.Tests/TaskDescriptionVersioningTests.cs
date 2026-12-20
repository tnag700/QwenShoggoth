using System.Text.Json;
using Shoggoth.Core.Background;
using Shoggoth.Core.Board;
using Shoggoth.Core.Serialization;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Версионирование описаний + бьютифай-джоба (BACKGROUND_JOBS.md волна 2):
/// оригинал фиксируется и не удаляется, генерация добавляет версию, навигация
/// выбирает текущую, скрытие не трогает оригинал, промпт бьютифая содержит
/// инструкцию + базу + выделенный фрагмент.
/// </summary>
public class TaskDescriptionVersioningTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_desc_" + Guid.NewGuid().ToString("N")[..8]);

    private readonly JsonFileStore _store;
    private readonly KanbanService _kanban;
    private readonly TaskDescriptionService _descriptions;

    public TaskDescriptionVersioningTests()
    {
        _store = new JsonFileStore(_root);
        _kanban = new KanbanService(new JsonTaskBoard(_store), new FileEventLog(_store));
        _descriptions = new TaskDescriptionService(
            new JsonTaskDescriptionStore(_store), _kanban, new FileEventLog(_store));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // best-effort
        }
    }

    private TaskCard CreateCard(string description) =>
        _kanban.Create("Задача", "human", description);

    // ── TaskDescriptionService ─────────────────────────────────────────────

    [Fact]
    public void EnsureOriginal_CreatesVersionFromDescription_AndPointsCard()
    {
        var card = CreateCard("исходный текст");

        var original = _descriptions.EnsureOriginal(card);

        Assert.NotNull(original);
        Assert.Equal(DescriptionVersionSource.Original, original!.Source);
        Assert.Equal("исходный текст", original.Text);

        var reloaded = _kanban.Find(card.Id)!;
        Assert.Equal(original.Id, reloaded.DescriptionVersionId);
    }

    [Fact]
    public void EnsureOriginal_Idempotent_NoSecondOriginal()
    {
        var card = CreateCard("текст");
        _descriptions.EnsureOriginal(card);
        _descriptions.EnsureOriginal(card);

        Assert.Single(_descriptions.List(card.Id));
    }

    [Fact]
    public void Add_CreatesVersionWithParent_AndUpdatesCard()
    {
        var card = CreateCard("ориг");
        var original = _descriptions.EnsureOriginal(card)!;

        var generated = _descriptions.Add(card.Id, "сгенерировано", DescriptionVersionSource.Beautify, "bg-1", "human");

        Assert.Equal(original.Id, generated.ParentId);
        Assert.Equal("bg-1", generated.JobId);
        var reloaded = _kanban.Find(card.Id)!;
        Assert.Equal("сгенерировано", reloaded.Description);
        Assert.Equal(generated.Id, reloaded.DescriptionVersionId);
    }

    [Fact]
    public void Select_SwitchesCardDescriptionToVersion()
    {
        var card = CreateCard("ориг");
        _descriptions.EnsureOriginal(card);
        var generated = _descriptions.Add(card.Id, "вариант Б", DescriptionVersionSource.Beautify, null, "human");

        Assert.True(_descriptions.Select(card.Id, generated.Id, "human"));
        var reloaded = _kanban.Find(card.Id)!;
        Assert.Equal("вариант Б", reloaded.Description);
        Assert.Equal(generated.Id, reloaded.DescriptionVersionId);
    }

    [Fact]
    public void Hide_MarksVersionHidden_OriginalCannotBeHidden()
    {
        var card = CreateCard("ориг");
        var original = _descriptions.EnsureOriginal(card)!;
        var generated = _descriptions.Add(card.Id, "вариант", DescriptionVersionSource.Beautify, null, "human");

        Assert.True(_descriptions.Hide(card.Id, generated.Id, "human"));
        Assert.True(_descriptions.Find(card.Id, generated.Id)!.Hidden);

        // Оригинал скрыть нельзя.
        Assert.False(_descriptions.Hide(card.Id, original.Id, "human"));
        Assert.False(_descriptions.Find(card.Id, original.Id)!.Hidden);
    }

    // ── KanbanBeautifyJobType ──────────────────────────────────────────────

    private KanbanBeautifyJobType CreateBeautifyType() => new(_kanban, _descriptions);

    private static BackgroundJob CreateJob(
        string taskId,
        string instruction,
        string? selection = null,
        bool reroll = false,
        string? jobId = null,
        string? baseVersionId = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            taskId,
            instruction,
            selection,
            reroll,
            baseVersionId,
        }, DomainJson.Options);
        return new BackgroundJob
        {
            Id = jobId ?? "bg-" + Guid.NewGuid().ToString("N")[..8],
            Type = KanbanBeautifyJobType.TypeId,
            PayloadJson = payload,
            Steps = [new BackgroundJobStep { Instruction = instruction }],
        };
    }

    [Fact]
    public void Beautify_BuildPrompt_ContainsInstructionBaseAndSelection()
    {
        var card = CreateCard("базовый текст");
        var type = CreateBeautifyType();
        var job = CreateJob(card.Id, "разверни подробнее", "важный фрагмент");

        var prompt = type.BuildPrompt(job, 0, job.Steps[0], "", new BackgroundJobTypeOptions());

        Assert.Contains("разверни подробнее", prompt);
        Assert.Contains("базовый текст", prompt);
        Assert.Contains("важный фрагмент", prompt);
    }

    [Fact]
    public void Beautify_BuildPrompt_Step0UsesCardDescription_NotPreviousOutput()
    {
        var card = CreateCard("текст карточки");
        var type = CreateBeautifyType();
        var job = CreateJob(card.Id, "инструкция");

        // previousOutput игнорируется на шаге 0 — база из карточки.
        var prompt = type.BuildPrompt(job, 0, job.Steps[0], "предыдущий выход", new BackgroundJobTypeOptions());

        Assert.Contains("текст карточки", prompt);
        Assert.DoesNotContain("предыдущий выход", prompt);
    }

    [Fact]
    public async Task StopAfterApply_BeforeComplete_DoesNotReapplyOrGenerate()
    {
        var card = CreateCard("original");
        var type = CreateBeautifyType();
        var store = new JsonBackgroundJobStore(_store);
        var queue = new BackgroundJobQueue(store);
        var job = queue.Enqueue(type.Id, CreateJob(card.Id, "polish").PayloadJson, [new(), new()]);
        Assert.Same(job, queue.TryDequeue());
        type.BuildPrompt(job, 0, job.Steps[0], "", new());
        for (var step = 0; step < 2; step++)
        {
            queue.MarkDispatch(job.Id, step, true);
            queue.CompleteStep(job.Id, step);
        }
        await type.ApplyAsync(job, "answer", "server-a");

        var restarted = new BackgroundJobQueue(store);
        Assert.Null(restarted.TryDequeue());
        Assert.Equal(BackgroundJobStatus.Unknown, Assert.Single(restarted.List()).Status);
        Assert.Contains("применение", restarted.Get(job.Id)!.LastError);
        Assert.DoesNotContain("answer", _store.ReadText("background/jobs.json"));
        Assert.Equal(card.Revision + 1, _kanban.Find(card.Id)!.Revision);
        Assert.Equal(job.Id, Assert.Single(_descriptions.List(card.Id)).JobId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyRetry_AfterVersionWrite_RespectsOriginalRevision(bool humanEdit)
    {
        var card = CreateCard("original");
        var type = CreateBeautifyType();
        var job = CreateJob(card.Id, "polish");
        type.BuildPrompt(job, 0, job.Steps[0], "", new());
        // Сбой между записью версии и обновлением карточки.
        var store = new JsonTaskDescriptionStore(_store);
        store.Save(new TaskDescriptionVersion
        {
            Id = "dv-0001", TaskId = card.Id, JobId = job.Id, SourceRevision = card.Revision,
            Text = "answer", Source = DescriptionVersionSource.Beautify, Author = "server-a",
        });
        if (humanEdit) _kanban.SetDescription(card.Id, "manual", null, "human");
        var service = new TaskDescriptionService(store, _kanban, new FileEventLog(_store));
        var retry = new KanbanBeautifyJobType(_kanban, service);
        await retry.ApplyAsync(job, "answer", "server-a");
        await retry.ApplyAsync(job, "answer", "server-a");
        // Даже повторная сборка промпта с уже новой ревизией не разрешает затереть ручное изменение.
        retry.BuildPrompt(job, 0, job.Steps[0], "", new());
        await retry.ApplyAsync(job, "answer", "server-a");
        var current = _kanban.Find(card.Id)!;
        Assert.Single(service.List(card.Id));
        Assert.Equal(card.Revision + 1, current.Revision);
        Assert.Equal(humanEdit ? "manual" : "answer", current.Description);
        Assert.Equal(humanEdit ? null : "dv-0001", current.DescriptionVersionId);
    }

    [Fact]
    public async Task Beautify_ApplyAsync_AddsBeautifyVersion_AndUpdatesCard()
    {
        var card = CreateCard("ориг");
        _descriptions.EnsureOriginal(card);
        var type = CreateBeautifyType();
        var job = CreateJob(card.Id, "бьютифай");

        await type.ApplyAsync(job, "  отполированный текст  ", endpointId: null, CancellationToken.None);

        var versions = _descriptions.List(card.Id);
        Assert.Equal(2, versions.Count); // оригинал + бьютифай
        Assert.Contains(versions, v => v.Source == DescriptionVersionSource.Beautify && v.Text == "отполированный текст");
        Assert.Equal("отполированный текст", _kanban.Find(card.Id)!.Description);
    }

    [Fact]
    public async Task Beautify_Reroll_AddsRerollSource()
    {
        var card = CreateCard("ориг");
        _descriptions.EnsureOriginal(card);
        var type = CreateBeautifyType();
        var job = CreateJob(card.Id, "ещё раз", reroll: true);

        await type.ApplyAsync(job, "новый вариант", endpointId: null, CancellationToken.None);

        Assert.Contains(_descriptions.List(card.Id), v => v.Source == DescriptionVersionSource.Reroll);
    }

    [Fact]
    public async Task Beautify_OriginalPreserved_AfterMultipleGenerations()
    {
        var card = CreateCard("самый первый текст");
        _descriptions.EnsureOriginal(card);
        var type = CreateBeautifyType();

        await type.ApplyAsync(CreateJob(card.Id, "v1"), "версия 1");
        await type.ApplyAsync(CreateJob(card.Id, "v2", reroll: true), "версия 2");

        var versions = _descriptions.List(card.Id);
        Assert.Equal(3, versions.Count);
        var original = versions.Single(v => v.Source == DescriptionVersionSource.Original);
        Assert.Equal("самый первый текст", original.Text);
        Assert.False(original.Hidden);
    }

    // ── Автор версии («имя_автора (слот)», BACKGROUND_JOBS волна 3) ────────

    [Fact]
    public void EnsureOriginal_AuthorIsCardCreator()
    {
        var card = CreateCard("текст");

        var original = _descriptions.EnsureOriginal(card);

        Assert.Equal("human", original!.Author);
    }

    [Fact]
    public void Add_ExplicitAuthor_OverridesActor()
    {
        var card = CreateCard("ориг");
        _descriptions.EnsureOriginal(card);

        var version = _descriptions.Add(
            card.Id, "текст", DescriptionVersionSource.Beautify, "bg-1",
            "background", author: "llama-main");

        Assert.Equal("llama-main", version.Author);
    }

    [Fact]
    public void Add_WithoutAuthor_AuthorEqualsActor()
    {
        var card = CreateCard("ориг");
        _descriptions.EnsureOriginal(card);

        var version = _descriptions.Add(
            card.Id, "текст", DescriptionVersionSource.Manual, null, "human");

        Assert.Equal("human", version.Author);
    }

    [Fact]
    public async Task Beautify_ApplyAsync_EndpointIdBecomesVersionAuthor()
    {
        var card = CreateCard("ориг");
        _descriptions.EnsureOriginal(card);
        var type = CreateBeautifyType();

        await type.ApplyAsync(CreateJob(card.Id, "бьютифай"), "отполированный текст", "llama-main");

        Assert.Contains(
            _descriptions.List(card.Id),
            v => v.Source == DescriptionVersionSource.Beautify && v.Author == "llama-main");
    }

    // ── baseVersionId: реролл конкретного варианта (BACKGROUND_JOBS волна 2) ──

    [Fact]
    public void Beautify_BuildPrompt_BaseVersionId_UsesVersionTextAsBase()
    {
        var card = CreateCard("текст карточки");
        _descriptions.EnsureOriginal(card);
        var variant = _descriptions.Add(
            card.Id, "вариант Б", DescriptionVersionSource.Beautify, null, "human");
        var type = CreateBeautifyType();
        var job = CreateJob(card.Id, "инструкция", baseVersionId: variant.Id);

        var prompt = type.BuildPrompt(job, 0, job.Steps[0], "", new BackgroundJobTypeOptions());

        Assert.Contains("вариант Б", prompt);
        Assert.DoesNotContain("текст карточки", prompt);
    }

    [Fact]
    public void Beautify_BuildPrompt_MissingBaseVersion_FallsBackToCardDescription()
    {
        var card = CreateCard("текст карточки");
        var type = CreateBeautifyType();
        var job = CreateJob(card.Id, "инструкция", baseVersionId: "dv-9999");

        var prompt = type.BuildPrompt(job, 0, job.Steps[0], "", new BackgroundJobTypeOptions());

        Assert.Contains("текст карточки", prompt);
    }
}