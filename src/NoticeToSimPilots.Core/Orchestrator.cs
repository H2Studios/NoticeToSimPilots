// Poll loop: position -> airports -> fetch -> classify -> plan -> reconcile -> spawn/remove -> snapshot.
// Pure logic against interfaces: tracker, airport source, provider and sim are all injected.
using System.Collections.Concurrent;
using System.Net.Http;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Parsing;
using NoticeToSimPilots.Core.Planning;
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Core;

public sealed class Orchestrator
{
    private const int MaxScopeAirports = 20;
    private static readonly TimeSpan ProviderRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan NullAirportRetry = TimeSpan.FromMinutes(5);

    private readonly AppConfig _config;
    private readonly INotamProvider _provider;
    private readonly NotamCache _cache;
    private readonly IAircraftTracker _tracker;
    private readonly IAirportSource _airports;
    private readonly ISimObjects _sim;
    private readonly Func<DateTimeOffset> _now;
    private readonly Reconciler _reconciler;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly ConcurrentQueue<uint> _removedBySim = new();
    private readonly Dictionary<string, (Airport? Airport, DateTimeOffset CheckedAt)> _airportCache =
        new(StringComparer.OrdinalIgnoreCase);

    private volatile StatusSnapshot _snapshot;
    private string? _providerWarning;
    private DateTimeOffset _nextFetchAllowed = DateTimeOffset.MinValue;

    public Orchestrator(AppConfig config, INotamProvider provider, NotamCache cache,
        IAircraftTracker tracker, IAirportSource airports, ISimObjects sim, Func<DateTimeOffset>? now = null)
    {
        _config = config;
        _provider = provider;
        _cache = cache;
        _tracker = tracker;
        _airports = airports;
        _sim = sim;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _reconciler = new Reconciler(_now);
        _snapshot = new StatusSnapshot(null, Array.Empty<string>(), provider.Name, null, 0, "Starting",
            Array.Empty<NotamView>());
        // The sim raises this on its own thread: only enqueue here, the tick applies it.
        _sim.Removed += id => _removedBySim.Enqueue(id);
    }

    public StatusSnapshot Snapshot => _snapshot;

    public async Task TickAsync(CancellationToken ct)
    {
        await _tickGate.WaitAsync(ct);
        try
        {
            DrainSimRemovals();
            var now = _now();

            var position = await _tracker.GetPositionAsync(ct);
            if (position is not { } pos)
            {
                Publish(_snapshot with
                {
                    Aircraft = null,
                    Warning = "Waiting for aircraft position",
                    LiveObjects = _reconciler.Live.Count,
                });
                return;
            }

            var (scope, scopeWarning) = await ResolveScopeAsync(pos, ct);
            var providerWarning = await RefreshStaleAsync(scope, now, ct);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var notams = new List<Notam>();
            foreach (var icao in scope)
                foreach (var notam in _cache.Load(icao))
                    if (seen.Add(notam.Id)) notams.Add(notam);
            var classified = notams.Select(NotamClassifier.Classify).ToList();

            var airportData = await LoadAirportsAsync(classified, now, ct);
            var plan = ObjectPlanner.Plan(pos, classified, airportData, _config, now);
            await ApplyAsync(plan.Placements, ct);

            Publish(BuildSnapshot(pos, scope, plan.Updated, Join(providerWarning, scopeWarning)));
        }
        finally
        {
            _tickGate.Release();
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try
                {
                    await TickAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One bad tick must not end the loop (and with it the viewer and the sim objects).
                    Log.Error($"Tick failed: {ex.GetType().Name}: {ex.Message}");
                }
                await Task.Delay(TimeSpan.FromSeconds(_config.PollSeconds), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            await ShutdownAsync();
        }
    }

    public async Task ShutdownAsync()
    {
        await _tickGate.WaitAsync();
        try
        {
            foreach (var (key, objectId) in _reconciler.Live)
            {
                try
                {
                    await _sim.RemoveAsync(objectId, CancellationToken.None);
                    Log.Info($"Removed {key}");
                }
                catch (SimException ex)
                {
                    Log.Warn($"Shutdown: remove {key} failed: {ex.Message}");
                }
                _reconciler.MarkRemoved(key);
            }

            var live = _reconciler.Live;
            Publish(_snapshot with
            {
                LiveObjects = live.Count,
                Notams = _snapshot.Notams.Select(v => ViewOf(v.Item, live)).ToList(),
            });
        }
        finally
        {
            _tickGate.Release();
        }
    }

    private void DrainSimRemovals()
    {
        while (_removedBySim.TryDequeue(out var objectId))
        {
            _reconciler.MarkLostBySim(objectId);
            Log.Info($"Sim removed object {objectId}; it will be placed again if still needed");
        }
    }

    // Nearest first, then the pinned airports. Upper-cased, trimmed, distinct, capped.
    private async Task<(IReadOnlyList<string> Scope, string? Warning)> ResolveScopeAsync(AircraftPosition pos, CancellationToken ct)
    {
        IReadOnlyList<string> nearby;
        try
        {
            nearby = await _airports.NearbyIcaosAsync(pos.Lat, pos.Lon, _config.FetchRadiusNm, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"Nearby airport lookup failed: {ex.Message}");
            nearby = Array.Empty<string>();
        }

        var scope = nearby.Concat(_config.PinnedAirports)
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => s.Length > 0)
            .Distinct()
            .ToList();
        if (scope.Count <= MaxScopeAirports) return (scope, null);
        return (scope.Take(MaxScopeAirports).ToList(), $"Showing the nearest {MaxScopeAirports} airports");
    }

    // Fetches the stale airports when the provider is not backing off. Returns the provider warning to show.
    private async Task<string?> RefreshStaleAsync(IReadOnlyList<string> scope, DateTimeOffset now, CancellationToken ct)
    {
        var ttl = TimeSpan.FromMinutes(_config.FetchTtlMinutes);
        var stale = scope.Where(icao => !_cache.IsFresh(icao, ttl)).ToList();
        if (stale.Count == 0) return _providerWarning;

        if (now < _nextFetchAllowed)
        {
            int seconds = (int)Math.Ceiling((_nextFetchAllowed - now).TotalSeconds);
            return _providerWarning is null ? null : $"{_providerWarning} (retry in {seconds} s)";
        }

        try
        {
            var fetched = await _provider.FetchAsync(stale, ct);
            StoreFetched(stale, fetched);
            _providerWarning = null;
            Log.Info($"Fetched {fetched.Count} NOTAMs for {stale.Count} airports from {_provider.Name}");
        }
        // An HttpClient timeout surfaces as a TaskCanceledException while our own token is not cancelled.
        catch (Exception ex) when (ex is ProviderException or HttpRequestException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            string message = ex is OperationCanceledException ? "request timed out" : ex.Message;
            Log.Warn($"Provider error: {message}");
            _providerWarning = $"Provider error: {message}";
            _nextFetchAllowed = now + ProviderRetryDelay;
        }
        return _providerWarning;
    }

    // Every stale airport is stored, even with no NOTAMs, so it counts as fresh until its TTL runs out.
    private void StoreFetched(IReadOnlyList<string> stale, IReadOnlyList<Notam> notams)
    {
        var byIcao = notams.GroupBy(n => n.Icao.ToUpperInvariant())
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Notam>)g.ToList());
        foreach (var icao in stale)
            _cache.Store(icao, byIcao.TryGetValue(icao, out var list) ? list : Array.Empty<Notam>());
    }

    private async Task<Dictionary<string, Airport>> LoadAirportsAsync(IReadOnlyList<ClassifiedNotam> classified,
        DateTimeOffset now, CancellationToken ct)
    {
        var result = new Dictionary<string, Airport>(StringComparer.OrdinalIgnoreCase);
        var icaos = classified
            .Where(c => c.Kind == NotamKind.RunwayClosed && c.Status == PlaceStatus.Placeable)
            .Select(c => c.Notam.Icao.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var icao in icaos)
        {
            if (!_airportCache.TryGetValue(icao, out var entry) ||
                (entry.Airport is null && now - entry.CheckedAt >= NullAirportRetry))
            {
                entry = (await LookupAirportAsync(icao, ct), now);
                _airportCache[icao] = entry;
            }
            if (entry.Airport is { } airport) result[icao] = airport;
        }
        return result;
    }

    private async Task<Airport?> LookupAirportAsync(string icao, CancellationToken ct)
    {
        try
        {
            return await _airports.GetAirportAsync(icao, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"Airport data for {icao} failed: {ex.Message}");
            return null;
        }
    }

    // Removes first, then spawns one at a time. A failed spawn backs off inside the Reconciler.
    private async Task ApplyAsync(IReadOnlyList<Placement> desired, CancellationToken ct)
    {
        var actions = _reconciler.Next(desired);

        foreach (var (key, objectId) in actions.Remove)
        {
            try
            {
                await _sim.RemoveAsync(objectId, ct);
                Log.Info($"Removed {key}");
            }
            catch (SimException ex)
            {
                Log.Warn($"Remove {key} failed: {ex.Message}");
            }
            _reconciler.MarkRemoved(key);
        }

        foreach (var placement in actions.Spawn)
        {
            try
            {
                var objectId = await _sim.SpawnAsync(placement, ct);
                _reconciler.MarkSpawned(placement.Key, objectId);
                Log.Info($"Spawned {placement.Key} ({placement.Title}) as {objectId}");
            }
            catch (SimException ex)
            {
                _reconciler.MarkSpawnFailed(placement.Key, ex.Message);
                Log.Warn($"Spawn {placement.Key} failed: {ex.Message}");
            }
        }
    }

    private StatusSnapshot BuildSnapshot(AircraftPosition pos, IReadOnlyList<string> scope,
        IReadOnlyList<ClassifiedNotam> items, string? warning)
    {
        DateTimeOffset? lastFetch = null;
        foreach (var icao in scope)
            if (_cache.FetchedAt(icao) is { } at && (lastFetch is null || at > lastFetch))
                lastFetch = at;

        var live = _reconciler.Live;
        var views = items.Select(item => ViewOf(item, live)).ToList();
        return new StatusSnapshot(pos, scope, _provider.Name, lastFetch, live.Count, warning, views);
    }

    private NotamView ViewOf(ClassifiedNotam item, IReadOnlyCollection<(string Key, uint ObjectId)> live)
    {
        string id = item.Notam.Id;
        string[] keys = [$"{id}:obstacle", $"{id}:primary", $"{id}:secondary"];
        bool inSim = live.Any(l => keys.Contains(l.Key));
        string? error = keys.Select(_reconciler.SpawnError).FirstOrDefault(e => e is not null);
        return new NotamView(item, inSim, error);
    }

    private void Publish(StatusSnapshot snapshot) => _snapshot = snapshot;

    private static string? Join(string? first, string? second) =>
        first is null ? second : second is null ? first : $"{first}; {second}";
}
