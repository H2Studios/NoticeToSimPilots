// Provider-neutral NOTAM record. Every provider maps its own format into this.
namespace NoticeToSimPilots.Core.Models;

public sealed record AffectedElement(string Type, string Identifier, string Effect);
public sealed record MapCircle(double Lat, double Lon, double RadiusNm);

public sealed record Notam(
    string Id, string Number, string Icao, string Message, string? IcaoMessage,
    DateTimeOffset StartsAt, DateTimeOffset? EndsAt, bool IsPermanent, bool IsEstimated,
    string? Qcode, IReadOnlyList<AffectedElement> Affected, MapCircle? Location);
