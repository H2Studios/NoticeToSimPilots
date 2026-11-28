// Tests for the NotamifyProvider component, using a stub HttpMessageHandler (no network).
using System.Net;
using System.Text.RegularExpressions;
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Tests;

public sealed class NotamifyProviderTests
{
    private const string Base = "https://api.notamify.com/api/v2/";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<string, (HttpStatusCode Status, string Body)> _respond;
        public List<string> Uris { get; } = new();
        public List<string?> Auth { get; } = new();

        public StubHandler(Func<string, (HttpStatusCode, string)> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!.ToString();
            Uris.Add(uri);
            Auth.Add(request.Headers.Authorization?.ToString());
            var (status, body) = _respond(uri);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static StubHandler Fixed(HttpStatusCode status, string body) => new(_ => (status, body));

    private static HttpClient Client(HttpMessageHandler h) => new(h);

    private static string Empty() => """{"notams":[],"total_count":0,"page":1,"per_page":30}""";

    // One NOTAM per requested ICAO, on the given page.
    private static string Page(int page, int total, string icao) =>
        $$"""{"notams":[{"id":"{{Guid.NewGuid()}}","notam_number":"A{{page}}/26","location":"{{icao}}","icao_code":"{{icao}}","starts_at":"2026-01-01T00:00:00Z","ends_at":"2099-01-01T00:00:00Z","is_permanent":false,"is_estimated":false,"message":"TEST"}],"total_count":{{total}},"page":{{page}},"per_page":30}""";

    [Fact]
    public async Task Request_uri_and_auth_header_are_exact()
    {
        var handler = Fixed(HttpStatusCode.OK, Empty());
        var provider = new NotamifyProvider(Client(handler), "test-key");

        await provider.FetchAsync(new[] { "EGLL", "EGKK" }, CancellationToken.None);

        Assert.Equal(Base + "notams?location=EGLL&location=EGKK&page=1&per_page=30", Assert.Single(handler.Uris));
        Assert.Equal("Bearer test-key", Assert.Single(handler.Auth));
    }

    [Fact]
    public async Task Six_icaos_make_two_requests_of_five_then_one()
    {
        var handler = Fixed(HttpStatusCode.OK, Empty());
        var provider = new NotamifyProvider(Client(handler), "k");

        await provider.FetchAsync(new[] { "EGLL", "EGKK", "EGCC", "EGNX", "EGPH", "EGGW" }, CancellationToken.None);

        Assert.Equal(2, handler.Uris.Count);
        Assert.Equal(5, Regex.Count(handler.Uris[0], "location="));
        Assert.Equal(1, Regex.Count(handler.Uris[1], "location="));
        Assert.EndsWith("notams?location=EGGW&page=1&per_page=30", handler.Uris[1]);
    }

    [Fact]
    public async Task Pagination_requests_page_two_and_concatenates_results()
    {
        var handler = new StubHandler(uri => Regex.IsMatch(uri, "page=2&")
            ? (HttpStatusCode.OK, Page(2, 31, "EGKK"))
            : (HttpStatusCode.OK, Page(1, 31, "EGLL")));
        var provider = new NotamifyProvider(Client(handler), "k");

        var result = await provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None);

        Assert.Equal(2, handler.Uris.Count);
        Assert.EndsWith("&page=2&per_page=30", handler.Uris[1]);
        Assert.Equal(2, result.Count);
        Assert.Equal("EGLL", result[0].Icao);
        Assert.Equal("EGKK", result[1].Icao);
    }

    [Fact]
    public async Task Lower_case_and_duplicate_icaos_are_normalised()
    {
        var handler = Fixed(HttpStatusCode.OK, Empty());
        var provider = new NotamifyProvider(Client(handler), "k");

        await provider.FetchAsync(new[] { "egll", " EGLL ", "", "egkk", "EGKK" }, CancellationToken.None);

        Assert.Equal(Base + "notams?location=EGLL&location=EGKK&page=1&per_page=30", Assert.Single(handler.Uris));
    }

    [Fact]
    public async Task Unauthorised_maps_to_provider_exception_with_status_and_message()
    {
        var provider = new NotamifyProvider(Client(Fixed(HttpStatusCode.Unauthorized,
            """{"status":"error","message":"Invalid or missing API key."}""")), "k");

        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None));

        Assert.Equal(401, ex.StatusCode);
        Assert.Contains("Invalid or missing API key", ex.Message);
    }

    [Fact]
    public async Task Rate_limited_maps_to_provider_exception_429()
    {
        var provider = new NotamifyProvider(Client(Fixed((HttpStatusCode)429, """{"error":"rate limited"}""")), "k");

        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None));

        Assert.Equal(429, ex.StatusCode);
        Assert.Contains("rate limited", ex.Message);
    }

    [Fact]
    public async Task Not_found_returns_empty_without_exception()
    {
        var provider = new NotamifyProvider(Client(Fixed(HttpStatusCode.NotFound, """{"error":"unknown location"}""")), "k");

        var result = await provider.FetchAsync(new[] { "ZZZZ" }, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public void Blank_api_key_throws_argument_exception()
    {
        Assert.Throws<ArgumentException>(() => new NotamifyProvider(Client(Fixed(HttpStatusCode.OK, Empty())), "  "));
    }

    [Fact]
    public async Task Rate_limiter_waits_on_the_21st_request_only()
    {
        // 1000 NOTAMs per chunk means every chunk pages to the 20-page cap, so 21+ requests go out.
        var handler = new StubHandler(uri =>
            (HttpStatusCode.OK, Page(int.Parse(Regex.Match(uri, @"page=(\d+)").Groups[1].Value), 1000, "EGLL")));
        var delays = new List<int>();
        var fixedNow = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Task Delay(TimeSpan _, CancellationToken __)
        {
            delays.Add(handler.Uris.Count); // requests already sent when the wait happened
            return Task.CompletedTask;
        }
        var provider = new NotamifyProvider(Client(handler), "k", now: () => fixedNow, delay: Delay);

        await provider.FetchAsync(new[] { "EGLL", "EGKK", "EGGW", "EGCC", "EGPH", "EGNX" }, CancellationToken.None);

        Assert.NotEmpty(delays);
        Assert.Equal(20, delays[0]); // the 21st request is the first to wait
    }
}
