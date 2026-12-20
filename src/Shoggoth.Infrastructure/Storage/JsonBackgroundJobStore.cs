using Shoggoth.Core.Background;

namespace Shoggoth.Infrastructure.Storage;

/// <summary>
/// Фоновые джобы на JSON-файле: background/jobs.json (паттерн <c>JsonTaskBoard</c>:
/// read-modify-write под локом; частота мутаций низкая — джобы фоновые).
/// Битый файл → карантин + пустой список (политика <c>JsonFileStore</c>, D-2).
/// </summary>
public sealed class JsonBackgroundJobStore : IBackgroundJobStore
{
    private const string FileName = "background/jobs.json";

    private readonly JsonFileStore _store;
    private readonly object _gate = new();

    public JsonBackgroundJobStore(JsonFileStore store) => _store = store;

    public IReadOnlyList<BackgroundJob> Load()
    {
        lock (_gate)
        {
            return _store.Read<JobsFile>(FileName)?.Jobs ?? [];
        }
    }

    public void Save(BackgroundJob job)
    {
        lock (_gate)
        {
            var file = _store.Read<JobsFile>(FileName) ?? new JobsFile();
            var index = file.Jobs.FindIndex(existing => existing.Id == job.Id);
            if (index >= 0)
            {
                file.Jobs[index] = job;
            }
            else
            {
                file.Jobs.Add(job);
            }

            _store.Write(FileName, file, requireAtomicReplace: true);
        }
    }

    public void Delete(string jobId)
    {
        lock (_gate)
        {
            var file = _store.Read<JobsFile>(FileName);
            if (file is null)
            {
                return;
            }

            if (file.Jobs.RemoveAll(job => job.Id == jobId) > 0)
            {
                _store.Write(FileName, file);
            }
        }
    }

    private sealed class JobsFile
    {
        /// <summary>Версия формата (миграции при эволюции схемы; см. JsonTaskBoard).</summary>
        public int Version { get; set; } = 1;

        public List<BackgroundJob> Jobs { get; set; } = [];
    }
}