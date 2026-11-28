// Tests for AppConfig.Load: defaults, parsing rules, environment overrides and validation.
// Env-var tests share the "env" collection so they never overlap with each other.
using NoticeToSimPilots.Core.Config;

namespace NoticeToSimPilots.Tests;

[Collection("env")]
public sealed class AppConfigTests
{
    // Loads with NTSP_PROVIDER and SIMCONNECT_DLL cleared, so the machine's environment cannot change the result.
    private static AppConfig LoadClean(string path) =>
        WithEnv("NTSP_PROVIDER", null, "SIMCONNECT_DLL", null, () => AppConfig.Load(path));

    private static AppConfig LoadJson(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), "ntsp-config-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, json);
        try
        {
            return LoadClean(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static T WithEnv<T>(string name1, string? value1, string name2, string? value2, Func<T> body)
    {
        var old1 = Environment.GetEnvironmentVariable(name1);
        var old2 = Environment.GetEnvironmentVariable(name2);
        try
        {
            Environment.SetEnvironmentVariable(name1, value1);
            Environment.SetEnvironmentVariable(name2, value2);
            return body();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name1, old1);
            Environment.SetEnvironmentVariable(name2, old2);
        }
    }

    [Fact]
    public void Default_load_gives_the_documented_defaults()
    {
        // Passes whether or not appsettings.json sits next to the test binary: both give the same values.
        var c = WithEnv("NTSP_PROVIDER", null, "SIMCONNECT_DLL", null, () => AppConfig.Load(null));

        Assert.Equal("fixture", c.Provider);
        Assert.Empty(c.PinnedAirports);
        Assert.Equal(50, c.FetchRadiusNm);
        Assert.Equal(10, c.PlaceRadiusNm);
        Assert.Equal(50, c.MaxObjects);
        Assert.Equal(2, c.PollSeconds);
        Assert.Equal(15, c.FetchTtlMinutes);
        Assert.Equal(5127, c.ViewerPort);
        Assert.Equal("ntsp-cache.db", c.DbPath);
        Assert.Equal("fixtures", c.FixturesDir);
        Assert.Equal("Construction_BigCrane01", c.ObjectTitles["Crane"]);
        Assert.Equal("NTSP_ClosureCross", c.ObjectTitles["RunwayClosed"]);
    }

    [Fact]
    public void Explicit_missing_path_throws_file_not_found()
    {
        var missing = Path.Combine(Path.GetTempPath(), "no-such-config-" + Guid.NewGuid().ToString("N") + ".json");

        var ex = Assert.Throws<FileNotFoundException>(() => LoadClean(missing));

        Assert.Contains("Config file not found", ex.Message);
    }

    [Fact]
    public void Values_are_loaded_from_the_file()
    {
        var c = LoadJson("""
            {"Provider":"fixture","FetchRadiusNm":30,"PlaceRadiusNm":8.5,"MaxObjects":25,"PollSeconds":3,
             "FetchTtlMinutes":20,"ViewerPort":5300,"DbPath":"x.db","FixturesDir":"fx",
             "ObjectTitles":{"Crane":"C1","RunwayClosed":"R1"}}
            """);

        Assert.Equal(30, c.FetchRadiusNm);
        Assert.Equal(8.5, c.PlaceRadiusNm);
        Assert.Equal(25, c.MaxObjects);
        Assert.Equal(3, c.PollSeconds);
        Assert.Equal(20, c.FetchTtlMinutes);
        Assert.Equal(5300, c.ViewerPort);
        Assert.Equal("x.db", c.DbPath);
        Assert.Equal("fx", c.FixturesDir);
        Assert.Equal("C1", c.ObjectTitles["Crane"]);
        Assert.Equal("R1", c.ObjectTitles["RunwayClosed"]);
    }

    [Fact]
    public void Keys_match_case_insensitively()
    {
        var c = LoadJson("""{"provider":"FIXTURE","viewerport":5201,"maxobjects":7}""");

        Assert.Equal("fixture", c.Provider);
        Assert.Equal(5201, c.ViewerPort);
        Assert.Equal(7, c.MaxObjects);
    }

    [Fact]
    public void Comments_and_trailing_commas_are_accepted()
    {
        var c = LoadJson("""
            // settings for the test
            {
              /* a block comment */
              "Provider": "fixture", // inline comment
              "MaxObjects": 12,
            }
            """);

        Assert.Equal(12, c.MaxObjects);
    }

    [Fact]
    public void Unknown_properties_are_ignored()
    {
        var c = LoadJson("""{"Nonsense":{"a":1},"ViewerPort":5555,"_note":"ignored"}""");

        Assert.Equal(5555, c.ViewerPort);
    }

    [Fact]
    public void Partial_ObjectTitles_keep_the_default_for_the_missing_key()
    {
        var c = LoadJson("""{"ObjectTitles":{"Crane":"X"}}""");

        Assert.Equal("X", c.ObjectTitles["Crane"]);
        Assert.Equal("NTSP_ClosureCross", c.ObjectTitles["RunwayClosed"]);
    }

    [Fact]
    public void Malformed_json_throws_invalid_data_naming_the_file()
    {
        var path = Path.Combine(Path.GetTempPath(), "ntsp-bad-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{"Provider": }""");
        try
        {
            var ex = Assert.Throws<InvalidDataException>(() => LoadClean(path));

            Assert.Contains(path, ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Environment_overrides_replace_provider_and_simconnect_dll()
    {
        var path = Path.Combine(Path.GetTempPath(), "ntsp-env-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, """{"Provider":"fixture"}""");
        try
        {
            var c = WithEnv("NTSP_PROVIDER", "NatsPib", "SIMCONNECT_DLL", @"C:\sim\SimConnect.dll",
                () => AppConfig.Load(path));

            Assert.Equal("natspib", c.Provider);
            Assert.Equal(@"C:\sim\SimConnect.dll", c.SimConnectDll);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Invalid_environment_provider_is_rejected()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            WithEnv("NTSP_PROVIDER", "bogus", "SIMCONNECT_DLL", null, () => AppConfig.Load(null)));

        Assert.Contains("Provider", ex.Message);
    }

    [Theory]
    [InlineData("""{"Provider":"bogus"}""", "Provider")]
    [InlineData("""{"PlaceRadiusNm":0}""", "PlaceRadiusNm")]
    [InlineData("""{"FetchRadiusNm":-1}""", "FetchRadiusNm")]
    [InlineData("""{"MaxObjects":0}""", "MaxObjects")]
    [InlineData("""{"MaxObjects":201}""", "MaxObjects")]
    [InlineData("""{"PollSeconds":0}""", "PollSeconds")]
    [InlineData("""{"FetchTtlMinutes":0}""", "FetchTtlMinutes")]
    [InlineData("""{"ViewerPort":0}""", "ViewerPort")]
    [InlineData("""{"ViewerPort":65536}""", "ViewerPort")]
    public void Invalid_value_is_rejected_and_names_the_field(string json, string field)
    {
        var ex = Assert.Throws<InvalidDataException>(() => LoadJson(json));

        Assert.Contains(field, ex.Message);
    }

    [Theory]
    [InlineData("""{"MaxObjects":1,"ViewerPort":1,"PlaceRadiusNm":0.1}""")]
    [InlineData("""{"MaxObjects":200,"ViewerPort":65535,"PollSeconds":1,"FetchTtlMinutes":1}""")]
    public void Boundary_values_are_accepted(string json)
    {
        LoadJson(json);
    }

    [Fact]
    public void Pinned_airports_are_trimmed_upper_cased_distinct_and_blanks_removed()
    {
        var c = LoadJson("""{"PinnedAirports":[" egll ","EGKK","egll","","   "]}""");

        Assert.Equal(new[] { "EGLL", "EGKK" }, c.PinnedAirports);
    }
}
