// Fakes for running without a sim: FakeAircraftTracker, LoggingSpawner, JsonAirportSource.
using System.Globalization;
using System.Text.Json;
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.App;

internal sealed class FakeAircraftTracker : IAircraftTracker
{
    private readonly AircraftPosition _position;

    public FakeAircraftTracker(double lat, double lon, double heading = 0)
        => _position = new AircraftPosition(lat, lon, heading);

    public Task<AircraftPosition?> GetPositionAsync(CancellationToken ct) => Task.FromResult<AircraftPosition?>(_position);
}

// Logs what would be drawn. Nothing reaches a sim.
internal sealed class LoggingSpawner : ISimObjects
{
    private uint _lastId;

    // The fake never removes objects by itself, so Removed is never raised.
#pragma warning disable CS0067
    public event Action<uint>? Removed;
#pragma warning restore CS0067

    public Task<uint> SpawnAsync(Placement placement, CancellationToken ct)
    {
        Log.Info(string.Create(CultureInfo.InvariantCulture,
            $"WOULD SPAWN {placement.Title} at {placement.Lat:F5},{placement.Lon:F5} hdg {placement.HeadingDeg:F0} [{placement.Key}]"));
        _lastId++;
        return Task.FromResult(_lastId);
    }

    public Task RemoveAsync(uint objectId, CancellationToken ct)
    {
        Log.Info(string.Create(CultureInfo.InvariantCulture, $"WOULD REMOVE {objectId}"));
        return Task.CompletedTask;
    }
}

// Airports from a JSON file (fixtures/airports.json format). Loaded once in the constructor.
internal sealed class JsonAirportSource : IAirportSource
{
    private readonly List<Airport> _airports;

    public JsonAirportSource(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Airport data not found: {Path.GetFullPath(path)}", path);
        try
        {
            var file = JsonSerializer.Deserialize<AirportFile>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            }) ?? throw new InvalidDataException($"Airport data {path} is empty.");
            _airports = (file.Airports ?? []).Select(a => new Airport(a.Icao.ToUpperInvariant(), a.Lat, a.Lon,
                (a.Runways ?? []).Select(r => new Runway(r.Designator, r.CenterLat, r.CenterLon, r.HeadingTrue, r.LengthM, r.WidthM)).ToList())).ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Airport data {path} is not valid: {ex.Message}", ex);
        }
    }

    public Task<IReadOnlyList<string>> NearbyIcaosAsync(double lat, double lon, double radiusNm, CancellationToken ct)
    {
        IReadOnlyList<string> result = _airports
            .Select(a => (a.Icao, Distance: GeoMath.DistanceNm(lat, lon, a.Lat, a.Lon)))
            .Where(x => x.Distance <= radiusNm)
            .OrderBy(x => x.Distance)
            .Select(x => x.Icao)
            .ToList();
        return Task.FromResult(result);
    }

    public Task<Airport?> GetAirportAsync(string icao, CancellationToken ct) =>
        Task.FromResult(_airports.FirstOrDefault(a => string.Equals(a.Icao, icao, StringComparison.OrdinalIgnoreCase)));

    private sealed record AirportFile(List<AirportEntry> Airports);
    private sealed record AirportEntry(string Icao, double Lat, double Lon, List<RunwayEntry> Runways);
    private sealed record RunwayEntry(string Designator, double CenterLat, double CenterLon, double HeadingTrue, double LengthM, double WidthM);
}
