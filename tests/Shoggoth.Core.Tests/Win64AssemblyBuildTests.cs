using System.Reflection.PortableExecutable;
using Shoggoth.Infrastructure.Builds;

namespace Shoggoth.Core.Tests;

public sealed class Win64AssemblyBuildTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("shoggoth-asm-");
    private string Game => Path.Combine(_root.FullName, "game");
    private string Scratch => Path.Combine(_root.FullName, "out");
    private string Source(string name) => Path.Combine(Game, "src", name + ".s");
    private string Exe(string digest) => Path.Combine(Scratch, digest, "CrystalFall.exe");
    private Win64AssemblyBuild Build => new(Game, Scratch,
        Environment.GetEnvironmentVariable("SHOGGOTH_TEST_ZIG") ?? "no-zig",
        Environment.GetEnvironmentVariable("SHOGGOTH_TEST_SDK") ?? "no-sdk");

    public Win64AssemblyBuildTests()
    {
        Directory.CreateDirectory(Path.Combine(Game, "src"));
        foreach (var name in new[] { "game", "audio", "graphics" })
            File.WriteAllText(Source(name), $".text\n.globl {name}\n{name}:\n ret\n");
        File.WriteAllText(Source("main"), ".text\n.globl WinMain\nWinMain:\n call game\n call graphics\n call audio\n ret\n");
    }

    [WithZig]
    public async Task IsolatedCleanupWaitsForBriefSharingViolationAfterExit()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Source("main"), ".text\n.globl WinMain\nWinMain:\n sub $40, %rsp\n mov $550, %ecx\n call Sleep\n add $40, %rsp\n mov $29, %eax\n ret\n");
        var build = GuardedBuild(Build.Digest());
        Directory.CreateDirectory(Scratch);
        var check = build.CheckAsync(default);
        FileStream? held = null;
        while (!check.IsCompleted && held is null)
        {
            try
            {
                string? copy = Directory.EnumerateFiles(Scratch, "window.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (copy != null) held = File.OpenRead(copy);
            }
            catch (IOException) { /* Scratch file not yet readable. */ }
            if (held is null) await Task.Delay(15);
        }
        using (held)
        {
            if (held != null) await Task.Delay(950);
        }
        var result = await check;
        Assert.NotNull(held);
        Assert.Empty(Directory.GetFileSystemEntries(Scratch));
        Assert.False(result.RuntimePassed);
        Assert.Contains("0x0000001D", result.Detail);
    }

    [WithZig]
    public async Task RecheckUsesPinnedExecutableAndRejectsTamperWithoutRebuilding()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Source("main"), ".text\n.globl WinMain\nWinMain:\n mov $7, %eax\n ret\n");
        var linked = await Build.CheckAsync(default);
        Assert.True(linked.Success);
        string file = Exe(linked.Digest);
        var original = File.ReadAllBytes(file);
        var incomplete = new Win64AssemblyBuild(Game, Scratch, "no-compiler", "no-sdk",
            trustedArtifactSha256: linked.ArtifactSha256);
        Assert.False((await incomplete.CheckAsync(default)).Success);
        Assert.Equal(original, File.ReadAllBytes(file));
        var guarded = new Win64AssemblyBuild(Game, Scratch, "no-compiler", "no-sdk",
            linked.Digest.ToUpperInvariant(), linked.ArtifactSha256);
        var failed = await guarded.CheckAsync(default);
        Assert.False(failed.Success);
        Assert.False(failed.RuntimePassed);
        Assert.Contains("0x00000007", failed.Detail);
        Assert.Equal(linked.ArtifactSha256, failed.ArtifactSha256);
        Assert.Equal(original, File.ReadAllBytes(file));
        File.WriteAllBytes(file, [0x00]);
        Assert.False(guarded.IsCurrent(failed));
        var changed = await guarded.CheckAsync(default);
        Assert.False(changed.Success);
        Assert.Null(changed.RuntimePassed);
        Assert.Contains("Хеш", changed.Detail);
        Assert.False(Build.IsCurrent(linked));
        Assert.Single(File.ReadAllBytes(file));
    }

    [Fact]
    public async Task DigestUsesOnlyFourNamedFilesIncludingMissingState()
    {
        var digest = Build.Digest();
        File.WriteAllText(Source("unused"), ".error");
        Assert.Equal(digest, Build.Digest());
        File.AppendAllText(Source("audio"), "\n");
        Assert.NotEqual(digest, Build.Digest());
        File.Delete(Source("audio"));
        var missing = Build.Digest();
        Assert.NotEqual(digest, missing);
        var proof = await Build.CheckAsync(default);
        Assert.Equal(missing, proof.Digest);
        Assert.False(proof.Success);
        Assert.Contains("src/audio.s", proof.Detail);
        Assert.DoesNotContain(_root.FullName, proof.Detail);
    }

    [Theory]
    [InlineData(".include \"other.s\"")]
    [InlineData("label: .INCBIN \"outside\"")]
    [InlineData(".section .drectve")]
    [InlineData(".linker_option \"secret.lib\"")]
    [InlineData(".macro read op\n.\\op \"file\"\n.endm\nread incbin")]
    public async Task BlocksExternalReferencesBeforeToolAndDiscardsOldResult(string line)
    {
        File.WriteAllText(Source("game"), ".text\n" + line);
        var exe = Exe(Build.Digest());
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "stale");
        var proof = await Build.CheckAsync(default);
        Assert.False(proof.Success);
        Assert.Contains("src/game.s:", proof.Detail);
        Assert.DoesNotContain(_root.FullName, proof.Detail);
        Assert.False(File.Exists(exe));
    }

    [Fact]
    public async Task InvalidInputFailsClosedButStillHashesTheOriginalBytes()
    {
        File.WriteAllBytes(Source("main"), [0xff]);
        var first = await Build.CheckAsync(default);
        Assert.False(first.Success);
        Assert.Contains("src/main.s", first.Detail);
        Assert.Contains("UTF-8", first.Detail);
        File.WriteAllBytes(Source("main"), [0xfe]);
        Assert.NotEqual(first.Digest, Build.Digest());
    }

    [WithZig]
    public async Task ModelDiagnosticConcealsAbsolutePathsContainingSpaces()
    {
        File.WriteAllText(Source("game"), ".error \"C:/local platform/private data/user.txt\"\n");
        var proof = await Build.CheckAsync(default);
        Assert.False(proof.Success);
        Assert.Contains("src/game.s:1", proof.Detail);
        Assert.DoesNotContain("private", proof.Detail);
        Assert.DoesNotContain("platform", proof.Detail);
    }

    [Fact]
    public async Task ObservesCancellation()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Build.CheckAsync(new CancellationToken(true)));
    }

    [WithZig]
    public async Task LinksAllFourObjectsIntoFreshWin64ExecutableAndRejectsBrokenLink()
    {
        var ok = await Build.CheckAsync(default);
        Assert.True(ok.Success, ok.Detail);
        Assert.Equal(Build.Digest(), ok.Digest);
        using (var pe = new PEReader(File.OpenRead(Exe(ok.Digest))))
        {
            Assert.Equal(Machine.Amd64, pe.PEHeaders.CoffHeader.Machine);
            Assert.Equal(Subsystem.WindowsGui, pe.PEHeaders.PEHeader?.Subsystem);
        }
        File.WriteAllText(Source("graphics"), ".text\nret\n");
        var bad = await Build.CheckAsync(default);
        Assert.False(bad.Success);
        Assert.NotEqual(ok.Digest, bad.Digest);
        Assert.Contains("graphics", bad.Detail);
        Assert.DoesNotContain(_root.FullName, bad.Detail);
        Assert.False(File.Exists(Exe(bad.Digest)));
    }

    [WithZig]
    public async Task ReturnsBoundedPerFileErrorsFromTheSnapshot()
    {
        File.AppendAllText(Source("game"), " badGameInstruction\n");
        File.AppendAllText(Source("audio"), " badAudioInstruction\n");
        var proof = await Build.CheckAsync(default);
        Assert.False(proof.Success);
        Assert.Contains("src/game.s:5", proof.Detail);
        Assert.Contains("src/audio.s:5", proof.Detail);
        Assert.Contains("badGameInstruction", proof.Detail);
        Assert.Contains("badAudioInstruction", proof.Detail);
        Assert.DoesNotContain(_root.FullName, proof.Detail);
        Assert.True(proof.Detail.Length <= 1600);
        Assert.False(File.Exists(Exe(proof.Digest)));
    }

    private sealed class WithZigAttribute : FactAttribute
    {
        public WithZigAttribute()
        {
            if (!File.Exists(Environment.GetEnvironmentVariable("SHOGGOTH_TEST_ZIG")) ||
                !Directory.Exists(Environment.GetEnvironmentVariable("SHOGGOTH_TEST_SDK")))
                Skip = "Укажите SHOGGOTH_TEST_ZIG и SHOGGOTH_TEST_SDK для локальной сборки Win64.";
        }
    }

    [WithZig]
    public async Task SilentExitIsNotAPlayableResultAndDoesNotPublishExe()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Source("main"), ".text\n.globl WinMain\nWinMain:\n xor %eax, %eax\n ret\n");
        var trusted = Build.Digest();
        var guarded = GuardedBuild(trusted);
        var proof = await guarded.CheckAsync(default);
        Assert.False(proof.Success);
        Assert.Contains("0x00000000", proof.Detail);
        Assert.False(File.Exists(Exe(guarded.Digest())));
    }

    [WithZig]
    public async Task EditedSourcesCannotActivateUnreviewedExecutable()
    {
        var trusted = Build.Digest();
        File.AppendAllText(Source("game"), "\n nop\n");
        var result = await GuardedBuild(trusted).CheckAsync(default);
        Assert.False(result.Success);
        Assert.Contains("не разрешён", result.Detail);
        Assert.False(File.Exists(Exe(result.Digest)));
    }

    private Win64AssemblyBuild GuardedBuild(string digest) => new(Game, Scratch,
        Environment.GetEnvironmentVariable("SHOGGOTH_TEST_ZIG")!,
        Environment.GetEnvironmentVariable("SHOGGOTH_TEST_SDK")!, digest);

    [WithZig]
    public async Task IsolatedModeTestsEveryFreshSnapshotWithoutTrustingOrPublishingBadOutputs()
    {
        if (!OperatingSystem.IsWindows()) return;
        var automatic = new Win64AssemblyBuild(Game, Scratch,
            Environment.GetEnvironmentVariable("SHOGGOTH_TEST_ZIG")!,
            Environment.GetEnvironmentVariable("SHOGGOTH_TEST_SDK")!,
            trustedSourceDigest: "previous-version", isolateNewBuilds: true);
        var monitor = new Shoggoth.Core.Board.ProjectBuildMonitor(automatic);
        string? previous = null;
        foreach (var code in new[] { 29, 37 })
        {
            File.WriteAllText(Source("main"), $".text\n.globl WinMain\nWinMain:\n mov ${code}, %eax\n ret\n");
            var proof = await monitor.CheckAsync(default);
            Assert.False(proof.Success);
            Assert.False(proof.RuntimePassed, proof.Detail);
            Assert.Contains($"0x{code:X8}", proof.Detail);
            Assert.Equal(64, proof.ArtifactSha256!.Length);
            Assert.NotEqual(previous, proof.Digest);
            Assert.Same(proof, monitor.Current);
            Assert.False(File.Exists(Exe(proof.Digest)));
            previous = proof.Digest;
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
