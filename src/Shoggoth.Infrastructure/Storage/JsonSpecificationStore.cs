using System.Security.Cryptography;
using Shoggoth.Core.Specifications;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>Только строгая замена. Никогда не копируем поверх живого файла.</summary>
public sealed class JsonSpecificationStore(string projectDir) : ISpecificationStore
{
    private readonly string path = Path.Combine(projectDir, "board", "specification.json");

    public void EnsureDirectory()
    {
        // Создавать корень проекта вправе только реестр, включая первую запись нового проекта.
        if (!Directory.Exists(projectDir)) throw new DirectoryNotFoundException("Каталог проекта удалён.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public byte[]? Read(bool backup = false)
    {
        try
        {
            using var stream = File.Open(backup ? path + ".bak" : path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > SpecJson.MaxStorageBytes) throw new InvalidDataException("Снимок больше 64 МиБ.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public bool Matches(string? expectedHash)
    {
        var bytes = Read();
        return bytes == null ? expectedHash == null : Convert.ToHexString(SHA256.HashData(bytes)) == expectedHash;
    }

    public IPreparedSpecification Prepare(byte[] data, string? expectedHash)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var write = new Prepared(path, temp, expectedHash == null);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.Delete))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            if (!File.ReadAllBytes(temp).AsSpan().SequenceEqual(data))
                throw new IOException("Содержимое временного снимка изменилось.");
            write.Acquire();
            if (!Matches(expectedHash))
                throw new InvalidOperationException("Конфликт версий на диске. Обновите проект и повторите предпросмотр.");
            return write;
        }
        catch
        {
            write.Dispose();
            throw;
        }
    }

    private sealed class Prepared(string path, string temp, bool first) : IPreparedSpecification
    {
        private FileStream? lease;

        public void Acquire()
        {
            try
            {
                lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException("Конфликт записи. Проверьте доступ и повторите предпросмотр.", ex);
            }
        }

        public void Commit()
        {
            if (lease == null) throw new ObjectDisposedException(nameof(Prepared));
            if (first) File.Move(temp, path);
            else File.Replace(temp, path, path + ".bak");
        }

        public void Dispose()
        {
            lease?.Dispose();
            lease = null;
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Уже заменён или каталог закрыт. */ }
        }
    }
}
