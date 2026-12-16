using System.Text;
using System.Text.Json;
using Shoggoth.Core.Chat;
using Shoggoth.Core.Compaction;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Security;
using Shoggoth.Core.Storage;
using Shoggoth.Core.Todo;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Файловое хранилище агента (DESIGN.md §8.2): agents/<id>/state.json,
/// history.jsonl, inbox.jsonl, layers.json. История и inbox — JSONL (запись
/// в строку), перезаписываются целиком атомарно (AtomicFile). Битые строки
/// пропускаются, битый state.json → null (§16.16).
/// </summary>
public sealed class FileAgentStore : IAgentStore, ITurnTraceStore
{
    private readonly JsonFileStore _store;
    private readonly object _gate = new();

    /// <summary>
    /// Вызывается при обнаружении битой строки в JSONL (history/inbox).
    /// Хост подключает к логированию (культура D-2: тихий пропуск битых
    /// строк = тихая потеря сообщений при реставрации; JsonFileStore для
    /// битых JSON-документов карантин + предупреждение — здесь тот же
    /// принцип для строк). Дедупликация: один раз на файл+сообщение.
    /// </summary>
    public Action<string>? CorruptLine { get; set; }

    private readonly HashSet<string> _warnedCorrupt = new(StringComparer.Ordinal);

    // Имена файлов внутри agents/<id>/ (wire-формат, DESIGN.md §8.2). Каталоги
    // agents/attachments/uploads — в AgentFileNames (их строят и снаружи:
    // upload-песочница Host, OutputSearch).
    private const string StateFileName = "state.json";
    private const string HistoryFileName = "history.jsonl";
    private const string HistoryBackupFileName = "history.backup.jsonl";
    private const string InboxFileName = "inbox.jsonl";
    private const string LayersFileName = "layers.json";
    private const string TodoFileName = "todo.json";
    private const string TurnsFileName = "turns.json";
    private const int TurnsVersion = 1;

    public FileAgentStore(JsonFileStore store) => _store = store;

    /// <summary>Хранилище закрыто (проект удаляется): записи глушатся.</summary>
    public bool IsClosed => _store.IsClosed;

    private static string AgentDir(string agentId) => Path.Combine(AgentFileNames.AgentsDir, agentId);

    public IReadOnlyList<TurnTrace> LoadTurns(string agentId)
    {
        using var document = _store.Read<JsonDocument>(Path.Combine(AgentDir(agentId), TurnsFileName));
        if (document is null) return [];
        var root = document.RootElement;
        // Ранние локальные снимки содержали только массив. Не затираем
        // неизвестную версию файла при запуске более старого приложения.
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (!root.TryGetProperty("Version", out var version) || version.GetInt32() != TurnsVersion)
                throw new InvalidDataException("Неизвестная версия сводок ходов");
            root = root.GetProperty("Turns");
        }
        return root.Deserialize<TurnTrace[]>(JsonFileStore.Options) ?? [];
    }

    public void SaveTurns(string agentId, IReadOnlyList<TurnTrace> turns)
    {
        if (IsClosed) return;
        // AtomicFile при блокировке может перезаписать файл неатомарно. Здесь
        // пропускаем запись без пауз, сохраняя целым предыдущий снимок.
        var path = ResolveAgentPath(agentId, TurnsFileName);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var snapshot = new { Version = TurnsVersion, Turns = turns };
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, JsonFileStore.CompactOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    public AgentStateRecord? LoadState(string agentId)
    {
        lock (_gate)
        {
            return _store.Read<AgentStateRecord>(Path.Combine(AgentDir(agentId), StateFileName));
        }
    }

    public IReadOnlyList<AgentStateRecord> LoadAllStates()
    {
        lock (_gate)
        {
            var root = _store.Resolve(AgentFileNames.AgentsDir);
            if (!Directory.Exists(root))
            {
                return [];
            }

            var result = new List<AgentStateRecord>();
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var stateFile = Path.Combine(dir, StateFileName);
                if (!File.Exists(stateFile))
                {
                    continue;
                }

                var record = _store.Read<AgentStateRecord>(
                    Path.GetRelativePath(_store.Root, stateFile));
                if (record is not null)
                {
                    result.Add(record);
                }
            }

            return result;
        }
    }

    public void SaveState(AgentStateRecord record)
    {
        lock (_gate)
        {
            _store.Write(Path.Combine(AgentDir(record.Id), StateFileName), WithRedactedReport(record));
        }
    }

    public IReadOnlyList<ChatMessage> LoadHistory(string agentId) =>
        ReadJsonl<ChatMessage>(Path.Combine(AgentDir(agentId), HistoryFileName));

    public void SaveHistory(string agentId, IReadOnlyList<ChatMessage> messages) =>
        WriteJsonl(Path.Combine(AgentDir(agentId), HistoryFileName), messages);

    /// <summary>
    /// Дописать хвост разговора в history.jsonl (fast path конца хода — весь
    /// батч одним AppendText). Вызывающий гарантирует, что messages —
    /// продолжение уже сохранённого (AgentSession.HistoryPersistedCount).
    /// </summary>
    public void AppendHistory(string agentId, IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Count == 0)
        {
            return; // нечего дописывать (ход без новых сообщений)
        }

        AppendJsonl(Path.Combine(AgentDir(agentId), HistoryFileName), messages);
    }

    public IReadOnlyList<InboxMessage> LoadInbox(string agentId) =>
        ReadJsonl<InboxMessage>(Path.Combine(AgentDir(agentId), InboxFileName));

    public void SaveInbox(string agentId, IReadOnlyList<InboxMessage> messages) =>
        WriteJsonl(Path.Combine(AgentDir(agentId), InboxFileName), messages);

    public AgentLayers? LoadLayers(string agentId)
    {
        lock (_gate)
        {
            return _store.Read<AgentLayers>(Path.Combine(AgentDir(agentId), LayersFileName));
        }
    }

    public void SaveLayers(string agentId, AgentLayers layers)
    {
        lock (_gate)
        {
            _store.Write(Path.Combine(AgentDir(agentId), LayersFileName), WithRedactedLayers(layers));
        }
    }

    public TodoList? LoadTodo(string agentId)
    {
        lock (_gate)
        {
            return _store.Read<TodoList>(Path.Combine(AgentDir(agentId), TodoFileName));
        }
    }

    public void SaveTodo(string agentId, TodoList list)
    {
        lock (_gate)
        {
            var relative = Path.Combine(AgentDir(agentId), TodoFileName);
            if (list.Items.Count == 0)
            {
                // «Нет файла — нет списка» (правило QP TodoStore): пустой план
                // не пишем, существующий файл удаляем.
                var full = _store.Resolve(relative);
                if (File.Exists(full))
                {
                    File.Delete(full);
                }

                return;
            }

            _store.Write(relative, list);
        }
    }

    public void BackupHistory(string agentId)
    {
        lock (_gate)
        {
            var source = _store.Resolve(Path.Combine(AgentDir(agentId), HistoryFileName));
            if (!File.Exists(source))
            {
                return;
            }

            var backup = _store.Resolve(Path.Combine(AgentDir(agentId), HistoryBackupFileName));
            File.Copy(source, backup, overwrite: true);
        }
    }

    public string ResolveAgentPath(string agentId, string relativePath) =>
        _store.Resolve(Path.Combine(AgentDir(agentId), relativePath));

    public string SaveAttachment(string agentId, string content)
    {
        lock (_gate)
        {
            // Хранилище закрыто (проект удаляется): WriteText стал бы no-op,
            // а возврат — путём к несуществующему файлу (тег <attachment> вёл
            // бы в пустоту). Честная ошибка: вызывающие (автокаппинг AgentLoop,
            // grep-тулза) её обрабатывают — вывод остаётся полным.
            if (_store.IsClosed)
            {
                throw new IOException("хранилище проекта закрыто (проект удаляется)");
            }

            var name = $"att_{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}_{Guid.NewGuid().ToString("N")[..8]}.txt";
            var relative = Path.Combine(AgentDir(agentId), AgentFileNames.AttachmentsDir, name);
            // Цензура секретов (волна S): артефакт вывода тулзы — персистентный
            // файл, зарегистрированные credentials в него не пишем.
            _store.WriteText(relative, SecretRedactor.Redact(content));
            return _store.Resolve(relative);
        }
    }

    public string SaveUpload(string agentId, string fileName, byte[] content)
    {
        lock (_gate)
        {
            // Хранилище закрыто (проект удаляется): этот путь пишет МИМО
            // JsonFileStore (CreateDirectory + WriteAllBytes) и восставил бы
            // удалённый каталог проекта — «зомби-каталог» (тот же класс, что
            // глушит ClosePersistence). TryStageImage ловит IOException → null.
            if (_store.IsClosed)
            {
                throw new IOException("хранилище проекта закрыто (проект удаляется)");
            }

            var safeName = SanitizeUploadName(fileName);
            var name =
                $"up_{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}_{Guid.NewGuid().ToString("N")[..8]}_{safeName}";
            var relative = Path.Combine(AgentDir(agentId), AgentFileNames.UploadsDir, name);

            // Resolve валидирует песочницу (путь под корнем хранилища); каталог
            // uploads/ может не существовать — создаём.
            var full = _store.Resolve(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, content);

            // Возвращаем data-root-относительный путь (portable history.jsonl +
            // resolver клиента), НЕ абсолютный (в отличие от SaveAttachment).
            return relative;
        }
    }

    public byte[]? ReadDataFile(string dataRootRelativePath)
    {
        lock (_gate)
        {
            // Resolve валидирует песочницу (путь под корнем хранилища); вне
            // корня — ArgumentException (эндпоинт фильтрует раньше, но defense
            // в глубину не мешает).
            var full = _store.Resolve(dataRootRelativePath);
            return File.Exists(full) ? File.ReadAllBytes(full) : null;
        }
    }

    /// <summary>
    /// Копия рекорда с цензурнутым LastReport (волна S, «секреты не персистятся»):
    /// отчёт агента — его текст, в нём может быть credential, эхо которого модель
    /// повторил. Копия, а не мутация: рекорд caller'а (in-memory сессия) остаётся
    /// живым — цензура касается только диска.
    /// </summary>
    private static AgentStateRecord WithRedactedReport(AgentStateRecord record)
    {
        if (record.LastReport is not { } report)
        {
            return record;
        }

        var redacted = SecretRedactor.Redact(report);
        if (string.Equals(redacted, report, StringComparison.Ordinal))
        {
            return record; // цензурировать нечего — пишем как есть
        }

        return new AgentStateRecord
        {
            Id = record.Id,
            Name = record.Name,
            ProfileId = record.ProfileId,
            Persistent = record.Persistent,
            CurrentTaskId = record.CurrentTaskId,
            Version = record.Version,
            ServerId = record.ServerId,
            WorkDir = record.WorkDir,
            UsesTaskWorktree = record.UsesTaskWorktree,
            SlotPriority = record.SlotPriority,
            ReasoningEffortOverride = record.ReasoningEffortOverride,
            FinalAnswerToUser = record.FinalAnswerToUser,
            SpawnedBy = record.SpawnedBy,
            State = record.State,
            SpawnOrder = record.SpawnOrder,
            NextMessageId = record.NextMessageId,
            LastReport = redacted,
            UpdatedAt = record.UpdatedAt,
        };
    }

    /// <summary>Копия слоёв с цензурнутым содержимым (сводки — производные от текста разговора).</summary>
    private static AgentLayers WithRedactedLayers(AgentLayers layers)
    {
        var l1 = RedactLayer(layers.L1);
        var l2 = RedactLayer(layers.L2);
        var l3 = RedactLayer(layers.L3);
        if (Same(l1, layers.L1) && Same(l2, layers.L2) && Same(l3, layers.L3))
        {
            return layers; // цензурировать нечего
        }

        return new AgentLayers { L1 = l1, L2 = l2, L3 = l3 };
    }

    private static string? RedactLayer(string? layer) =>
        layer is null ? null : SecretRedactor.Redact(layer);

    private static bool Same(string? a, string? b) =>
        string.Equals(a, b, StringComparison.Ordinal);

    private static string SanitizeUploadName(string fileName)
    {
        // Path.GetFileName отрезает каталоги (защита от traversal в имени);
        // невалидные для ФС символы заменяем.
        var name = Path.GetFileName(fileName ?? string.Empty);
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        return string.IsNullOrWhiteSpace(name) ? "file" : name;
    }

    private IReadOnlyList<T> ReadJsonl<T>(string relativePath)
    {
        lock (_gate)
        {
            var text = _store.ReadText(relativePath);
            if (string.IsNullOrWhiteSpace(text))
            {
                return [];
            }

            var result = new List<T>();
            foreach (var line in text.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var item = JsonSerializer.Deserialize<T>(line.Trim(), JsonFileStore.CompactOptions);
                    if (item is not null)
                    {
                        result.Add(item);
                    }
                }
                catch (JsonException ex)
                {
                    // Битая строка — пропускаем (§16.16), но НЕ молча
                    // (культура D-2): тихий пропуск = тихая потеря
                    // сообщения при реставрации.
                    ReportCorruptLine(relativePath, ex);
                }
            }

            return result;
        }
    }

    private void ReportCorruptLine(string relativePath, JsonException ex)
    {
        if (!_warnedCorrupt.Add(relativePath + "|" + ex.Message))
        {
            return; // уже предупредили — не спамим лог на повторных чтениях
        }

        try
        {
            CorruptLine?.Invoke($"{relativePath}: битая JSONL-строка ({ex.Message})");
        }
        catch
        {
            // хук логирования не должен ломать чтение
        }
    }

    private void WriteJsonl<T>(string relativePath, IReadOnlyList<T> items)
    {
        lock (_gate)
        {
            _store.WriteText(relativePath, SerializeJsonl(items));
        }
    }

    private void AppendJsonl<T>(string relativePath, IReadOnlyList<T> items)
    {
        lock (_gate)
        {
            _store.AppendText(relativePath, SerializeJsonl(items));
        }
    }

    private static string SerializeJsonl<T>(IReadOnlyList<T> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            // Цензура секретов (TOOL_EXPANSION волна S, позиция QP «секреты не
            // персистятся»): история/inbox — транскрипт, редактируется при
            // записи. Плейсхолдер <redacted> валиден внутри JSON-строки.
            sb.Append(SecretRedactor.Redact(
                JsonSerializer.Serialize(item, JsonFileStore.CompactOptions)));
            sb.Append('\n');
        }

        return sb.ToString();
    }
}
