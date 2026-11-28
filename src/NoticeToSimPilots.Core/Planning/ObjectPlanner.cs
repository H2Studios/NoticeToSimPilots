// Pure function: aircraft + classified NOTAMs + airports + config + now -> desired Placement list.
using System.Globalization;
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Core.Planning;

public sealed record PlanResult(IReadOnlyList<Placement> Placements, IReadOnlyList<ClassifiedNotam> Updated);

public static class ObjectPlanner
{
    private sealed record Candidate(int Index, double Distance, string NotamId, Placement[] Placements);

    public static PlanResult Plan(AircraftPosition aircraft, IReadOnlyList<ClassifiedNotam> notams,
        IReadOnlyDictionary<string, Airport> airports, AppConfig config, DateTimeOffset now)
    {
        var byIcao = new Dictionary<string, Airport>(StringComparer.OrdinalIgnoreCase);
        foreach (var (icao, airport) in airports) byIcao.TryAdd(icao, airport);

        var updated = new ClassifiedNotam[notams.Count];
        var candidates = new List<Candidate>();
        for (int i = 0; i < notams.Count; i++)
        {
            updated[i] = Evaluate(notams[i], i, aircraft, byIcao, config, now, out var candidate);
            if (candidate is not null) candidates.Add(candidate);
        }

        // Nearest first; ties by NOTAM id, then input order, so the output is deterministic.
        candidates.Sort((x, y) =>
        {
            int d = x.Distance.CompareTo(y.Distance);
            if (d != 0) return d;
            int s = string.CompareOrdinal(x.NotamId, y.NotamId);
            return s != 0 ? s : x.Index.CompareTo(y.Index);
        });

        // Whole NOTAMs only, and stop at the first one that does not fit: the rest are over the limit.
        var placements = new List<Placement>();
        int k = 0;
        for (; k < candidates.Count; k++)
        {
            var cand = candidates[k];
            if (placements.Count + cand.Placements.Length > config.MaxObjects) break;
            placements.AddRange(cand.Placements);
        }
        for (int j = k; j < candidates.Count; j++)
        {
            int idx = candidates[j].Index;
            updated[idx] = updated[idx] with
            {
                Status = PlaceStatus.OutOfRange,
                Reason = $"Over the limit of {config.MaxObjects} objects; nearer NOTAMs are drawn first",
            };
        }

        return new PlanResult(placements, updated);
    }

    private static ClassifiedNotam Evaluate(ClassifiedNotam c, int index, AircraftPosition aircraft,
        Dictionary<string, Airport> airports, AppConfig config, DateTimeOffset now, out Candidate? candidate)
    {
        candidate = null;
        var n = c.Notam;
        if (now < n.StartsAt)
            return Set(c, PlaceStatus.Expired, $"Not active yet (starts {Fmt(n.StartsAt)}Z)");
        if (n.EndsAt is { } ends && ends <= now)
            return Set(c, PlaceStatus.Expired, $"Expired {Fmt(ends)}Z");
        if (c.Status != PlaceStatus.Placeable) return c;

        return c.Kind switch
        {
            NotamKind.Obstacle => EvaluateObstacle(c, index, aircraft, config, out candidate),
            NotamKind.RunwayClosed => EvaluateRunway(c, index, aircraft, airports, config, out candidate),
            _ => c,
        };
    }

    private static ClassifiedNotam EvaluateObstacle(ClassifiedNotam c, int index, AircraftPosition a,
        AppConfig config, out Candidate? candidate)
    {
        candidate = null;
        if (c.Obstacle is not { } o) return Set(c, PlaceStatus.NoPosition, "No position for obstacle");

        double dist = GeoMath.DistanceNm(a.Lat, a.Lon, o.Lat, o.Lon);
        if (dist > config.PlaceRadiusNm)
            return Set(c, PlaceStatus.OutOfRange, RangeReason(config));
        if (!TryTitle(config, "Crane", out var title))
            return Set(c, PlaceStatus.ListOnly, "No object title configured for Crane");

        string id = c.Notam.Id;
        candidate = new Candidate(index, dist, id,
            [new Placement($"{id}:obstacle", title, o.Lat, o.Lon, 0, id)]);
        return c;
    }

    private static ClassifiedNotam EvaluateRunway(ClassifiedNotam c, int index, AircraftPosition a,
        Dictionary<string, Airport> airports, AppConfig config, out Candidate? candidate)
    {
        candidate = null;
        string icao = c.Notam.Icao;
        if (!airports.TryGetValue(icao, out var airport))
            return Set(c, PlaceStatus.NoAirportData, $"No airport data for {icao}");

        var runway = FindRunway(airport, c.RunwayId);
        if (runway is null)
            return Set(c, PlaceStatus.NoAirportData, $"Runway {c.RunwayId} not found at {icao}");

        double dist = GeoMath.DistanceNm(a.Lat, a.Lon, runway.CenterLat, runway.CenterLon);
        if (dist > config.PlaceRadiusNm)
            return Set(c, PlaceStatus.OutOfRange, RangeReason(config));
        if (!TryTitle(config, "RunwayClosed", out var title))
            return Set(c, PlaceStatus.ListOnly, "No object title configured for RunwayClosed");

        var ends = runway.EndPositions();
        string id = c.Notam.Id;
        candidate = new Candidate(index, dist, id,
        [
            new Placement($"{id}:primary", title, ends.Primary.Position.Lat, ends.Primary.Position.Lon, ends.Primary.HeadingDeg, id),
            new Placement($"{id}:secondary", title, ends.Secondary.Position.Lat, ends.Secondary.Position.Lon, ends.Secondary.HeadingDeg, id),
        ]);
        return c;
    }

    // Exact designator match first. Only if that fails, a RunwayId that is a bare number matches by number.
    // When several runways share that number, the first one in the airport data wins (keys must stay unique).
    private static Runway? FindRunway(Airport airport, string? runwayId)
    {
        var ids = (runwayId ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Length == 0) return null;

        var exact = airport.Runways.FirstOrDefault(r => r.Designator.Split('/').Any(ids.Contains));
        if (exact is not null) return exact;

        foreach (var id in ids.Where(id => id.All(char.IsDigit)))
        {
            var byNumber = airport.Runways.FirstOrDefault(r =>
                r.Designator.Split('/').Any(d => NumberOf(d) == id));
            if (byNumber is not null) return byNumber;
        }
        return null;
    }

    private static string NumberOf(string designator) => new string(designator.TakeWhile(char.IsDigit).ToArray());

    private static bool TryTitle(AppConfig config, string key, out string title)
    {
        if (config.ObjectTitles.TryGetValue(key, out var t) && !string.IsNullOrWhiteSpace(t)) { title = t; return true; }
        title = "";
        return false;
    }

    private static string RangeReason(AppConfig config) =>
        $"Beyond {config.PlaceRadiusNm.ToString(CultureInfo.InvariantCulture)} nm of the aircraft";

    private static string Fmt(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static ClassifiedNotam Set(ClassifiedNotam c, PlaceStatus status, string reason) =>
        c with { Status = status, Reason = reason };
}
