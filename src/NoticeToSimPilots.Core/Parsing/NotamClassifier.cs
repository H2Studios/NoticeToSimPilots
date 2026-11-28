// Ordered rules that classify a Notam into NotamKind and PlaceStatus, always with a Reason.
// Pure logic: never reads the clock. Expiry and distance are decided later by the planner.
using System.Globalization;
using System.Text.RegularExpressions;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Core.Parsing;

public static class NotamClassifier
{
    private const double FeetPerMetre = 3.28084;

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex RunwayIdPattern = new(@"\d{2}[LRC]?(?:/\d{2}[LRC]?)?", RegexOptions.CultureInvariant);
    private static readonly Regex RunwayClosedText = new(
        @"(?<!\bLOOP )\bRWY\s*(\d{2}[LRC]?(?:/\d{2}[LRC]?)?)\s+(?:CLSD|CLOSED)\b", RegexOptions.CultureInvariant); // "TURNING LOOP RWY 08 CLSD" is not a closure of the runway
    private static readonly Regex TaxiwayClosedText = new(
        @"\bTWY\s+[A-Z0-9]+\b[^.]*\b(?:CLSD|CLOSED)\b", RegexOptions.CultureInvariant);
    private static readonly Regex ObstacleWord = new(
        @"\b(CRANE|OBST|OBSTACLE|MAST|TOWER|ANTENNA|CHIMNEY|TURBINES?)\b", RegexOptions.CultureInvariant);
    private static readonly Regex NaturalWord = new(@"\bTREES?\b", RegexOptions.CultureInvariant);
    private static readonly Regex HeightAgl = new(
        @"(\d+(?:\.\d+)?)\s*(FT|M)\s*AGL", RegexOptions.CultureInvariant);
    private static readonly Regex LitWord = new(@"\b(?:LGTD|LIT|LIGHTED)\b", RegexOptions.CultureInvariant);
    private static readonly string[] UnlitPhrases = ["UNLGTD", "UNLIT", "NOT LGTD", "NOT LIT", "UNLIGHTED"];

    public static ClassifiedNotam Classify(Notam notam)
    {
        string text = Spaces.Replace(notam.Message.ToUpperInvariant(), " ").Trim();

        if (RunwayClosure(notam, text) is string runway)
            return new ClassifiedNotam(notam, NotamKind.RunwayClosed, runway, null, PlaceStatus.Placeable,
                $"Runway {runway} closed: crosses at both ends");

        if (TaxiwayClosed(notam, text))
            return new ClassifiedNotam(notam, NotamKind.TaxiwayClosed, null, null, PlaceStatus.ListOnly,
                "Taxiway closures are listed only in this version");

        if (IsObstacle(notam, text))
            return ClassifyObstacle(notam, text);

        return new ClassifiedNotam(notam, NotamKind.Other, null, null, PlaceStatus.ListOnly,
            "Not a type that can be drawn");
    }

    // shortcut: only the first full runway closure in the text is taken (a NOTAM closing two
    // runways gets the first one only); the Affected hint is trusted before the text.
    private static string? RunwayClosure(Notam notam, string text)
    {
        foreach (var element in notam.Affected)
        {
            if (!string.Equals(element.Type, "RUNWAY", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(element.Effect, "CLOSED", StringComparison.OrdinalIgnoreCase))
                continue;
            var id = RunwayIdPattern.Match(element.Identifier.ToUpperInvariant());
            if (id.Success) return id.Value;
        }

        foreach (Match m in RunwayClosedText.Matches(text))
        {
            // "CLOSED TO FIXED-WING ACFT" is a partial restriction, not a closure.
            if (text[(m.Index + m.Length)..].StartsWith(" TO ", StringComparison.Ordinal)) continue;
            return m.Groups[1].Value;
        }
        return null;
    }

    private static bool TaxiwayClosed(Notam notam, string text) =>
        notam.Affected.Any(e => string.Equals(e.Type, "TAXIWAY", StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(e.Effect, "CLOSED", StringComparison.OrdinalIgnoreCase))
        || TaxiwayClosedText.IsMatch(text);

    private static bool IsObstacle(Notam notam, string text)
    {
        string? qcode = notam.Qcode?.ToUpperInvariant();
        if (qcode is not null && qcode.StartsWith("QOL", StringComparison.Ordinal)) return false; // obstacle lights U/S
        if (NaturalWord.IsMatch(text)) return false; // trees are natural obstacles, not drawn
        // When the provider gives a Q-code it decides: in the live UK feed all 334 real obstacle NOTAMs are QOB**,
        // while navaid / tower / comms NOTAMs only mention a crane or tower in passing (14 false positives otherwise).
        // The word match is the fallback for providers that send no Q-code.
        if (!string.IsNullOrEmpty(qcode)) return qcode.StartsWith("QOB", StringComparison.Ordinal);
        return ObstacleWord.IsMatch(text);
    }

    private static ClassifiedNotam ClassifyObstacle(Notam notam, string text)
    {
        string word = ObstacleWord.Match(text) is { Success: true } w ? w.Value : "OBSTACLE";
        string title = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(word.ToLowerInvariant());

        GeoPoint? position = Position(notam, text);
        if (position is not GeoPoint p)
            return new ClassifiedNotam(notam, NotamKind.Obstacle, null, null, PlaceStatus.NoPosition,
                "Obstacle with no usable position");

        double? height = HeightFt(text);
        bool? lit = Lit(text);
        var info = new ObstacleInfo(p.Lat, p.Lon, height, lit);

        string heightPart = height is double h ? $", {Num(h, "0")} ft AGL" : "";
        string litPart = lit switch { true => ", lit", false => ", unlit", null => "" };
        string reason = $"{title} at {Num(p.Lat, "0.0000")}, {Num(p.Lon, "0.0000")}{heightPart}{litPart}";
        return new ClassifiedNotam(notam, NotamKind.Obstacle, null, info, PlaceStatus.Placeable, reason);
    }

    // Order: coordinates in the text, then the provider position, then the ICAO Q-line centre.
    // A polygon's closing point repeats the first, so it is dropped before averaging.
    private static GeoPoint? Position(Notam notam, string text)
    {
        var points = IcaoCoordinates.FindAll(text);
        if (points.Count > 0)
        {
            int n = points.Count > 1 && points[^1] == points[0] ? points.Count - 1 : points.Count;
            double lat = 0, lon = 0;
            for (int i = 0; i < n; i++)
            {
                lat += points[i].Lat;
                lon += points[i].Lon;
            }
            return new GeoPoint(lat / n, lon / n);
        }

        if (notam.Location is { } location) return new GeoPoint(location.Lat, location.Lon);

        if (notam.IcaoMessage is { } icao && IcaoCoordinates.FindInQLine(icao.ToUpperInvariant()) is { } q)
            return q.Centre;

        return null;
    }

    // shortcut: only AGL heights are used. An AMSL-only height gives null because ground level is unknown.
    private static double? HeightFt(string text)
    {
        var m = HeightAgl.Match(text);
        if (!m.Success) return null;
        double value = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value == "M" ? value * FeetPerMetre : value;
    }

    private static bool? Lit(string text)
    {
        if (UnlitPhrases.Any(phrase => text.Contains(phrase, StringComparison.Ordinal))) return false;
        return LitWord.IsMatch(text) ? true : null;
    }

    private static string Num(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
}
