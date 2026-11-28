// Hand-parsed command line. Bad input throws UsageException; Program prints the usage text and exits 2.
using System.Globalization;

namespace NoticeToSimPilots.App;

internal sealed class UsageException(string message) : Exception(message);

internal sealed class CommandLine
{
    private static readonly string[] Providers = ["notamify", "notac", "natspib", "fixture"];

    public bool Help { get; private set; }
    public bool NoSim { get; private set; }
    public string? Provider { get; private set; }
    public double? Lat { get; private set; }
    public double? Lon { get; private set; }
    public List<string>? Airports { get; private set; }
    public string? ConfigPath { get; private set; }
    public int? Port { get; private set; }
    public string? DbPath { get; private set; }
    public string? FixturesDir { get; private set; }

    public static CommandLine Parse(string[] args)
    {
        var cli = new CommandLine();
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string Value()
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new UsageException($"{arg} needs a value.");
                return args[++i];
            }

            switch (arg)
            {
                case "--help":
                case "-h":
                    cli.Help = true;
                    break;
                case "--no-sim":
                    cli.NoSim = true;
                    break;
                case "--provider":
                    var provider = Value().Trim().ToLowerInvariant();
                    if (!Providers.Contains(provider))
                        throw new UsageException("--provider must be notamify, notac, natspib or fixture.");
                    cli.Provider = provider;
                    break;
                case "--lat":
                    cli.Lat = Number(arg, Value(), -90, 90);
                    break;
                case "--lon":
                    cli.Lon = Number(arg, Value(), -180, 180);
                    break;
                case "--airports":
                    var icaos = Value().Split(',').Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0).ToList();
                    if (icaos.Count == 0) throw new UsageException("--airports needs at least one ICAO code.");
                    cli.Airports = icaos;
                    break;
                case "--config":
                    cli.ConfigPath = Value();
                    break;
                case "--port":
                    if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
                        throw new UsageException("--port must be a number from 1 to 65535.");
                    cli.Port = port;
                    break;
                case "--db":
                    cli.DbPath = Value();
                    break;
                case "--fixtures":
                    cli.FixturesDir = Value();
                    break;
                default:
                    throw new UsageException($"Unknown argument '{arg}'.");
            }
        }

        if (!cli.Help && cli.NoSim && (cli.Lat is null || cli.Lon is null))
            throw new UsageException("--no-sim requires --lat and --lon.");
        return cli;
    }

    private static double Number(string option, string text, double min, double max)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            double.IsNaN(value) || value < min || value > max)
            throw new UsageException($"{option} must be a number from {min} to {max}.");
        return value;
    }
}
