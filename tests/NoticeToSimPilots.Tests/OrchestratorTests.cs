// Tests for the Orchestrator component. Everything runs on fakes: no sim, no network, a fake clock.
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Tests;

public sealed class OrchestratorTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly AircraftPosition Home = new(51.47, -0.46, 0);
    private static readonly Airport Egll = new("EGLL", 51.4649, -0.4614,
        [new Runway("09R/27L", 51.4649, -0.4614, 90, 3660, 45)]);

    private static AppConfig TestConfig() => new()
    {
        PlaceRadiusNm = 10,
        MaxObjects = 50,
        FetchTtlMinutes = 15,
        ObjectTitles = new() { ["Crane"] = "TestCrane", ["RunwayClosed"] = "TestCross" },
    };

    private static Notam Crane(string id = "crane", DateTimeOffset? ends = null) => new(
        id, id, "EGLL", "TOWER CRANE 150FT AGL", null, Start.AddDays(-1), ends, ends is null, false, "QOBCE",
        Array.Empty<AffectedElement>(), new MapCircle(51.4667, -0.4667, 0));

    private static Notam RunwayClosed(string id = "rwy") => new(
        id, id, "EGLL", "RWY 09R/27L CLSD.", null, Start.AddDays(-1), null, true, false, "QMRLC",
        Array.Empty<AffectedElement>(), null);

    private static Notam Ils(string id = "ils") => new(
        id, id, "EGLL", "ILS RWY 09R U/S", null, Start.AddDays(-1), null, true, false, "QICAS",
        Array.Empty<AffectedElement>(), null);

    private static NotamView View(StatusSnapshot snapshot, string id) =>
        snapshot.Notams.Single(v => v.Item.Notam.Id == id);

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; set; } = Start;
    }

    private sealed class FakeProvider : INotamProvider
    {
        public string Name => "fake";
        public List<Notam> Notams { get; set; } = new();
        public bool Fail { get; set; }
        public bool Timeout { get; set; }   // HttpClient timeouts surface as TaskCanceledException
        public int Calls { get; private set; }
        public List<string> LastIcaos { get; private set; } = new();

        public Task<IReadOnlyList<Notam>> FetchAsync(IReadOnlyList<string> icaos, CancellationToken ct)
        {
            Calls++;
            LastIcaos = icaos.ToList();
            if (Fail) throw new ProviderException("upstream 503", 503);
            if (Timeout) throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
            return Task.FromResult<IReadOnlyList<Notam>>(Notams.ToList());
        }
    }

    private sealed class FakeTracker : IAircraftTracker
    {
        public AircraftPosition? Position { get; set; } = Home;
        public Task<AircraftPosition?> GetPositionAsync(CancellationToken ct) => Task.FromResult(Position);
    }

    private sealed class FakeAirports : IAirportSource
    {
        public List<string> Nearby { get; set; } = new() { "EGLL" };
        public Dictionary<string, Airport> Data { get; } = new() { ["EGLL"] = Egll };

        public Task<IReadOnlyList<string>> NearbyIcaosAsync(double lat, double lon, double radiusNm, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Nearby.ToList());

        public Task<Airport?> GetAirportAsync(string icao, CancellationToken ct) =>
            Task.FromResult<Airport?>(Data.TryGetValue(icao, out var airport) ? airport : null);
    }

    private sealed class FakeSim : ISimObjects
    {
        private uint _nextId;

        public Dictionary<uint, Placement> Live { get; } = new();
        public List<Placement> Attempts { get; } = new();
        public List<uint> RemoveCalls { get; } = new();
        public string? FailTitle { get; set; }

        public event Action<uint>? Removed;

        public Task<uint> SpawnAsync(Placement placement, CancellationToken ct)
        {
            Attempts.Add(placement);
            if (placement.Title == FailTitle) throw new SimException($"rejected {placement.Title}");
            var id = ++_nextId;
            Live[id] = placement;
            return Task.FromResult(id);
        }

        public Task RemoveAsync(uint objectId, CancellationToken ct)
        {
            RemoveCalls.Add(objectId);
            Live.Remove(objectId);
            return Task.CompletedTask;
        }

        // The sim removes an object by itself: the object is gone and the event fires.
        public void RaiseRemoved(uint objectId)
        {
            Live.Remove(objectId);
            Removed?.Invoke(objectId);
        }

        public int AttemptsFor(string title) => Attempts.Count(p => p.Title == title);
    }

    private sealed class Harness : IDisposable
    {
        public FakeClock Clock { get; } = new();
        public FakeProvider Provider { get; } = new();
        public FakeTracker Tracker { get; } = new();
        public FakeAirports Airports { get; } = new();
        public FakeSim Sim { get; } = new();
        public AppConfig Config { get; }
        public NotamCache Cache { get; }
        public Orchestrator Orch { get; }

        public Harness(AppConfig? config = null)
        {
            Config = config ?? TestConfig();
            Cache = new NotamCache(":memory:", () => Clock.Now);
            Orch = new Orchestrator(Config, Provider, Cache, Tracker, Airports, Sim, () => Clock.Now);
        }

        public Task Tick() => Orch.TickAsync(CancellationToken.None);

        public void Advance(TimeSpan by) => Clock.Now += by;

        public void Dispose() => Cache.Dispose();
    }

    [Fact]
    public async Task FirstTick_SpawnsCraneAndRunwayCross_AndListsEveryNotam()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane(), RunwayClosed(), Ils()];

        await h.Tick();

        Assert.Equal(["TestCrane", "TestCross", "TestCross"], h.Sim.Live.Values.Select(p => p.Title).OrderBy(t => t));
        var craneSpawn = Assert.Single(h.Sim.Live.Values, p => p.Title == "TestCrane");
        Assert.Equal("crane:obstacle", craneSpawn.Key);
        Assert.Equal(51.4667, craneSpawn.Lat, 4);
        Assert.Equal(-0.4667, craneSpawn.Lon, 4);

        var snapshot = h.Orch.Snapshot;
        Assert.Equal(3, snapshot.Notams.Count);
        Assert.True(View(snapshot, "crane").InSim);
        Assert.True(View(snapshot, "rwy").InSim);
        Assert.False(View(snapshot, "ils").InSim);
        Assert.Equal(PlaceStatus.ListOnly, View(snapshot, "ils").Item.Status);
        Assert.Equal(3, snapshot.LiveObjects);
    }

    [Fact]
    public async Task SecondTick_SameClock_DoesNotFetchAgainOrSpawn()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane(), RunwayClosed(), Ils()];
        await h.Tick();

        await h.Tick();

        Assert.Equal(1, h.Provider.Calls);
        Assert.Equal(3, h.Sim.Attempts.Count);
    }

    [Fact]
    public async Task AfterTtl_ProviderIsCalledAgain()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane()];
        await h.Tick();

        h.Advance(TimeSpan.FromMinutes(16));
        await h.Tick();

        Assert.Equal(2, h.Provider.Calls);
    }

    [Fact]
    public async Task ProviderError_UsesStaleCache_BacksOffFor60Seconds()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane()];
        await h.Tick();
        h.Advance(TimeSpan.FromMinutes(16));
        h.Provider.Fail = true;

        await h.Tick();

        Assert.Equal(2, h.Provider.Calls);
        Assert.Contains("Provider error", h.Orch.Snapshot.Warning);
        Assert.Single(h.Sim.Live); // stale cached data still gives the object
        Assert.True(View(h.Orch.Snapshot, "crane").InSim);

        h.Advance(TimeSpan.FromSeconds(30));
        await h.Tick();
        Assert.Equal(2, h.Provider.Calls);
        Assert.Contains("retry in", h.Orch.Snapshot.Warning);

        h.Advance(TimeSpan.FromSeconds(31));
        await h.Tick();
        Assert.Equal(3, h.Provider.Calls);
    }

    // Regression: a provider timeout must be a warning plus backoff, not an exception that ends the loop.
    [Fact]
    public async Task ProviderTimeout_IsAWarningNotACrash_AndBacksOff()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane()];
        await h.Tick();
        h.Advance(TimeSpan.FromMinutes(16));
        h.Provider.Timeout = true;

        await h.Tick();   // must not throw

        Assert.Contains("timed out", h.Orch.Snapshot.Warning);
        Assert.Single(h.Sim.Live);   // stale cached data keeps the object
        h.Advance(TimeSpan.FromSeconds(30));
        await h.Tick();
        Assert.Equal(2, h.Provider.Calls);   // backing off: no second attempt yet
    }

    [Fact]
    public async Task Expiry_RemovesObjectsAndShowsExpired()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane(ends: Start.AddMinutes(5))];
        await h.Tick();
        var liveId = h.Sim.Live.Keys.Single();

        h.Advance(TimeSpan.FromMinutes(6));
        await h.Tick();

        Assert.Equal([liveId], h.Sim.RemoveCalls);
        Assert.Empty(h.Sim.Live);
        var view = View(h.Orch.Snapshot, "crane");
        Assert.Equal(PlaceStatus.Expired, view.Item.Status);
        Assert.False(view.InSim);
    }

    [Fact]
    public async Task AircraftMovesAway_RemovesObjects_AndMovingBackSpawnsThemAgain()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane()];
        await h.Tick();

        h.Tracker.Position = new AircraftPosition(52.30, -0.46, 0); // about 50 nm north
        await h.Tick();

        Assert.Empty(h.Sim.Live);
        Assert.Single(h.Sim.RemoveCalls);
        Assert.Equal(PlaceStatus.OutOfRange, View(h.Orch.Snapshot, "crane").Item.Status);

        h.Tracker.Position = Home;
        await h.Tick();

        Assert.Single(h.Sim.Live);
        Assert.Equal(2, h.Sim.AttemptsFor("TestCrane"));
    }

    [Fact]
    public async Task SpawnRejected_ShowsErrorAndRetriesOnlyAfter30Seconds()
    {
        using var h = new Harness();
        h.Sim.FailTitle = "TestCrane";
        h.Provider.Notams = [Crane()];
        await h.Tick();

        Assert.Equal(1, h.Sim.AttemptsFor("TestCrane"));
        var view = View(h.Orch.Snapshot, "crane");
        Assert.False(view.InSim);
        Assert.NotNull(view.SpawnError);

        h.Advance(TimeSpan.FromSeconds(2));
        await h.Tick();
        Assert.Equal(1, h.Sim.AttemptsFor("TestCrane"));

        h.Advance(TimeSpan.FromSeconds(29));
        await h.Tick();
        Assert.Equal(2, h.Sim.AttemptsFor("TestCrane"));
    }

    [Fact]
    public async Task SimRemovesObjectItself_NextTickSpawnsItAgain()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane()];
        await h.Tick();
        var firstId = h.Sim.Live.Keys.Single();

        h.Sim.RaiseRemoved(firstId);
        await h.Tick();

        Assert.Empty(h.Sim.RemoveCalls);
        Assert.Single(h.Sim.Live);
        Assert.NotEqual(firstId, h.Sim.Live.Keys.Single());
        Assert.Equal(2, h.Sim.AttemptsFor("TestCrane"));
    }

    [Fact]
    public async Task Shutdown_RemovesEveryLiveObject()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane(), RunwayClosed()];
        await h.Tick();
        Assert.Equal(3, h.Orch.Snapshot.LiveObjects);

        await h.Orch.ShutdownAsync();

        Assert.Empty(h.Sim.Live);
        Assert.Equal(3, h.Sim.RemoveCalls.Count);
        Assert.Equal(0, h.Orch.Snapshot.LiveObjects);
    }

    [Fact]
    public async Task NoAircraftPosition_WarnsAndDoesNothingElse()
    {
        using var h = new Harness();
        h.Tracker.Position = null;

        await h.Tick();

        Assert.Equal("Waiting for aircraft position", h.Orch.Snapshot.Warning);
        Assert.Null(h.Orch.Snapshot.Aircraft);
        Assert.Equal(0, h.Provider.Calls);
        Assert.Empty(h.Sim.Attempts);
    }

    [Fact]
    public async Task Scope_NearbyThenPinned_DistinctUpperCase()
    {
        var config = TestConfig();
        config.PinnedAirports = ["EGKK", "egll"];
        using var h = new Harness(config);
        h.Airports.Nearby = ["EGLL"];

        await h.Tick();

        Assert.Equal(["EGLL", "EGKK"], h.Provider.LastIcaos);
    }

    [Fact]
    public async Task Scope_CappedAt20_WithWarning()
    {
        using var h = new Harness();
        h.Airports.Nearby = Enumerable.Range(1, 25).Select(i => $"K{i:D3}").ToList();

        await h.Tick();

        Assert.Equal(20, h.Provider.LastIcaos.Count);
        Assert.Contains("Showing the nearest 20 airports", h.Orch.Snapshot.Warning);
    }

    [Fact]
    public async Task AirportWithNoNotams_IsCachedAsFresh()
    {
        using var h = new Harness();
        h.Airports.Nearby = ["EGLL", "EGKK"];
        h.Provider.Notams = [Crane()]; // EGKK gets none
        await h.Tick();
        Assert.Equal(1, h.Provider.Calls);

        await h.Tick();

        Assert.Equal(1, h.Provider.Calls);
    }

    [Fact]
    public async Task RunAsync_CancelAfterFirstTick_EndsCleanlyAndRemovesObjects()
    {
        using var h = new Harness();
        h.Provider.Notams = [Crane()];
        using var cts = new CancellationTokenSource();

        var run = h.Orch.RunAsync(cts.Token);
        for (int i = 0; i < 500 && h.Orch.Snapshot.LiveObjects == 0; i++)
            await Task.Delay(10);
        cts.Cancel();

        await run; // must complete without throwing
        Assert.Empty(h.Sim.Live);
        Assert.Equal(0, h.Orch.Snapshot.LiveObjects);
    }
}
