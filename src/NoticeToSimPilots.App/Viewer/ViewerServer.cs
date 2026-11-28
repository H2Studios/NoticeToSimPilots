// HttpListener on localhost only: the embedded page plus two JSON endpoints. No file serving, so no path traversal.
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.App.Viewer;

public sealed class ViewerServer : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly Func<StatusSnapshot> _getSnapshot;
    private readonly int _port;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private byte[] _page = Array.Empty<byte>();
    private bool _disposed;

    public ViewerServer(Func<StatusSnapshot> getSnapshot, int port)
    {
        ArgumentNullException.ThrowIfNull(getSnapshot);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port), "Port must be 1 to 65535.");
        _getSnapshot = getSnapshot;
        _port = port;
    }

    public void Start()
    {
        _page = LoadPage();
        _listener.Prefixes.Add($"http://localhost:{_port}/");
        _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
        try
        {
            _listener.Start();
        }
        catch (HttpListenerException ex)
        {
            throw new InvalidOperationException(
                $"Could not start the viewer on port {_port}: the port is already in use or not permitted ({ex.Message}). Choose another port with --port.", ex);
        }
        _ = AcceptLoopAsync(_cts.Token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        if (_listener.IsListening) _listener.Stop();
        _listener.Close();
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception) when (!_listener.IsListening || ct.IsCancellationRequested)
            {
                return; // stopped by Dispose
            }
            catch (Exception ex)
            {
                Log.Warn($"Viewer accept failed: {ex.Message}");
                await Task.Delay(100, CancellationToken.None);
                continue;
            }
            _ = Task.Run(() => Handle(context));
        }
    }

    private void Handle(HttpListenerContext context)
    {
        var res = context.Response;
        try
        {
            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Cache-Control"] = "no-store";
            res.Headers["X-Content-Type-Options"] = "nosniff";

            string method = context.Request.HttpMethod;
            if (method == "OPTIONS")
            {
                Send(res, 204, null, null);
            }
            else if (method != "GET")
            {
                res.Headers["Allow"] = "GET, OPTIONS";
                SendJson(res, 405, new { error = "method not allowed" });
            }
            else
            {
                Route(context.Request.Url?.AbsolutePath ?? "/", res);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Viewer request failed: {ex.GetType().Name}: {ex.Message}");
            try { SendJson(res, 500, new { error = "internal error" }); } catch (Exception) { /* response already started */ }
        }
        finally
        {
            try { res.Close(); } catch (Exception) { /* client went away */ }
        }
    }

    private void Route(string path, HttpListenerResponse res)
    {
        switch (path)
        {
            case "/":
            case "/index.html":
                Send(res, 200, "text/html; charset=utf-8", _page);
                break;
            case "/api/status":
                SendJson(res, 200, ViewerDto.Status(_getSnapshot()));
                break;
            case "/api/notams":
                SendJson(res, 200, _getSnapshot().Notams.Select(ViewerDto.Notam).ToList());
                break;
            default:
                SendJson(res, 404, new { error = "not found" });
                break;
        }
    }

    private static void Send(HttpListenerResponse res, int status, string? contentType, byte[]? body)
    {
        body ??= Array.Empty<byte>();
        res.StatusCode = status;
        if (contentType is not null) res.ContentType = contentType;
        res.ContentLength64 = body.Length;
        if (body.Length > 0) res.OutputStream.Write(body, 0, body.Length);
    }

    private static void SendJson(HttpListenerResponse res, int status, object body) =>
        Send(res, status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions));

    private static byte[] LoadPage()
    {
        using var stream = typeof(ViewerServer).Assembly.GetManifestResourceStream("index.html")
            ?? throw new InvalidOperationException("The embedded viewer page (index.html) is missing from the build.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}

// Wire shapes for the JSON endpoints. Property names become camelCase; enums become camelCase strings.
public static class ViewerDto
{
    public sealed record AircraftDto(double Lat, double Lon, double HeadingTrue);
    public sealed record StatusDto(AircraftDto? Aircraft, IReadOnlyList<string> Airports, string Provider,
        DateTimeOffset? LastFetch, int LiveObjects, string? Warning);
    public sealed record ObstacleDto(double Lat, double Lon, double? HeightFt, bool? Lit);
    public sealed record NotamDto(string Id, string Number, string Icao, NotamKind Kind, PlaceStatus Status,
        string Reason, bool InSim, string? SpawnError, DateTimeOffset StartsAt, DateTimeOffset? EndsAt,
        bool IsPermanent, bool IsEstimated, string? Qcode, string Message, string? RunwayId, ObstacleDto? Obstacle);

    public static StatusDto Status(StatusSnapshot s) => new(
        s.Aircraft is { } a ? new AircraftDto(a.Lat, a.Lon, a.HeadingTrue) : null,
        s.Airports, s.Provider, s.LastFetch, s.LiveObjects, s.Warning);

    public static NotamDto Notam(NotamView v)
    {
        var n = v.Item.Notam;
        var o = v.Item.Obstacle;
        return new NotamDto(n.Id, n.Number, n.Icao, v.Item.Kind, v.Item.Status, v.Item.Reason, v.InSim, v.SpawnError,
            n.StartsAt, n.EndsAt, n.IsPermanent, n.IsEstimated, n.Qcode, n.Message, v.Item.RunwayId,
            o is null ? null : new ObstacleDto(o.Lat, o.Lon, o.HeightFt, o.Lit));
    }
}
