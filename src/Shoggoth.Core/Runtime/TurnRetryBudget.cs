using System.Diagnostics;

namespace Shoggoth.Core.Runtime;

/// <summary>Один последовательный ход, включая шаги после смены пина и сжатие.</summary>
internal sealed class TurnRetryBudget
{
    private int _attempts;
    private readonly Stopwatch _elapsed = new();
    public RetryPolicySnapshot Policy { get; set; } = RetryPolicySnapshot.Default;

    public TimeSpan Remaining =>
        TimeSpan.FromMinutes(Math.Max(0, Policy.PersistentMaxMinutes)) - _elapsed.Elapsed;

    public bool CanRetry => Policy.Mode switch
    {
        RetryModes.FailFast => false,
        RetryModes.Persistent => !_elapsed.IsRunning || Remaining > TimeSpan.Zero,
        _ => _attempts < Policy.MaxAttempts
    };

    public int NextAttempt()
    {
        _elapsed.Start();
        return ++_attempts;
    }

    public static TimeSpan TurnRetryBackoff(int attempt, RetryPolicySnapshot policy)
    {
        var baseMs = Math.Max(1, policy.BackoffBaseMs);
        var maxMs = Math.Max(baseMs, policy.BackoffMaxMs);
        return TimeSpan.FromMilliseconds(Math.Min(maxMs, baseMs * Math.Pow(2, attempt - 1)));
    }

    public TimeSpan NextDelay(TimeSpan retryAfter = default)
    {
        var backoff = TurnRetryBackoff(NextAttempt(), Policy);
        return retryAfter > backoff ? retryAfter : backoff;
    }
}
