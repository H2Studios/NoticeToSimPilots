// Implements IAircraftTracker: PLANE LATITUDE / LONGITUDE / HEADING DEGREES TRUE, requested once per second.
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Geo;
using NoticeToSimPilots.Sim.Native;

namespace NoticeToSimPilots.Sim;

public sealed class AircraftTracker : IAircraftTracker
{
    private sealed record Snapshot(AircraftPosition Position);

    private readonly SimConnectSession _session;
    private readonly uint _defineId;
    private readonly uint _requestId;
    private volatile Snapshot? _latest;

    public AircraftTracker(SimConnectSession session)
    {
        _session = session;
        _defineId = session.NextId();
        _requestId = session.NextId();
        session.MessageReceived += OnMessage;
    }

    public void Start()
    {
        string[] names = { "PLANE LATITUDE", "PLANE LONGITUDE", "PLANE HEADING DEGREES TRUE" };
        foreach (string name in names)
        {
            _session.Call(() => SimConnectNative.SimConnect_AddToDataDefinition(
                _session.Handle, _defineId, name, "degrees", SimConnectNative.DatatypeFloat64, 0f, SimConnectNative.Unused),
                $"AddToDataDefinition {name}");
        }

        _session.Call(() => SimConnectNative.SimConnect_RequestDataOnSimObject(
            _session.Handle, _requestId, _defineId, SimConnectNative.ObjectIdUser, SimConnectNative.PeriodSecond, 0, 0, 0, 0),
            "RequestDataOnSimObject");
    }

    public Task<AircraftPosition?> GetPositionAsync(CancellationToken ct) =>
        Task.FromResult<AircraftPosition?>(_latest?.Position);

    private void OnMessage(uint recvId, byte[] message)
    {
        if (recvId != SimMessages.RecvSimObjectData) return;
        if (SimMessages.SimObjectDataRequestId(message) != _requestId) return;

        var (lat, lon, heading) = SimMessages.ParsePosition(message);
        _latest = new Snapshot(new AircraftPosition(lat, lon, heading));
    }
}
