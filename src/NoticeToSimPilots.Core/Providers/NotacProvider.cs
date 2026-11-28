// TEST provider: NOTAC delta feed (docs: https://notac.aero/api/notam-delta/). GET /api/v1/notam/delta/, bearer token
// (lb_ + 40 hex) from NOTAC_API_KEY. The first call for an airport loads what is in force; every later call asks only for
// what changed since the stored cursor. Everything lives in the NotamCache delta mirror, so a restart does not start over.
// Built from the docs and never run against the live API (no token yet). NOTAC's terms for a commercial product are
// unchecked: do not ship this.
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Models;
using static NoticeToSimPilots.Core.Providers.NotamifyJson;

namespace NoticeToSimPilots.Core.Providers;

public sealed class NotacProvider : INotamProvider
{
    private const int MaxPages = 100; // per request series, 3 credits a page
    private static readonly TimeSpan FullSyncEvery = TimeSpan.FromHours(24); // NOTAC advises a slow full reconcile; daily
    private static readonly Regex ValidIcao = new("^[A-Z0-9]{3,4}$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly Uri _baseUri;
    private readonly NotamCache _db;
    private readonly Func<DateTimeOffset> _now;
    private string? _creditsRemaining;

    public NotacProvider(HttpClient http, string apiKey, NotamCache db, string baseUrl = "https://notac.aero/api/v1/",
                         Func<DateTimeOffset>? now = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("NOTAC API key is required.", nameof(apiKey));
        _baseUri = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
        if (_baseUri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("NOTAC base URL must be HTTPS.", nameof(baseUrl));
        _http = http;
        _apiKey = apiKey;
        _db = db;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public string Name => "notac";

    public async Task<IReadOnlyList<Notam>> FetchAsync(IReadOnlyList<string> icaos, CancellationToken ct)
    {
        // Codes go into the URL, so anything outside ^[A-Z0-9]{3,4}$ is dropped here.
        var codes = icaos.Select(i => (i ?? "").Trim().ToUpperInvariant()).Where(i => ValidIcao.IsMatch(i)).Distinct().ToList();
        var now = _now();

        // Airports on the same cursor have the same gap to catch up on, so one request serves them all. Each group that
        // finishes is then stored under the first finished group's cursor: it is the oldest position, so the others only
        // replay a few changes (harmless), and next time all these airports share one cursor and cost one request.
        string? shared = null;
        foreach (var group in codes.GroupBy(c => UsableCursor(c, now)))
        {
            var done = await SyncAsync(group.Key, group.ToList(), shared, ct);
            shared ??= done;
        }

        if (_creditsRemaining is not null) Log.Info($"NOTAC credits remaining: {_creditsRemaining}");
        return codes.SelectMany(_db.DeltaLoad).Where(n => n.EndsAt is null || n.EndsAt > now).ToList();
    }

    // The stored cursor, or null (= full sync) when there is none or the last full sync is a day old.
    private string? UsableCursor(string icao, DateTimeOffset now) =>
        _db.DeltaState(icao) is { } s && now - s.FullSyncAt < FullSyncEvery ? s.Cursor : null;

    // Returns the cursor the group ended on, or null when it stopped early at MaxPages.
    private async Task<string?> SyncAsync(string? cursor, List<string> airports, string? shared, CancellationToken ct)
    {
        try
        {
            return await SyncOnceAsync(cursor, airports, shared, ct);
        }
        // shortcut: a rejected cursor is assumed to answer 400, 404 or 410 (the docs do not say). The fallback costs a full
        // sync, so it is logged; if it shows up on every run, the cursor-sharing assumption is wrong.
        catch (ProviderException ex) when (cursor is not null && ex.StatusCode is 400 or 404 or 410)
        {
            Log.Warn($"NOTAC refused the stored cursor ({ex.Message}); full sync of {string.Join(",", airports)}.");
            return await SyncOnceAsync(null, airports, shared, ct);
        }
    }

    private async Task<string?> SyncOnceAsync(string? cursor, List<string> airports, string? shared, CancellationToken ct)
    {
        var uri = new Uri(_baseUri, "notam/delta/?location=" + string.Join(",", airports)
            + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
        var changes = new Dictionary<string, Notam?>(); // by id, the last change wins; null is a withdrawal
        string? position = null;
        var complete = false;
        for (var page = 1; ; page++)
        {
            var body = await GetAsync(uri, ct);
            string? next, nextCursor;
            try
            {
                (next, nextCursor) = ParsePage(body, airports, changes);
            }
            catch (JsonException ex)
            {
                throw new ProviderException("NOTAC returned an unreadable response.", null, ex);
            }
            position = nextCursor ?? position;
            if (next is null)
            {
                complete = true;
                break;
            }
            if (page == MaxPages)
            {
                Log.Warn($"NOTAC page limit ({MaxPages}) reached for {string.Join(",", airports)}; the sync continues next time.");
                break;
            }
            uri = FollowLink(next);
        }

        if (position is null) throw new ProviderException("NOTAC did not return a sync position.");
        // Stopped early: keep this series' own cursor (it is mid-sync), or the rest of the sync would be skipped.
        _db.DeltaApply(airports, full: cursor is null, changes, complete ? shared ?? position : position);
        return complete ? position : null;
    }

    // Withdrawn rows are slim (id, number, location_code, text, status, timestamps); changed rows are whole documents.
    private static (string? Next, string? NextCursor) ParsePage(string json, List<string> airports, Dictionary<string, Notam?> changes)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var skipped = 0;
        foreach (var e in Items(root, "results"))
        {
            var id = Str(e, "id") ?? throw new JsonException("NOTAM is missing id");
            if (Str(e, "status") == "cancelled" || Str(e, "record_archived_at") is not null)
                changes[id] = null;
            else if (Str(e, "notam_type") == "C")
                continue; // a cancellation notice, not a NOTAM in force
            else if (AirportOf(e, airports) is { } icao)
                changes[id] = MapNotam(e, icao);
            else
                skipped++;
        }
        if (skipped > 0) Log.Warn($"NOTAC sent {skipped} NOTAMs that match none of {string.Join(",", airports)}; ignored.");
        return (Str(root, "next"), Str(root, "next_cursor"));
    }

    // The requested airport a row belongs to. With one airport asked for, every row is that airport's.
    private static string? AirportOf(JsonElement e, List<string> airports)
    {
        foreach (var code in new[] { Str(Prop(e, "location"), "icao_code"), Str(e, "location_code") })
            if (code is not null && airports.FirstOrDefault(a => a.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase)) is { } a)
                return a;
        return airports.Count == 1 ? airports[0] : null;
    }

    // shortcut: Affected stays empty, so runways and taxiways are found by the classifier's text rules (NOTAC gives
    // an element type and ref but no effect); IsEstimated is always false. Upgrade once real rows show what is missed.
    private static Notam MapNotam(JsonElement e, string icao)
    {
        var geo = Prop(e, "geography");
        var lat = Num(geo, "latitude");
        var lon = Num(geo, "longitude");
        var ends = Date(e, "effective_end");
        return new Notam(
            Id: Str(e, "id") ?? "",
            Number: Str(e, "number") ?? "",
            Icao: icao,
            Message: Str(e, "text") ?? "",
            IcaoMessage: Str(e, "raw"),
            StartsAt: Date(e, "effective_start") ?? throw new JsonException("NOTAM is missing effective_start"),
            EndsAt: ends,
            IsPermanent: ends is null, // NOTAC: a permanent NOTAM is "effective_end": null
            IsEstimated: false,
            Qcode: Str(e, "q_code"),
            Affected: [],
            Location: lat is not null && lon is not null ? new MapCircle(lat.Value, lon.Value, Num(geo, "radius_nm") ?? 0) : null);
    }

    // The feed's next link is followed as given, but the token only goes to the configured host.
    private Uri FollowLink(string next)
    {
        if (!Uri.TryCreate(_baseUri, next, out var uri) || uri.Scheme != _baseUri.Scheme
            || uri.Host != _baseUri.Host || uri.Port != _baseUri.Port)
            throw new ProviderException("NOTAC sent a next link to another host; not followed.");
        return uri;
    }

    private async Task<string> GetAsync(Uri uri, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        HttpStatusCode status;
        string body;
        try
        {
            using var res = await _http.SendAsync(req, ct);
            status = res.StatusCode;
            body = await res.Content.ReadAsStringAsync(ct);
            if (res.Headers.TryGetValues("X-Credits-Remaining", out var credits)) _creditsRemaining = credits.FirstOrDefault();
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"NOTAC request failed: {ex.Message}", null, ex);
        }

        // 401 = bad token, 402 = credits used up until the reset, 429 = rate limited: all carry a {"detail"} text.
        if ((int)status < 200 || (int)status > 299)
            throw new ProviderException($"NOTAC HTTP {(int)status}: {NotamifyProvider.ErrorText(body)}", (int)status);
        return body;
    }
}
