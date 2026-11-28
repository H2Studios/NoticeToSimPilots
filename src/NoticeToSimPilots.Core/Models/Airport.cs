// Airport and runway data. Designator is "09L/27R", primary end first; HeadingTrue is the primary end's heading.
using NoticeToSimPilots.Core.Geo;
namespace NoticeToSimPilots.Core.Models;

public sealed record RunwayEnd(string Designator, GeoPoint Position, double HeadingDeg);
public sealed record RunwayEnds(RunwayEnd Primary, RunwayEnd Secondary);

public sealed record Runway(string Designator, double CenterLat, double CenterLon, double HeadingTrue, double LengthM, double WidthM)
{
    // Threshold positions = centre +/- LengthM/2 along HeadingTrue. To be implemented with GeoMath.Destination.
    public RunwayEnds EndPositions()
    {
        static double Norm(double deg) => ((deg % 360) + 360) % 360;

        string[] names = Designator.Split('/', 2);
        string primaryName = names[0];
        string secondaryName = names.Length > 1 ? names[1] : "";
        double half = LengthM / 2;

        // Primary: fly HeadingTrue and touch down at the end behind it, so the threshold lies at heading + 180.
        var primaryPos = GeoMath.Destination(CenterLat, CenterLon, HeadingTrue + 180, half);
        var secondaryPos = GeoMath.Destination(CenterLat, CenterLon, HeadingTrue, half);

        return new RunwayEnds(
            new RunwayEnd(primaryName, primaryPos, Norm(HeadingTrue)),
            new RunwayEnd(secondaryName, secondaryPos, Norm(HeadingTrue + 180)));
    }
}

public sealed record Airport(string Icao, double Lat, double Lon, IReadOnlyList<Runway> Runways);
