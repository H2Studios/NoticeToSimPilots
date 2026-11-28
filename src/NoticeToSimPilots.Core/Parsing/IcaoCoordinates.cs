// Parses ICAO coordinate strings (5130N00028W, 513000N0002800W) and Q-line tails (4505N00736E005).
// Returns null on anything malformed.
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using NoticeToSimPilots.Core.Geo;

namespace NoticeToSimPilots.Core.Parsing;

public static class IcaoCoordinates
{
    // Lat DDMM[SS[.s]]N/S, optional single space, lon DDDMM[SS[.s]]E/W.
    private const string Core =
        @"(?<lat>[0-9]{2})(?<latm>[0-9]{2})(?:(?<lats>[0-9]{2}(?:\.[0-9]+)?))?(?<ns>[NS])\s?" +
        @"(?<lon>[0-9]{3})(?<lonm>[0-9]{2})(?:(?<lons>[0-9]{2}(?:\.[0-9]+)?))?(?<ew>[EW])";

    private static readonly Regex Single = new(@"\A" + Core + @"\z", RegexOptions.CultureInvariant);
    private static readonly Regex Inline = new(@"(?<![0-9.])" + Core + @"(?![0-9])", RegexOptions.CultureInvariant);
    private static readonly Regex QLine = new(@"\A" + Core + @"(?<radius>[0-9]{3})\z", RegexOptions.CultureInvariant);
    private static readonly Regex QLineStart = new(@"^Q\)[^\r\n]*", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public static GeoPoint? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Single.Match(text.Trim());
        return m.Success ? ToPoint(m) : null;
    }

    public static IReadOnlyList<GeoPoint> FindAll(string text)
    {
        var points = new List<GeoPoint>();
        if (string.IsNullOrEmpty(text)) return points;
        foreach (Match m in Inline.Matches(text))
        {
            if (ToPoint(m) is GeoPoint p) points.Add(p);
        }
        return points;
    }

    public static (GeoPoint Centre, double RadiusNm)? ParseQLine(string field)
    {
        if (string.IsNullOrWhiteSpace(field)) return null;
        var m = QLine.Match(field.Trim());
        if (!m.Success || ToPoint(m) is not GeoPoint centre) return null;
        return (centre, double.Parse(m.Groups["radius"].Value, CultureInfo.InvariantCulture));
    }

    public static (GeoPoint Centre, double RadiusNm)? FindInQLine(string icaoMessage)
    {
        if (string.IsNullOrEmpty(icaoMessage)) return null;
        var line = QLineStart.Match(icaoMessage);
        if (!line.Success) return null;
        string text = line.Value;
        return ParseQLine(text[(text.LastIndexOf('/') + 1)..]);
    }

    private static GeoPoint? ToPoint(Match m)
    {
        double? lat = Angle(m, "lat", "latm", "lats", 90);
        double? lon = Angle(m, "lon", "lonm", "lons", 180);
        if (lat is null || lon is null) return null;
        double latSigned = m.Groups["ns"].Value == "S" ? -lat.Value : lat.Value;
        double lonSigned = m.Groups["ew"].Value == "W" ? -lon.Value : lon.Value;
        return new GeoPoint(latSigned, lonSigned);
    }

    private static double? Angle(Match m, string degName, string minName, string secName, double max)
    {
        int min = int.Parse(m.Groups[minName].Value, CultureInfo.InvariantCulture);
        string secText = m.Groups[secName].Value;
        double sec = secText.Length == 0 ? 0 : double.Parse(secText, CultureInfo.InvariantCulture);
        if (min >= 60 || sec >= 60) return null;
        double value = int.Parse(m.Groups[degName].Value, CultureInfo.InvariantCulture) + min / 60.0 + sec / 3600.0;
        return value > max ? null : value;
    }
}
