// The only code in the App that touches the Sim assembly. Kept apart so --no-sim never loads that assembly.
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Sim;

namespace NoticeToSimPilots.App;

internal static class SimWiring
{
    // Returns the session, which the caller disposes. A failed open is exit code 3.
    // onQuit runs when the simulator exits; it is raised on the dispatch thread, so it must not block.
    public static IDisposable Open(AppConfig config, Action onQuit, out IAircraftTracker tracker, out ISimObjects spawner, out IAirportSource airports)
    {
        var session = new SimConnectSession("NoticeToSimPilots", config.SimConnectDll);
        session.Quit += onQuit;
        try
        {
            session.Open();
        }
        catch (SimException ex)
        {
            session.Dispose();
            throw new StartupException(ex.Message, 3);
        }

        var aircraft = new AircraftTracker(session);
        aircraft.Start();
        tracker = aircraft;
        spawner = new SimObjectSpawner(session);
        airports = new AirportFacilities(session);
        return session;
    }
}
