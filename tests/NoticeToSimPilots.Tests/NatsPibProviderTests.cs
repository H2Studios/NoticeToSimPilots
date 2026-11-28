// Tests for the NatsPibProvider component: parsing the fixture, and FetchAsync with a stub HttpMessageHandler (no network).
using System.Net;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Tests;

public sealed class NatsPibProviderTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public List<string> Uris { get; } = new();
        public List<string> UserAgents { get; } = new();

        public StubHandler(HttpStatusCode status, string body) { _status = status; _body = body; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uris.Add(request.RequestUri!.ToString());
            UserAgents.Add(request.Headers.UserAgent.ToString());
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
        }
    }

    // Walks up from the test binary until a folder named "fixtures" holds the PIB sample.
    private static string FixtureXml()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "fixtures", "nats-pib-sample.xml");
            if (File.Exists(candidate)) return File.ReadAllText(candidate);
        }
        throw new InvalidOperationException("fixtures/nats-pib-sample.xml not found above " + AppContext.BaseDirectory);
    }

    private static IReadOnlyList<Notam> Fixture() => NatsPibProvider.ParseFeed(FixtureXml());

    private static Notam ByNumber(string number) => Fixture().Single(n => n.Number == number);

    // Minimal one-NOTAM feed for the EndValidity cases the real sample does not contain.
    private static string InlineFeed(string endValidity) =>
        "<Pib><FIRSection><ADSection><NotamList><Notam>" +
        "<NOF>EGGN</NOF><Series>A</Series><Number>1</Number><Year>26</Year><Type>N</Type>" +
        "<ItemA>EGLL</ItemA><StartValidity>2609222130</StartValidity>" +
        $"<EndValidity>{endValidity}</EndValidity><ItemE>TEST</ItemE>" +
        "</Notam></NotamList></ADSection></FIRSection></Pib>";

    [Fact]
    public void Cancellation_notam_is_skipped()
    {
        var all = Fixture();

        Assert.DoesNotContain(all, n => n.Number == "A3734/26");
        Assert.Equal(all.Count, all.Select(n => n.Id).Distinct().Count());
    }

    [Fact]
    public void Lit_crane_maps_to_notam_fields()
    {
        var crane = ByNumber("A3733/26");

        Assert.Equal("EGGN-A3733/26", crane.Id);
        Assert.Equal("EGLL", crane.Icao);
        Assert.Equal("QOBCE", crane.Qcode);
        Assert.Equal(new DateTimeOffset(2026, 9, 22, 21, 30, 0, TimeSpan.Zero), crane.StartsAt);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 4, 30, 0, TimeSpan.Zero), crane.EndsAt);
        Assert.False(crane.IsPermanent);
        Assert.False(crane.IsEstimated);
        Assert.Empty(crane.Affected);
        Assert.NotNull(crane.Location);
        Assert.Equal(51.46667, crane.Location!.Lat, 5);
        Assert.Equal(-0.46667, crane.Location.Lon, 5);
        Assert.Equal(1, crane.Location.RadiusNm);
    }

    [Fact]
    public void Lit_crane_message_is_one_line_and_icao_message_keeps_multiline_item_e()
    {
        var crane = ByNumber("A3733/26");

        Assert.Contains("LIT CRANE", crane.Message);
        Assert.DoesNotContain('\n', crane.Message);
        Assert.DoesNotContain('\r', crane.Message);
        Assert.StartsWith("Q) EGTT/QOBCE/IV/M/AE/000/002/5128N00028W001", crane.IcaoMessage);
        Assert.Contains("OPR WI AREA BOUNDED BY:\n512745N 0002740W", crane.IcaoMessage);
    }

    [Fact]
    public void Taxiway_notam_message_is_collapsed()
    {
        var taxiway = ByNumber("A3781/26");

        Assert.Equal("TWY A NORTH CLSD BTN TWY C AND TWY E.", taxiway.Message);
    }

    [Fact]
    public void Runway_closure_at_EGLL_and_EGKK_is_parsed()
    {
        Assert.StartsWith("RWY 09L/27R AND RWY 09R/27L CLSD.", ByNumber("A4528/26").Message);
        var egkk = Fixture().Single(n => n.Number == "A4690/26");
        Assert.Equal("EGKK", egkk.Icao);
        Assert.StartsWith("RWY 08R/26L CLSD.", egkk.Message);
    }

    [Fact]
    public void Perm_end_validity_sets_IsPermanent_and_no_EndsAt()
    {
        var perm = ByNumber("C7745/26");

        Assert.Equal("EGNH", perm.Icao);
        Assert.True(perm.IsPermanent);
        Assert.Null(perm.EndsAt);
        Assert.False(perm.IsEstimated);
    }

    [Fact]
    public void Est_suffix_sets_IsEstimated_and_is_stripped_before_parsing()
    {
        var notam = NatsPibProvider.ParseFeed(InlineFeed("2612180430EST")).Single();

        Assert.True(notam.IsEstimated);
        Assert.False(notam.IsPermanent);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 4, 30, 0, TimeSpan.Zero), notam.EndsAt);
    }

    [Fact]
    public void Multi_location_item_a_makes_one_notam_per_location()
    {
        var pair = Fixture().Where(n => n.Number == "A9001/26").ToList();

        Assert.Equal(2, pair.Count);
        Assert.Equal(new[] { "EGKK", "EGLL" }, pair.Select(n => n.Icao).OrderBy(i => i, StringComparer.Ordinal));
        Assert.Equal(new[] { "EGGN-A9001/26:EGKK", "EGGN-A9001/26:EGLL" }, pair.Select(n => n.Id).OrderBy(i => i, StringComparer.Ordinal));
        Assert.All(pair, n => Assert.Equal("HAND-WRITTEN TEST TEXT SPANS TWO LINES", n.Message));
        Assert.Contains(pair, n => n.IcaoMessage!.Contains("\nA) EGKK B) "));
    }

    [Fact]
    public async Task FetchAsync_returns_only_requested_icao_and_sends_user_agent()
    {
        var handler = new StubHandler(HttpStatusCode.OK, FixtureXml());
        var provider = new NatsPibProvider(new HttpClient(handler), TimeSpan.FromMinutes(10));

        var result = await provider.FetchAsync(new[] { "egll" }, CancellationToken.None);

        Assert.Equal(4, result.Count); // A3733, A3781, A4528 and the EGLL copy of A9001
        Assert.All(result, n => Assert.Equal("EGLL", n.Icao));
        Assert.Equal(NatsPibProvider.DefaultUrl, handler.Uris.Single());
        Assert.Equal("NoticeToSimPilots-dev", handler.UserAgents.Single());
    }

    [Fact]
    public async Task Two_fetches_inside_the_ttl_make_one_request()
    {
        var handler = new StubHandler(HttpStatusCode.OK, FixtureXml());
        var start = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var now = start;
        var provider = new NatsPibProvider(new HttpClient(handler), TimeSpan.FromMinutes(10), () => now);

        await provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None);
        now = start.AddMinutes(5);
        await provider.FetchAsync(new[] { "EGKK" }, CancellationToken.None);

        Assert.Single(handler.Uris);
    }

    [Fact]
    public async Task Fetch_after_the_ttl_makes_a_second_request()
    {
        var handler = new StubHandler(HttpStatusCode.OK, FixtureXml());
        var start = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        var now = start;
        var provider = new NatsPibProvider(new HttpClient(handler), TimeSpan.FromMinutes(10), () => now);

        await provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None);
        now = start.AddMinutes(11);
        await provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None);

        Assert.Equal(2, handler.Uris.Count);
    }

    [Fact]
    public async Task Concurrent_fetches_share_one_request()
    {
        var handler = new StubHandler(HttpStatusCode.OK, FixtureXml());
        var provider = new NatsPibProvider(new HttpClient(handler), TimeSpan.FromMinutes(10));

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None)));

        Assert.Single(handler.Uris);
        Assert.All(results, r => Assert.Equal(4, r.Count));
    }

    [Fact]
    public async Task Http_500_throws_provider_exception_with_status_code()
    {
        var provider = new NatsPibProvider(new HttpClient(new StubHandler(HttpStatusCode.InternalServerError, "")), TimeSpan.FromMinutes(10));

        var ex = await Assert.ThrowsAsync<ProviderException>(() => provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None));

        Assert.Equal(500, ex.StatusCode);
    }

    [Fact]
    public void Doctype_in_feed_throws_provider_exception()
    {
        Assert.Throws<ProviderException>(() => NatsPibProvider.ParseFeed("<!DOCTYPE foo [<!ENTITY x \"y\">]><Pib/>"));
    }

    [Fact]
    public void Garbage_text_throws_provider_exception()
    {
        Assert.Throws<ProviderException>(() => NatsPibProvider.ParseFeed("this is not xml at all"));
    }
}
