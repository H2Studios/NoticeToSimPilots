// Implements IAirportSource from the SimConnect facilities API. One airport-list request gives the nearby search;
// one facility-definition request per airport gives its position and runways. Requests run one at a time.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Threading.Channels;
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Sim.Native;

namespace NoticeToSimPilots.Sim;

public sealed class AirportFacilities : IAirportSource
{
    private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ListRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AirportTimeout = TimeSpan.FromSeconds(5);

    // Field order is the decode order: airport payload is LATITUDE, LONGITUDE, N_RUNWAYS; runway payload is 44 bytes.
    private static readonly string[] FacilityFields =
    {
        "OPEN AIRPORT", "LATITUDE", "LONGITUDE", "N_RUNWAYS",
        "OPEN RUNWAY", "LATITUDE", "LONGITUDE", "HEADING", "LENGTH", "WIDTH",
        "PRIMARY_NUMBER", "PRIMARY_DESIGNATOR", "SECONDARY_NUMBER", "SECONDARY_DESIGNATOR",
        "CLOSE RUNWAY", "CLOSE AIRPORT",
    };

    private readonly SimConnectSession _session;
    private readonly SemaphoreSlim _requestGate = new(1, 1);   // one list or airport request at a time
    private readonly ConcurrentDictionary<string, Airport> _airportCache = new(StringComparer.OrdinalIgnoreCase);
    private volatile Channel<(uint Id, byte[] Message)>? _inbox;  // set while a request waits; the dispatch thread writes to it
    private IReadOnlyList<AirportEntry>? _allAirports;           // complete list only; guarded by _requestGate
    private IReadOnlyList<AirportEntry> _partialAirports = Array.Empty<AirportEntry>(); // entries from the last incomplete try; guarded by _requestGate
    private readonly RequestThrottle _listRetry = new(ListRetryDelay); // guarded by _requestGate
    private uint _defineId;                                       // guarded by _requestGate; a new id per definition attempt
    private bool _definitionSent;                                 // guarded by _requestGate
    private bool _loggedFirstFacility;                            // guarded by _requestGate

    public AirportFacilities(SimConnectSession session)
    {
        _session = session;
        session.MessageReceived += OnMessage;
    }

    public async Task<IReadOnlyList<string>> NearbyIcaosAsync(double lat, double lon, double radiusNm, CancellationToken ct)
    {
        IReadOnlyList<AirportEntry> all = await LoadAirportListAsync(ct).ConfigureAwait(false);
        return all
            .Select(a => (a.Icao, Distance: GeoMath.DistanceNm(lat, lon, a.Lat, a.Lon)))
            .Where(x => x.Distance <= radiusNm)
            .OrderBy(x => x.Distance)
            .Select(x => x.Icao)
            .ToList();
    }

    public async Task<Airport?> GetAirportAsync(string icao, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(icao)) return null;
        string key = icao.Trim().ToUpperInvariant();

        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_airportCache.TryGetValue(key, out Airport? cached)) return cached;
            EnsureFacilityDefinition();
            Airport? airport = await RequestAirportAsync(key, ct).ConfigureAwait(false);
            if (airport != null) _airportCache[key] = airport;
            return airport;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    /// <summary>
    /// Returns the complete airport list once it has loaded. After a failed or incomplete try it returns what arrived,
    /// and does not ask again for ListRetryDelay, so a periodic caller is not blocked on every tick.
    /// </summary>
    private async Task<IReadOnlyList<AirportEntry>> LoadAirportListAsync(CancellationToken ct)
    {
        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_allAirports != null) return _allAirports;
            if (!_listRetry.IsReady) return _partialAirports;

            var entries = new List<AirportEntry>();
            _partialAirports = entries;
            bool complete = await RequestAirportListAsync(entries, ct).ConfigureAwait(false);
            if (complete)
            {
                _allAirports = entries;
                return entries;
            }

            _listRetry.Delay();
            return entries;
        }
        finally
        {
            _requestGate.Release();
        }
    }

    /// <summary>Runs one airport-list request into entries. Returns true only when the packet marked as last arrived.</summary>
    private async Task<bool> RequestAirportListAsync(List<AirportEntry> entries, CancellationToken ct)
    {
        var inbox = Channel.CreateUnbounded<(uint Id, byte[] Message)>();
        _inbox = inbox;
        try
        {
            uint requestId = _session.NextId();
            uint sendId;
            try
            {
                sendId = _session.Call(() => SimConnectNative.SimConnect_RequestFacilitiesList(
                    _session.Handle, SimConnectNative.FacilityListAirport, requestId), "RequestFacilitiesList (airports)");
            }
            catch (SimException ex)
            {
                Log.Warn($"Airport list request was not sent: {ex.Message}");
                return false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ListTimeout);
            try
            {
                while (true)
                {
                    var (id, msg) = await inbox.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                    if (id == SimMessages.RecvException && msg.Length >= 20)
                    {
                        var (code, rejectedSendId) = SimMessages.ParseException(msg);
                        if (rejectedSendId == sendId)
                        {
                            Log.Warn($"The sim rejected the airport list ({SimMessages.ExceptionName(code)}); using the {entries.Count} airports received.");
                            return false;
                        }
                        continue;
                    }
                    if (id != SimMessages.RecvAirportList) continue;
                    AirportListPacket? packet = SimMessages.ParseAirportList(msg);
                    if (packet == null || packet.RequestId != requestId) continue;
                    entries.AddRange(packet.Airports);
                    if (packet.IsLast) return true;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Warn($"Airport list timed out after {ListTimeout.TotalSeconds:0} s; using the {entries.Count} airports received.");
                return false;
            }
        }
        finally
        {
            _inbox = null;
        }
    }

    private void EnsureFacilityDefinition()
    {
        if (_definitionSent) return;
        // A new define id per attempt: fields a failed attempt added stay on the old id and are never added twice.
        uint defineId = _session.NextId();
        foreach (string field in FacilityFields)
        {
            _session.Call(() => SimConnectNative.SimConnect_AddToFacilityDefinition(_session.Handle, defineId, field),
                $"AddToFacilityDefinition {field}");
        }
        _defineId = defineId;
        _definitionSent = true;
    }

    private async Task<Airport?> RequestAirportAsync(string icao, CancellationToken ct)
    {
        uint requestId = _session.NextId();
        var inbox = Channel.CreateUnbounded<(uint Id, byte[] Message)>();
        _inbox = inbox;
        try
        {
            uint sendId = _session.Call(() => SimConnectNative.SimConnect_RequestFacilityData(
                _session.Handle, _defineId, requestId, icao, ""), $"RequestFacilityData '{icao}'");

            double? lat = null, lon = null;
            var runways = new List<Runway>();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AirportTimeout);
            try
            {
                while (true)
                {
                    var (id, msg) = await inbox.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                    if (SimMessages.IsFacilityDataEnd(msg, requestId)) break;

                    if (id == SimMessages.RecvException && msg.Length >= 20)
                    {
                        var (code, rejectedSendId) = SimMessages.ParseException(msg);
                        if (rejectedSendId == sendId)
                        {
                            Log.Warn($"Airport {icao}: the sim rejected the facility request ({SimMessages.ExceptionName(code)}).");
                            return null;
                        }
                        continue;
                    }

                    if (!SimMessages.IsFacilityData(msg, requestId)) continue;
                    if (!_loggedFirstFacility)
                    {
                        _loggedFirstFacility = true;
                        Log.Info($"First facility message: dwID {BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(8))}, " +
                                 $"dwSize {BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(0))}.");
                    }

                    if (SimMessages.FacilityType(msg) == SimMessages.FacilityTypeAirport)
                    {
                        AirportFacility? facility = SimMessages.ParseAirportFacility(msg);
                        if (facility != null) (lat, lon) = (facility.Lat, facility.Lon);
                    }
                    else
                    {
                        Runway? runway = SimMessages.ParseRunway(msg);
                        if (runway != null) runways.Add(runway);
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Warn($"Airport {icao}: no end of facility data within {AirportTimeout.TotalSeconds:0} s; ignoring it.");
                return null;
            }

            if (lat is not double airportLat || lon is not double airportLon)
            {
                Log.Warn($"Airport {icao}: the facility data had no airport record.");
                return null;
            }
            return new Airport(icao, airportLat, airportLon, runways);
        }
        finally
        {
            _inbox = null;
        }
    }

    private void OnMessage(uint recvId, byte[] message)
    {
        _inbox?.Writer.TryWrite((recvId, message));
    }
}

/// <summary>Says when a retry may run again after a failed attempt. Not thread-safe: callers hold their own lock.</summary>
public sealed class RequestThrottle
{
    private readonly TimeSpan _delay;
    private readonly Func<DateTime> _utcNow;
    private DateTime _readyAtUtc = DateTime.MinValue;

    public RequestThrottle(TimeSpan delay, Func<DateTime>? utcNow = null)
    {
        _delay = delay;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool IsReady => _utcNow() >= _readyAtUtc;

    /// <summary>Holds off the next attempt for the configured delay, counted from now.</summary>
    public void Delay() => _readyAtUtc = _utcNow() + _delay;
}
