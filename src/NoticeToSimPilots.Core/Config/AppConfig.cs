// Settings with defaults. No secrets here: API keys come from environment variables only.
using System.Text.Json;
namespace NoticeToSimPilots.Core.Config;

public sealed class AppConfig
{
    public string Provider { get; set; } = "fixture";                 // notamify | notac | natspib | fixture
    public List<string> PinnedAirports { get; set; } = new();
    public double FetchRadiusNm { get; set; } = 50;
    public double PlaceRadiusNm { get; set; } = 10;
    public int MaxObjects { get; set; } = 50;
    public int PollSeconds { get; set; } = 2;
    public int FetchTtlMinutes { get; set; } = 15;
    public int ViewerPort { get; set; } = 5127;
    public string DbPath { get; set; } = "ntsp-cache.db";
    public string FixturesDir { get; set; } = "fixtures";
    public string? SimConnectDll { get; set; }
    public Dictionary<string, string> ObjectTitles { get; set; } = new()
    {
        ["Crane"] = "Construction_BigCrane01",
        ["RunwayClosed"] = "NTSP_ClosureCross",
    };

    // Reads appsettings.json (explicit path, else the default next to the exe), then env overrides, then validation.
    // NOTAMIFY_API_KEY is read by the composition root, never stored here.
    public static AppConfig Load(string? path)
    {
        AppConfig config;
        if (path is null)
        {
            var defaultFile = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            config = File.Exists(defaultFile) ? ReadFile(defaultFile) : new AppConfig();
        }
        else
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"Config file not found: {Path.GetFullPath(path)}", path);
            config = ReadFile(path);
        }

        var provider = Environment.GetEnvironmentVariable("NTSP_PROVIDER");
        if (!string.IsNullOrWhiteSpace(provider)) config.Provider = provider;
        var dll = Environment.GetEnvironmentVariable("SIMCONNECT_DLL");
        if (!string.IsNullOrWhiteSpace(dll)) config.SimConnectDll = dll;

        config.Provider = (config.Provider ?? "").Trim().ToLowerInvariant();
        config.PinnedAirports = (config.PinnedAirports ?? [])
            .Select(s => (s ?? "").Trim().ToUpperInvariant())
            .Where(s => s.Length > 0)
            .Distinct()
            .ToList();

        Validate(config);
        return config;
    }

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static AppConfig ReadFile(string file)
    {
        AppConfig config;
        try
        {
            config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(file), ReadOptions)
                ?? throw new InvalidDataException($"Config file {file} must contain a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Config file {file} is not valid JSON: {ex.Message}", ex);
        }

        // Defaults first, then the file: a partial ObjectTitles keeps the defaults it does not mention.
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in new AppConfig().ObjectTitles) titles[key] = value;
        foreach (var (key, value) in config.ObjectTitles ?? [])
            if (value is not null) titles[key] = value;
        config.ObjectTitles = titles;
        return config;
    }

    private static void Validate(AppConfig c)
    {
        if (c.Provider is not ("notamify" or "notac" or "natspib" or "fixture"))
            throw new InvalidDataException($"Provider must be notamify, notac, natspib or fixture (got '{c.Provider}').");
        Check(c.PlaceRadiusNm > 0, nameof(PlaceRadiusNm), "must be greater than 0");
        Check(c.FetchRadiusNm > 0, nameof(FetchRadiusNm), "must be greater than 0");
        Check(c.MaxObjects is >= 1 and <= 200, nameof(MaxObjects), $"must be between 1 and 200 (got {c.MaxObjects})");
        Check(c.PollSeconds >= 1, nameof(PollSeconds), $"must be at least 1 (got {c.PollSeconds})");
        Check(c.FetchTtlMinutes >= 1, nameof(FetchTtlMinutes), $"must be at least 1 (got {c.FetchTtlMinutes})");
        Check(c.ViewerPort is >= 1 and <= 65535, nameof(ViewerPort), $"must be between 1 and 65535 (got {c.ViewerPort})");
    }

    private static void Check(bool ok, string field, string rule)
    {
        if (!ok) throw new InvalidDataException($"{field} {rule}.");
    }
}
