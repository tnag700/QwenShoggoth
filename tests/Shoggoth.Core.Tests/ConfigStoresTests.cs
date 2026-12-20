using Shoggoth.Core.Agents;
using Shoggoth.Core.Git;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Config;
using Shoggoth.Infrastructure.Profiles;
using Xunit;

namespace Shoggoth.Core.Tests;

public class ConfigStoresTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), $"shoggoth-cfg-{Guid.NewGuid():N}");

    public ConfigStoresTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public void ServerStore_RoundTrip()
    {
        var path = Path.Combine(_dir, "servers.json");
        var endpoints = new List<ServerEndpoint>
        {
            new()
            {
                Id = "main",
                BaseUrl = "http://localhost:8000/v1",
                Model = "qwen3",
                MaxParallel = 4,
            },
            new() { Id = "backup", BaseUrl = "http://localhost:8001/v1" },
        };

        ServerConfigStore.Save(path, endpoints);
        var loaded = ServerConfigStore.Load(path);

        Assert.Equal(2, loaded.Count);
        Assert.Equal("main", loaded[0].Id);
        Assert.Equal("qwen3", loaded[0].Model);
        Assert.Equal("backup", loaded[1].Id);
    }

    [Fact]
    public void ServerPreferenceStore_RequiresExplicitPermissionWithoutLosingSoftOrder()
    {
        var path = Path.Combine(_dir, "server-preference.json");
        Assert.True(ServerPreferenceStore.Load(path).Resolve().Blocked);
        File.WriteAllText(path, """{"allowedEndpoints":["b","a"],"softGlobal":true}""");
        var options = ServerPreferenceStore.Load(path);
        Assert.True(options.Resolve().Soft);
        Assert.False(options.Resolve().Permits("c"));
        foreach (var allow in new[] { true, false })
        {
            options.AllowAutoSelection = allow;
            ServerPreferenceStore.Save(path, options);
            options = ServerPreferenceStore.Load(path);
            Assert.Equal(["b", "a"], options.Resolve().Listed);
            Assert.Equal(allow, options.Resolve().Permits("c"));
        }

        options.AllowedEndpoints.Clear();
        ServerPreferenceStore.Save(path, options);
        Assert.True(ServerPreferenceStore.Load(path).Resolve().Blocked);
    }

    [Fact]
    public void ServerPreferenceStore_RoundTrip_PreservesSoftGlobal()
    {
        var path = Path.Combine(_dir, "server-preference.json");
        ServerPreferenceStore.Save(path, new ServerPreferenceOptions
        {
            AllowedEndpoints = ["a", "b"],
            SoftGlobal = true,
        });

        var loaded = ServerPreferenceStore.Load(path);
        Assert.Equal(["a", "b"], loaded.AllowedEndpoints);
        Assert.True(loaded.SoftGlobal);
    }

    [Fact]
    public void ServerPreferenceStore_LegacyJsonWithoutSoftGlobal_DefaultsHard()
    {
        var path = Path.Combine(_dir, "server-preference.json");
        File.WriteAllText(path, """{"allowedEndpoints":["a"]}""");

        var loaded = ServerPreferenceStore.Load(path);
        Assert.Equal(["a"], loaded.AllowedEndpoints);
        Assert.False(loaded.SoftGlobal);
    }

    [Fact]
    public void ServerStore_LegacyJsonWithPriority_LoadsWithoutIt()
    {
        // Старый servers.json с "priority" — поле удалено: JSON игнорируется,
        // загрузка не падает (System.Text.Json без UnmappedMemberHandling).
        var path = Path.Combine(_dir, "servers.json");
        File.WriteAllText(path, """[{"id":"main","baseUrl":"http://localhost:8000/v1","model":"qwen3","maxParallel":4,"priority":10}]""");

        var loaded = ServerConfigStore.Load(path);
        var main = Assert.Single(loaded);
        Assert.Equal("main", main.Id);
        Assert.Equal(4, main.MaxParallel);
    }

    [Fact]
    public void ServerStore_RoundTrip_PreservesEnabled()
    {
        // SERVER_TOGGLE: состояние вкл/выкл переживает сохранение в servers.json.
        var path = Path.Combine(_dir, "servers.json");
        var endpoints = new List<ServerEndpoint>
        {
            new() { Id = "off", BaseUrl = "http://off/v1", Enabled = false },
            new() { Id = "on", BaseUrl = "http://on/v1" },
        };

        ServerConfigStore.Save(path, endpoints);
        var loaded = ServerConfigStore.Load(path);

        Assert.False(loaded[0].Enabled);
        Assert.True(loaded[1].Enabled);
    }

    [Fact]
    public void ServerStore_CorruptFile_EmptyWithWarning()
    {
        var path = Path.Combine(_dir, "servers.json");
        File.WriteAllText(path, "{ broken");

        string? warning = null;
        var loaded = ServerConfigStore.Load(path, w => warning = w);

        Assert.Empty(loaded);
        Assert.NotNull(warning);
    }

    [Fact]
    public void ServerStore_MissingFile_Empty()
    {
        Assert.Empty(ServerConfigStore.Load(Path.Combine(_dir, "nope.json")));
    }

    [Fact]
    public void TryParse_BotExportShape_ParsesEndpoints()
    {
        // Ровно то, что отдаёт бот: /provider shoggoth_config (PascalCase-ключи).
        var json = """
        [
          {
            "Id": "krokozor",
            "BaseUrl": "https://krokozor.trycloudflare.com/v1",
            "Model": "qwen3-30b",
            "MaxParallel": 4,
            "Priority": 0,
            "ContextLimit": 32768,
            "OutputLimit": 4096
          },
          {
            "Id": "friend",
            "BaseUrl": "https://friend.trycloudflare.com/v1",
            "Model": "",
            "MaxParallel": 4,
            "Priority": 0,
            "ContextLimit": 0,
            "OutputLimit": 0
          }
        ]
        """;

        var parsed = ServerConfigStore.TryParse(json, out var error);

        Assert.Null(error);
        Assert.NotNull(parsed);
        Assert.Equal(2, parsed!.Count);
        Assert.Equal("krokozor", parsed[0].Id);
        Assert.Equal("qwen3-30b", parsed[0].Model);
        Assert.Equal(32768, parsed[0].ContextLimit);
        Assert.Equal(4096, parsed[0].OutputLimit);
        Assert.Equal("", parsed[1].Model);
    }

    [Fact]
    public void TryParse_CamelCaseAndMissingOptionals_Defaults()
    {
        // Формат из комментария к servers.json (camelCase) + минимум полей.
        var parsed = ServerConfigStore.TryParse(
            """[{"id":"mini","baseUrl":"http://localhost:8000/v1"}]""", out var error);

        Assert.Null(error);
        var e = Assert.Single(parsed!);
        Assert.Equal("mini", e.Id);
        Assert.Equal(4, e.MaxParallel);
        Assert.Equal(0, e.ContextLimit);
        Assert.Equal(0, e.OutputLimit);
        Assert.Null(e.ApiKey);
        // SERVER_TOGGLE: старый конфиг без поля Enabled — сервер включён.
        Assert.True(e.Enabled);
    }

    [Fact]
    public void TryParse_Enabled_Preserved()
    {
        // Регрессия: импорт пересобирает объект поле-в-поле — выключение
        // сервера (SERVER_TOGGLE) не должно теряться при импорте из экспорта.
        var parsed = ServerConfigStore.TryParse(
            """[{"Id":"off","BaseUrl":"http://off/v1","Enabled":false}]""", out var error);

        Assert.Null(error);
        Assert.False(Assert.Single(parsed!).Enabled);
    }

    [Fact]
    public void TryParse_ApiKey_Preserved()
    {
        // Аудит: импорт из экспорта бота не должен терять Bearer-ключ.
        var parsed = ServerConfigStore.TryParse(
            """[{"Id":"sec","BaseUrl":"https://x/v1","ApiKey":"  tok-123  "}]""",
            out var error);

        Assert.Null(error);
        var e = Assert.Single(parsed!);
        Assert.Equal("tok-123", e.ApiKey); // trim
    }

    [Fact]
    public void TryParse_Vision_Preserved()
    {
        // Регрессия: импорт пересобирает объект endpoint'а поле-в-поле —
        // зрение (MULTIMODAL волна 1) не должно теряться.
        var parsed = ServerConfigStore.TryParse(
            """[{"Id":"v","BaseUrl":"http://v/v1","Vision":true}]""", out var error);

        Assert.Null(error);
        Assert.True(Assert.Single(parsed!).Vision);
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""[{"Id":"x"}]""")]                       // нет BaseUrl
    [InlineData("""[{"BaseUrl":"http://x/v1"}]""")]        // нет Id
    [InlineData("""[{"Id":"x","BaseUrl":""}]""")]          // пустой BaseUrl
    public void TryParse_InvalidJson_ReturnsError(string json)
    {
        var parsed = ServerConfigStore.TryParse(json, out var error);

        Assert.Null(parsed);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void TryParse_DuplicateIds_KeepsFirst()
    {
        var parsed = ServerConfigStore.TryParse(
            """
            [
              {"Id":"dup","BaseUrl":"http://first/v1"},
              {"Id":"dup","BaseUrl":"http://second/v1"}
            ]
            """, out var error);

        Assert.Null(error);
        var e = Assert.Single(parsed!);
        Assert.Equal("http://first/v1", e.BaseUrl);
    }

    [Fact]
    public void TryParse_ClampsMaxParallel()
    {
        var parsed = ServerConfigStore.TryParse(
            """[{"Id":"z","BaseUrl":"http://x/v1","MaxParallel":0}]""", out _);

        Assert.Equal(1, Assert.Single(parsed!).MaxParallel);
    }

    [Fact]
    public void RepoConfig_RoundTrip()
    {
        var path = Path.Combine(_dir, "repos.json");
        var repos = new List<RepoConfig>
        {
            new() { Name = "main", Path = "V:/repo", BaseBranch = "master" },
        };

        RepoConfigLoader.Save(path, repos);
        var loaded = RepoConfigLoader.Load(path);

        Assert.Single(loaded);
        Assert.Equal("main", loaded[0].Name);
        Assert.Equal("master", loaded[0].BaseBranch);
    }

    [Fact]
    public void ProfileStore_SaveLoadDelete()
    {
        var profile = new AgentProfile
        {
            Id = "tester",
            Name = "Тестер",
            SystemPrompt = "prompt",
            AllowedTools = ["read_file"],
            DeniedTools = ["rebuild_harness"],
            Limits = new AgentLimits { MaxEmptyRerolls = 42 },
        };

        ProfileStore.Save(_dir, profile);
        Assert.True(File.Exists(ProfileStore.PathFor(_dir, "tester")));

        var loaded = ProfileLoader.Load(_dir);
        var found = Assert.Single(loaded, p => p.Id == "tester");
        Assert.Equal("Тестер", found.Name);
        Assert.Equal(new[] { "read_file" }, found.AllowedTools);
        Assert.Equal(42, found.Limits.MaxEmptyRerolls);

        Assert.True(ProfileStore.Delete(_dir, "tester"));
        Assert.False(ProfileStore.Delete(_dir, "tester"));
        Assert.DoesNotContain(ProfileLoader.Load(_dir), p => p.Id == "tester");
    }

    [Fact]
    public void ProfileLoader_LegacyMaxTurnsFile_IgnoredNotFatal()
    {
        // Потолок ходов стал глобальным (HostRuntimeOptions.MaxTurns, решение
        // владельца 2026-12-14): легаси-файлы профилей с "maxTurns" в limits
        // грузятся без краха — поле молча игнорируется, остальные лимиты целы.
        File.WriteAllText(
            Path.Combine(_dir, "legacy.json"),
            """{"id":"legacy","limits":{"maxTurns":300,"temperature":0.3}}""");

        var found = Assert.Single(ProfileLoader.Load(_dir), p => p.Id == "legacy");
        Assert.Equal(0.3, found.Limits.Temperature);
    }

    [Fact]
    public void ProfileStore_Save_WritesReadableFormat()
    {
        // Формат профилей — читаемый для человека: camelCase, отступы, кириллица
        // без \u-эскейпов (файлы правят руками и смотрят диффы). Производные поля
        // (EffectiveStance/EffectiveRole) на диск не пишутся — это вычисляемое
        // значение, не данные.
        var profile = new AgentProfile
        {
            Id = "tester",
            Name = "Тестер",
            SystemPrompt = "привет",
            AllowedTools = ["read_file"],
            Stance = ToolStance.Deny,
            Role = AgentRole.Manager,
        };

        ProfileStore.Save(_dir, profile);
        var json = File.ReadAllText(ProfileStore.PathFor(_dir, "tester"));

        Assert.Contains("\"id\"", json);
        Assert.Contains("\"allowedTools\"", json);
        Assert.DoesNotContain("\"Id\"", json);
        Assert.Contains("Тестер", json); // без \u-эскейпов
        Assert.DoesNotContain("ffectiveStance", json); // EffectiveStance/effectiveStance
        Assert.DoesNotContain("ffectiveRole", json);
        Assert.Contains("\n", json); // отступы — читаемый вид

        // Enum'ы — строки snake_case (конвертер тот же, что у DomainJson):
        // числа сломали бы читаемый вид файлов профилей.
        Assert.Contains("\"stance\": \"deny\"", json);
        Assert.Contains("\"role\": \"manager\"", json);

        // Round-trip: ProfileLoader читает записанное теми же правилами.
        var loaded = Assert.Single(ProfileLoader.Load(_dir), p => p.Id == "tester");
        Assert.Equal(ToolStance.Deny, loaded.Stance);
        Assert.Equal(AgentRole.Manager, loaded.Role);
    }

    [Fact]
    public void ProfileLoader_RestoreDefault_OverwritesEditedProfile()
    {
        // «Восстановить дефолт» перезаписывает файл кодовым дефолтом и отказывает
        // пользовательским профилям (нет кодового дефолта — ничего не пишем).
        ProfileLoader.EnsureDefaults(_dir);
        File.WriteAllText(
            Path.Combine(_dir, "worker.json"),
            """{"id":"worker","name":"свой","systemPrompt":"кастом"}""");

        Assert.True(ProfileLoader.RestoreDefault(_dir, "worker"));
        var restored = Assert.Single(ProfileLoader.Load(_dir), p => p.Id == "worker");
        Assert.Equal("Исполнитель", restored.Name);
        Assert.Contains("автономно", restored.SystemPrompt); // дефолтный промпт вернулся

        // Остальные дефолты не тронуты.
        Assert.Equal(3, ProfileLoader.Load(_dir).Count);

        // Пользовательский профиль — false, файл не создаётся.
        Assert.False(ProfileLoader.RestoreDefault(_dir, "no-such-profile"));
        Assert.False(File.Exists(Path.Combine(_dir, "no-such-profile.json")));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch { /* best effort */ }
    }
}