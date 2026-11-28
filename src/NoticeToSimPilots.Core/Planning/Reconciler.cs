// Desired vs live placement keys -> spawn and remove lists, with exponential backoff on failed spawns.
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Core.Planning;

public sealed record ReconcileActions(IReadOnlyList<Placement> Spawn, IReadOnlyList<(string Key, uint ObjectId)> Remove);

public sealed class Reconciler
{
    private static readonly double BaseBackoffSeconds = 30;
    private static readonly double MaxBackoffSeconds = 600;

    private sealed record Failure(int Count, DateTimeOffset RetryAt, string Error);

    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, uint> _live = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Failure> _failures = new(StringComparer.Ordinal);

    public Reconciler(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.UtcNow);

    public IReadOnlyCollection<(string Key, uint ObjectId)> Live =>
        _live.Select(kv => (Key: kv.Key, ObjectId: kv.Value)).ToList();

    public ReconcileActions Next(IReadOnlyList<Placement> desired)
    {
        var now = _now();
        var desiredKeys = new HashSet<string>(desired.Select(p => p.Key), StringComparer.Ordinal);

        foreach (var key in _failures.Keys.Where(k => !desiredKeys.Contains(k)).ToList())
            _failures.Remove(key);

        var spawn = new List<Placement>();
        var queued = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in desired)
        {
            if (_live.ContainsKey(p.Key) || !queued.Add(p.Key)) continue;
            if (_failures.TryGetValue(p.Key, out var f) && now < f.RetryAt) continue;
            spawn.Add(p);
        }

        var remove = _live
            .Where(kv => !desiredKeys.Contains(kv.Key))
            .Select(kv => (Key: kv.Key, ObjectId: kv.Value))
            .ToList();

        return new ReconcileActions(spawn, remove);
    }

    public void MarkSpawned(string key, uint objectId)
    {
        _live[key] = objectId;
        _failures.Remove(key);
    }

    public void MarkSpawnFailed(string key, string error)
    {
        int count = (_failures.TryGetValue(key, out var prev) ? prev.Count : 0) + 1;
        // 30, 60, 120, ... seconds, capped at 600. The exponent is clamped so the power cannot overflow.
        double seconds = Math.Min(MaxBackoffSeconds, BaseBackoffSeconds * Math.Pow(2, Math.Min(count - 1, 30)));
        _failures[key] = new Failure(count, _now().AddSeconds(seconds), error);
    }

    public void MarkRemoved(string key) => _live.Remove(key);

    public void MarkLostBySim(uint objectId)
    {
        foreach (var key in _live.Where(kv => kv.Value == objectId).Select(kv => kv.Key).ToList())
            _live.Remove(key);
    }

    public string? SpawnError(string key) => _failures.TryGetValue(key, out var f) ? f.Error : null;
}
