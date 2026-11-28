// Composition root: argument parsing, config, provider, cache, sim or fakes, orchestrator, viewer.
using NoticeToSimPilots.Core;
using NoticeToSimPilots.Core.Abstractions;
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Core.Providers;
using NoticeToSimPilots.App.Viewer;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("NoticeToSimPilots.Tests")]

namespace NoticeToSimPilots.App;

internal static class Program
{
    private const string Banner = "Not for real-world navigation. Information may be incomplete or wrong. Consult official NOTAM sources and your own briefing before flight.";

    private const string Usage = """
        Usage: NoticeToSimPilots [options]
          --provider notamify|notac|natspib|fixture   NOTAM source (overrides the config file)
          --no-sim                              run without MSFS: fake position, spawns are logged only
          --lat L --lon L                       aircraft position (required with --no-sim)
          --airports EGLL,EGKK                  pinned airports (replaces PinnedAirports)
          --config PATH                         settings file (default: appsettings.json next to the exe)
          --port N                              viewer port on localhost
          --db PATH                             NOTAM cache database
          --fixtures DIR                        fixtures folder (fixture provider and --no-sim)
          --help                                show this help
        """;

    public static async Task<int> Main(string[] args)
    {
        CommandLine cli;
        try
        {
            cli = CommandLine.Parse(args);
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (cli.Help)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        Console.WriteLine("NoticeToSimPilots");
        Console.WriteLine(Banner);
        try
        {
            return await RunAsync(cli);
        }
        catch (StartupException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ex.ExitCode;
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static async Task<int> RunAsync(CommandLine cli)
    {
        var config = LoadConfig(cli);
        string? fixturesDir = config.Provider == "fixture" || cli.NoSim
            ? ProviderFactory.ResolveFixtures(config.FixturesDir)
            : null;
        using var cache = new NotamCache(config.DbPath); // before the provider: the notac provider syncs into it
        var provider = ProviderFactory.Create(config, fixturesDir, cache);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        IDisposable? sim = null;
        ViewerServer? viewer = null;
        try
        {
            IAircraftTracker tracker;
            ISimObjects spawner;
            IAirportSource airports;
            if (cli.NoSim)
            {
                tracker = new FakeAircraftTracker(cli.Lat!.Value, cli.Lon!.Value);
                spawner = new LoggingSpawner();
                airports = new JsonAirportSource(Path.Combine(fixturesDir!, "airports.json"));
                Console.WriteLine("No sim: nothing is drawn in a sim. Spawns are only logged.");
            }
            else
            {
                // Kept in SimWiring so that a --no-sim run never loads the Sim assembly.
                // Task.Run: Cancel() can run the shutdown continuation inline, and that must not be on the dispatch thread.
                sim = SimWiring.Open(config, () => Task.Run(cts.Cancel), out tracker, out spawner, out airports);
            }

            var orchestrator = new Orchestrator(config, provider, cache, tracker, airports, spawner);
            viewer = new ViewerServer(() => orchestrator.Snapshot, config.ViewerPort);
            try
            {
                viewer.Start();
            }
            catch (InvalidOperationException ex)
            {
                throw new StartupException(ex.Message, 4);
            }
            Console.WriteLine($"Viewer: http://localhost:{config.ViewerPort}/");
            Console.WriteLine("Press Ctrl+C to stop.");

            await orchestrator.RunAsync(cts.Token);
            return 0;
        }
        finally
        {
            viewer?.Dispose();
            sim?.Dispose();
        }
    }

    // Command-line options override the file; the API key is read by ProviderFactory, never stored in config.
    private static AppConfig LoadConfig(CommandLine cli)
    {
        var config = AppConfig.Load(cli.ConfigPath);
        if (cli.Provider is not null) config.Provider = cli.Provider;
        if (cli.Airports is not null) config.PinnedAirports = cli.Airports;
        if (cli.Port is not null) config.ViewerPort = cli.Port.Value;
        if (cli.DbPath is not null) config.DbPath = cli.DbPath;
        if (cli.FixturesDir is not null) config.FixturesDir = cli.FixturesDir;
        return config;
    }
}
