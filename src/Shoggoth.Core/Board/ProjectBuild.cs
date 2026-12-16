namespace Shoggoth.Core.Board;

public sealed record BuildProof(string Digest, bool Success, string Detail, bool? RuntimePassed = null,
    string? ArtifactSha256 = null)
{
    internal bool Accepted => Success && RuntimePassed is not false;
}

/// <summary>Проверка доверенной конфигурации проекта, без команд из текста карточки.</summary>
public interface IProjectBuild
{
    string Digest();
    Task<BuildProof> CheckAsync(CancellationToken cancellationToken);
    bool RequiresRuntime => false;
    bool IsCurrent(BuildProof proof) => Digest() == proof.Digest;
}

/// <summary>Одна компиляция на снимок. Смена исходников немедленно отзывает результат.</summary>
public sealed class ProjectBuildMonitor(IProjectBuild compiler)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile BuildProof? _last;

    public bool RequiresRuntime => compiler.RequiresRuntime;
    public event Action? Changed;
    public BuildProof? Current => _last is { } proof && compiler.IsCurrent(proof)
        && ReferenceEquals(proof, _last) ? proof : null;

    public async Task<BuildProof> CheckAsync(CancellationToken ct, bool retryFailure = false, bool force = false)
    {
        await _gate.WaitAsync(ct);
        var previous = _last;
        try
        {
            if (!force && Current is { } known && (known.Success || !retryFailure)) return known;
            _last = null;
            var proof = await compiler.CheckAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (proof.Success && (!proof.Accepted || RequiresRuntime && proof.RuntimePassed != true))
                proof = proof with { Success = false, Detail = "Нет подтверждения работы программы. " + proof.Detail };
            if (!compiler.IsCurrent(proof))
                return proof with { Success = false, Detail = "Файлы изменились во время проверки. Ожидается новая сборка." };
            _last = proof;
            return proof;
        }
        finally
        {
            _gate.Release();
            if (!ReferenceEquals(previous, _last)) Shoggoth.Core.Events.SafeEvents.Invoke(Changed);
        }
    }

    public static string Describe(BuildProof? proof) => proof is null
        ? "Текущая версия ещё не собрана. Вызови check_build."
        : (proof.RuntimePassed switch
        {
            false => "Проверка запуска провалена",
            true when proof.Accepted => "Сборка и запуск подтверждены",
            _ => proof.Success ? "Сборка успешна" : "Результат не подтверждён"
        }) +
            $" [{proof.Digest[..Math.Min(12, proof.Digest.Length)]}]. {proof.Detail}";
}
