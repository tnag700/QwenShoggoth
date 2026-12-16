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
    private List<TaskCard>? _snapshot;

    public JsonTaskBoard(JsonFileStore store) => _store = store;

    public IReadOnlyList<TaskCard> Load()
    {
        lock (_gate)
        {
            // Защитная копия (аудит): читатели перечисляют результат ВНЕ лока
            // (KanbanService.Find/List, сериализация API), а конкурентный
            // Save/Delete мутирует тот же List под _gate — без копии перечисление
            // падало бы «Collection was modified». Доска мала, копия дешёвая.
            return Snapshot.ToList();
        }
    }

    public void Save(TaskCard card)
    {
        lock (_gate)
        {
            // При отказе записи в памяти должна остаться последняя сохранённая
            // ревизия. В частности, можно повторить переход Review → Done.
            var tasks = Snapshot.ToList();
            var index = tasks.FindIndex(t => t.Id == card.Id);
            if (index >= 0)
            {
                tasks[index] = card;
            }
            else
            {
                tasks.Add(card);
            }

            _store.Write(FileName, new BoardFile { Tasks = tasks });
            _snapshot = tasks;
        }
    }

    public void Delete(string taskId)
    {
        lock (_gate)
        {
            var tasks = Snapshot;
            if (tasks.RemoveAll(task => task.Id == taskId) > 0)
            {
                _store.Write(FileName, new BoardFile { Tasks = tasks });
            }
        }
    }

    /// <summary>Снимок (под _gate): ленивое чтение файла при первом обращении.</summary>
    private List<TaskCard> Snapshot
    {
        get
        {
            _snapshot ??= _store.Read<BoardFile>(FileName)?.Tasks ?? [];
            return _snapshot;
        }
    }

    private sealed class BoardFile
    {
        /// <summary>
        /// Версия формата tasks.json (миграции при эволюции схемы).
        /// Текущий формат — 1; файлы без поля считаются первыми.
        /// </summary>
        public int Version { get; set; } = 1;

        public List<TaskCard> Tasks { get; set; } = [];
    }
}
