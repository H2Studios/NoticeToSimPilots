// Pure parser: Notamify V2 NotamListResult JSON to Notam list. Shared by live and fixture providers.
// Missing or null optional fields map to empty/null; a missing or malformed starts_at throws JsonException.
using System.Globalization;
using System.Text.Json;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Core.Providers;

public static class NotamifyJson
{
    public static IReadOnlyList<Notam> Parse(string json) => ParsePage(json).Notams;

    public static (IReadOnlyList<Notam> Notams, int TotalCount, int Page, int PerPage) ParsePage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var notams = Items(root, "notams").Select(MapNotam).ToList();
        return (notams, Int(root, "total_count"), Int(root, "page"), Int(root, "per_page"));
    }

    private static Notam MapNotam(JsonElement e)
    {
        var icao = Str(e, "icao_code");
        if (string.IsNullOrWhiteSpace(icao)) icao = Str(e, "location");
        var permanent = Prop(e, "is_permanent").ValueKind == JsonValueKind.True;
        var interp = Prop(e, "interpretation");
        var affected = Items(interp, "affected_elements")
            .Select(a => new AffectedElement(Str(a, "type") ?? "", Str(a, "identifier") ?? "", Str(a, "effect") ?? ""))
            .ToList();
        return new Notam(
            Id: Str(e, "id") ?? "",
            Number: Str(e, "notam_number") ?? "",
            Icao: (icao ?? "").Trim().ToUpperInvariant(),
            Message: Str(e, "message") ?? "",
            IcaoMessage: Str(e, "icao_message"),
            StartsAt: Date(e, "starts_at") ?? throw new JsonException("NOTAM is missing starts_at"),
            EndsAt: permanent ? null : Date(e, "ends_at"),
            IsPermanent: permanent,
            IsEstimated: Prop(e, "is_estimated").ValueKind == JsonValueKind.True,
            Qcode: Str(e, "qcode"),
            Affected: affected,
            Location: Circle(interp));
    }

    // First map element of type "circle" whose first coordinate has lat and lon.
    private static MapCircle? Circle(JsonElement e)
    {
        foreach (var m in Items(e, "map_elements"))
        {
            if (Str(m, "element_type") != "circle") continue;
            var c = Items(m, "coordinates").FirstOrDefault();
            var lat = Num(c, "lat");
            var lon = Num(c, "lon");
            if (lat is not null && lon is not null) return new MapCircle(lat.Value, lon.Value, Num(c, "radius_nm") ?? 0);
        }
        return null;
    }

    // Returns the property only when e is an object; a missing property yields default (ValueKind Undefined).
    internal static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    internal static IEnumerable<JsonElement> Items(JsonElement e, string name)
    {
        var p = Prop(e, name);
        return p.ValueKind == JsonValueKind.Array ? p.EnumerateArray() : Enumerable.Empty<JsonElement>();
    }

    internal static string? Str(JsonElement e, string name)
    {
        var p = Prop(e, name);
        return p.ValueKind == JsonValueKind.String ? p.GetString() : null;
    }

    private static int Int(JsonElement e, string name)
    {
        var p = Prop(e, name);
        return p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var i) ? i : 0;
    }

    internal static double? Num(JsonElement e, string name)
    {
        var p = Prop(e, name);
        return p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var d) ? d : null;
    }

    internal static DateTimeOffset? Date(JsonElement e, string name)
    {
        var s = Str(e, name);
        if (s is null) return null;
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d
            : throw new JsonException($"NOTAM has invalid {name}: {s}");
    }
}
