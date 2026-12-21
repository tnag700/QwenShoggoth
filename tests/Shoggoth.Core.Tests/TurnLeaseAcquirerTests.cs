using Shoggoth.Core.Agents;
using Shoggoth.Core.Events;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Runtime;
using Shoggoth.Core.Slots;
using Shoggoth.Core.Testing;
using Shoggoth.Core.Tools;
using Shoggoth.Infrastructure.Storage;
using Xunit;

namespace Shoggoth.Core.Tests;

/// <summary>
/// Characterization-тесты <see cref="TurnLeaseAcquirer.RecordServerFallback"/>:
/// фиксация LastServerId, анти-спам события slot.fallback и батчинг
/// staged-деактиваций полок при смене сервера.
/// </summary>
public class TurnLeaseAcquirerTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "shoggoth_lease_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly JsonFileStore _store;
    private readonly FileEventLog _events;
    private readonly FileAgentStore _agentStore;
    private readonly ShelfManager _shelves;
    private readonly TurnLeaseAcquirer _acquirer;

    public TurnLeaseAcquirerTests()
    {
        _store = new JsonFileStore(_root);
        _events = new FileEventLog(_store);
        _agentStore = new FileAgentStore(_store);
        _shelves = new ShelfManager(_ => null, _agentStore, new InMemoryToolRegistry(), () => { });
        var slots = new SlotManager(
            [new ServerEndpoint { Id = "a", BaseUrl = "http://a/v1" }],
            _ => new ScriptedLlmClient());
        _acquirer = new TurnLeaseAcquirer(
            slots, _ => new ServerSelection(ServerListSource.None, null, false, true), _agentStore, _events, _shelves, () => { });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private AgentSession NewSession(string name = "W1") => new()
    {
        Agent = new Agent { Id = AgentId.New(), Name = name, ProfileId = "worker" },
        Profile = new AgentProfile { Id = "worker", Name = "Worker", SystemPrompt = "x" },
    };

    [Fact]
    public void RecordServerFallback_SetsLastServerId_NoEventWithoutPin()
    {
        var session = NewSession();

        _acquirer.RecordServerFallback(session, null, "a");

        Assert.Equal("a", session.LastServerId);
        Assert.DoesNotContain(_events.Read(), e => e.Type == DomainEventTypes.SlotFallback);
    }

    [Fact]
    public void RecordServerFallback_PinnedMismatch_FiresEventOnce()
    {
        var session = NewSession();

        _acquirer.RecordServerFallback(session, ["a"], "b");
        _acquirer.RecordServerFallback(session, ["a"], "b"); // та же цель — анти-спам

        Assert.Single(_events.Read(), e => e.Type == DomainEventTypes.SlotFallback);
    }

    [Fact]
    public void RecordServerFallback_PinnedMatch_NoEvent()
    {
        var session = NewSession();

        _acquirer.RecordServerFallback(session, ["a"], "a");

        Assert.DoesNotContain(_events.Read(), e => e.Type == DomainEventTypes.SlotFallback);
    }

    [Fact]
    public void RecordServerFallback_ServerChange_FlushesPendingShelves()
    {
        var session = NewSession();
        session.LastServerId = "a";
        session.ActiveShelves.Add("Browser");
        session.PendingShelves.Add("Browser");

        _acquirer.RecordServerFallback(session, null, "b");

        Assert.Empty(session.ActiveShelves);
        Assert.Empty(session.PendingShelves);
    }

    [Fact]
    public void RecordServerFallback_SameServer_KeepsPendingShelves()
    {
        var session = NewSession();
        session.LastServerId = "b";
        session.ActiveShelves.Add("Browser");
        session.PendingShelves.Add("Browser");

        _acquirer.RecordServerFallback(session, null, "b");

        Assert.Equal(["Browser"], session.ActiveShelves);
        Assert.Equal(["Browser"], session.PendingShelves);
    }
}
