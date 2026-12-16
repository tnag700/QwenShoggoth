using System.Collections.Immutable;
using Shoggoth.Core.Board;
using Shoggoth.Core.Storage;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Канбан на JSON-файле: board/tasks.json (материализованное состояние, §8.2).
///
/// D-12 (волна 4): доска держится в памяти как снимок — List()/Find() больше
/// не читают файл (раньше: 10 чтений tasks.json на рендер канбана). Файл —
/// персистентный слой: каждая мутация снимок + полную запись.
///
/// Допущение: единственный писатель — рантайм-процесс (§8.1). Внешняя правка
/// файла «на живую» снимком не подхватывается (до рестарта) — осознанный trade-off.
/// </summary>
public sealed class JsonTaskBoard : ITaskBoard
{
    private const string FileName = "board/tasks.json";

    private readonly JsonFileStore _store;
    private readonly object _gate = new();
    private BoardFile? _snapshot;

    public JsonTaskBoard(JsonFileStore store) => _store = store;

    public IReadOnlyList<TaskCard> Load()
    {
        lock (_gate)
        {
            // Защитная копия (аудит): читатели перечисляют результат ВНЕ лока
            // (KanbanService.Find/List, сериализация API), а конкурентный
            // Save/Delete мутирует тот же List под _gate — без копии перечисление
            // падало бы «Collection was modified». Доска мала, копия дешёвая.
            return Snapshot.Tasks.ToList();
        }
    }

    public void Save(TaskCard card)
    {
        lock (_gate)
        {
            var tasks = Snapshot.Tasks.ToList();
            var index = tasks.FindIndex(t => t.Id == card.Id);
            if (index >= 0)
            {
                tasks[index] = card;
            }
            else
            {
                tasks.Add(card);
            }

            Publish(Snapshot with { Tasks = tasks });
        }
    }

    public void Delete(string taskId)
    {
        lock (_gate)
        {
            var tasks = Snapshot.Tasks.ToList();
            if (tasks.RemoveAll(task => task.Id == taskId) > 0)
            {
                Publish(Snapshot with { Tasks = tasks });
            }
        }
    }

    public ImmutableArray<ProjectDecision> Decisions
    {
        get { lock (_gate) return Snapshot.Decisions; }
    }

    public void SaveDecisions(ImmutableArray<ProjectDecision> decisions, IReadOnlyList<TaskCard> changes)
    {
        lock (_gate)
        {
            if (_store.IsClosed) throw new InvalidOperationException("Проект закрыт.");
            var changed = changes.ToDictionary(c => c.Id);
            var tasks = Snapshot.Tasks.ConvertAll(c => changed.GetValueOrDefault(c.Id, c));
            Publish(Snapshot with { Version = 2, Tasks = tasks, Decisions = decisions });
        }
    }

    // Публикуем в памяти только после успешной атомарной записи всего снимка.
    private void Publish(BoardFile next)
    {
        _store.Write(FileName, next, requireAtomicReplace: next.Version >= 2);
        _snapshot = next;
    }

    private BoardFile Snapshot => _snapshot ??= _store.Read<BoardFile>(FileName) ?? new();

    private sealed record BoardFile
    {
        // Файлы v1 (в том числе без Version) получают пустой каталог до первой записи решений.
        public int Version { get; init; } = 1;
        // В v1 явное Tasks:null также означало пустую доску.
        public List<TaskCard> Tasks { get; init => field = value ?? []; } = [];
        public ImmutableArray<ProjectDecision> Decisions { get; init; } = [];
    }
}
