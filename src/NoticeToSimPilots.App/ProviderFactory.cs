// Builds the NOTAM provider and resolves the fixtures folder. Failures carry the exit code Program returns.
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Config;
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.App;

internal sealed class StartupException(string message, int exitCode) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

internal static class ProviderFactory
{
    public static INotamProvider Create(AppConfig config, string? fixturesDir, NotamCache cache)
    {
        switch (config.Provider)
        {
            case "notamify":
                var key = Environment.GetEnvironmentVariable("NOTAMIFY_API_KEY");
                if (string.IsNullOrWhiteSpace(key))
                    throw new StartupException("Set the NOTAMIFY_API_KEY environment variable to use the notamify provider.", 2);
                return new NotamifyProvider(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, key);
            case "notac":
                var notacKey = Environment.GetEnvironmentVariable("NOTAC_API_KEY");
                if (string.IsNullOrWhiteSpace(notacKey))
                    throw new StartupException("Set the NOTAC_API_KEY environment variable to use the notac provider.", 2);
                Console.WriteLine("WARNING: notac is a TEST provider (its terms for a commercial product are unchecked). It must not ship.");
                return new NotacProvider(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, notacKey, cache);
            case "natspib":
                Console.WriteLine("WARNING: natspib is a DEV-ONLY provider: UK airports only, an undocumented feed with no stated licence. It must never ship.");
                return new NatsPibProvider(new HttpClient { Timeout = TimeSpan.FromSeconds(60) },
                    TimeSpan.FromMinutes(config.FetchTtlMinutes));
            default:
                return new FixtureProvider(fixturesDir ?? throw new StartupException("No fixtures folder.", 2));
        }
    }

    // An absolute path must exist. A relative one is searched for upward from the working folder, then from the exe folder.
    public static string ResolveFixtures(string dir)
    {
        if (Path.IsPathRooted(dir))
        {
            if (Directory.Exists(dir)) return dir;
            throw Missing(dir);
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
            {
                var candidate = Path.Combine(folder.FullName, dir);
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        throw Missing(dir);
    }

    private static StartupException Missing(string dir) =>
        new($"Fixtures folder '{dir}' not found. Run from the repository, or pass --fixtures with a folder path.", 2);
}
