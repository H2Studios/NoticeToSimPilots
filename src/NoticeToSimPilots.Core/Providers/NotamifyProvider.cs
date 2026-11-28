// Live Notamify V2 provider: batched GET, bearer key from NOTAMIFY_API_KEY, typed ProviderException mapping.
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Core.Providers;

public sealed class NotamifyProvider : INotamProvider
{
    private const int LocationsPerRequest = 5;
    private const int PerPage = 30;
    private const int MaxPages = 20;
    private const int RequestsPerWindow = 20;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    private static readonly Regex ValidIcao = new("^[A-Z0-9]{3,4}$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly Uri _baseUri;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Queue<DateTimeOffset> _sent = new(); // send times of requests inside the rolling window

    public NotamifyProvider(HttpClient http, string apiKey, string baseUrl = "https://api.notamify.com/api/v2/",
                            Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("Notamify API key is required.", nameof(apiKey));
        _baseUri = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
        if (_baseUri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("Notamify base URL must be HTTPS.", nameof(baseUrl));
        _http = http;
        _apiKey = apiKey;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
    }

    public string Name => "notamify";

    public async Task<IReadOnlyList<Notam>> FetchAsync(IReadOnlyList<string> icaos, CancellationToken ct)
    {
        // Codes go into the URL, so anything outside ^[A-Z0-9]{3,4}$ is dropped here.
        var codes = icaos.Select(i => (i ?? "").Trim().ToUpperInvariant())
            .Where(i => ValidIcao.IsMatch(i)).Distinct().ToList();
        var result = new List<Notam>();
        foreach (var chunk in codes.Chunk(LocationsPerRequest))
            result.AddRange(await FetchChunkAsync(chunk, ct));
        return result;
    }

    private async Task<List<Notam>> FetchChunkAsync(IReadOnlyList<string> chunk, CancellationToken ct)
    {
        var query = string.Join("&", chunk.Select(c => "location=" + c));
        var list = new List<Notam>();
        for (var page = 1; ; page++)
        {
            var res = await FetchPageAsync(query, page, ct);
            if (res is null) break; // 404: no NOTAMs for this chunk
            list.AddRange(res.Value.Notams);
            var perPage = res.Value.PerPage > 0 ? res.Value.PerPage : PerPage;
            if (page * perPage >= res.Value.TotalCount) break;
            if (page == MaxPages)
            {
                Log.Warn($"Notamify page limit ({MaxPages}) reached for {query}; results are incomplete.");
                break;
            }
        }
        return list;
    }

    private async Task<(IReadOnlyList<Notam> Notams, int TotalCount, int PerPage)?> FetchPageAsync(string query, int page, CancellationToken ct)
    {
        await AwaitRateSlotAsync(ct);
        var uri = new Uri(_baseUri, $"notams?{query}&page={page}&per_page={PerPage}");
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);

        HttpStatusCode status;
        string body;
        try
        {
            using var res = await _http.SendAsync(req, ct);
            status = res.StatusCode;
            body = await res.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"Notamify request failed: {ex.Message}", null, ex);
        }

        if (status == HttpStatusCode.NotFound) return null;
        if ((int)status < 200 || (int)status > 299)
            throw new ProviderException($"Notamify HTTP {(int)status}: {ErrorText(body)}", (int)status);

        try
        {
            var parsed = NotamifyJson.ParsePage(body);
            return (parsed.Notams, parsed.TotalCount, parsed.PerPage);
        }
        catch (JsonException ex)
        {
            throw new ProviderException("Notamify returned an unreadable response.", (int)status, ex);
        }
    }

    // Sliding window: at most RequestsPerWindow sends per Window. When full, wait for the oldest send to expire.
    private async Task AwaitRateSlotAsync(CancellationToken ct)
    {
        var now = _now();
        while (_sent.Count > 0 && now - _sent.Peek() >= Window) _sent.Dequeue();
        if (_sent.Count >= RequestsPerWindow)
        {
            await _delay(Window - (now - _sent.Peek()), ct);
            _sent.Dequeue(); // the oldest send has expired once the wait is over
            now = _now();
        }
        _sent.Enqueue(now);
    }

    // Prefers the {"message"} shape, then {"error"}, then {"detail"} (NOTAC); falls back to the raw body. Shared with NotacProvider.
    internal static string ErrorText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in new[] { "message", "error", "detail" })
                    if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString()!;
            }
        }
        catch (JsonException)
        {
            // not JSON: use the raw text below
        }
        if (string.IsNullOrWhiteSpace(body)) return "no details";
        return body.Length > 200 ? body[..200] : body;
    }
}
