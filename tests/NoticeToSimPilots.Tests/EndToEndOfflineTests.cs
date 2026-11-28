// Acceptance test: a real Orchestrator on the offline fixtures, one tick, no sim and no network.
using NoticeToSimPilots.App;
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Tests;

public sealed class EndToEndOfflineTests
{
    // Notam ids from fixtures/notamify-egll.json
    private const string RunwayClosed = "5b1e0c7a-3f2d-4e8a-9c41-0a7d2e6f1b01";   // RWY 09R/27L CLSD
    private const string LitCrane = "8c4a9d21-7e3b-4f60-a2d5-1b9e8c7f2a02";       // Heathrow lit crane
    private const string Taxiway = "2f6d1b3e-9a85-4c17-b0e4-6d2a7f9c3b03";        // TWY A NORTH CLSD
    private const string Ils = "7e9a2c5d-1b4f-4a3e-8d6c-f0b1e2a4c904";            // ILS RWY 27L U/S
    private const string ExpiredRunway = "c3d8f1a6-6e2b-4d9f-93a7-5b8c0e1d2f05";  // RWY 09L/27R, expired 2025
    private const string BirdHazard = "4a0b7e92-d5c1-4f38-a6e9-27f3b8d1c706";     // permanent bird hazard

    private sealed class RecordingSpawner : ISimObjects
    {
        public List<Placement> Spawned { get; } = new();
        private uint _lastId;

#pragma warning disable CS0067 // this fake never removes objects by itself
        public event Action<uint>? Removed;
#pragma warning restore CS0067

        public Task<uint> SpawnAsync(Placement placement, CancellationToken ct)
        {
            Spawned.Add(placement);
            return Task.FromResult(++_lastId);
        }

        public Task RemoveAsync(uint objectId, CancellationToken ct) => Task.CompletedTask;
    }

    private static string FixturesDir() => FixturePaths.Dir();

    [Fact]
    public async Task One_tick_over_heathrow_places_the_expected_objects_offline()
    {
        var fixtures = FixturesDir();
        var config = new AppConfig { PinnedAirports = new List<string> { "EGLL" }, FetchRadiusNm = 5 };
        var spawner = new RecordingSpawner();
        var now = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        using var cache = new NotamCache(":memory:");
        var orchestrator = new Orchestrator(config, new FixtureProvider(fixtures), cache,
            new FakeAircraftTracker(51.47, -0.46), new JsonAirportSource(Path.Combine(fixtures, "airports.json")),
            spawner, () => now);

        await orchestrator.TickAsync(CancellationToken.None);
        var snapshot = orchestrator.Snapshot;

        // Spawns: the lit crane, then the two thresholds of 09R/27L.
        Assert.Equal(3, spawner.Spawned.Count);
        Assert.Single(spawner.Spawned, p => p.Title == "Construction_BigCrane01" && p.Key == $"{LitCrane}:obstacle");
        Assert.Equal(2, spawner.Spawned.Count(p => p.Title == "NTSP_ClosureCross"));
        Assert.Contains(spawner.Spawned, p => p.Key == $"{RunwayClosed}:primary");
        Assert.Contains(spawner.Spawned, p => p.Key == $"{RunwayClosed}:secondary");

        // Snapshot: all six EGLL NOTAMs, nothing from EGKK.
        Assert.Equal(6, snapshot.Notams.Count);
        Assert.All(snapshot.Notams, v => Assert.Equal("EGLL", v.Item.Notam.Icao));
        Assert.Equal(new[] { "EGLL" }, snapshot.Airports);
        Assert.Null(snapshot.Warning);
        Assert.Equal(3, snapshot.LiveObjects);

        Assert.True(View(snapshot, LitCrane).InSim);
        Assert.Equal(NotamKind.Obstacle, View(snapshot, LitCrane).Item.Kind);
        Assert.True(View(snapshot, RunwayClosed).InSim);
        Assert.Equal(NotamKind.RunwayClosed, View(snapshot, RunwayClosed).Item.Kind);

        // List-only: taxiway, ILS and the permanent bird hazard are shown but never drawn.
        foreach (var id in new[] { Taxiway, Ils, BirdHazard })
        {
            var v = View(snapshot, id);
            Assert.False(v.InSim);
            Assert.Equal(PlaceStatus.ListOnly, v.Item.Status);
        }
        Assert.Equal(NotamKind.TaxiwayClosed, View(snapshot, Taxiway).Item.Kind);
        Assert.True(View(snapshot, BirdHazard).Item.Notam.IsPermanent);

        // The expired runway NOTAM is listed as expired and never drawn.
        Assert.Equal(PlaceStatus.Expired, View(snapshot, ExpiredRunway).Item.Status);
        Assert.False(View(snapshot, ExpiredRunway).InSim);
    }

    private static NotamView View(StatusSnapshot snapshot, string id) =>
        snapshot.Notams.Single(v => v.Item.Notam.Id == id);
}
