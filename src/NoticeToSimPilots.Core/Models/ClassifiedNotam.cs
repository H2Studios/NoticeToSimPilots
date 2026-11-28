// A NOTAM after classification, plus the snapshot types the viewer reads.
using NoticeToSimPilots.Core.Geo;
namespace NoticeToSimPilots.Core.Models;

public sealed record ObstacleInfo(double Lat, double Lon, double? HeightFt, bool? Lit);
public sealed record ClassifiedNotam(Notam Notam, NotamKind Kind, string? RunwayId, ObstacleInfo? Obstacle, PlaceStatus Status, string Reason);
public sealed record NotamView(ClassifiedNotam Item, bool InSim, string? SpawnError);
public sealed record StatusSnapshot(AircraftPosition? Aircraft, IReadOnlyList<string> Airports, string Provider,
    DateTimeOffset? LastFetch, int LiveObjects, string? Warning, IReadOnlyList<NotamView> Notams);
