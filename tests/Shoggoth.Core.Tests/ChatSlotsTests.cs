using System.Text.Json;
using Shoggoth.Core.Agents;
using Shoggoth.Core.Board;
using Shoggoth.Core.Events;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// CHAT_SLOTS + SERVER_PREFERENCE: пер-чат приоритеты серверов
/// (SetServerPreference / Spawn serverPreference), персист и восстановление,
/// порядок списка (голова легла — следующий), честная видимость
/// (событие slot.fallback + LastServerId, анти-спам), «список исчерпан» —
/// ожидание, а не фолбэк на авто.
/// </summary>
public class ChatSlotsTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_chatslots_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _fileStore;
    private readonly FileAgentStore _agentStore;
    private readonly FileEventLog _events;
    private readonly KanbanService _kanban;
    private readonly InMemoryToolRegistry _tools = new();
    private readonly ScriptedLlmClient _llm = new();
    private readonly SlotManager _slots;

    public ChatSlotsTests()
    {
        _fileStore = new JsonFileStore(_root);
        _agentStore = new FileAgentStore(_fileStore);
        _events = new FileEventLog(_fileStore);
        _kanban = new KanbanService(new JsonTaskBoard(_fileStore), _events);

        // Авто-порядок по Id: "bad" первый, но в тестах фолбэка принудительно Down;
        // "test" — цель фолбэка по умолчанию; "test2" — вторая цель.
        _slots = new SlotManager(
            [
                new ServerEndpoint { Id = "bad", BaseUrl = "http://bad/v1" },
                new ServerEndpoint { Id = "test", BaseUrl = "http://test/v1" },
                new ServerEndpoint { Id = "test2", BaseUrl = "http://test2/v1" },
            ],
            _ => _llm);
    }

    [Fact]
    public async Task EmptyConfiguration_AfterClearingLastServer_DoesNotGenerate()
    {
        var supervisor = CreateSupervisor();
        supervisor.ServerPreference = new();
        var id = supervisor.Spawn("worker", "W", serverPreference: ["test"]);
        supervisor.SetServerPreference(id, []);
        _llm.EnqueueText("unexpected");

        var outcome = await supervisor.RunTurnAsync(id);

        Assert.Empty(_llm.Requests);
        Assert.Contains("Выберите сервер", outcome.Error);
    }

    [Fact]
    public async Task SelectionInheritsOnlyTheFirstNonemptyListAndItsSoftFlag()
    {
        var supervisor = CreateSupervisor();
        var global = new ServerPreferenceOptions { AllowedEndpoints = ["test"], SoftGlobal = true };
        supervisor.ServerPreference = global;
        var id = supervisor.Spawn("worker", "W", serverPreference: ["bad"]);
        var session = supervisor.GetSession(id);
        session.Profile.ServerPreference.Add("test2");
        Assert.Equal(ServerListSource.Node, supervisor.SelectionFor(session).Source);
        supervisor.SetServerPreference(id, []);
        Assert.Equal(ServerListSource.Profile, supervisor.SelectionFor(session).Source);
        global.AllowAutoSelection = true;
        Assert.False(supervisor.SelectionFor(session).ExpandList);
        session.Profile.ServerPreference.Clear();
        Assert.Equal(ServerListSource.Global, supervisor.SelectionFor(session).Source);
        Assert.True(supervisor.SelectionFor(session).ExpandList);
        global.AllowAutoSelection = false;
        Assert.False(supervisor.SelectionFor(session).ExpandList);
        _llm.EnqueueText("ok");
        await supervisor.RunTurnAsync(id);
        Assert.Single(_llm.Requests);
        Assert.Contains("test (напрямую)", session.LastServerRoute);
    }

    [Fact]
    public async Task SavedProfileUnblocksIdleChatBeforeTheNextTurn()
    {
        var supervisor = CreateSupervisor();
        supervisor.ServerPreference = new();
        var id = supervisor.Spawn("worker", "W");
        var session = supervisor.GetSession(id);
        Assert.True(supervisor.SelectionFor(session).Blocked);

        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker", Name = "Worker", SystemPrompt = "test", ServerPreference = ["test2"]
        });

        Assert.Equal(["test2"], supervisor.SelectionFor(session).Listed);
        _llm.EnqueueText("ok");
        Assert.Null((await supervisor.RunTurnAsync(id)).Error);
        Assert.Equal("test2", session.LastServerId);
    }

    private AgentSupervisor CreateSupervisor()
    {
        var supervisor = new AgentSupervisor(_tools, _events, _kanban, _slots, _agentStore);
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "worker",
            Name = "Worker",
            SystemPrompt = "Ты — исполнитель.",
        });
        return supervisor;
    }

    /// <summary>Уронить endpoint в Down (порог отказов по умолчанию — 3).</summary>
    private void ForceDown(string endpointId)
    {
        for (var i = 0; i < 3; i++)
        {
            _slots.ReportFailure(endpointId);
        }
    }

    private List<DomainEvent> EventsOfType(string type) =>
        _events.Read().Where(e => e.Type == type).ToList();

    [Fact]
    public async Task DirectorReceivesOnlyActiveModelNotesOutsideHistory()
    {
        var supervisor = CreateSupervisor();
        supervisor.RegisterProfile(new AgentProfile { Id = "director", Name = "Директор", SystemPrompt = "Распредели работу." });
        var endpoint = _slots.Endpoints.Single(e => e.Id == "test");
        _slots.ModelProfiles.Save(endpoint, new ModelProfile { Name = "Кодер", Description = "Проверка кода" });
        _slots.ModelProfiles.Save(_slots.Endpoints.Single(e => e.Id == "bad"), new ModelProfile { Description = "Скрытая" });
        ForceDown("bad");
        var director = supervisor.Spawn("director", "Director");
        var worker = supervisor.Spawn("worker", "Helper");
        _llm.EnqueueText("ok").EnqueueText("ok");
        await supervisor.RunTurnAsync(director);
        await supervisor.RunTurnAsync(worker);
        var messages = _llm.Requests[0].Messages;
        Assert.Contains(messages, m => m.Content.Contains("Проверка кода") && m.Content.Contains("Кодер"));
        Assert.DoesNotContain(messages, m => m.Content.Contains("Скрытая") || m.Content.Contains("http://test"));
        Assert.DoesNotContain(supervisor.GetSession(director).ConversationSnapshot(), m => m.Content.Contains("Проверка кода"));
        Assert.DoesNotContain(_llm.Requests[1].Messages, m => m.Content.Contains("Проверка кода"));
    }

    // — SetServerPreference —

    [Fact]
    public void SetServerPreference_SetsAndPersists()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1");

        Assert.True(supervisor.SetServerPreference(id, ["test2"]));

        Assert.Equal("test2", supervisor.GetSession(id).Agent.ServerPreference!.Single());
        Assert.Equal("test2", _agentStore.LoadState(id.Value)!.ServerPreference!.Single());

        var pinned = EventsOfType("agent.server_pinned");
        Assert.Single(pinned);
        using var doc = JsonDocument.Parse(pinned[0].PayloadJson);
        Assert.Equal(id.Value, doc.RootElement.GetProperty("agent").GetString());
        Assert.Equal("test2", doc.RootElement.GetProperty("serverPreference")[0].GetString());
    }

    [Fact]
    public void ForgetServerPin_ClearsPreferenceAndPersists()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["test2"]);
        Assert.Equal("test2", supervisor.GetSession(id).Agent.ServerPreference!.Single());

        var cleared = supervisor.ForgetServerPin("test2");

        Assert.Equal(1, cleared);
        // Список опустел — оверрайда больше нет, наследуем профиль.
        Assert.Null(supervisor.GetSession(id).Agent.ServerPreference);
        Assert.Null(_agentStore.LoadState(id.Value)!.ServerPreference);
        // Повторное забывание того же сервера — никого не задевает.
        Assert.Equal(0, supervisor.ForgetServerPin("test2"));
    }

    [Fact]
    public void ForgetServerPin_LastServer_KeepsUnrelatedPreference()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["test"]);
        // LastServerId: последний ход отработал на "test2" (фолбэк по списку).
        supervisor.GetSession(id).LastServerId = "test2";

        var cleared = supervisor.ForgetServerPin("test2");

        // "test2" не был в списке — чистить нечего, приоритет на "test" выжил.
        Assert.Equal(0, cleared);
        Assert.Equal("test", supervisor.GetSession(id).Agent.ServerPreference!.Single());
        // Висячая ссылка на забытый сервер убрана.
        Assert.Null(supervisor.GetSession(id).LastServerId);
    }

    [Fact]
    public void SetServerPreference_UnknownEndpoint_ThrowsWithoutMutation()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1");

        Assert.Throws<InvalidOperationException>(() => supervisor.SetServerPreference(id, ["nope"]));
        Assert.Null(supervisor.GetSession(id).Agent.ServerPreference);
        Assert.Empty(EventsOfType("agent.server_pinned"));
    }

    [Fact]
    public void SetServerPreference_Null_ClearsOverride()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["test2"]);

        supervisor.SetServerPreference(id, null);

        Assert.Null(supervisor.GetSession(id).Agent.ServerPreference);
        Assert.Null(_agentStore.LoadState(id.Value)!.ServerPreference);
    }

    [Fact]
    public void SetServerPreference_UnknownAgent_ReturnsFalse()
    {
        var supervisor = CreateSupervisor();
        Assert.False(supervisor.SetServerPreference(new AgentId("deadbeef"), ["test2"]));
    }

    [Fact]
    public void SetServerPreference_RestoresAfterRestart()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1");
        supervisor.SetServerPreference(id, ["test2"]);

        // «рестарт»: новый супервайзер на том же сторе.
        var restarted = CreateSupervisor();
        restarted.RestoreSessions();

        Assert.Equal("test2", restarted.GetSession(id).Agent.ServerPreference!.Single());
    }

    // — Мягкость глобального списка (SoftGlobal): только источник — глобал —

    [Fact]
    public void IsSoftPreference_GlobalSoft_True()
    {
        var supervisor = CreateSupervisor();
        supervisor.ServerPreference.AllowedEndpoints = ["test"];
        supervisor.ServerPreference.SoftGlobal = true;
        var id = supervisor.Spawn("worker", "W-1");

        Assert.True(supervisor.IsSoftPreference(supervisor.GetSession(id)));
        Assert.Equal(["test"], supervisor.EffectiveServerPreference(supervisor.GetSession(id)));
    }

    [Fact]
    public void IsSoftPreference_GlobalNotSoft_False()
    {
        var supervisor = CreateSupervisor();
        supervisor.ServerPreference.AllowedEndpoints = ["test"];
        var id = supervisor.Spawn("worker", "W-1");

        Assert.False(supervisor.IsSoftPreference(supervisor.GetSession(id)));
    }

    [Fact]
    public void IsSoftPreference_NodePreference_HardByDefault()
    {
        // Мягкость — флаг уровня: дефолт жёсткий, SoftGlobal не «просачивается»
        // в список ноды.
        var supervisor = CreateSupervisor();
        supervisor.ServerPreference.AllowedEndpoints = ["test"];
        supervisor.ServerPreference.SoftGlobal = true;
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["test2"]);

        Assert.False(supervisor.IsSoftPreference(supervisor.GetSession(id)));
    }

    [Fact]
    public void IsSoftPreference_NodePreference_Soft_True()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["test2"]);
        Assert.True(supervisor.SetServerPreference(id, ["test2"], soft: true));

        Assert.True(supervisor.IsSoftPreference(supervisor.GetSession(id)));
        Assert.Equal(["test2"], supervisor.EffectiveServerPreference(supervisor.GetSession(id)));
    }

    [Fact]
    public void SetServerPreference_Soft_PersistsAcrossRestart()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1");
        Assert.True(supervisor.SetServerPreference(id, ["test2"], soft: true));

        var restarted = CreateSupervisor();
        restarted.RestoreSessions();
        Assert.True(restarted.GetSession(id).Agent.SoftServerPreference);
        Assert.True(restarted.IsSoftPreference(restarted.GetSession(id)));
    }

    [Fact]
    public void IsSoftPreference_EmptyNodePreference_FallsThroughToGlobalSoft()
    {
        // Пустой список ноды — «авто на этом уровне»: профиль пуст (дефолт),
        // поэтому цепочка доходит до глобала, IsSoftPreference зеркалит это.
        var supervisor = CreateSupervisor();
        supervisor.ServerPreference.AllowedEndpoints = ["test"];
        supervisor.ServerPreference.SoftGlobal = true;
        var id = supervisor.Spawn("worker", "W-1");
        Assert.True(supervisor.SetServerPreference(id, []));

        Assert.Equal(["test"], supervisor.EffectiveServerPreference(supervisor.GetSession(id)));
        Assert.True(supervisor.IsSoftPreference(supervisor.GetSession(id)));
    }

    [Fact]
    public void SetServerPreference_EmptyList_ClearsSoftFlag()
    {
        // Мягкость без непустого списка бессмысленна: флаг сбрасывается,
        // иначе «воскреснет» при добавлении первого сервера.
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1");
        Assert.True(supervisor.SetServerPreference(id, ["test2"], soft: true));
        Assert.True(supervisor.GetSession(id).Agent.SoftServerPreference);

        Assert.True(supervisor.SetServerPreference(id, [], soft: true));
        Assert.False(supervisor.GetSession(id).Agent.SoftServerPreference);
    }

    [Fact]
    public void IsSoftPreference_ProfilePreference_HardByDefault()
    {
        var supervisor = CreateSupervisor();
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "pinned",
            Name = "Pinned",
            SystemPrompt = "Работа.",
            ServerPreference = ["test2"],
        });
        supervisor.ServerPreference.AllowedEndpoints = ["test"];
        supervisor.ServerPreference.SoftGlobal = true;
        var id = supervisor.Spawn("pinned", "W-1");

        Assert.False(supervisor.IsSoftPreference(supervisor.GetSession(id)));
    }

    [Fact]
    public void IsSoftPreference_ProfilePreference_Soft_True()
    {
        var supervisor = CreateSupervisor();
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "pinned",
            Name = "Pinned",
            SystemPrompt = "Работа.",
            ServerPreference = ["test2"],
            SoftServerPreference = true,
        });
        var id = supervisor.Spawn("pinned", "W-1");

        Assert.True(supervisor.IsSoftPreference(supervisor.GetSession(id)));
    }

    [Fact]
    public void IsSoftPreference_EmptyNodeWithProfilePreference_InheritsProfile()
    {
        // Пустой список ноды — «авто на этом уровне»: наследует профиль
        // (не пропускает его в глобал). Мягкость — у источника, т.е. профиля.
        var supervisor = CreateSupervisor();
        supervisor.RegisterProfile(new AgentProfile
        {
            Id = "pinned",
            Name = "Pinned",
            SystemPrompt = "Работа.",
            ServerPreference = ["test2"],
            SoftServerPreference = true,
        });
        supervisor.ServerPreference.AllowedEndpoints = ["test"];
        supervisor.ServerPreference.SoftGlobal = true;
        var id = supervisor.Spawn("pinned", "W-1");
        Assert.True(supervisor.SetServerPreference(id, []));

        Assert.Equal(["test2"], supervisor.EffectiveServerPreference(supervisor.GetSession(id)));
        Assert.True(supervisor.IsSoftPreference(supervisor.GetSession(id)));
    }

    // — Spawn с приоритетами серверов —

    [Fact]
    public async Task Spawn_WithServerPreference_UsesListedEndpoint()
    {
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["test2"]);
        _llm.EnqueueText("Готово");

        await supervisor.RunTurnAsync(id);

        Assert.Equal("test2", supervisor.GetSession(id).LastServerId);
    }

    [Fact]
    public void Spawn_UnknownServerId_Throws()
    {
        var supervisor = CreateSupervisor();
        Assert.Throws<InvalidOperationException>(
            () => supervisor.Spawn("worker", "W-1", serverPreference: ["nope"]));
    }

    // — Порядок списка и честная видимость (SERVER_PREFERENCE) —

    [Fact]
    public async Task Preference_HeadDown_UsesNextInList_EventsOncePerState()
    {
        ForceDown("bad");
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["bad", "test"]);

        _llm.EnqueueText("Ход 1");
        await supervisor.RunTurnAsync(id);

        // Голова "bad" легла — ход ушёл на следующий в списке ("test").
        Assert.Equal("test", supervisor.GetSession(id).LastServerId);
        var fallbacks = EventsOfType("slot.fallback");
        Assert.Single(fallbacks);
        using (var doc = JsonDocument.Parse(fallbacks[0].PayloadJson))
        {
            Assert.Equal("bad", doc.RootElement.GetProperty("pinned").GetString());
            Assert.Equal("test", doc.RootElement.GetProperty("actual").GetString());
        }

        // Второй ход: та же цель — событие не повторяется (анти-спам).
        _llm.EnqueueText("Ход 2");
        await supervisor.RunTurnAsync(id);

        Assert.Equal("test", supervisor.GetSession(id).LastServerId);
        Assert.Single(EventsOfType("slot.fallback"));
    }

    [Fact]
    public async Task Preference_TargetChange_EventsAgain()
    {
        ForceDown("bad");
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["bad", "test", "test2"]);

        _llm.EnqueueText("Ход 1");
        await supervisor.RunTurnAsync(id);
        Assert.Equal("test", supervisor.GetSession(id).LastServerId);

        // Цель тоже легла — ход уехал на "test2": смена состояния → событие.
        ForceDown("test");
        _llm.EnqueueText("Ход 2");
        await supervisor.RunTurnAsync(id);

        Assert.Equal("test2", supervisor.GetSession(id).LastServerId);
        var fallbacks = EventsOfType("slot.fallback");
        Assert.Equal(2, fallbacks.Count);
        using var doc = JsonDocument.Parse(fallbacks[1].PayloadJson);
        Assert.Equal("test2", doc.RootElement.GetProperty("actual").GetString());
    }

    [Fact]
    public async Task Preference_ListExhausted_TurnErrors_NoAutoFallback()
    {
        // Все серверы списка легли — агент НЕ падает на авто-выбор: ход
        // завершается ошибкой (политика ретраев вычерпана), LastServerId пуст.
        ForceDown("bad");
        ForceDown("test");
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1", serverPreference: ["bad"]);

        _llm.EnqueueText("Готово");
        var outcome = await supervisor.RunTurnAsync(id);

        Assert.NotNull(outcome.Error);
        Assert.Null(supervisor.GetSession(id).LastServerId);
        Assert.Empty(EventsOfType("slot.fallback"));
    }

    [Fact]
    public async Task Fallback_NoPin_NoEvent()
    {
        // Без пиннинга выбор endpoint'а — штатный (авто по приоритету),
        // событие slot.fallback не пишется даже при Down у приоритетного.
        ForceDown("bad");
        var supervisor = CreateSupervisor();
        var id = supervisor.Spawn("worker", "W-1");

        _llm.EnqueueText("Готово");
        await supervisor.RunTurnAsync(id);

        Assert.Equal("test", supervisor.GetSession(id).LastServerId);
        Assert.Empty(EventsOfType("slot.fallback"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch { /* уборка фикстуры — не критична */ }
    }
}
