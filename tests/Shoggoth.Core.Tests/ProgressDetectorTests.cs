using Shoggoth.Core.Agents;

namespace Shoggoth.Core.Tests;

public sealed class ProgressDetectorTests
{
    private readonly ProgressDetector _detector = new();

    private string? Read(int offset, int limit = 10, string path = "secret", string? result = null) =>
        _detector.Observe("read_file", $$"""{"path":"{{path}}","offset":{{offset}},"limit":{{limit}}}""",
            result ?? $"private {offset}", false);

    private string? Crash(string hash, string code = "0xC0000005") =>
        _detector.Observe("check_build", "{}",
            $"Error: Проверка запуска провалена [{hash}]. Win64. Этап «появление окна». Код {code}.", true);

    [Fact]
    public void RepeatedThreeRangeCycleIsLatchedUntilExplicitReset()
    {
        foreach (var offset in new[] { 141, 147, 149, 141, 147, 149 }) Assert.Null(Read(offset));
        var reason = _detector.Observe("read_file",
            """{"limit":"10","offset":141,"path":"secret"}""", "private 141", false);
        Assert.NotNull(reason);
        Assert.DoesNotContain("secret", reason);
        Assert.DoesNotContain("private", reason);
        Assert.Equal(reason, _detector.Observe("edit_file", "{}", "ok", false));
        _detector.Reset();
        Assert.Null(Read(141));
    }

    [Theory]
    [InlineData(1, -1)]
    [InlineData(1, 1)]
    [InlineData(10, -10)]
    [InlineData(10, 9)]
    public void TinySequentialReadsRequireSustainedMovement(int limit, int step)
    {
        for (int i = 0; i < 11; i++) Assert.Null(Read(500 + i * step, limit));
        Assert.NotNull(Read(500 + 11 * step, limit));
    }

    [Fact]
    public void NormalFileInspectionDoesNotTrip()
    {
        for (int i = 1; i <= 30; i++) Assert.Null(Read(i * 200, 200));
        for (int i = 1; i <= 30; i++) Assert.Null(Read(i * 30));
        for (int i = 1; i <= 30; i++) Assert.Null(Read(i, path: $"file-{i}"));
        for (int i = 1; i <= 30; i++) Assert.Null(Read(20, result: $"revision {i}"));
    }

    [Fact]
    public void ReadNameMatchesCaseInsensitiveToolRegistry()
    {
        Assert.Null(Read(141));
        Assert.Null(_detector.Observe("READ_FILE", """{"path":"secret","offset":141,"limit":10}""",
            "private 141", false));
        Assert.NotNull(Read(141));
    }

    [Fact]
    public void NearbyShortSearchesAllowDifferentDirectionsAndBreaks()
    {
        for (int i = 1; i <= 8; i++) Assert.Null(Read(i));
        for (int i = 7; i >= 1; i--) Assert.Null(Read(i));
        Assert.Null(_detector.Observe("grep", "{}", "match", false));
        for (int i = 9; i <= 18; i++) Assert.Null(Read(i));
    }

    [Fact]
    public void ChangedAssignmentEvidenceAndSuccessBreakFailureRun()
    {
        string? Denied(string cause) => _detector.Observe("assign_task", "{}", cause, true);
        Assert.Null(Denied("busy"));
        Assert.Null(Denied("busy"));
        Assert.Null(Denied("not found"));
        Assert.Null(Denied("busy"));
        Assert.Null(Denied("busy"));
        Assert.Null(_detector.Observe("assign_task", "{}", "assigned", false));
        Assert.Null(Denied("busy"));
    }

    [Fact]
    public void SuccessfulEditBreaksReadCycle()
    {
        for (int i = 0; i < 8; i++)
        {
            Assert.Null(Read(5));
            Assert.Null(Read(5));
            Assert.Null(_detector.Observe("edit_file", "{}", "ok", false));
        }
    }

    [Fact]
    public void OldReadsExpireAndChangedReplyRestartsRepetitionCount()
    {
        Assert.Null(Read(5));
        Assert.Null(Read(5));
        for (int i = 1; i <= 8; i++) Assert.Null(Read(i * 20, 20));
        Assert.Null(Read(5));
        Assert.Null(Read(5, result: "new"));
        Assert.Null(Read(5));
        Assert.Null(Read(5));
        Assert.NotNull(Read(5));
    }

    [Fact]
    public void SameDeniedSpawnWithDifferentNamesAndInterveningChecksTrips()
    {
        string? Denied(int n) => _detector.Observe("spawn_agent",
            $$"""{"name":"worker-{{n}}"}""", "Error: задача secret занята.", true);
        Assert.Null(Denied(1));
        Assert.Null(_detector.Observe("list_tasks", "{}", "busy", false));
        Assert.Null(Denied(2));
        var reason = Denied(3);
        Assert.NotNull(reason);
        Assert.DoesNotContain("secret", reason);
    }

    [Fact]
    public void ManagementPollingOfIdenticalStateIsDetected()
    {
        Assert.Null(_detector.Observe("list_tasks", "{}", "unchanged", false));
        Assert.Null(_detector.Observe("list_tasks", "{}", "unchanged", false));
        Assert.NotNull(_detector.Observe("list_tasks", "{}", "unchanged", false));
    }

    [Fact]
    public void RecheckingUnchangedSnapshotTrips()
    {
        Assert.Null(Crash("abcdef000001"));
        Assert.Null(Crash("abcdef000001"));
        Assert.NotNull(Crash("abcdef000001"));
    }

    [Fact]
    public void SameRuntimeFailureOnThreeDifferentSnapshotsSurvivesEdits()
    {
        foreach (var hash in new[] { "abcdef000001", "abcdef000002", "abcdef000001" })
        {
            Assert.Null(Crash(hash));
            Assert.Null(_detector.Observe("write_file", "{}", "ok", false));
        }
        var reason = Crash("abcdef000003");
        Assert.NotNull(reason);
        Assert.DoesNotContain("abcdef", reason);
        Assert.DoesNotContain("C0000005", reason);
        _detector.Reset();
        Assert.Null(Crash("abcdef000004"));
    }

    [Fact]
    public void NewFailureOrSuccessfulCheckBreaksRuntimeStreak()
    {
        Assert.Null(Crash("abcdef000001"));
        Assert.Null(Crash("abcdef000002"));
        Assert.Null(Crash("abcdef000003", "0xC0000006"));
        Assert.Null(Crash("abcdef000004", "0xC0000006"));
        Assert.Null(_detector.Observe("check_build", "{}", "ok", false));
        Assert.Null(Crash("abcdef000005", "0xC0000006"));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"offset":false,"path":"f"}""")]
    [InlineData("[]")]
    public void MalformedArgumentsDoNotCrashDetector(string args) =>
        Assert.Null(_detector.Observe("read_file", args, "Error", true));
}
