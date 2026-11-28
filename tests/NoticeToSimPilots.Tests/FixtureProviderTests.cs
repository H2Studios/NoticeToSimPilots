// Tests for the FixtureProvider component, reading the real repo fixtures folder.
using NoticeToSimPilots.Core.Providers;

namespace NoticeToSimPilots.Tests;

public sealed class FixtureProviderTests
{
    // Walks up from the test binary until a folder named "fixtures" holds notamify-egll.json.
    private static string FixturesDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "fixtures");
            if (File.Exists(Path.Combine(candidate, "notamify-egll.json"))) return candidate;
        }
        throw new InvalidOperationException("fixtures/notamify-egll.json not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public async Task Egll_returns_the_six_egll_notams()
    {
        var provider = new FixtureProvider(FixturesDir());

        var result = await provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None);

        Assert.Equal(6, result.Count);
        Assert.All(result, n => Assert.Equal("EGLL", n.Icao));
        Assert.Single(result, n => n.Location is not null); // the lit crane's map circle
    }

    [Fact]
    public async Task Egkk_returns_the_two_egkk_notams()
    {
        var provider = new FixtureProvider(FixturesDir());

        var result = await provider.FetchAsync(new[] { "EGKK" }, CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.All(result, n => Assert.Equal("EGKK", n.Icao));
    }

    [Fact]
    public async Task Lower_case_icao_matches()
    {
        var provider = new FixtureProvider(FixturesDir());

        var result = await provider.FetchAsync(new[] { "egll" }, CancellationToken.None);

        Assert.Equal(6, result.Count);
    }

    [Fact]
    public async Task Unknown_icao_returns_none()
    {
        var provider = new FixtureProvider(FixturesDir());

        var result = await provider.FetchAsync(new[] { "ZZZZ" }, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task Missing_directory_throws_provider_exception()
    {
        var missing = Path.Combine(Path.GetTempPath(), "no-such-fixtures-" + Guid.NewGuid().ToString("N"));
        var provider = new FixtureProvider(missing);

        await Assert.ThrowsAsync<ProviderException>(() => provider.FetchAsync(new[] { "EGLL" }, CancellationToken.None));
    }
}
