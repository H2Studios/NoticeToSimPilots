// Tests for the NotamCache component.
using Microsoft.Data.Sqlite;
using NoticeToSimPilots.Core.Cache;
using NoticeToSimPilots.Core.Models;

namespace NoticeToSimPilots.Tests;

public sealed class NotamCacheTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    private static NotamCache NewCache(Func<DateTimeOffset>? now = null) => new(":memory:", now);

    private static Notam Full(string id, string icao = "EGLL") => new(
        Id: id, Number: "A0001/26", Icao: icao, Message: "RWY 09L CLSD", IcaoMessage: "RWY 09L CLSD ICAO",
        StartsAt: new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero),
        EndsAt: new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
        IsPermanent: false, IsEstimated: true, Qcode: "QMRLC",
        Affected: [new AffectedElement("RWY", "09L", "CLSD"), new AffectedElement("TWY", "B", "CLSD")],
        Location: new MapCircle(51.47, -0.45, 2.5));

    private static Notam Bare(string id, string icao = "EGLL") => new(
        Id: id, Number: "B0002/26", Icao: icao, Message: "CRANE ERECTED", IcaoMessage: null,
        StartsAt: T0, EndsAt: null, IsPermanent: true, IsEstimated: false, Qcode: null,
        Affected: [], Location: null);

    private static void AssertSame(Notam expected, Notam actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Number, actual.Number);
        Assert.Equal(expected.Icao, actual.Icao);
        Assert.Equal(expected.Message, actual.Message);
        Assert.Equal(expected.IcaoMessage, actual.IcaoMessage);
        Assert.Equal(expected.StartsAt, actual.StartsAt);
        Assert.Equal(expected.EndsAt, actual.EndsAt);
        Assert.Equal(expected.IsPermanent, actual.IsPermanent);
        Assert.Equal(expected.IsEstimated, actual.IsEstimated);
        Assert.Equal(expected.Qcode, actual.Qcode);
        Assert.Equal(expected.Affected, actual.Affected);
        Assert.Equal(expected.Location, actual.Location);
    }

    [Fact]
    public void Store_then_Load_round_trips_full_and_null_fields()
    {
        using var cache = NewCache(() => T0);
        cache.Store("EGLL", [Full("A1"), Bare("B1")]);

        var loaded = cache.Load("EGLL");

        Assert.Equal(2, loaded.Count);
        AssertSame(Full("A1"), loaded[0]);
        AssertSame(Bare("B1"), loaded[1]);
    }

    [Fact]
    public void IsFresh_is_false_before_any_store_and_true_after()
    {
        using var cache = NewCache(() => T0);
        Assert.False(cache.IsFresh("EGLL", TimeSpan.FromHours(1)));

        cache.Store("EGLL", [Full("A1")]);

        Assert.True(cache.IsFresh("EGLL", TimeSpan.FromHours(1)));
    }

    [Fact]
    public void IsFresh_flips_at_the_ttl_boundary()
    {
        var ttl = TimeSpan.FromHours(3);
        var now = T0;
        using var cache = NewCache(() => now);
        cache.Store("EGLL", [Full("A1")]);

        now = T0 + ttl - TimeSpan.FromMilliseconds(1);
        Assert.True(cache.IsFresh("EGLL", ttl));

        now = T0 + ttl + TimeSpan.FromMilliseconds(1);
        Assert.False(cache.IsFresh("EGLL", ttl));
    }

    [Fact]
    public void Storing_an_empty_list_marks_fresh_and_loads_empty()
    {
        using var cache = NewCache(() => T0);
        cache.Store("EGLL", []);

        Assert.True(cache.IsFresh("EGLL", TimeSpan.FromHours(1)));
        Assert.Empty(cache.Load("EGLL"));
    }

    [Fact]
    public void Second_store_replaces_only_that_airports_rows()
    {
        using var cache = NewCache(() => T0);
        cache.Store("EGLL", [Full("A1"), Full("A2")]);
        cache.Store("EGKK", [Full("K1", "EGKK")]);

        cache.Store("EGLL", [Bare("C1")]);

        var egll = cache.Load("EGLL");
        Assert.Single(egll);
        Assert.Equal("C1", egll[0].Id);
        var egkk = cache.Load("EGKK");
        Assert.Single(egkk);
        Assert.Equal("K1", egkk[0].Id);
    }

    [Fact]
    public void Icao_is_case_insensitive()
    {
        using var cache = NewCache(() => T0);
        cache.Store("egll", [Full("A1")]);

        Assert.Single(cache.Load("EGLL"));
        Assert.True(cache.IsFresh("egll", TimeSpan.FromHours(1)));
    }

    [Fact]
    public void FetchedAt_returns_the_clock_time()
    {
        using var cache = NewCache(() => T0);
        Assert.Null(cache.FetchedAt("EGLL"));

        cache.Store("EGLL", []);

        Assert.Equal(T0, cache.FetchedAt("EGLL"));
    }

    [Fact]
    public void Delta_full_apply_replaces_rows_and_stamps_the_sync_time()
    {
        using var cache = NewCache(() => T0);
        cache.DeltaApply(["EGLL"], full: true, new Dictionary<string, Notam?> { ["A1"] = Full("A1"), ["A2"] = Full("A2") }, "c1");

        cache.DeltaApply(["EGLL"], full: true, new Dictionary<string, Notam?> { ["A3"] = Full("A3") }, "c2");

        AssertSame(Full("A3"), Assert.Single(cache.DeltaLoad("EGLL")));
        Assert.Equal(("c2", T0), cache.DeltaState("EGLL"));
    }

    [Fact]
    public void Delta_merge_upserts_withdraws_and_moves_only_the_cursor()
    {
        var now = T0;
        using var cache = NewCache(() => now);
        cache.DeltaApply(["EGLL", "EGKK"], full: true, new Dictionary<string, Notam?> { ["A1"] = Full("A1"), ["B1"] = Full("B1", "EGKK") }, "c1");
        now = T0.AddHours(1);

        cache.DeltaApply(["EGLL", "EGKK"], full: false,
            new Dictionary<string, Notam?> { ["A1"] = null, ["A2"] = Bare("A2"), ["B1"] = Full("B1", "EGKK") }, "c2");

        AssertSame(Bare("A2"), Assert.Single(cache.DeltaLoad("EGLL")));
        Assert.Single(cache.DeltaLoad("EGKK"));
        Assert.Equal(("c2", T0), cache.DeltaState("EGLL")); // the full-sync time is kept
        Assert.Equal(("c2", T0), cache.DeltaState("EGKK"));
        Assert.Null(cache.DeltaState("EGGW"));
    }

    [Fact]
    public void Delta_mirror_is_separate_from_the_snapshot_and_survives_a_snapshot_store()
    {
        using var cache = NewCache(() => T0);
        cache.DeltaApply(["EGLL"], full: true, new Dictionary<string, Notam?> { ["A1"] = Full("A1") }, "c1");

        cache.Store("EGLL", []);

        Assert.Single(cache.DeltaLoad("EGLL"));
        Assert.Empty(cache.Load("EGLL"));
    }

    [Fact]
    public void Data_persists_to_a_file_across_instances()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var first = new NotamCache(path, () => T0)) first.Store("EGLL", [Full("A1")]);

            using var second = new NotamCache(path, () => T0.AddMinutes(1));
            Assert.Single(second.Load("EGLL"));
            Assert.True(second.IsFresh("EGLL", TimeSpan.FromHours(1)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
