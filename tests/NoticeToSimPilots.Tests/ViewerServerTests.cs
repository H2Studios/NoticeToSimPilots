// Tests for the localhost viewer: routes, JSON shape, headers, method and path handling, lifecycle.
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NoticeToSimPilots.App.Viewer;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Tests;

public sealed class ViewerServerTests
{
    private const string Banner = "Not for real-world navigation. Information may be incomplete or wrong. Consult official NOTAM sources and your own briefing before flight.";

    private static StatusSnapshot Snapshot()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2099, 12, 31, 23, 59, 0, TimeSpan.Zero);
        var crane = new ClassifiedNotam(
            new Notam("n-crane", "A4013/26", "EGLL", "LIT CRANE OPR", null, start, end, false, false, "QOBCE",
                Array.Empty<AffectedElement>(), new MapCircle(51.4625, -0.46111, 0.05)),
            NotamKind.Obstacle, null, new ObstacleInfo(51.4625, -0.46111, 92, true), PlaceStatus.Placeable,
            "Crane placed");
        var taxiway = new ClassifiedNotam(
            new Notam("n-taxi", "A4014/26", "EGLL", "TWY A NORTH CLSD.", null, start, end, false, false, "QMXLC",
                Array.Empty<AffectedElement>(), null),
            NotamKind.TaxiwayClosed, null, null, PlaceStatus.ListOnly, "Taxiway closures are listed only in this version");
        return new StatusSnapshot(new AircraftPosition(51.47, -0.46, 90), new[] { "EGLL" }, "fixture",
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), 1, "Test warning",
            new[] { new NotamView(crane, true, null), new NotamView(taxiway, false, null) });
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string url) =>
        await client.SendAsync(new HttpRequestMessage(method, url));

    [Fact]
    public async Task Status_endpoint_returns_the_documented_fields()
    {
        int port = FreePort();
        using var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();

        using var response = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/api/status");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(51.47, root.GetProperty("aircraft").GetProperty("lat").GetDouble());
        Assert.Equal(-0.46, root.GetProperty("aircraft").GetProperty("lon").GetDouble());
        Assert.Equal(90, root.GetProperty("aircraft").GetProperty("headingTrue").GetDouble());
        Assert.Equal("EGLL", root.GetProperty("airports")[0].GetString());
        Assert.Equal("fixture", root.GetProperty("provider").GetString());
        Assert.Equal("2026-01-02T03:04:05+00:00", root.GetProperty("lastFetch").GetString());
        Assert.Equal(1, root.GetProperty("liveObjects").GetInt32());
        Assert.Equal("Test warning", root.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task Status_endpoint_gives_null_aircraft_when_there_is_no_position()
    {
        int port = FreePort();
        var empty = new StatusSnapshot(null, Array.Empty<string>(), "fixture", null, 0, null, Array.Empty<NotamView>());
        using var server = new ViewerServer(() => empty, port);
        server.Start();
        using var client = new HttpClient();

        using var response = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/api/status");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("aircraft").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("lastFetch").ValueKind);
    }

    [Fact]
    public async Task Notams_endpoint_returns_one_object_per_notam()
    {
        int port = FreePort();
        using var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();

        using var response = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/api/notams");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var list = json.RootElement;

        Assert.Equal(2, list.GetArrayLength());

        var crane = list[0];
        Assert.Equal("n-crane", crane.GetProperty("id").GetString());
        Assert.Equal("A4013/26", crane.GetProperty("number").GetString());
        Assert.Equal("EGLL", crane.GetProperty("icao").GetString());
        Assert.Equal("obstacle", crane.GetProperty("kind").GetString());
        Assert.Equal("placeable", crane.GetProperty("status").GetString());
        Assert.Equal("Crane placed", crane.GetProperty("reason").GetString());
        Assert.True(crane.GetProperty("inSim").GetBoolean());
        Assert.Equal(JsonValueKind.Null, crane.GetProperty("spawnError").ValueKind);
        Assert.False(crane.GetProperty("isPermanent").GetBoolean());
        Assert.False(crane.GetProperty("isEstimated").GetBoolean());
        Assert.Equal("QOBCE", crane.GetProperty("qcode").GetString());
        Assert.Equal("LIT CRANE OPR", crane.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Null, crane.GetProperty("runwayId").ValueKind);
        var obstacle = crane.GetProperty("obstacle");
        Assert.Equal(51.4625, obstacle.GetProperty("lat").GetDouble());
        Assert.Equal(-0.46111, obstacle.GetProperty("lon").GetDouble());
        Assert.Equal(92, obstacle.GetProperty("heightFt").GetDouble());
        Assert.True(obstacle.GetProperty("lit").GetBoolean());

        var taxiway = list[1];
        Assert.Equal("taxiwayClosed", taxiway.GetProperty("kind").GetString());
        Assert.Equal("listOnly", taxiway.GetProperty("status").GetString());
        Assert.False(taxiway.GetProperty("inSim").GetBoolean());
        Assert.Equal(JsonValueKind.Null, taxiway.GetProperty("obstacle").ValueKind);
    }

    [Fact]
    public async Task Root_and_index_return_the_page_with_the_banner()
    {
        int port = FreePort();
        using var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();

        using var root = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/");
        using var index = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/index.html");
        var html = await root.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, root.StatusCode);
        Assert.Equal("text/html", root.Content.Headers.ContentType!.MediaType);
        Assert.Contains(Banner, html);
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
    }

    [Fact]
    public async Task Unknown_path_returns_404_json()
    {
        int port = FreePort();
        using var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();

        using var response = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/secret.txt");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("{\"error\":\"not found\"}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Post_returns_405()
    {
        int port = FreePort();
        using var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();

        using var response = await client.PostAsync($"http://127.0.0.1:{port}/api/status", new StringContent("x"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task Options_returns_204()
    {
        int port = FreePort();
        using var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();

        using var response = await Send(client, HttpMethod.Options, $"http://127.0.0.1:{port}/api/status");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Every_response_carries_the_cors_and_security_headers()
    {
        int port = FreePort();
        using var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();

        using var response = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/api/notams");
        using var missing = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/nope");

        foreach (var r in new[] { response, missing })
        {
            Assert.Equal("*", r.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("no-store", r.Headers.GetValues("Cache-Control").Single());
        }
    }

    [Fact]
    public async Task Requests_fail_after_dispose()
    {
        int port = FreePort();
        var server = new ViewerServer(Snapshot, port);
        server.Start();
        using var client = new HttpClient();
        using (var ok = await Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/api/status"))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        server.Dispose();

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => Send(client, HttpMethod.Get, $"http://127.0.0.1:{port}/api/status"));
    }

    [Fact]
    public void Second_server_on_the_same_port_throws_invalid_operation()
    {
        int port = FreePort();
        using var first = new ViewerServer(Snapshot, port);
        first.Start();
        using var second = new ViewerServer(Snapshot, port);

        var ex = Assert.Throws<InvalidOperationException>(() => second.Start());

        Assert.Contains(port.ToString(), ex.Message);
    }
}
