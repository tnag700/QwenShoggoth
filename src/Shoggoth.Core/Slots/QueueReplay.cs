using System.Text;
using System.Text.Json;

namespace Shoggoth.Core.Slots;

/// <summary>Изолированное воспроизведение локального допуска. Все ID действуют только в этом сценарии.</summary>
public sealed record QueueReplay(string Json, int[] Grants, int Active, int? Mismatch, int ExpectedActive)
{
    public bool Matches => Mismatch is null && Active == ExpectedActive;
    public const int MaxBytes = 65536;
    public const string Example = """
        {
          "version": 1,
          "steps": [
            ["capacity",0], ["acquire",1,0], ["acquire",2,3], ["acquire",3,3],
            ["acquire",4,9], ["cancel",4], ["capacity",1],
            ["release",2], ["release",3], ["release",1]
          ],
          "expected": [2,3,1],
          "active": 0
        }
        """;

    public static async Task<QueueReplay> RunAsync(string json)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes) throw new JsonException();
        using var doc = JsonDocument.Parse(json, new() { MaxDepth = 8, AllowDuplicateProperties = false });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4
            || !root.TryGetProperty("version", out var version) || Number(version) != 1
            || !root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array
            || steps.GetArrayLength() is < 1 or > 256
            || !root.TryGetProperty("expected", out var expected) || expected.ValueKind != JsonValueKind.Array
            || expected.GetArrayLength() > 256 || !root.TryGetProperty("active", out var active))
            throw new JsonException();
        var remaining = Number(active);
        var order = expected.EnumerateArray().Select(Number).ToArray();
        if (remaining is < 0 or > 256 || order.Any(id => id <= 0) || order.Distinct().Count() != order.Length)
            throw new JsonException();
        await using var simulation = new Simulation(limit.Token);
        foreach (var step in steps.EnumerateArray())
            await simulation.ApplyAsync(step);
        var grants = simulation.Grants.ToArray();
        int? mismatch = null;
        for (int i = 0; i < Math.Max(order.Length, grants.Length); i++)
        {
            if (i < order.Length && i < grants.Length && order[i] == grants[i]) continue;
            mismatch = i + 1;
            break;
        }
        return new(JsonSerializer.Serialize(root), grants, simulation.Gate.Active, mismatch, remaining);
    }

    private static int Number(JsonElement e) =>
        e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var n) ? n : throw new JsonException();

    private sealed class Simulation : IAsyncDisposable
    {
        private readonly CancellationToken _token;
        private readonly Dictionary<int, (Task Task, CancellationTokenSource Stop)> _pending = [];
        private readonly HashSet<int> _seen = [];
        private readonly HashSet<int> _active = [];
        public PriorityGate Gate { get; } = new(1);
        public List<int> Grants { get; } = [];

        public Simulation(CancellationToken token)
        {
            _token = token;
            Gate.UpdateRemoteCapacity(0, 0);
        }

        public async Task ApplyAsync(JsonElement step)
        {
            _token.ThrowIfCancellationRequested();
            if (step.ValueKind != JsonValueKind.Array || step.GetArrayLength() is < 2 or > 3
                || step[0].ValueKind != JsonValueKind.String) throw new JsonException();
            var id = Number(step[1]);
            var length = step.GetArrayLength();
            switch (step[0].GetString())
            {
                case "capacity" when length == 2 && id is >= 0 and <= 256:
                    // Наращиваем по одному месту, чтобы видеть порядок выдачи, а не порядок запуска continuations.
                    while (Gate.Capacity + 1 < id && Gate.WaitCount > 0)
                    {
                        Gate.UpdateRemoteCapacity(Gate.Capacity + 1, 1);
                        await CollectAsync();
                    }
                    Gate.UpdateRemoteCapacity(id, id);
                    break;
                case "acquire" when length == 3 && id > 0 && _seen.Add(id):
                    int priority = Number(step[2]);
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(_token);
                    _pending.Add(id, (Gate.AcquireAsync(priority, id.ToString(), stop.Token), stop));
                    break;
                case "cancel" when length == 2 && _pending.Remove(id, out var item):
                    await CancelAsync(item);
                    break;
                // Если выдача опередила отмену, выданное место возвращает сам получатель.
                case "cancel" or "release" when length == 2 && _active.Remove(id):
                    Gate.Release();
                    break;
                default: throw new JsonException();
            }
            await CollectAsync();
        }

        private async Task CollectAsync()
        {
            if (Gate.Active == _active.Count) return;
            var id = _pending.Keys.Single(key => Gate.PositionOf(key.ToString()) is null);
            var item = _pending[id];
            await item.Task.WaitAsync(_token);
            _pending.Remove(id);
            item.Stop.Dispose();
            _active.Add(id);
            Grants.Add(id);
        }

        private async Task CancelAsync((Task Task, CancellationTokenSource Stop) item)
        {
            using var stop = item.Stop;
            stop.Cancel();
            try { await item.Task; Gate.Release(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var item in _pending.Values) await CancelAsync(item);
            foreach (var _ in _active) Gate.Release();
        }
    }
}
