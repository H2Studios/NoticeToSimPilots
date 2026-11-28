// What the orchestrator sees of the simulator. Real versions are in the Sim project; fakes are in the App project.
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;
namespace NoticeToSimPilots.Core.Abstractions;

public interface IAircraftTracker { Task<AircraftPosition?> GetPositionAsync(CancellationToken ct); }

public interface IAirportSource
{
    Task<IReadOnlyList<string>> NearbyIcaosAsync(double lat, double lon, double radiusNm, CancellationToken ct);
    Task<Airport?> GetAirportAsync(string icao, CancellationToken ct);
}

public interface ISimObjects
{
    /// <summary>Returns the sim's object id. Throws SimException when the sim rejects the object.</summary>
    Task<uint> SpawnAsync(Placement placement, CancellationToken ct);
    Task RemoveAsync(uint objectId, CancellationToken ct);
    /// <summary>Raised when the sim removes an object by itself.</summary>
    event Action<uint>? Removed;
}

public sealed class SimException : Exception { public SimException(string message) : base(message) { } }
