using Shoggoth.Core.Events;

namespace Shoggoth.Core.BoardV2;

/// <summary>Результат перемещения: карточка и предупреждение (не запрет, KANBAN_V2.md §2).</summary>
public sealed record MoveResult(V2Card? Card, string? Warning);

/// <summary>Состояние поиска карточки: отличаем «удалена» от «никогда не была».</summary>
public enum V2CardLookup
{
    Found,
    Deleted,
    Missing,
    Damaged,
}

/// <summary>
/// Менеджер канбана V2 (KANBAN_V2.md): единственный писатель папок карточек
/// и владелец отношений «карточка ↔ агент». Инварианты в коде — только
/// целостности: уникальный ID, непустая Description, проверка Revision.
/// Всё поведенческое — предупреждения и промпты, не запреты.
/// </summary>
public sealed class V2KanbanService
{
    public const int MaxReasonLength = 200;

    private readonly IV2CardStore _store;
    private readonly object _gate = new();

    // Кэш List() (производительность KANBAN_V2): JsonV2CardStore.List читает все
    // card.json с диска, и на плотной доске это ~95% CPU рендера Blazor (замеры
    // PR #150). Кэш живёт до Changed (любая мутация гасит его). Внешние правки
    // файлов (ручное редактирование) не отслеживаются — для них InvalidateCache()
    // (кнопка «Обновить»). Гонка «мутация → Changed» (пара ns вне лока): List()
    // может отдать устаревшее на один рендер, самолечется следующим вызовом — та
    // же семантика, что у Hub.BoardVersion в PR #150.
    private List<V2Card> _listCache = [];    // includeDeleted: false
    private List<V2Card> _listCacheAll = []; // includeDeleted: true
    private IReadOnlyList<int> _damagedCache = Array.Empty<int>();
    private volatile bool _cacheValid;

    // Кэш ListAttachments (производительность /kanban): страница канбана зовёт
    // его на КАЖДУЮ карточку на КАЖДЫЙ рендер — без кэша это O(карточек) чтений
    // card.json (RequireCardLocked) + папок attachments/ с диска на каждый
    // рендер. Кэш пер-карточку (id → список вложений), гасится тем же Changed
    // (вложения — мутация доски). Гонка «мутация → Changed» та же, что у
    // List()-кэша: устаревшее на один рендер, самолечается следующим вызовом.
    // volatile — как у _cacheValid: обнуляется ВНЕ _gate (обработчик Changed).
    private volatile Dictionary<int, IReadOnlyList<AttachmentInfo>>? _attachCache;

    /// <summary>Доска изменилась (создание/перемещение/назначение/удаление/описание/
    /// todo/вложения) — для live-UI (LiveHub подписывается и перерисовывает страницы).
    /// Событие поднимается ВНЕ лока мутации (паттерн D-8, как у V1-канбана).</summary>
    public event Action? Changed;

    /// <summary>
    /// Хук уведомления исполнителя об удалении карточки (KANBAN_V2.md §5). Проводится
    /// в Program.cs после создания супервайзера: сервис не знает про inbox — только
    /// вызывает. Вызывается ВНЕ лока (AgentInbox.Send делает файловый IO). Аргументы:
    /// agentId и текст сообщения.
    /// </summary>
    public Action<string, string>? NotifyAssigneeOfDeletion { get; set; }

    public V2KanbanService(IV2CardStore store)
    {
        _store = store;
        // Внутренняя инвалидация кэша: любая мутация поднимает Changed → забываем
        // List()-кэш. Срабатывает ВНЕ лока (D-8); _cacheValid volatile — запись
        // атомарна и видна другим потокам.
        Changed += () => { _cacheValid = false; _attachCache = null; };
    }

    /// <summary>Создать карточку. Description обязательна; Title опциональна.</summary>
    public V2Card Create(string description, string actor, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            throw new InvalidOperationException("Description обязательна: это контракт с исполнителем.");
        }

        V2Card card;
        lock (_gate)
        {
            var id = _store.AllocateId();
            var versionFile = "v1.json";
            _store.WriteVersion(id, versionFile, new VersionFile(
                description, actor, "original", DateTimeOffset.UtcNow, false));
            card = new V2Card
            {
                Id = id,
                Status = CardStatus.Backlog,
                Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                ActiveDescription = versionFile,
                CreatedBy = actor,
                Revision = 1,
            };
            _store.Save(card);
            AppendJournalLocked(id, "card.created", actor, version: versionFile);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
        return card.Snapshot();
    }

    public IReadOnlyList<V2Card> List(bool includeDeleted = false)
    {
        lock (_gate)
        {
            if (!_cacheValid)
            {
                // Одно чтение полного списка (с tombstone) — из него выводим оба
                // варианта и DamagedIds. _store.List попутно наполняет _damagedIds
                // (повреждённые карточки в результат не попадают, но в счётчик — да).
                // Snapshot один раз на карточку: оба кэша ссылаются на одни и те же
                // снимки (двойной Snapshot плодил бы по объекту на карточку зря).
                var snapshots = _store.List(includeDeleted: true)
                    .Select(card => card.Snapshot())
                    .ToList();
                _listCacheAll = snapshots;
                _listCache = snapshots.Where(card => !card.IsDeleted).ToList();
                _damagedCache = _store.DamagedIds;
                _cacheValid = true;
            }

            return includeDeleted ? _listCacheAll : _listCache;
        }
    }

    /// <summary>
    /// Принудительно забыть кэши <see cref="List"/> и <see cref="ListAttachments"/>:
    /// для кнопки «Обновить» и внешних правок файлов (сервис их не видит — события
    /// Changed нет). Следующие List()/ListAttachments() перечитают с диска.
    /// </summary>
    public void InvalidateCache()
    {
        _cacheValid = false;
        _attachCache = null; // вложения живут на диске — «Обновить» должен перечитать и их
    }

    /// <summary>ID повреждённых карточек при последнем чтении доски (кэш <see cref="List"/>).
    /// Наполняется вместе со списком при промахе кэша; до первого List() — пуст.</summary>
    public IReadOnlyList<int> DamagedIds
    {
        get
        {
            lock (_gate)
            {
                return _damagedCache;
            }
        }
    }

    public V2CardLookup Lookup(int id)
    {
        lock (_gate)
        {
            try
            {
                var card = _store.Load(id);
                if (card is null)
                {
                    return V2CardLookup.Missing;
                }

                return card.IsDeleted ? V2CardLookup.Deleted : V2CardLookup.Found;
            }
            catch (DamagedCardException)
            {
                return V2CardLookup.Damaged;
            }
        }
    }

    /// <summary>Скелет карточки или `null` (нет / удалена / повреждена — различать через <see cref="Lookup"/>).</summary>
    public V2Card? Find(int id)
    {
        lock (_gate)
        {
            try
            {
                return _store.Load(id)?.Snapshot();
            }
            catch (DamagedCardException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Журнал карточки (события с актором и временем). Читается и у удалённых
    /// карточек: tombstone — это запись в истории, аудит имеет его видеть
    /// (KANBAN_V2.md §5).
    /// </summary>
    public IReadOnlyList<JournalEntry> ReadJournal(int id)
    {
        lock (_gate)
        {
            RequireCardLocked(id);
            return _store.ReadJournal(id);
        }
    }

    /// <summary>
    /// Текст активной версии описания; `null`, если файла нет. Читается и у
    /// удалённых карточек (tombstone хранит файлы — UI и тулзы показывают их).
    /// </summary>
    public string? ReadActiveDescription(int id)
    {
        lock (_gate)
        {
            var card = RequireCardLocked(id);
            return _store.ReadDescription(id, card.ActiveDescription);
        }
    }

    /// <summary>
    /// Текст конкретной версии описания по имени файла (`versions/&lt;file&gt;`).
    /// Имя санитизируется до базового: путь с traversal — не версия карточки.
    /// </summary>
    public string? ReadDescriptionVersion(int id, string file)
    {
        lock (_gate)
        {
            RequireCardLocked(id);
            return _store.ReadDescription(id, Path.GetFileName(file));
        }
    }

    public IReadOnlyList<DescriptionVersion> ListDescriptionVersions(int id)
    {
        lock (_gate)
        {
            RequireCardLocked(id);
            return _store.ListVersionFiles(id)
                .Select(file =>
                {
                    var vf = _store.ReadVersion(id, file);
                    return new DescriptionVersion(
                        file, vf?.Author ?? "", vf?.Source ?? "", vf?.CreatedAt ?? default, vf?.Hidden ?? false);
                })
                .OrderBy(v => VersionNumber(v.File))
                .ToList();
        }
    }

    /// <summary>
    /// Новая версия описания (генерация/правка юзера). Файл версии не
    /// перезаписывается; при `makeActive` указатель в скелете переезжает.
    /// </summary>
    public DescriptionVersion AddDescriptionVersion(int id, string text, string actor, string source, bool makeActive = true, string? author = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("Текст версии описания не может быть пустым.");
        }

        DescriptionVersion version;
        lock (_gate)
        {
            var card = RequireAliveLocked(id);
            // Номер следующей версии — из скана папки, а не из индекса: индекс может
            // отставать от диска, и аллокатор выбирал бы занятое имя (#115).
            var next = _store.ListVersionFiles(id).Select(VersionNumber).DefaultIfEmpty(0).Max() + 1;
            var file = $"v{next}.json";
            var createdAt = DateTimeOffset.UtcNow;
            _store.WriteVersion(id, file, new VersionFile(text, author ?? actor, source, createdAt, false));
            version = new DescriptionVersion(file, author ?? actor, source, createdAt);
            AppendJournalLocked(id, "description_version_created", actor, version: file);
            if (makeActive)
            {
                card.ActiveDescription = file;
                TouchLocked(card);
                _store.Save(card);
                AppendJournalLocked(id, "description_version_selected", actor, version: file);
            }
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
        return version;
    }

    /// <summary>
    /// Номер версии из имени «vN.json». Нестандартное имя файла → 0, а не
    /// ArgumentOutOfRangeException от среза [1..^5].
    /// </summary>
    private static int VersionNumber(string file) =>
        file.Length >= 7
        && file.StartsWith("v", StringComparison.Ordinal)
        && file.EndsWith(".json", StringComparison.Ordinal)
        && int.TryParse(file[1..^5], out var n)
            ? n
            : 0;

    /// <summary>Сделать существующую версию активной (переключить указатель, файл не создаётся).</summary>
    public void SelectDescriptionVersion(int id, string file, string actor)
    {
        lock (_gate)
        {
            var card = RequireAliveLocked(id);
            // Санитизируем один раз: указатель в скелете — базовое имя, как в
            // ListDescriptionVersions, иначе «versions/v1.json» уехал бы в card.json.
            var safe = Path.GetFileName(file);
            var version = _store.ReadVersion(id, safe)
                ?? throw new InvalidOperationException($"Версия {file} у карточки {id} не найдена.");
            if (version.Hidden)
            {
                throw new InvalidOperationException($"Версия {file} скрыта.");
            }

            if (card.ActiveDescription == safe)
            {
                return; // уже активна — ничего не изменилось, события нет
            }

            card.ActiveDescription = safe;
            TouchLocked(card);
            _store.Save(card);
            AppendJournalLocked(id, "description_version_selected", actor, version: safe);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
    }

    /// <summary>
    /// Ставит намерение «бьютифай запрошен» на карточку (приёмка на стороне карточки,
    /// KANBAN_V2.md §5). Вызывается при клике юзера до постановки джобы. Applier гасит
    /// намерение при записи результата; при рестарте незакрытые намерения ре-энqueue'ит
    /// recovery. Revision не трогает — намерение внутреннее, с правками юзера не спорит.
    /// </summary>
    public void RequestBeautify(int id, BeautifyRequest request)
    {
        lock (_gate)
        {
            var card = RequireAliveLocked(id);
            card.Beautify = request;
            card.UpdatedAt = DateTimeOffset.UtcNow;
            _store.Save(card);
        }

        SafeEvents.Invoke(Changed);
    }

    /// <summary>Гасит намерение «бьютифай запрошен» — приёмка: applier вызывает при записи результата.</summary>
    public void ClearBeautify(int id)
    {
        lock (_gate)
        {
            var card = RequireAliveLocked(id);
            if (card.Beautify is null)
            {
                return; // намерения нет — нечего гасить, события нет
            }

            card.Beautify = null;
            card.UpdatedAt = DateTimeOffset.UtcNow;
            _store.Save(card);
        }

        SafeEvents.Invoke(Changed);
    }

    /// <summary>
    /// Карточки с незакрытым намерением бьютифая — для ре-энqueue при рестарте
    /// (recovery-шаг, BACKGROUND_QUEUE.md §7.6). Tombstone'ы не входят: намерение
    /// гибнет вместе с карточкой.
    /// </summary>
    public IReadOnlyList<V2Card> ListBeautifyRequested()
    {
        lock (_gate)
        {
            return _store.List(includeDeleted: false)
                .Where(card => card.Beautify is not null)
                .Select(card => card.Snapshot())
                .ToList();
        }
    }

    /// <summary>Изменить заголовок (пусто — сбросить в null, UI возьмёт первую строку описания).</summary>
    public void SetTitle(int id, string? title, string actor)
    {
        lock (_gate)
        {
            var card = RequireAliveLocked(id);
            var newTitle = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
            if (card.Title == newTitle)
            {
                return; // без изменений — события нет
            }

            var oldTitle = card.Title;
            card.Title = newTitle;
            TouchLocked(card);
            _store.Save(card);
            AppendJournalLocked(id, "title_changed", actor, from: oldTitle, to: newTitle);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
    }

    /// <summary>
    /// Файлы вложений — из папки `attachments/` (источник правды), а не из
    /// скелета. Читается и у удалённых карточек (tombstone хранит файлы).
    /// </summary>
    public IReadOnlyList<AttachmentInfo> ListAttachments(int id)
    {
        lock (_gate)
        {
            RequireCardLocked(id);
            var cache = _attachCache;
            if (cache is not null && cache.TryGetValue(id, out var cached))
                return cached;
            var list = _store.ListAttachments(id);
            (_attachCache ??= new Dictionary<int, IReadOnlyList<AttachmentInfo>>())[id] = list;
            return list;
        }
    }

    /// <summary>
    /// Содержимое файла вложения (для смотрелки/скачивания в UI) или `null`.
    /// Имя санитизируется до базового. Читается и у удалённых карточек.
    /// </summary>
    public byte[]? ReadAttachment(int id, string fileName)
    {
        lock (_gate)
        {
            RequireCardLocked(id);
            return _store.ReadAttachment(id, Path.GetFileName(fileName));
        }
    }

    /// <summary>
    /// Сбросить файл в папку карточки (имя санитизируется до базового).
    /// Скелет не меняется: вложения живут в ФС, а не в card.json.
    /// </summary>
    public void AddAttachment(int id, string fileName, byte[] bytes, string actor)
    {
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            throw new InvalidOperationException("Имя файла вложения пустое.");
        }

        lock (_gate)
        {
            RequireAliveLocked(id);
            _store.WriteAttachment(id, safeName, bytes);
            AppendJournalLocked(id, "attachment_added", actor, file: safeName);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
    }

    /// <summary>Убрать вложение (файл удаляется из папки).</summary>
    public void RemoveAttachment(int id, string fileName, string actor)
    {
        var safeName = Path.GetFileName(fileName);
        lock (_gate)
        {
            RequireAliveLocked(id);
            if (!_store.ListAttachments(id).Any(a => string.Equals(a.Name, safeName, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Вложения {safeName} у карточки {id} нет.");
            }

            _store.DeleteAttachment(id, safeName);
            AppendJournalLocked(id, "attachment_removed", actor, file: safeName);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
    }

    /// <summary>Список todo карточки. Пустой, если `todo.json` нет.</summary>
    public IReadOnlyList<TodoItem> ListTodo(int id)
    {
        lock (_gate)
        {
            RequireCardLocked(id);
            return _store.ReadTodo(id)?.Items ?? [];
        }
    }

    /// <summary>
    /// Добавить пункт todo. Пункты — общая память всех, кто работает над
    /// карточкой (решение владельца 2026-12-22): и директор, и исполнитель
    /// могут добавлять и закрывать. Возвращает созданный пункт.
    /// </summary>
    public TodoItem AddTodoItem(int id, string text, string actor)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("Текст пункта todo пустой.");
        }

        TodoItem item;
        lock (_gate)
        {
            RequireAliveLocked(id);
            var items = _store.ReadTodo(id)?.Items.ToList() ?? [];
            item = new TodoItem(NextTodoId(items), text.Trim());
            items.Add(item);
            _store.WriteTodo(id, new TodoList(items));
            AppendJournalLocked(id, "todo_item_added", actor, reason: item.Text);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
        return item;
    }

    /// <summary>Закрыть пункт todo (`Done`/`DoneBy`/`DoneAt`). Пункт не удаляется.</summary>
    public TodoItem CloseTodoItem(int id, string itemId, string actor)
    {
        TodoItem closed;
        lock (_gate)
        {
            RequireAliveLocked(id);
            var items = _store.ReadTodo(id)?.Items.ToList() ?? [];
            var index = items.FindIndex(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
            if (index < 0)
            {
                throw new InvalidOperationException($"Пункт todo {itemId} у карточки {id} не найден.");
            }

            closed = items[index] with { Done = true, DoneBy = actor, DoneAt = DateTimeOffset.UtcNow };
            items[index] = closed;
            _store.WriteTodo(id, new TodoList(items));
            AppendJournalLocked(id, "todo_item_closed", actor, reason: closed.Text);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
        return closed;
    }

    /// <summary>
    /// Карточка, назначенная агенту, или `null`. Для `my_task` и всех, кто
    /// спрашивает «какая задача у агента»: единственный источник правды «кому
    /// какая карточка» (KANBAN_V2.md §3). Читает assignments.json через стор
    /// без кэша — назначения не устаревают и нет гонок перестроения (#124).
    /// Под тем же <see cref="_gate"/>, что и <see cref="AssigneeOf"/>: стор не
    /// синхронизируется сам (контракт IV2CardStore), а карантин битого файла
    /// трогает общее состояние. Считаем, что у агента одна карточка; если вдруг
    /// несколько — возвращается первая в порядке файла.
    /// </summary>
    public int? CardIdForAgent(string agentId)
    {
        lock (_gate)
        {
            return _store.LoadAssignments().FirstOrDefault(a => a.AgentId == agentId)?.CardId;
        }
    }

    /// <summary>Абсолютный путь к папке карточки — агенту нужна ссылка на вложения.</summary>
    public string CardFolderPath(int id) => _store.GetCardDir(id);

    private static string NextTodoId(IReadOnlyList<TodoItem> items)
    {
        var max = items
            .Select(i => int.TryParse(i.Id.AsSpan(1), out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return $"t{max + 1}";
    }

    public void HideDescriptionVersion(int id, string file, bool hidden, string actor)
    {
        lock (_gate)
        {
            RequireAliveLocked(id);
            var safe = Path.GetFileName(file);
            var version = _store.ReadVersion(id, safe)
                ?? throw new InvalidOperationException($"Версия {file} у карточки {id} не найдена.");
            _store.UpdateVersion(id, safe, version with { Hidden = hidden });
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
    }

    /// <summary>
    /// Переместить карточку. Переходы свободные, кроме `Done` из `Review` —
    /// и то не запрет, а предупреждение (KANBAN_V2.md §2): приёмка пропущена.
    /// </summary>
    public MoveResult Move(int id, CardStatus status, string actor, string? reason = null, long? expectedRevision = null)
    {
        MoveResult result;
        lock (_gate)
        {
            var card = RequireAliveLocked(id);
            if (expectedRevision.HasValue && card.Revision != expectedRevision.Value)
            {
                throw new InvalidOperationException($"Карточка {id} изменилась. Обновите её перед перемещением.");
            }

            var from = card.Status;
            var warning = status == CardStatus.Done && from != CardStatus.Review
                ? $"Перемещаешь в Done без Review — приёмка пропущена."
                : null;
            card.Status = status;
            TouchLocked(card);
            _store.Save(card);
            AppendJournalLocked(id, "status_changed", actor,
                from: from.ToString(), to: status.ToString(), reason: NormalizeReason(reason));
            result = new MoveResult(card.Snapshot(), warning);
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
        return result;
    }

    /// <summary>
    /// Назначить агента (или снять назначение при `agentId == null`).
    /// Отношение владеет менеджер (`assignments.json`), не карточка.
    /// </summary>
    public V2Card Assign(int id, string? agentId, string actor)
    {
        V2Card card;
        lock (_gate)
        {
            card = RequireAliveLocked(id);
            var assignments = _store.LoadAssignments().ToList();
            assignments.RemoveAll(a => a.CardId == id);
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                assignments.Add(new CardAssignment(id, agentId.Trim()));
            }

            _store.SaveAssignments(assignments);
            TouchLocked(card);
            _store.Save(card);
            AppendJournalLocked(id, string.IsNullOrWhiteSpace(agentId) ? "unassigned" : "assigned",
                actor, agent: string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim());
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
        return card.Snapshot();
    }

    /// <summary>Агент, которому назначена карточка, или `null`.</summary>
    public string? AssigneeOf(int id)
    {
        lock (_gate)
        {
            return _store.LoadAssignments().FirstOrDefault(a => a.CardId == id)?.AgentId;
        }
    }

    /// <summary>
    /// Карта «карточка → исполнитель» одним чтением assignments.json — для
    /// списков вместо <see cref="AssigneeOf"/> на каждую карточку (N+1).
    /// У карточки не больше одного исполнителя: <see cref="Assign"/> снимает
    /// предыдущего перед новым.
    /// </summary>
    public IReadOnlyDictionary<int, string> AssigneeMap()
    {
        lock (_gate)
        {
            var map = new Dictionary<int, string>();
            foreach (var a in _store.LoadAssignments())
            {
                map[a.CardId] = a.AgentId;
            }

            return map;
        }
    }

    /// <summary>
    /// Снять все назначения агента (убит/удалён): записи уходят из
    /// assignments.json, на каждой живой карточке — событие unassigned в журнал.
    /// Файлы карточек не трогаются (KANBAN_V2.md §3, §5). Возвращает ID
    /// затронутых карточек.
    /// </summary>
    public IReadOnlyList<int> UnassignAgent(string agentId)
    {
        IReadOnlyList<int> affected;
        lock (_gate)
        {
            var assignments = _store.LoadAssignments().ToList();
            affected = assignments.Where(a => a.AgentId == agentId).Select(a => a.CardId).ToList();
            if (affected.Count == 0)
            {
                return affected; // нечего снимать — события нет
            }

            assignments.RemoveAll(a => a.AgentId == agentId);
            _store.SaveAssignments(assignments);

            foreach (var cardId in affected)
            {
                var card = _store.Load(cardId);
                if (card is { IsDeleted: false })
                {
                    TouchLocked(card);
                    _store.Save(card);
                }

                AppendJournalLocked(cardId, "unassigned", Actors.Runtime, agent: agentId);
            }
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока
        return affected;
    }

    /// <summary>
    /// Удалить карточку — только человеком (UI). Tombstone: файлы остаются,
    /// скелет получает `DeletedAt`/`DeletedBy`, назначение снимается, в журнал
    /// пишется событие. ID не переиспользуется (счётчик не откатывается).
    /// </summary>
    public V2Card Delete(int id, string actor, string? reason = null)
    {
        if (actor != Actors.Human)
        {
            throw new InvalidOperationException("Удаление карточки — только человеком (UI), не агенту и не директору.");
        }

        string? assignee;
        V2Card card;
        lock (_gate)
        {
            card = RequireAliveLocked(id);
            var assignments = _store.LoadAssignments().ToList();
            assignee = assignments.FirstOrDefault(a => a.CardId == id)?.AgentId;
            assignments.RemoveAll(a => a.CardId == id);
            _store.SaveAssignments(assignments);
            card.DeletedAt = DateTimeOffset.UtcNow;
            card.DeletedBy = actor;
            TouchLocked(card);
            _store.Save(card);
            AppendJournalLocked(id, "card.deleted", actor, reason: NormalizeReason(reason));
        }

        SafeEvents.Invoke(Changed); // D-8: вне лока

        // KANBAN_V2.md §5: исполнителю в inbox — задача отменена удалением.
        // Вне лока: AgentInbox.Send делает файловый IO.
        if (assignee is not null)
        {
            NotifyAssigneeOfDeletion?.Invoke(assignee,
                $"Задача T-{id} удалена человеком. Работа по ней отменена — прекрати и доложи, что успел.");
        }

        return card.Snapshot();
    }

    private V2Card RequireAliveLocked(int id)
    {
        var card = _store.Load(id) ?? throw new InvalidOperationException($"Карточка {id} не найдена.");
        if (card.IsDeleted)
        {
            throw new InvalidOperationException(
                $"Карточка {id} удалена {(card.DeletedBy is { } by ? $"{by} " : "")}в {card.DeletedAt:dd.MM HH:mm}. Работа по ней отменена.");
        }

        return card;
    }

    /// <summary>Карточка существует — живая или tombstone. Для чтений: удалённые
    /// карточки видны аудиту и UI; мутации требуют живую (<see cref="RequireAliveLocked"/>).</summary>
    private V2Card RequireCardLocked(int id)
    {
        return _store.Load(id) ?? throw new InvalidOperationException($"Карточка {id} не найдена.");
    }

    private void TouchLocked(V2Card card)
    {
        card.Revision++;
        card.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private void AppendJournalLocked(int id, string type, string actor,
        string? from = null, string? to = null, string? reason = null,
        string? agent = null, string? version = null, string? file = null)
    {
        var seq = _store.ReadJournal(id).Select(e => e.Seq).DefaultIfEmpty(0).Max() + 1;
        _store.AppendJournal(id, new JournalEntry(
            seq, DateTimeOffset.UtcNow, type, actor, From: from, To: to, Reason: reason, Agent: agent, Version: version, File: file));
    }

    public static string? NormalizeReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        reason = reason.Trim();
        return reason.Length <= MaxReasonLength ? reason : reason[..MaxReasonLength] + "…";
    }
}
