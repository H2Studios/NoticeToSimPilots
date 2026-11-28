// DEV/TEST ONLY. UK airports only. Reads the NATS PIB XML feed, an undocumented feed with no stated licence.
// Never ship this in the product.
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Parsing;

namespace NoticeToSimPilots.Core.Providers;

public sealed class NatsPibProvider : INotamProvider
{
    public const string DefaultUrl = "https://pibs.nats.co.uk/operational/pibs/PIB.xml";

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly TimeSpan _feedTtl;
    private readonly Func<DateTimeOffset> _now;
    private readonly Uri _url;
    private readonly SemaphoreSlim _gate = new(1, 1); // one fetch at a time, so concurrent callers share it
    private IReadOnlyList<Notam>? _cache;
    private DateTimeOffset _cachedAt;

    public NatsPibProvider(HttpClient http, TimeSpan feedTtl, Func<DateTimeOffset>? now = null, string? url = null)
    {
        _http = http;
        _feedTtl = feedTtl;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _url = new Uri(url ?? DefaultUrl, UriKind.Absolute);
    }

    public string Name => "natspib";

    public async Task<IReadOnlyList<Notam>> FetchAsync(IReadOnlyList<string> icaos, CancellationToken ct)
    {
        var feed = await GetFeedAsync(ct);
        var wanted = new HashSet<string>(icaos.Select(i => (i ?? "").Trim()), StringComparer.OrdinalIgnoreCase);
        return feed.Where(n => wanted.Contains(n.Icao)).ToList();
    }

    // Every NOTAM in the feed, unfiltered. One Notam per (NOTAM, ItemA location) pair. Cancellations (Type C) are skipped.
    public static IReadOnlyList<Notam> ParseFeed(string xml)
    {
        XDocument doc;
        try
        {
            // Untrusted input: no DTDs, no external entities.
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            doc = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new ProviderException("NATS PIB feed is not well-formed XML, or it contains a DTD.", null, ex);
        }

        var result = new List<Notam>();
        foreach (var el in doc.Descendants("Notam"))
        {
            if (Child(el, "Type").Trim() == "C") continue;
            AddNotam(el, result);
        }
        return result;
    }

    private async Task<IReadOnlyList<Notam>> GetFeedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache is not null && _now() - _cachedAt < _feedTtl) return _cache;
            _cache = await DownloadAsync(ct);
            _cachedAt = _now();
            return _cache;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<IReadOnlyList<Notam>> DownloadAsync(CancellationToken ct)
    {
        string body;
        using var req = new HttpRequestMessage(HttpMethod.Get, _url);
        req.Headers.UserAgent.ParseAdd("NoticeToSimPilots-dev");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        try
        {
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
                throw new ProviderException($"NATS PIB HTTP {(int)res.StatusCode}", (int)res.StatusCode);
            body = await res.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"NATS PIB request failed: {ex.Message}", null, ex);
        }
        return ParseFeed(body);
    }

    private static void AddNotam(XElement el, List<Notam> into)
    {
        string number = Child(el, "Series").Trim() + Child(el, "Number").Trim() + "/" + Child(el, "Year").Trim();
        string baseId = Child(el, "NOF").Trim() + "-" + number;

        if (!TryParseValidity(Child(el, "StartValidity").Trim(), out var startsAt))
        {
            Log.Warn($"NATS PIB: skipping {number}, unreadable StartValidity.");
            return;
        }

        var endText = Child(el, "EndValidity").Trim();
        bool isPermanent = endText == "PERM";
        bool isEstimated = !isPermanent && endText.EndsWith("EST", StringComparison.Ordinal);
        if (isEstimated) endText = endText[..^3].Trim();
        DateTimeOffset? endsAt = null;
        if (!isPermanent && endText.Length > 0)
        {
            if (!TryParseValidity(endText, out var end))
            {
                Log.Warn($"NATS PIB: skipping {number}, unreadable EndValidity.");
                return;
            }
            endsAt = end;
        }

        // ItemD (schedule text) is deliberately ignored; the schedule is not used by the sim.
        var message = Whitespace.Replace(Child(el, "ItemE"), " ").Trim();
        var qcode = QCode(el);
        var location = MapLocation(el);
        var locations = Child(el, "ItemA").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (locations.Length == 0)
        {
            Log.Warn($"NATS PIB: skipping {number}, no ItemA location.");
            return;
        }

        foreach (var icao in locations)
        {
            var id = locations.Length > 1 ? $"{baseId}:{icao}" : baseId;
            var icaoMessage = BuildIcaoMessage(el, icao);
            into.Add(new Notam(id, number, icao, message, icaoMessage, startsAt, endsAt, isPermanent, isEstimated,
                qcode, Array.Empty<AffectedElement>(), location));
        }
    }

    // Synthesised ICAO-format text. A) carries this copy's single location, so split NOTAMs each name their own.
    private static string BuildIcaoMessage(XElement el, string icao)
    {
        var lines = new List<string>();
        var q = el.Element("QLine");
        if (q is not null)
        {
            lines.Add($"Q) {Child(q, "FIR").Trim()}/Q{Child(q, "Code23").Trim()}{Child(q, "Code45").Trim()}/" +
                      $"{Child(q, "Traffic").Trim()}/{Child(q, "Purpose").Trim()}/{Child(q, "Scope").Trim()}/" +
                      $"{Pad3(Child(q, "Lower"))}/{Pad3(Child(q, "Upper"))}/" +
                      $"{Child(el, "Coordinates").Trim()}{Pad3(Child(el, "Radius"))}");
        }
        lines.Add($"A) {icao} B) {Child(el, "StartValidity").Trim()} C) {Child(el, "EndValidity").Trim()}");
        lines.Add("E) " + Child(el, "ItemE")); // verbatim, original newlines kept
        return string.Join("\n", lines);
    }

    private static string? QCode(XElement el)
    {
        var q = el.Element("QLine");
        if (q is null) return null;
        var c23 = Child(q, "Code23").Trim();
        var c45 = Child(q, "Code45").Trim();
        return c23.Length == 0 || c45.Length == 0 ? null : "Q" + c23 + c45;
    }

    private static MapCircle? MapLocation(XElement el)
    {
        var point = IcaoCoordinates.Parse(Child(el, "Coordinates"));
        if (point is null) return null;
        double radius = double.TryParse(Child(el, "Radius").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 0;
        return new MapCircle(point.Value.Lat, point.Value.Lon, radius);
    }

    // Validity is YYMMDDHHMM in UTC. The two-digit year is read as 2000 + YY.
    private static bool TryParseValidity(string text, out DateTimeOffset value)
    {
        value = default;
        if (!DateTime.TryParseExact("20" + text, "yyyyMMddHHmm", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)) return false;
        value = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
        return true;
    }

    private static string Pad3(string text) => text.Trim().PadLeft(3, '0');

    private static string Child(XElement parent, string name) => parent.Element(name)?.Value ?? "";
}
