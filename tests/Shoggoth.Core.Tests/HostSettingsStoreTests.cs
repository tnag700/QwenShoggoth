using Shoggoth.Core.Runtime;
using Shoggoth.Infrastructure.Config;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Настройки рантайма хоста (config/settings.json, волна 3). Политика как у
/// остальных конфиг-сторов: отсутствующий/битый файл → дефолты с предупреждением.
/// </summary>
public class HostSettingsStoreTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_hostset_" + Guid.NewGuid().ToString("N")[..8]);

    [Fact]
    public void Load_MissingFile_Defaults()
    {
        var options = HostSettingsStore.Load(Path.Combine(_root, "settings.json"));

        // QP-урок: промпт жжёт память — сохранение промптов по умолчанию ВЫКЛ.
        Assert.False(options.SavePrompts);
        // Idle-таймаут LLM-стрима: 120с дефолт (OpenAiLlmClient.DefaultIdleTimeout).
        Assert.Equal(120, options.LlmStreamIdleTimeoutSeconds);
        Assert.Equal(720, options.GatewayHeadersTimeoutSeconds);
        // Глобальный потолок ходов: дефолт 300 (единственный источник потолка —
        // решение владельца 2026-12-14: пер-ролевые лимиты вредят автономии).
        Assert.Equal(300, options.MaxTurns);
    }

    [Fact]
    public void Load_MinusOneMaxTurns_KeptAsUnlimited()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "maxTurns": -1 }""");

        var options = HostSettingsStore.Load(path);

        // -1 = «без лимита» — легальное значение (тот же паттерн, что у
        // idle-таймаута и MaxToolCallsPerTurn).
        Assert.Equal(-1, options.MaxTurns);
    }

    [Fact]
    public void Load_InvalidMaxTurns_SanitizedToDefault()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");

        // 0 и значения глубже -1 — мусор ручной правки → дефолт (Sanitize);
        // иначе -5 превратился бы в -1 (потолок стал бы безлимитным).
        File.WriteAllText(path, """{ "maxTurns": 0 }""");
        Assert.Equal(300, HostSettingsStore.Load(path).MaxTurns);

        File.WriteAllText(path, """{ "maxTurns": -7 }""");
        Assert.Equal(300, HostSettingsStore.Load(path).MaxTurns);
    }

    [Theory]
    [InlineData(-1, 720)]
    [InlineData(0, 720)]
    [InlineData(1, 1)]
    [InlineData(132, 132)]
    [InlineData(86400, 86400)]
    [InlineData(86401, 720)]
    public void GatewayHeaderTimeoutStaysFiniteWithIdleDisabled(int configured, int expected)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        HostSettingsStore.Save(path, new HostRuntimeOptions
        {
            GatewayHeadersTimeoutSeconds = configured, LlmStreamIdleTimeoutSeconds = -1
        });
        var options = HostSettingsStore.Load(path);
        Assert.Equal(expected, options.GatewayHeadersTimeoutSeconds);
        Assert.Equal(-1, options.LlmStreamIdleTimeoutSeconds);
    }

    [Theory]
    [InlineData(4_294_967, 4_294_967)]
    [InlineData(4_294_968, 120)]
    [InlineData(int.MaxValue, 120)]
    public void IdleTimeoutFitsStreamCancellationTimer(int seconds, int expected)
    {
        var settings = new HostRuntimeOptions { LlmStreamIdleTimeoutSeconds = seconds };
        settings.Sanitize();
        Assert.Equal(expected, settings.LlmStreamIdleTimeoutSeconds);
        using var timer = new CancellationTokenSource();
        timer.CancelAfter(TimeSpan.FromSeconds(settings.LlmStreamIdleTimeoutSeconds));
    }

    [Fact]
    public void Load_MinusOneIdleTimeout_KeptAsNoTimeout()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "llmStreamIdleTimeoutSeconds": -1 }""");

        var options = HostSettingsStore.Load(path);

        // -1 = «без таймаута» — легальное значение (паттерн shell-таймаутов).
        Assert.Equal(-1, options.LlmStreamIdleTimeoutSeconds);
    }

    [Fact]
    public void Load_InvalidIdleTimeout_SanitizedToDefault()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");

        // 0 и значения глубже -1 — мусор ручной правки → дефолт (Sanitize).
        File.WriteAllText(path, """{ "llmStreamIdleTimeoutSeconds": 0 }""");
        Assert.Equal(120, HostSettingsStore.Load(path).LlmStreamIdleTimeoutSeconds);

        File.WriteAllText(path, """{ "llmStreamIdleTimeoutSeconds": -7 }""");
        Assert.Equal(120, HostSettingsStore.Load(path).LlmStreamIdleTimeoutSeconds);
    }

    [Fact]
    public void Load_CompactionStrategy_NormalizedOrSanitized()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");

        // Ручная правка: регистр/пробелы/дефисы → канон (Normalize прощает).
        File.WriteAllText(path, """{ "compactionStrategy": " First-Without-Compaction " }""");
        Assert.Equal(CompactionStrategies.FirstWithoutCompaction,
            HostSettingsStore.Load(path).CompactionStrategy);

        // Мусор → дефолт (Sanitize, тот же паттерн, что у RetryMode/MaxTurns).
        File.WriteAllText(path, """{ "compactionStrategy": "какая-то-чепуха" }""");
        Assert.Equal(CompactionStrategies.CompressOnFirstMatch,
            HostSettingsStore.Load(path).CompactionStrategy);
    }

    [Fact]
    public void Load_ValidFile_ReadsValues()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, """{ "savePrompts": true }""");

        var options = HostSettingsStore.Load(path);

        Assert.True(options.SavePrompts);
    }

    [Fact]
    public void Load_CorruptFile_DefaultsWithWarning()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "{broken json");

        var warnings = new List<string>();
        var options = HostSettingsStore.Load(path, warnings.Add);

        Assert.False(options.SavePrompts);
        Assert.Single(warnings);
        Assert.Contains("settings.json", warnings[0]);
    }

    [Fact]
    public void Save_ThenLoad_RoundTrip()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "settings.json");
        HostSettingsStore.Save(path, new HostRuntimeOptions { SavePrompts = true });

        var options = HostSettingsStore.Load(path);

        Assert.True(options.SavePrompts);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }
}
