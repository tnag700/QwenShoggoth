using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shoggoth.Core.IO;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Хранилище JSON-документов на диске (один файл на сущность, DESIGN.md §8).
/// Чтение: битый файл → карантин + громкое предупреждение (D-2, аудит волны 4:
/// молчаливый «файла нет» сбрасывал счётчик id задач и терял доску); запись —
/// атомарно через AtomicFile. Единственный писатель — рантайм-процесс (§8.1).
/// </summary>
public sealed class JsonFileStore
{
    /// <summary>Опции для одиночных документов (отступы — читаемость человеком).</summary>
    public static readonly JsonSerializerOptions Options = Create(writeIndented: true);

    /// <summary>Опции для JSONL (компактно — одна запись на строку).</summary>
    public static readonly JsonSerializerOptions CompactOptions = Create(writeIndented: false);

    private static JsonSerializerOptions Create(bool writeIndented) => new()
    {
        WriteIndented = writeIndented,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly string _root;
    private readonly HashSet<string> _warnedCorrupt = new(StringComparer.Ordinal);
    private volatile bool _closed;

    public JsonFileStore(string root)
    {
        _root = Path.GetFullPath(root);
    }

    public string Root => _root;

    /// <summary>
    /// Хранилище закрыто (проект удалён): записи — no-op. Страховка от
    /// «зомби-каталога»: AtomicFile/AppendText создают каталог при записи,
    /// и запоздалый персист идущего хода восставил бы удалённый каталог
    /// проекта. Читатели не блокируются (чтение с диска возможно всегда).
    /// </summary>
    public bool IsClosed => _closed;

    public void Close() => _closed = true;

    /// <summary>
    /// Вызывается при обнаружении битого JSON-файла (путь + описание). Хост
    /// подключает к логированию; исключение из хука не должно ломать чтение.
    /// </summary>
    public Action<string>? CorruptFile { get; set; }

    public string Resolve(string relativePath)
    {
        var full = Path.GetFullPath(Path.Combine(_root, relativePath));

        // W5-8 (волна 5): defense-in-depth — путь обязан оставаться под корнем
        // хранилища. Сейчас все вызовы внутренне-сгенерированные, но Resolve —
        // публичный seam: будущий вызов с пользовательской строкой («..\\..»)
        // без этой проверки открыл бы запись куда угодно.
        var rootPrefix = _root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
            && !full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Equals(_root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"путь вне корня хранилища: {relativePath}", nameof(relativePath));
        }

        return full;
    }

    public T? Read<T>(string relativePath) where T : class
    {
        var path = Resolve(relativePath);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options);
        }
        catch (JsonException ex)
        {
            // D-2 (волна 4): битый файл не «файла нет» — карантин + предупреждение.
            // Иначе следующая запись перезаписывает файл одной карточкой, а счётчик
            // id задач сбрасывается в ноль (переиспользование T-N).
            ReportCorrupt(path, ex);
            QuarantineCorrupt(path);
            return null;
        }
    }

    private void ReportCorrupt(string path, JsonException ex)
    {
        if (!_warnedCorrupt.Add(path))
        {
            return; // уже предупредили — не спамим лог на повторных чтениях
        }

        try
        {
            CorruptFile?.Invoke($"{path}: битый JSON ({ex.Message})");
        }
        catch
        {
            // хук логирования не должен ломать чтение
        }
    }

    private static void QuarantineCorrupt(string path)
    {
        try
        {
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            File.Move(path, path + ".corrupt-" + stamp);
        }
        catch (IOException)
        {
            // файл занят (антивирус, другой процесс) — оставляем на месте;
            // следующее чтение повторит попытку.
        }
    }

    public void Write<T>(string relativePath, T value) where T : class
        => Write(relativePath, value, requireAtomicReplace: false);

    internal void Write<T>(string relativePath, T value, bool requireAtomicReplace) where T : class
    {
        if (_closed)
        {
            return; // хранилище закрыто (проект удалён) — запись no-op
        }

        AtomicFile.WriteAllText(Resolve(relativePath), JsonSerializer.Serialize(value, Options),
            encoding: null, requireAtomicReplace: requireAtomicReplace);
    }

    public string? ReadText(string relativePath)
    {
        var path = Resolve(relativePath);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void WriteText(string relativePath, string contents)
    {
        if (_closed)
        {
            return; // хранилище закрыто (проект удалён) — запись no-op
        }

        AtomicFile.WriteAllText(Resolve(relativePath), contents);
    }

    /// <summary>
    /// Дописать в файл (создав каталог и файл при необходимости). Для
    /// append-only JSONL (история): весь батч сообщений пишется ОДНИМ вызовом —
    /// краш роняет либо весь батч, либо ни одного сообщения (хвост не рвётся
    /// на части между ходами). Share.ReadWrite|Delete — сосуществование с
    /// читателями (File.ReadAllText) и внешним удалением/перемещением файла.
    /// </summary>
    public void AppendText(string relativePath, string contents)
    {
        if (_closed)
        {
            return; // хранилище закрыто (проект удалён) — запись no-op
        }

        var path = Resolve(relativePath);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = new FileStream(
            path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var writer = new StreamWriter(stream);
        writer.Write(contents);
    }
}
