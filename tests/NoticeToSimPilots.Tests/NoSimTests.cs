// Tests for the no-sim fakes in the App project: the airport JSON source (real fixtures file), the logging spawner and the fake tracker.
using NoticeToSimPilots.App;
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Tests;

// Finds the repo's fixtures folder by walking up from the test binary.
internal static class FixturePaths
{
    public static string Dir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "fixtures");
            if (File.Exists(Path.Combine(candidate, "airports.json")) && File.Exists(Path.Combine(candidate, "notamify-egll.json")))
                return candidate;
        }
        throw new InvalidOperationException("fixtures folder with airports.json not found above " + AppContext.BaseDirectory);
    }
}

public sealed class NoSimTests
{
    private static JsonAirportSource RealAirports() => new(Path.Combine(FixturePaths.Dir(), "airports.json"));

    [Fact]
    public async Task Nearby_airports_are_returned_nearest_first()
    {
        var icaos = await RealAirports().NearbyIcaosAsync(51.47, -0.45, 50, CancellationToken.None);

        Assert.Equal(new[] { "EGLL", "EGKK" }, icaos);
    }

    [Fact]
    public async Task Small_radius_returns_only_the_near_airport()
    {
        var icaos = await RealAirports().NearbyIcaosAsync(51.47, -0.45, 5, CancellationToken.None);

        Assert.Equal(new[] { "EGLL" }, icaos);
    }

    [Fact]
    public async Task Airport_lookup_is_case_insensitive_and_has_both_runways()
    {
        var airport = await RealAirports().GetAirportAsync("egll", CancellationToken.None);

        Assert.NotNull(airport);
        Assert.Equal("EGLL", airport!.Icao);
        Assert.Equal(2, airport.Runways.Count);
        Assert.Equal(new[] { "09L/27R", "09R/27L" }, airport.Runways.Select(r => r.Designator));
    }

    [Fact]
    public async Task Unknown_airport_returns_null()
    {
        Assert.Null(await RealAirports().GetAirportAsync("ZZZZ", CancellationToken.None));
    }

    [Fact]
    public void Missing_airport_file_throws_file_not_found()
    {
        var missing = Path.Combine(Path.GetTempPath(), "no-airports-" + Guid.NewGuid().ToString("N") + ".json");

        Assert.Throws<FileNotFoundException>(() => new JsonAirportSource(missing));
    }

    [Fact]
    public void Invalid_airport_file_throws_invalid_data()
    {
        var path = Path.Combine(Path.GetTempPath(), "bad-airports-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{ not json");
        try
        {
            Assert.Throws<InvalidDataException>(() => new JsonAirportSource(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Logging_spawner_returns_incrementing_ids_and_logs_each_action()
    {
        var lines = new List<string>();
        var previous = Log.Sink;
        Log.Sink = lines.Add;
        try
        {
            var spawner = new LoggingSpawner();
            var placement = new Placement("n1:obstacle", "Construction_BigCrane01", 51.4625, -0.46111, 0, "n1");

            var first = await spawner.SpawnAsync(placement, CancellationToken.None);
            var second = await spawner.SpawnAsync(placement with { Key = "n1:primary" }, CancellationToken.None);
            await spawner.RemoveAsync(first, CancellationToken.None);

            Assert.Equal(1u, first);
            Assert.Equal(2u, second);
            Assert.Contains(lines, l => l.Contains("WOULD SPAWN Construction_BigCrane01 at 51.46250,-0.46111 hdg 0 [n1:obstacle]"));
            Assert.Contains(lines, l => l.Contains("WOULD REMOVE 1"));
        }
        finally
        {
            Log.Sink = previous;
        }
    }

    [Fact]
    public async Task Fake_tracker_returns_its_position()
    {
        var tracker = new FakeAircraftTracker(51.47, -0.46, 89.5);

        var position = await tracker.GetPositionAsync(CancellationToken.None);

        Assert.Equal(new AircraftPosition(51.47, -0.46, 89.5), position);
    }
}
