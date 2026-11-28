// Offline provider: reads fixtures/notamify-*.json through NotamifyJson. No network, no key.
using System.Text.Json;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Core.Providers;

public sealed class FixtureProvider : INotamProvider
{
    private readonly string _dir;

    public FixtureProvider(string fixturesDir) => _dir = fixturesDir;

    public string Name => "fixture";

    public async Task<IReadOnlyList<Notam>> FetchAsync(IReadOnlyList<string> icaos, CancellationToken ct)
    {
        var wanted = new HashSet<string>(icaos.Select(i => (i ?? "").Trim().ToUpperInvariant()), StringComparer.Ordinal);
        return await Task.Run(() => Load(wanted), ct);
    }

    private IReadOnlyList<Notam> Load(HashSet<string> wanted)
    {
        if (!Directory.Exists(_dir)) throw new ProviderException($"Fixtures directory not found: {_dir}");
        var result = new List<Notam>();
        foreach (var file in Directory.GetFiles(_dir, "notamify-*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            IReadOnlyList<Notam> all;
            try
            {
                all = NotamifyJson.Parse(File.ReadAllText(file));
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                throw new ProviderException($"Could not read fixture '{Path.GetFileName(file)}': {ex.Message}", null, ex);
            }
            result.AddRange(all.Where(n => wanted.Contains(n.Icao)));
        }
        return result;
    }
}
