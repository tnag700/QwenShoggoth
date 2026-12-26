using Shoggoth.Core.BoardV2;
using Shoggoth.Core.Events;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Канбан V2 (KANBAN_V2.md): папка на карточку, int-ID из сериализованного
/// счётчика, назначения в менеджере, tombstone, предупреждения вместо запретов.
/// </summary>
public class BoardV2Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "shoggoth_v2_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly V2KanbanService _service;

    public BoardV2Tests()
    {
        _service = new V2KanbanService(new JsonV2CardStore(Path.Combine(_root, "board-v2")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }

    [Fact]
    public void Create_AssignsSequentialIntIds_AndWritesFolder()
    {
        var first = _service.Create("Починить логин", Actors.Human);
        var second = _service.Create("Написать тесты", Actors.Agent("dir1"));

        Assert.Equal(1, first.Id);
        Assert.Equal(2, second.Id);
        Assert.Equal(CardStatus.Backlog, first.Status);
        Assert.True(File.Exists(Path.Combine(_root, "board-v2", "cards", "1", "card.json")));
        Assert.True(File.Exists(Path.Combine(_root, "board-v2", "cards", "1", "versions", "v1.json")));
        Assert.Equal("Починить логин", _service.ReadActiveDescription(first.Id));
        Assert.Equal(V2CardLookup.Found, _service.Lookup(first.Id));
    }

    [Fact]
    public void Create_EmptyDescription_Rejected()
    {
        Assert.Throws<InvalidOperationException>(() => _service.Create("   ", Actors.Human));
        Assert.Empty(_service.List());
    }

    [Fact]
    public void Create_TitleOptional_FallsBackToNull()
    {
        var card = _service.Create("Текст задания", Actors.Human);
        Assert.Null(card.Title);
    }

    [Fact]
    public void CardIdForAgent_TracksAssignUnassign()
    {
        var card = _service.Create("Задача", Actors.Human);
        Assert.Null(_service.CardIdForAgent("agent-7"));

        _service.Assign(card.Id, "agent-7", Actors.Human);
        Assert.Equal(card.Id, _service.CardIdForAgent("agent-7"));

        _service.Assign(card.Id, null, Actors.Human); // снять назначение
        Assert.Null(_service.CardIdForAgent("agent-7"));
    }

    [Fact]
    public void CardIdForAgent_ClearedOnUnassignAgent()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Human);
        Assert.Equal(card.Id, _service.CardIdForAgent("agent-7"));

        _service.UnassignAgent("agent-7"); // kill агента
        Assert.Null(_service.CardIdForAgent("agent-7"));
    }

    [Fact]
    public void CardIdForAgent_ClearedOnDelete()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Human);

        _service.Delete(card.Id, Actors.Human);
        Assert.Null(_service.CardIdForAgent("agent-7"));
    }

    [Fact]
    public void CardIdForAgent_RestoredFromStore()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Human);

        // Новый сервис на том же сторе — читает assignments.json напрямую, кэш не нужен.
        var revived = new V2KanbanService(new JsonV2CardStore(Path.Combine(_root, "board-v2")));
        Assert.Equal(card.Id, revived.CardIdForAgent("agent-7"));
    }

    [Fact]
    public void Assignments_CorruptedFile_QuarantinedAndReported()
    {
        // Аудит 2026-12-23 #2: битый assignments.json молча становился пустым
        // списком — следующий Assign перезаписывал файл, и все назначения
        // терялись безвозвратно. Теперь: карантин + предупреждение (D-2,
        // как у JsonFileStore).
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Human);
        File.WriteAllText(Path.Combine(_root, "board-v2", "assignments.json"), "{ битый json");

        var warnings = new List<string>();
        var store = new JsonV2CardStore(Path.Combine(_root, "board-v2"));
        store.CorruptFile = warnings.Add;
        var revived = new V2KanbanService(store); // ctor читает назначения → карантин

        revived.Assign(card.Id, "agent-8", Actors.Human);

        Assert.Single(warnings);
        Assert.Contains("assignments.json", warnings[0]);
        // Данные восстановимы: битый файл сохранён с суффиксом .corrupt-*
        var quarantined = Directory.GetFiles(
            Path.Combine(_root, "board-v2"), "assignments.json.corrupt-*");
        Assert.Single(quarantined);
        Assert.Contains("битый json", File.ReadAllText(quarantined[0]));
        // Живой файл содержит только новое назначение
        Assert.Equal("agent-8", revived.AssigneeOf(card.Id));
    }

    [Fact]
    public void CardIdForAgent_CorruptedAssignments_ConsistentWithAssigneeMap()
    {
        // #124/#125: CardIdForAgent читает через стор, а не кэш — после карантина
        // битого assignments.json обе выдачи согласованы (пусты), рассинхрона нет.
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Human);
        Assert.Equal(card.Id, _service.CardIdForAgent("agent-7"));

        // Внешняя порча файла (не сервисом): AssigneeMap читает → карантин → [].
        File.WriteAllText(Path.Combine(_root, "board-v2", "assignments.json"), "{ битый json");
        Assert.Empty(_service.AssigneeMap());

        // CardIdForAgent идёт через тот же стор → тоже пусто, старой карточки нет.
        Assert.Null(_service.CardIdForAgent("agent-7"));
    }

    [Fact]
    public void List_ExcludesDeleted_ByDefault()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Delete(card.Id, Actors.Human);

        Assert.Empty(_service.List());
        Assert.Single(_service.List(includeDeleted: true));
        Assert.Equal(V2CardLookup.Deleted, _service.Lookup(card.Id));
    }

    [Fact]
    public void List_CachesUntilChanged_InvalidateCache_RereadsExternalEdits()
    {
        var card = _service.Create("Задача", Actors.Human);
        Assert.Equal(CardStatus.Backlog, Assert.Single(_service.List()).Status);

        // Внешняя правка (ручное редактирование файла): сервиса не видно —
        // события Changed нет, кэш List() остаётся валидным.
        var path = Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "card.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"backlog\"", "\"done\""));
        Assert.Equal(CardStatus.Backlog, Assert.Single(_service.List()).Status);

        // InvalidateCache — следующий List() перечитывает доску с диска.
        _service.InvalidateCache();
        Assert.Equal(CardStatus.Done, Assert.Single(_service.List()).Status);
    }

    [Fact]
    public void InvalidateCache_ClearsAttachmentCache_RereadsExternalEdits()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.AddAttachment(card.Id, "ref.png", [1], Actors.Human);
        Assert.Contains("ref.png", _service.ListAttachments(card.Id).Select(a => a.Name));

        // Внешняя правка: файл вложения удалён с диска — сервиса не видно
        // (события Changed нет), кэш ListAttachments остаётся валидным.
        File.Delete(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "attachments", "ref.png"));
        Assert.Contains("ref.png", _service.ListAttachments(card.Id).Select(a => a.Name));

        // InvalidateCache гасит и кэш вложений — следующий ListAttachments()
        // перечитывает папку attachments/ с диска.
        _service.InvalidateCache();
        Assert.Empty(_service.ListAttachments(card.Id));
    }

    [Fact]
    public void Move_ToDoneWithoutReview_ReturnsWarningNotException()
    {
        var card = _service.Create("Задача", Actors.Human);

        var result = _service.Move(card.Id, CardStatus.Done, Actors.Agent("dir1"));

        Assert.NotNull(result.Card);
        Assert.Equal(CardStatus.Done, result.Card!.Status);
        Assert.Contains("Review", result.Warning);
        var journal = _service.ReadJournal(card.Id);
        Assert.Equal("status_changed", journal[^1].Type);
        Assert.Equal("Backlog", journal[^1].From);
        Assert.Equal("Done", journal[^1].To);
    }

    [Fact]
    public void Move_FromReviewToDone_NoWarning()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Move(card.Id, CardStatus.Review, Actors.Agent("dir1"));

        var result = _service.Move(card.Id, CardStatus.Done, Actors.Agent("dir1"));

        Assert.Null(result.Warning);
    }

    [Fact]
    public void Move_DeletedCard_ReportsDeletionNotNotFound()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Delete(card.Id, Actors.Human, "дубликат");

        var ex = Assert.Throws<InvalidOperationException>(
            () => _service.Move(card.Id, CardStatus.InProgress, Actors.Agent("dir1")));
        Assert.Contains("удалена", ex.Message);
    }

    [Fact]
    public void Move_StaleRevision_Rejected()
    {
        var card = _service.Create("Задача", Actors.Human);

        Assert.Throws<InvalidOperationException>(
            () => _service.Move(card.Id, CardStatus.InProgress, Actors.Agent("dir1"), expectedRevision: 999));
    }

    [Fact]
    public void Assign_LivesInManager_NotOnCard()
    {
        var card = _service.Create("Задача", Actors.Human);

        _service.Assign(card.Id, "agent-7", Actors.Agent("dir1"));

        Assert.Equal("agent-7", _service.AssigneeOf(card.Id));
        // Скелет карточки назначения не содержит: правда — в assignments.json.
        var raw = File.ReadAllText(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "card.json"));
        Assert.DoesNotContain("agent-7", raw);
        Assert.True(File.Exists(Path.Combine(_root, "board-v2", "assignments.json")));
    }

    [Fact]
    public void Assign_Null_Unassigns()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Agent("dir1"));

        _service.Assign(card.Id, null, Actors.Agent("dir1"));

        Assert.Null(_service.AssigneeOf(card.Id));
    }

    [Fact]
    public void Delete_ByAgent_Forbidden()
    {
        var card = _service.Create("Задача", Actors.Human);

        Assert.Throws<InvalidOperationException>(
            () => _service.Delete(card.Id, Actors.Agent("dir1")));
    }

    [Fact]
    public void Delete_Unassigns_AndKeepsIdSpent()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Agent("dir1"));

        _service.Delete(card.Id, Actors.Human);

        Assert.Null(_service.AssigneeOf(card.Id));
        // ID потрачен: следующий — 2, а не повторный 1.
        Assert.Equal(2, _service.Create("Другая", Actors.Human).Id);
    }

    [Fact]
    public void Delete_NotifiesAssignee_ViaHook()
    {
        // KANBAN_V2.md §5: уведомление исполнителя — свойство сервиса Delete,
        // не UI. Хук вызывается с agentId и текстом «задача отменена удалением».
        var card = _service.Create("Задача", Actors.Human);
        _service.Assign(card.Id, "agent-7", Actors.Agent("dir1"));

        string? notifiedAgent = null;
        string? notifiedMessage = null;
        _service.NotifyAssigneeOfDeletion = (agent, message) =>
        {
            notifiedAgent = agent;
            notifiedMessage = message;
        };

        _service.Delete(card.Id, Actors.Human);

        Assert.Equal("agent-7", notifiedAgent);
        Assert.NotNull(notifiedMessage);
        Assert.Contains("удалена", notifiedMessage);
    }

    [Fact]
    public void Delete_NoAssignee_HookNotCalled()
    {
        var card = _service.Create("Задача", Actors.Human);
        var called = false;
        _service.NotifyAssigneeOfDeletion = (_, _) => called = true;

        _service.Delete(card.Id, Actors.Human);

        Assert.False(called);
    }

    [Fact]
    public void Changed_Fires_OnMutations()
    {
        // Live-обновления: доска поднимает Changed для UI (LiveHub подписывается).
        var fired = 0;
        _service.Changed += () => fired++;

        var card = _service.Create("Задача", Actors.Human);
        Assert.Equal(1, fired);

        _service.Move(card.Id, CardStatus.InProgress, Actors.Human);
        Assert.Equal(2, fired);

        _service.Assign(card.Id, "agent-7", Actors.Human);
        Assert.Equal(3, fired);
    }

    [Fact]
    public void Changed_NoFire_WhenNothingChanged()
    {
        // СетTitle тем же заголовком / выбор активной версии — без события.
        var card = _service.Create("Задача", Actors.Human, "Title");
        var fired = 0;
        _service.Changed += () => fired++;

        _service.SetTitle(card.Id, "Title", Actors.Human); // без изменений
        Assert.Equal(0, fired);

        _service.SelectDescriptionVersion(card.Id, "v1.json", Actors.Human); // уже активна
        Assert.Equal(0, fired);
    }

    [Fact]
    public void AddDescriptionVersion_CreatesNewFile_MovesPointer()
    {
        var card = _service.Create("Оригинал", Actors.Human);

        var version = _service.AddDescriptionVersion(card.Id, "Развёрнутая идея", Actors.Human, "beautify");

        Assert.Equal("v2.json", version.File);
        Assert.Equal("Развёрнутая идея", _service.ReadActiveDescription(card.Id));
        Assert.True(File.Exists(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "versions", "v1.json")));
        Assert.True(File.Exists(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "versions", "v2.json")));
    }

    [Fact]
    public void AddDescriptionVersion_GarbageVersionFile_DoesNotThrow()
    {
        // Аудит 2026-12-23 #3 (адаптация под файловую схему #115): нестандартное имя
        // файла версии не должно ронять нумерацию. Мусор → 0, номер продолжается
        // от максимума валидных vN.json (индекса больше нет — источник правды папка).
        var card = _service.Create("Оригинал", Actors.Human);
        var versionsDir = Path.Combine(
            _root, "board-v2", "cards", card.Id.ToString(), "versions");
        // Валидный «пропуск» v3 + мусор vfoo.json — как после ручной правки / стороннего инструмента.
        File.WriteAllText(Path.Combine(versionsDir, "v3.json"),
            """{"Content":"x","Author":"a","Source":"manual","CreatedAt":"2026-12-23T00:00:00Z"}""");
        File.WriteAllText(Path.Combine(versionsDir, "vfoo.json"), "мусор");

        var version = _service.AddDescriptionVersion(card.Id, "Вариант", Actors.Human, "manual");

        Assert.Equal("v4.json", version.File);
    }

    [Fact]
    public void SelectDescriptionVersion_SwitchesPointer_WithoutNewFile()
    {
        var card = _service.Create("Оригинал", Actors.Human);
        _service.AddDescriptionVersion(card.Id, "Вариант", Actors.Human, "manual", makeActive: true);

        _service.SelectDescriptionVersion(card.Id, "v1.json", Actors.Human);

        Assert.Equal("Оригинал", _service.ReadActiveDescription(card.Id));
        Assert.Equal(2, _service.ListDescriptionVersions(card.Id).Count);
    }

    [Fact]
    public void SelectDescriptionVersion_Hidden_Rejected()
    {
        var card = _service.Create("Оригинал", Actors.Human);
        _service.AddDescriptionVersion(card.Id, "Вариант", Actors.Human, "manual", makeActive: false);
        _service.HideDescriptionVersion(card.Id, "v2.json", true, Actors.Human);

        Assert.Throws<InvalidOperationException>(
            () => _service.SelectDescriptionVersion(card.Id, "v2.json", Actors.Human));
    }

    [Fact]
    public void AddDescriptionVersion_MakeActiveFalse_LeavesPointer()
    {
        var card = _service.Create("Оригинал", Actors.Human);

        _service.AddDescriptionVersion(card.Id, "Вариант", Actors.Human, "manual", makeActive: false);

        Assert.Equal("Оригинал", _service.ReadActiveDescription(card.Id));
        Assert.Equal(2, _service.ListDescriptionVersions(card.Id).Count);
    }

    [Fact]
    public void SetTitle_UpdatesSkeleton_AndJournals()
    {
        var card = _service.Create("Текст", Actors.Human);

        _service.SetTitle(card.Id, "Новый заголовок", Actors.Agent("dir1"));

        Assert.Equal("Новый заголовок", _service.Find(card.Id)!.Title);
        Assert.Equal("title_changed", _service.ReadJournal(card.Id)[^1].Type);
    }

    [Fact]
    public void AddAttachment_WritesFile_AndListsIt()
    {
        var card = _service.Create("Задача", Actors.Human);

        _service.AddAttachment(card.Id, @"..\ref.png", [1, 2, 3], Actors.Human);

        // Источник правды — папка: список выводится сканированием attachments/.
        Assert.Contains("ref.png", _service.ListAttachments(card.Id).Select(a => a.Name));
        Assert.True(File.Exists(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "attachments", "ref.png")));
        Assert.Equal("attachment_added", _service.ReadJournal(card.Id)[^1].Type);
    }

    [Fact]
    public void AddAttachment_SkeletonHasNoAttachmentsField()
    {
        // Вложения не дублируются в card.json — надстройки над ФС больше нет.
        var card = _service.Create("Задача", Actors.Human);
        _service.AddAttachment(card.Id, "ref.png", [1], Actors.Human);

        var raw = File.ReadAllText(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "card.json"));
        Assert.DoesNotContain("Attachments", raw);
        Assert.DoesNotContain("ref.png", raw);
    }

    [Fact]
    public void RemoveAttachment_DeletesFile_AndEntry()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.AddAttachment(card.Id, "ref.png", [1], Actors.Human);

        _service.RemoveAttachment(card.Id, "ref.png", Actors.Human);

        Assert.Empty(_service.ListAttachments(card.Id));
        Assert.False(File.Exists(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "attachments", "ref.png")));
    }

    [Fact]
    public void ListAttachments_DeletedCard_StillReadable()
    {
        // Tombstone хранит файлы: вложения удалённой карточки видны аудиту.
        var card = _service.Create("Задача", Actors.Human);
        _service.AddAttachment(card.Id, "ref.png", [1], Actors.Human);
        _service.Delete(card.Id, Actors.Human);

        Assert.Contains("ref.png", _service.ListAttachments(card.Id).Select(a => a.Name));
    }

    [Fact]
    public void AddDescriptionVersion_AuthorOverridesActor()
    {
        var card = _service.Create("Оригинал", Actors.Human);

        var version = _service.AddDescriptionVersion(card.Id, "Переработанное", Actors.Background, "beautify", author: "slot-1");

        Assert.Equal("slot-1", version.Author);
    }

    [Fact]
    public void CorruptSkeleton_IsDamaged_NotMissing()
    {
        var card = _service.Create("Задача", Actors.Human);
        File.WriteAllText(Path.Combine(_root, "board-v2", "cards", card.Id.ToString(), "card.json"), "{ не json");

        Assert.Equal(V2CardLookup.Damaged, _service.Lookup(card.Id));
        Assert.Empty(_service.List());
        Assert.Contains(card.Id, _service.DamagedIds);
    }

    [Fact]
    public void ReadActiveDescription_DeletedCard_StillReadable()
    {
        // Tombstone хранит файлы: UI и тулзы показывают текст удалённой карточки
        // (KANBAN_V2.md §5), иначе include_deleted в тулзах падает.
        var card = _service.Create("Описание задачи", Actors.Human);
        _service.Delete(card.Id, Actors.Human);

        Assert.Equal("Описание задачи", _service.ReadActiveDescription(card.Id));
    }

    [Fact]
    public void ReadJournal_DeletedCard_StillReadable()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.Delete(card.Id, Actors.Human, "дубликат");

        var journal = _service.ReadJournal(card.Id);
        Assert.Contains(journal, e => e.Type == "card.created");
        Assert.Contains(journal, e => e.Type == "card.deleted");
    }

    [Fact]
    public void ReadDescriptionVersion_PathTraversal_SanitizedToBaseName()
    {
        var card = _service.Create("Оригинал", Actors.Human);
        _service.AddDescriptionVersion(card.Id, "Вариант", Actors.Human, "manual");

        // traversal не проходит: читается только базовое имя внутри versions/.
        Assert.Null(_service.ReadDescriptionVersion(card.Id, @"..\..\card.json"));
        Assert.Equal("Вариант", _service.ReadDescriptionVersion(card.Id, "v2.json"));
    }

    [Fact]
    public void UnassignAgent_RemovesOnlyItsCards_AndWritesJournal()
    {
        var first = _service.Create("Задача 1", Actors.Human);
        var second = _service.Create("Задача 2", Actors.Human);
        var third = _service.Create("Задача 3", Actors.Human);
        _service.Assign(first.Id, "agent-7", Actors.Agent("dir1"));
        _service.Assign(second.Id, "agent-7", Actors.Agent("dir1"));
        _service.Assign(third.Id, "agent-8", Actors.Agent("dir1"));

        var affected = _service.UnassignAgent("agent-7");

        Assert.Equal([first.Id, second.Id], affected);
        Assert.Null(_service.AssigneeOf(first.Id));
        Assert.Null(_service.AssigneeOf(second.Id));
        Assert.Equal("agent-8", _service.AssigneeOf(third.Id));
        var journal = _service.ReadJournal(first.Id);
        Assert.Equal("unassigned", journal[^1].Type);
        Assert.Equal("runtime", journal[^1].Actor);
        Assert.Equal("agent-7", journal[^1].Agent);
    }

    [Fact]
    public void UnassignAgent_NoAssignments_ReturnsEmpty()
    {
        var card = _service.Create("Задача", Actors.Human);

        Assert.Empty(_service.UnassignAgent("ghost-agent"));
        Assert.Null(_service.AssigneeOf(card.Id));
    }

    [Fact]
    public void AssigneeMap_MapsCardsToAgents()
    {
        // Join одним чтением: карта «карточка → исполнитель» для списков.
        var first = _service.Create("Задача 1", Actors.Human);
        var second = _service.Create("Задача 2", Actors.Human);
        _service.Assign(first.Id, "agent-7", Actors.Agent("dir1"));
        _service.Assign(second.Id, "agent-8", Actors.Agent("dir1"));

        var map = _service.AssigneeMap();

        Assert.Equal(2, map.Count);
        Assert.Equal("agent-7", map[first.Id]);
        Assert.Equal("agent-8", map[second.Id]);
    }

    [Fact]
    public void Todo_AddCloseList_Works()
    {
        var card = _service.Create("Задача", Actors.Human);

        var t1 = _service.AddTodoItem(card.Id, "Собрать куст", Actors.Agent("dir1"));
        var t2 = _service.AddTodoItem(card.Id, "Прогнать тесты", Actors.Agent("dir1"));

        Assert.Equal("t1", t1.Id);
        Assert.Equal("t2", t2.Id);
        Assert.Equal(2, _service.ListTodo(card.Id).Count);

        _service.CloseTodoItem(card.Id, "t1", Actors.Agent("w1"));

        var todo = _service.ListTodo(card.Id);
        Assert.True(todo[0].Done);
        Assert.Equal("agent:w1", todo[0].DoneBy);
        Assert.NotNull(todo[0].DoneAt);
        Assert.False(todo[1].Done);
    }

    [Fact]
    public void Todo_Empty_WhenNoFile()
    {
        var card = _service.Create("Задача", Actors.Human);
        Assert.Empty(_service.ListTodo(card.Id));
    }

    [Fact]
    public void Todo_JournalEvents()
    {
        var card = _service.Create("Задача", Actors.Human);
        _service.AddTodoItem(card.Id, "Пункт", Actors.Human);
        _service.CloseTodoItem(card.Id, "t1", Actors.Human);

        var journal = _service.ReadJournal(card.Id);
        Assert.Contains(journal, e => e.Type == "todo_item_added");
        Assert.Contains(journal, e => e.Type == "todo_item_closed");
    }

    [Fact]
    public void Todo_ClosedItem_KeptNotRemoved()
    {
        // Пункты не удаляются, а закрываются — todo есть рабочая память.
        var card = _service.Create("Задача", Actors.Human);
        _service.AddTodoItem(card.Id, "Пункт", Actors.Human);
        _service.CloseTodoItem(card.Id, "t1", Actors.Human);

        Assert.Single(_service.ListTodo(card.Id));
    }

    [Fact]
    public void CardIdForAgent_ResolvesAssignment()
    {
        var card = _service.Create("Задача", Actors.Human);
        Assert.Null(_service.CardIdForAgent("agent-7"));

        _service.Assign(card.Id, "agent-7", Actors.Agent("dir1"));
        Assert.Equal(card.Id, _service.CardIdForAgent("agent-7"));
    }

    [Fact]
    public void CardFolderPath_PointsToCardDir()
    {
        var card = _service.Create("Задача", Actors.Human);
        var folder = _service.CardFolderPath(card.Id);

        Assert.True(File.Exists(Path.Combine(folder, "card.json")));
        Assert.True(Directory.Exists(Path.Combine(folder, "versions")));
    }
}
