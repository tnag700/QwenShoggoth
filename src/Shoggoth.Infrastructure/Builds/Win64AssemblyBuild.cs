using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Shoggoth.Core.Board;

namespace Shoggoth.Infrastructure.Builds;

/// <summary>Фиксированный профиль стенда Crystal Fall. Каталоги инструментария и вывода задаёт хост.</summary>
public sealed class Win64AssemblyBuild(string gameDirectory, string scratchDirectory, string zigPath, string sdkLibDirectory,
    string? trustedSourceDigest = null, string? trustedArtifactSha256 = null, bool isolateNewBuilds = false)
    : IProjectBuild
{
    private const string Target = "x86_64-windows-gnu";
    private const string Exe = "CrystalFall.exe";
    private static readonly string[] Modules = ["game", "graphics", "audio", "main"];
    private static readonly string[] Libraries = ["kernel32.lib", "user32.lib", "gdi32.lib", "winmm.lib"];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Forbidden = new(
        """\.(?:include|incbin|drectve|linker[_-]option|linkonce|defsym|altmacro|irp|purgem)|#\s*(?:include|import)|\\(?!["'])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record Source(string Name, byte[] Bytes, string Error);
    private sealed record Snapshot(string Digest, Source[] Files);

    public bool RequiresRuntime => true;
    public string Digest() => Capture().Digest;

    private string PublishedPath(string digest) => Path.GetFullPath(Path.Combine(scratchDirectory, digest, Exe));
    private static string Sha(Stream file) => Convert.ToHexStringLower(SHA256.HashData(file));
    public bool IsCurrent(BuildProof proof)
    {
        if (Digest() != proof.Digest) return false;
        if (proof.ArtifactSha256 is null || !proof.Success &&
            (trustedArtifactSha256 is null || !string.Equals(proof.Digest, trustedSourceDigest, StringComparison.OrdinalIgnoreCase))) return true;
        try
        {
            var path = PublishedPath(proof.Digest);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            using var file = File.OpenRead(path);
            return Sha(file) == proof.ArtifactSha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static BuildProof Inspect(string digest, string exe, string detail, CancellationToken token)
    {
        using var locked = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        var sha = Sha(locked);
        var run = CrystalFallProbe.Check(exe, token, static (_, _) => { });
        return new(digest, run.Passed, detail + " AppContainer. " + run.Detail,
            run.RuntimeVerdict, sha);
    }

    private Snapshot Capture()
    {
        var sources = Modules.Select(Read).ToArray();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        writer.Write(Target + "/WinMain/windows/nodefaultlib/" + string.Join(',', Libraries));
        foreach (var source in sources)
        {
            writer.Write("src/" + source.Name + ".s");
            writer.Write(source.Error);
            writer.Write(source.Bytes.Length);
            writer.Write(source.Bytes);
        }
        writer.Flush();
        return new(Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))), sources);
    }

    private Source Read(string name)
    {
        var path = Path.Combine(gameDirectory, "src", name + ".s");
        try
        {
            RejectLinks(Path.GetDirectoryName(path)!);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return new(name, [], "нужен обычный файл");
            using var stream = File.OpenRead(path);
            if (stream.Length is 0 or > 2097152) return new(name, [], "нужен непустой файл до 2 МиБ");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return new(name, bytes, "");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(name, [], "файл отсутствует");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(name, [], "чтение запрещено или файл занят");
        }
    }

    private static void RejectLinks(string directory)
    {
        for (var dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent)
            if (dir.LinkTarget != null) throw new IOException("Ссылки на каталоги запрещены");
    }

    private static string? Validate(Source source)
    {
        var prefix = $"src/{source.Name}.s";
        if (source.Error.Length > 0) return $"{prefix} — {source.Error}";
        try
        {
            var number = 0;
            foreach (var line in Utf8.GetString(source.Bytes).EnumerateLines())
            {
                number++;
                if (line.Contains('\0') || Forbidden.IsMatch(line))
                    return $"{prefix}:{number} — запрещённая директива или подстановка";
            }
            return null;
        }
        catch (DecoderFallbackException) { return $"{prefix} — требуется UTF-8"; }
    }

    public async Task<BuildProof> CheckAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = Capture();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            try { return await Compile(snapshot, limit.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(snapshot.Digest, false, "Проверка Win64 превысила 60 секунд.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or BadImageFormatException)
            {
                return new(snapshot.Digest, false, "Не удалось выполнить проверку Win64. Проверьте Zig, SDK и каталог сборки.");
            }
        }
        finally { _gate.Release(); }
    }

    private async Task<BuildProof> Compile(Snapshot snapshot, CancellationToken token)
    {
        BuildProof Fail(string message) => new(snapshot.Digest, false, message);
        var output = Path.GetFullPath(Path.Combine(scratchDirectory, snapshot.Digest));
        RejectLinks(output);
        var artifact = Path.Combine(output, Exe);
        // При повторной проверке выдачи запускаем именно доставленный файл,
        // если оператор закрепил обе версии. Никакой подмены пересборкой.
        if (trustedArtifactSha256 != null && string.IsNullOrWhiteSpace(trustedSourceDigest))
            return Fail("Для проверки закреплённого EXE нужен хеш исходников.");
        if (trustedArtifactSha256 != null && string.Equals(snapshot.Digest, trustedSourceDigest, StringComparison.OrdinalIgnoreCase))
        {
            if (!OperatingSystem.IsWindows()) return Fail("Для проверки окна требуется Windows.");
            if (!File.Exists(artifact) || (File.GetAttributes(artifact) & FileAttributes.ReparsePoint) != 0)
                return Fail("Выданный артефакт отсутствует или заменён ссылкой.");
            using var locked = File.OpenRead(artifact);
            if (!Sha(locked).Equals(trustedArtifactSha256, StringComparison.OrdinalIgnoreCase))
                return Fail("Хеш выданного EXE изменился. Запуск запрещён.");
            return await Task.Run(() => Inspect(snapshot.Digest, artifact,
                "Повторная проверка выданного EXE.", token), token);
        }
        if (File.Exists(artifact)) File.Delete(artifact);
        var invalid = string.Join("\n", snapshot.Files.Select(Validate).OfType<string>());
        if (invalid.Length > 0) return Fail(invalid);

        var stage = Path.GetFullPath(Path.Combine(scratchDirectory, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(stage);
        try
        {
            List<string> errors = [];
            foreach (var source in snapshot.Files)
            {
                var name = source.Name + ".s";
                await File.WriteAllBytesAsync(Path.Combine(stage, name), source.Bytes, token);
                var error = await Run(stage, token, "cc", "-target", Target, "-x", "assembler",
                    "-c", name, "-o", source.Name + ".obj");
                if (error != null)
                {
                    errors.Add(Diagnostic(source, error));
                    continue;
                }
                // COFF может содержать встроенные флаги линковщика, в том числе из макросов.
                using var obj = new PEReader(File.OpenRead(Path.Combine(stage, source.Name + ".obj")));
                if (obj.PEHeaders.SectionHeaders.Any(s => s.Name.Equals(".drectve", StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"src/{name} — встроенные команды линковщика запрещены");
            }
            if (errors.Count != 0) return Fail(string.Join("\n", errors));

            var libraries = Libraries.Select(lib => Path.GetFullPath(Path.Combine(sdkLibDirectory, lib))).ToArray();
            if (!libraries.All(File.Exists)) return Fail("Отсутствуют библиотеки Windows SDK x64.");
            var link = await Run(stage, token, ["lld-link", "/entry:WinMain", "/subsystem:windows",
                "/nodefaultlib", "/timestamp:0", "/out:" + Exe, .. Modules.Select(m => m + ".obj"), .. libraries]);
            if (link != null) return Fail("Ошибка линковки Win64 — " + SafeText(link, 640));

            var built = Path.Combine(stage, Exe);
            using (var pe = new PEReader(File.OpenRead(built)))
            {
                if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 ||
                    pe.PEHeaders.PEHeader?.Subsystem != Subsystem.WindowsGui)
                    return Fail("Неверная цель сборки. Ожидался Win64 GUI.");
            }
            token.ThrowIfCancellationRequested();
            var detail = "Win64 — собрано 4 модуля, слинкован CrystalFall.exe.";
            BuildProof result;
            if (isolateNewBuilds || trustedSourceDigest is not null)
            {
                if (!isolateNewBuilds && !string.Equals(trustedSourceDigest, snapshot.Digest, StringComparison.OrdinalIgnoreCase))
                    return Fail(detail + " Запуск не разрешён для новой версии исходников. Нужна проверка владельцем стенда.");
                if (!OperatingSystem.IsWindows()) return Fail(detail + " Проверка окна требует Windows.");
                if (snapshot.Digest != Digest()) return Fail("Исходники изменились перед запуском.");
                result = await Task.Run(() => Inspect(snapshot.Digest, built, detail, token), token);
                if (!result.Success) return result;
            }
            else
            {
                using var locked = File.OpenRead(built);
                result = new(snapshot.Digest, true, detail + " Игра не запускалась.", null, Sha(locked));
            }
            token.ThrowIfCancellationRequested();
            if (snapshot.Digest != Digest()) return Fail("Исходники изменились во время сборки. Повторите проверку.");
            Directory.CreateDirectory(output);
            File.Move(built, artifact, overwrite: true);
            return result;
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    private async Task<string?> Run(string stage, CancellationToken token, params string[] args)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(zigPath))
        {
            WorkingDirectory = stage, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["ZIG_GLOBAL_CACHE_DIR"] = Path.Combine(stage, "cache");
        start.Environment["ZIG_LOCAL_CACHE_DIR"] = Path.Combine(stage, "local");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        var stdout = Drain(process.StandardOutput);
        var stderr = Drain(process.StandardError);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        var result = (await stderr + "\n" + await stdout).Trim();
        return process.ExitCode == 0 ? null : result;
    }

    private static async Task<string> Drain(StreamReader stream)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        while (await stream.ReadAsync(buffer) is > 0 and var read)
            if (output.Length < 8192) output.Append(buffer, 0, read);
        return output.ToString();
    }

    private static string Diagnostic(Source source, string error)
    {
        var name = source.Name + ".s";
        var match = Regex.Match(error, Regex.Escape(name) + @":(\d+):\d+: (?:fatal )?error: ([^\r\n]+)");
        if (match.Success && int.TryParse(match.Groups[1].Value, out var line) && line > 0)
        {
            var code = Utf8.GetString(source.Bytes).Split('\n').ElementAtOrDefault(line - 1) ?? "";
            var message = match.Groups[2].Value switch
            {
                "invalid operand for instruction" => "недопустимый операнд инструкции",
                "unexpected token in directive" => "неожиданный токен в директиве",
                var other => SafeText(other, 160)
            };
            return $"src/{name}:{line} — {message} | {SafeText(code, 120)}";
        }
        return $"src/{name} — ошибка ассемблера: {SafeText(error, 240)}";
    }

    private static string SafeText(string text, int limit)
    {
        var clean = Regex.Replace(text, @"(?:[A-Za-z]:[\\/]|\\\\|/)[^\r\n]*", "[путь]");
        clean = Regex.Replace(clean, @"[\p{C}\s]+", " ").Trim();
        return clean.Length > limit ? clean[..limit] + "…" : clean;
    }
}
