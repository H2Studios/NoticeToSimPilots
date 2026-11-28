// Tests for the Reconciler component.
using NoticeToSimPilots.Core.Models;
using NoticeToSimPilots.Core.Planning;

namespace NoticeToSimPilots.Tests;

public sealed class ReconcilerTests
{
    private sealed class Clock
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        public void Advance(double seconds) => Now = Now.AddSeconds(seconds);
    }

    private static Placement P(string key) => new(key, "T", 0, 0, 0, "n");

    private static Reconciler Make(Clock clock) => new(() => clock.Now);

    [Fact]
    public void FirstNext_TwoDesired_SpawnsBoth_RemovesNone()
    {
        var r = Make(new Clock());

        var actions = r.Next([P("a"), P("b")]);

        Assert.Equal(["a", "b"], actions.Spawn.Select(p => p.Key));
        Assert.Empty(actions.Remove);
    }

    [Fact]
    public void AfterBothSpawned_SameDesired_DoesNothing()
    {
        var r = Make(new Clock());
        r.MarkSpawned("a", 1);
        r.MarkSpawned("b", 2);

        var actions = r.Next([P("a"), P("b")]);

        Assert.Empty(actions.Spawn);
        Assert.Empty(actions.Remove);
    }

    [Fact]
    public void DesiredShrinksToOne_RemovesOtherWithItsId()
    {
        var r = Make(new Clock());
        r.MarkSpawned("a", 1);
        r.MarkSpawned("b", 2);

        var actions = r.Next([P("a")]);

        Assert.Empty(actions.Spawn);
        var removed = Assert.Single(actions.Remove);
        Assert.Equal("b", removed.Key);
        Assert.Equal(2u, removed.ObjectId);
    }

    [Fact]
    public void SpawnFailed_NotRetriedUntil30Seconds()
    {
        var clock = new Clock();
        var r = Make(clock);
        r.MarkSpawnFailed("a", "boom");

        clock.Advance(29);
        Assert.Empty(r.Next([P("a")]).Spawn);

        clock.Advance(1);
        Assert.Equal(["a"], r.Next([P("a")]).Spawn.Select(p => p.Key));
    }

    [Fact]
    public void SecondFailure_BacksOffFor60Seconds()
    {
        var clock = new Clock();
        var r = Make(clock);
        r.MarkSpawnFailed("a", "boom");
        clock.Advance(30);
        r.MarkSpawnFailed("a", "boom again");

        clock.Advance(59);
        Assert.Empty(r.Next([P("a")]).Spawn);

        clock.Advance(1);
        Assert.Single(r.Next([P("a")]).Spawn);
    }

    [Fact]
    public void Failures_CapBackoffAt600Seconds()
    {
        var clock = new Clock();
        var r = Make(clock);
        // Six earlier failures: 30, 60, 120, 240, 480, 600 (capped from here on).
        for (int i = 0; i < 6; i++)
        {
            r.MarkSpawnFailed("a", "boom");
            clock.Advance(1000);
        }

        r.MarkSpawnFailed("a", "seventh");
        clock.Advance(599);
        Assert.Empty(r.Next([P("a")]).Spawn);

        clock.Advance(1);
        Assert.Single(r.Next([P("a")]).Spawn);
    }

    [Fact]
    public void SuccessfulSpawn_ClearsBackoff()
    {
        var r = Make(new Clock());
        r.MarkSpawnFailed("a", "boom");
        r.MarkSpawned("a", 1);
        r.MarkRemoved("a");

        Assert.Single(r.Next([P("a")]).Spawn);
    }

    [Fact]
    public void KeyNoLongerDesired_ForgetsFailure_SoReAddingSpawnsAtOnce()
    {
        var r = Make(new Clock());
        r.MarkSpawnFailed("a", "boom");

        r.Next([]);
        var actions = r.Next([P("a")]);

        Assert.Equal(["a"], actions.Spawn.Select(p => p.Key));
    }

    [Fact]
    public void MarkLostBySim_KeySpawnsAgainImmediately()
    {
        var r = Make(new Clock());
        r.MarkSpawned("a", 7);

        r.MarkLostBySim(7);
        var actions = r.Next([P("a")]);

        Assert.Empty(r.Live);
        Assert.Equal(["a"], actions.Spawn.Select(p => p.Key));
        Assert.Empty(actions.Remove);
    }

    [Fact]
    public void UnknownIdsAndKeys_AreIgnored()
    {
        var r = Make(new Clock());
        r.MarkSpawned("a", 1);

        r.MarkLostBySim(999);
        r.MarkRemoved("nope");

        var live = Assert.Single(r.Live);
        Assert.Equal("a", live.Key);
        Assert.Equal(1u, live.ObjectId);
    }

    [Fact]
    public void SpawnError_ReturnsMessageWhileFailed_NullAfterSuccess()
    {
        var r = Make(new Clock());
        Assert.Null(r.SpawnError("a"));

        r.MarkSpawnFailed("a", "boom");
        Assert.Equal("boom", r.SpawnError("a"));

        r.MarkSpawned("a", 1);
        Assert.Null(r.SpawnError("a"));
    }

    [Fact]
    public void SpawnError_ClearedWhenKeyNoLongerDesired()
    {
        var r = Make(new Clock());
        r.MarkSpawnFailed("a", "boom");

        r.Next([]);

        Assert.Null(r.SpawnError("a"));
    }
}
