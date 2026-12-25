using Shoggoth.Core.Tools;
using Shoggoth.Core.Tools.Shell;
using Xunit;

namespace Shoggoth.Core.Tests;

public class WorkerTurnChecksTests
{
    [Fact]
    public void Build_InconclusiveRunsAndUntrustedOutput_CannotConfirmSuccess()
    {
        var checks = new WorkerTurnChecks();
        checks.RecordBuild(null, 0);
        checks.RecordBuild(new ShellRunResult(-1, "PASS", ""), 0);
        checks.RecordBuild(new ShellRunResult(0, "", "", TimedOut: true), 0);
        checks.RecordBuild(new ShellRunResult(1, "PASS", ""), 1);
        Assert.Contains("shell(is_build) UNKNOWN ×4", checks.Summary());
        Assert.DoesNotContain("PASS", checks.Summary());
        Assert.DoesNotContain("exit=0", checks.Summary());
    }

    [Fact]
    public void Diagnostics_PartialResultsPreserveKnownErrors_AndSizeDependsOnlyOnCounters()
    {
        var checks = new WorkerTurnChecks();
        checks.RecordDiagnostics(singleFile: false, hasErrors: true, complete: false);
        for (var i = 0; i < 1000; i++)
        {
            checks.RecordDiagnostics(singleFile: false, hasErrors: false, complete: false);
        }

        var summary = checks.Summary();
        Assert.Contains("Roslyn (решение) FAIL ×1, UNKNOWN ×1000", summary);
        Assert.DoesNotContain("PASS", summary);
        Assert.True(summary.Length < 300);
    }
}
