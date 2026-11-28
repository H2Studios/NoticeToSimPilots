// Tests for the NotacProvider component, using a stub HttpMessageHandler and an in-memory NotamCache (no network).
// The sample rows are the response shapes printed in the NOTAC docs; none comes from the live API.
using System.Net;
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Parsing;
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Tests;

public sealed class NotacProviderTests : IDisposable
{
    private const string Base = "https://notac.aero/api/v1/notam/delta/";
    private static readonly DateTimeOffset T0 = new(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<string, (HttpStatusCode Status, string Body)> _respond;
        public List<string> Uris { get; } = new();
        public List<string?> Auth { get; } = new();

        public StubHandler(Func<string, (HttpStatusCode, string)> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!.AbsoluteUri; // keeps %2B and friends as sent
            Uris.Add(uri);
            Auth.Add(request.Headers.Authorization?.ToString());
            var (status, body) = _respond(uri);
            var res = new HttpResponseMessage(status) { Content = new StringContent(body) };
            res.Headers.Add("X-Credits-Remaining", "9877");
            return Task.FromResult(res);
        }
    }

    private readonly NotamCache _db;
    private DateTimeOffset _now = T0;

    public NotacProviderTests() => _db = new NotamCache(":memory:", () => _now);
    public void Dispose() => _db.Dispose();

    private NotacProvider Provider(HttpMessageHandler h) => new(new HttpClient(h), "lb_test", _db, now: () => _now);
    private static StubHandler Fixed(string body) => new(_ => (HttpStatusCode.OK, body));
    private static Task<IReadOnlyList<Notam>> Fetch(NotacProvider p, params string[] icaos) => p.FetchAsync(icaos, CancellationToken.None);

    // A changed NOTAM: the whole document. Optional parts are what NOTAC sends on a real row.
    private static string Row(string id, string icao = "EGLL", string text = "RWY 09R/27L CLSD DUE WIP", string type = "N",
        string end = "\"2026-09-04T05:00:00Z\"") => $$"""
        {"id":"{{id}}","number":"B1204/26","notam_type":"{{type}}","status":"active","q_code":"QMRLC","location_code":"{{icao}}",
         "location":{"id":1,"code":"{{icao}}","icao_code":"{{icao}}","iata_code":"LHR","name":"Heathrow"},
         "effective_start":"2026-08-30T22:00:00Z","effective_end":{{end}},"text":"{{text}}",
         "raw":"B1204/26 NOTAMN\r Q) EGTT/QMRLC/IV/NBO/A/000/999/5128N00027W005\r A) {{icao}}",
         "category":{"code":"RUNWAY","label":"Runway"},"tags":[{"name":"runway"},{"name":"closure"}],
         "geography":{"coordinates":"5128N00027W","radius":"005","radius_nm":5,"latitude":51.4667,"longitude":-0.45},
         "record_updated_at":"2026-09-01T14:01:12Z","record_archived_at":null,"readings":[]}
        """;

    // A withdrawn NOTAM: slim, with no body to map.
    private static string Withdrawn(string id) => $$"""
        {"id":"{{id}}","number":"A0987/26","location_code":"EGLL","text":"AD AP FUEL NOT AVBL","status":"cancelled",
         "record_updated_at":"2026-09-01T14:02:00Z","record_archived_at":"2026-09-01T14:02:00Z"}
        """;

    private static string Page(string rows, string cursor = "c1", string? next = null)
    {
        var nextJson = next is null ? "null" : "\"" + next + "\"";
        return $$"""{"next":{{nextJson}},"next_cursor":"{{cursor}}","as_of":"2026-09-01T14:07:33Z","results":[{{rows}}]}""";
    }

    [Fact]
    public async Task First_fetch_is_a_full_sync_with_the_exact_uri_and_auth_header()
    {
        var handler = Fixed(Page(Row("a1")));

        var result = await Fetch(Provider(handler), "EGLL");

        Assert.Equal(Base + "?location=EGLL", Assert.Single(handler.Uris));
        Assert.Equal("Bearer lb_test", Assert.Single(handler.Auth));
        var n = Assert.Single(result);
        Assert.Equal("a1", n.Id);
        Assert.Equal("B1204/26", n.Number);
        Assert.Equal("EGLL", n.Icao);
        Assert.Equal("RWY 09R/27L CLSD DUE WIP", n.Message);
        Assert.Contains("Q) EGTT/QMRLC", n.IcaoMessage);
        Assert.Equal("QMRLC", n.Qcode);
        Assert.Equal(new DateTimeOffset(2026, 8, 30, 22, 0, 0, TimeSpan.Zero), n.StartsAt);
        Assert.Equal(new DateTimeOffset(2026, 9, 4, 5, 0, 0, TimeSpan.Zero), n.EndsAt);
        Assert.False(n.IsPermanent);
        Assert.Equal(new MapCircle(51.4667, -0.45, 5), n.Location);
        Assert.Equal(("c1", T0), _db.DeltaState("EGLL"));
    }

    [Fact]
    public async Task Second_fetch_sends_the_cursor_and_merges_only_the_changes()
    {
        var calls = 0;
        var handler = new StubHandler(_ => (HttpStatusCode.OK, ++calls == 1
            ? Page(Row("a1") + "," + Row("a2"), "c+/1=")
            : Page(Row("a3", text: "RWY 09L CLSD") + "," + Withdrawn("a1"), "c2")));
        var provider = Provider(handler);
        await Fetch(provider, "EGLL");

        var result = await Fetch(provider, "EGLL");

        Assert.Equal(Base + "?location=EGLL&cursor=c%2B%2F1%3D", handler.Uris[1]); // the cursor is escaped
        Assert.Equal(["a2", "a3"], result.Select(n => n.Id).Order());
        Assert.Equal("c2", _db.DeltaState("EGLL")!.Value.Cursor);
    }

    [Fact]
    public async Task A_changed_row_replaces_the_stored_one_and_withdrawal_order_is_last_wins()
    {
        var calls = 0;
        var handler = new StubHandler(_ => (HttpStatusCode.OK, ++calls == 1
            ? Page(Row("a1") + "," + Row("a2"))
            : Page(Row("a1", text: "REVISED") + "," + Withdrawn("a2") + "," + Row("a2", text: "REINSTATED") + "," + Row("a3") + "," + Withdrawn("a3"), "c2")));
        var provider = Provider(handler);
        await Fetch(provider, "EGLL");

        var result = await Fetch(provider, "EGLL");

        Assert.Equal(["REINSTATED", "REVISED"], result.Select(n => n.Message).Order()); // a3 was added then withdrawn
    }

    [Fact]
    public async Task Airports_on_the_same_cursor_share_one_request_and_rows_go_to_their_own_airport()
    {
        var handler = Fixed(Page(Row("a1") + "," + Row("b1", "EGKK")));
        var provider = Provider(handler);

        await Fetch(provider, "egll", " EGLL ", "", "bad code!", "egkk", "EGKK");
        Assert.Equal(Base + "?location=EGLL,EGKK", Assert.Single(handler.Uris));
        Assert.Equal("a1", Assert.Single(_db.DeltaLoad("EGLL")).Id);
        Assert.Equal("b1", Assert.Single(_db.DeltaLoad("EGKK")).Id);

        await Fetch(provider, "EGLL", "EGKK"); // both now sit on c1: still one request, and it carries that cursor
        Assert.Equal(Base + "?location=EGLL,EGKK&cursor=c1", handler.Uris[1]);
        Assert.Equal(2, handler.Uris.Count);
    }

    [Fact]
    public async Task Different_cursors_are_separate_requests_and_then_merge_onto_the_first_cursor()
    {
        var handler = new StubHandler(uri => (HttpStatusCode.OK, uri.Contains("EGKK") ? Page("", "ckk") : Page("", "cll")));
        var provider = Provider(handler);
        await Fetch(provider, "EGLL"); // EGLL on cll
        await Fetch(provider, "EGKK"); // EGKK on ckk
        handler.Uris.Clear();

        await Fetch(provider, "EGKK", "EGLL");

        Assert.Equal(2, handler.Uris.Count); // one cursor each this time
        Assert.Equal(Base + "?location=EGKK&cursor=ckk", handler.Uris[0]);
        Assert.Equal(Base + "?location=EGLL&cursor=cll", handler.Uris[1]);
        Assert.Equal("ckk", _db.DeltaState("EGKK")!.Value.Cursor); // the first finished group's cursor is shared
        Assert.Equal("ckk", _db.DeltaState("EGLL")!.Value.Cursor);
        handler.Uris.Clear();

        await Fetch(provider, "EGKK", "EGLL");

        Assert.Equal(Base + "?location=EGKK,EGLL&cursor=ckk", Assert.Single(handler.Uris));
    }

    [Fact]
    public async Task A_full_sync_is_redone_after_a_day_and_drops_rows_that_are_gone()
    {
        var calls = 0;
        var handler = new StubHandler(_ => (HttpStatusCode.OK, ++calls == 1 ? Page(Row("a1") + "," + Row("a2")) : Page(Row("a2"), "c9")));
        var provider = Provider(handler);
        await Fetch(provider, "EGLL");
        _now = T0.AddHours(23);
        await Fetch(provider, "EGLL");
        Assert.EndsWith("&cursor=c1", handler.Uris[1]); // still a delta call inside the day

        _now = T0.AddHours(25);
        var result = await Fetch(provider, "EGLL");

        Assert.Equal(Base + "?location=EGLL", handler.Uris[2]); // no cursor: a full sync again
        Assert.Equal("a2", Assert.Single(result).Id); // a1 no longer matches, so the full sync dropped it
        Assert.Equal(("c9", T0.AddHours(25)), _db.DeltaState("EGLL"));
    }

    [Fact]
    public async Task Pages_are_followed_until_next_is_null_and_the_last_cursor_is_kept()
    {
        var handler = new StubHandler(uri => uri.EndsWith("?location=EGLL")
            ? (HttpStatusCode.OK, Page(Row("a1"), "mid", Base + "?location=EGLL&cursor=mid"))
            : (HttpStatusCode.OK, Page(Row("a2"), "end")));

        var result = await Fetch(Provider(handler), "EGLL");

        Assert.Equal([Base + "?location=EGLL", Base + "?location=EGLL&cursor=mid"], handler.Uris);
        Assert.Equal(2, result.Count);
        Assert.Equal("end", _db.DeltaState("EGLL")!.Value.Cursor);
    }

    [Fact]
    public async Task A_relative_next_link_is_resolved_against_the_base_url()
    {
        var handler = new StubHandler(uri => uri.EndsWith("?location=EGLL")
            ? (HttpStatusCode.OK, Page(Row("a1"), "mid", "/api/v1/notam/delta/?location=EGLL&cursor=mid"))
            : (HttpStatusCode.OK, Page(Row("a2"), "end")));

        await Fetch(Provider(handler), "EGLL");

        Assert.Equal(Base + "?location=EGLL&cursor=mid", handler.Uris[1]);
    }

    [Fact]
    public async Task A_next_link_to_another_host_is_refused_and_nothing_is_stored()
    {
        var handler = Fixed(Page(Row("a1"), "mid", "https://evil.example/notam/delta/?cursor=mid"));

        var ex = await Assert.ThrowsAsync<ProviderException>(() => Fetch(Provider(handler), "EGLL"));

        Assert.Contains("another host", ex.Message);
        Assert.Single(handler.Uris); // the token went to NOTAC only
        Assert.Null(_db.DeltaState("EGLL"));
        Assert.Empty(_db.DeltaLoad("EGLL"));
    }

    [Fact]
    public async Task A_feed_that_never_ends_stops_at_the_page_cap_and_keeps_its_mid_sync_cursor()
    {
        var handler = new StubHandler(uri => (HttpStatusCode.OK, Page(Row(Guid.NewGuid().ToString()), "mid", Base + "?location=EGLL&cursor=mid")));

        var result = await Fetch(Provider(handler), "EGLL");

        Assert.Equal(100, handler.Uris.Count);
        Assert.Equal(100, result.Count);
        Assert.Equal("mid", _db.DeltaState("EGLL")!.Value.Cursor);
    }

    [Fact]
    public async Task A_refused_cursor_falls_back_to_a_full_sync()
    {
        var handler = new StubHandler(uri => uri.Contains("cursor=")
            ? (HttpStatusCode.BadRequest, """{"detail":"Invalid cursor."}""")
            : (HttpStatusCode.OK, Page(Row("a2"), "c5")));
        _db.DeltaApply(["EGLL"], full: true, new Dictionary<string, Notam?> { ["a1"] = null }, "old");

        var result = await Fetch(Provider(handler), "EGLL");

        Assert.Equal([Base + "?location=EGLL&cursor=old", Base + "?location=EGLL"], handler.Uris);
        Assert.Equal("a2", Assert.Single(result).Id);
        Assert.Equal("c5", _db.DeltaState("EGLL")!.Value.Cursor);
    }

    [Theory]
    [InlineData(401, """{"detail":"Token has been revoked.","code":"token_revoked"}""", "Token has been revoked.")]
    [InlineData(402, """{"detail":"Credit allowance exhausted (1,000 of 1,000 used by this account)."}""", "Credit allowance exhausted")]
    [InlineData(429, """{"detail":"Request was throttled.","code":"rate_limited"}""", "Request was throttled.")]
    public async Task Error_statuses_map_to_provider_exception_and_leave_the_mirror_alone(int status, string body, string expected)
    {
        _db.DeltaApply(["EGLL"], full: true, new Dictionary<string, Notam?> { ["a1"] = Existing("a1") }, "keep");
        var handler = new StubHandler(_ => ((HttpStatusCode)status, body));

        var ex = await Assert.ThrowsAsync<ProviderException>(() => Fetch(Provider(handler), "EGLL"));

        Assert.Equal(status, ex.StatusCode);
        Assert.Contains(expected, ex.Message);
        Assert.Single(handler.Uris); // no retry: the cursor was not the problem
        Assert.Equal("keep", _db.DeltaState("EGLL")!.Value.Cursor);
        Assert.Single(_db.DeltaLoad("EGLL"));
    }

    [Fact]
    public async Task Expired_rows_are_not_returned_and_a_missing_end_date_means_permanent()
    {
        var rows = Row("old", end: "\"2026-08-31T00:00:00Z\"") + "," + Row("perm", end: "null");

        var n = Assert.Single(await Fetch(Provider(Fixed(Page(rows))), "EGLL"));

        Assert.Equal("perm", n.Id);
        Assert.True(n.IsPermanent);
        Assert.Null(n.EndsAt);
    }

    [Fact]
    public async Task Cancellation_notices_are_skipped()
    {
        var rows = Row("a1") + "," + Row("c1", type: "C");

        Assert.Equal("a1", Assert.Single(await Fetch(Provider(Fixed(Page(rows))), "EGLL")).Id);
    }

    [Fact]
    public async Task A_row_with_no_airport_code_belongs_to_the_one_airport_asked_for_but_not_to_a_guess_among_several()
    {
        const string bare = """{"id":"x1","number":"1/1","location_code":"DEN","effective_start":"2026-09-01T18:00:00Z","effective_end":null,"text":"X","geography":null}""";

        var n = Assert.Single(await Fetch(Provider(Fixed(Page(bare))), "KDEN"));
        Assert.Equal("KDEN", n.Icao);
        Assert.Null(n.Location);
        Assert.Null(n.IcaoMessage);
        Assert.Null(n.Qcode);

        var two = await Fetch(Provider(Fixed(Page(bare))), "KJFK", "KLAX"); // new airports, one request: cannot tell which, so ignored, not guessed
        Assert.Empty(two);
    }

    [Fact]
    public async Task A_row_without_a_start_date_is_an_unreadable_response_and_nothing_is_stored()
    {
        var row = Row("a1").Replace("\"effective_start\":\"2026-08-30T22:00:00Z\",", "");

        var ex = await Assert.ThrowsAsync<ProviderException>(() => Fetch(Provider(Fixed(Page(row))), "EGLL"));

        Assert.Contains("unreadable", ex.Message);
        Assert.Null(_db.DeltaState("EGLL"));
    }

    [Fact]
    public async Task A_response_without_a_position_is_an_error()
    {
        var ex = await Assert.ThrowsAsync<ProviderException>(() => Fetch(Provider(Fixed("""{"next":null,"results":[]}""")), "EGLL"));

        Assert.Contains("sync position", ex.Message);
    }

    [Fact]
    public void Blank_key_and_non_https_base_url_are_rejected()
    {
        var http = new HttpClient(Fixed(Page("")));
        Assert.Throws<ArgumentException>(() => new NotacProvider(http, "  ", _db));
        Assert.Throws<ArgumentException>(() => new NotacProvider(http, "lb_test", _db, "http://notac.aero/api/v1/"));
    }

    [Fact]
    public async Task Doc_runway_closure_row_classifies_as_a_runway_closure()
    {
        var n = Assert.Single(await Fetch(Provider(Fixed(Page(Row("a1")))), "EGLL"));

        var c = NotamClassifier.Classify(n);

        Assert.Equal(NotamKind.RunwayClosed, c.Kind);
        Assert.Equal("09R/27L", c.RunwayId);
        Assert.Equal(PlaceStatus.Placeable, c.Status);
    }

    private static Notam Existing(string id) => new(id, "A1/26", "EGLL", "X", null, T0.AddDays(-1), null, true, false, null, [], null);
}
