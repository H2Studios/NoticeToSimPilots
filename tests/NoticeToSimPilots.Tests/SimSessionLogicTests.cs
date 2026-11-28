// Unit tests for the non-native logic pulled out of the SimConnect layer: expiring sets (abandoned spawns, removed-by-us)
// and the retry throttle (airport list). A fake clock drives time; no SimConnect.dll is loaded.
using NoticeToSimPilots.Sim;

namespace NoticeToSimPilots.Tests;

public class SimSessionLogicTests
{
    private sealed class FakeClock
    {
        public DateTime Now { get; set; } = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        public void Advance(TimeSpan by) => Now += by;
    }

    [Fact]
    public void ExpiringSet_KeepsItemsWithinMaxAge_AndPurgesOlderOnes()
    {
        var clock = new FakeClock();
        var set = new ExpiringSet<uint>(TimeSpan.FromSeconds(60), () => clock.Now);

        set.Add(1);
        clock.Advance(TimeSpan.FromSeconds(30));
        set.Add(2);
        clock.Advance(TimeSpan.FromSeconds(40)); // item 1 is now 70 s old, item 2 is 40 s old

        Assert.Equal(1, set.Purge());
        Assert.False(set.Contains(1));
        Assert.True(set.Contains(2));
        Assert.Equal(1, set.Count);
    }

    [Fact]
    public void ExpiringSet_ItemExactlyAtMaxAge_IsKept()
    {
        var clock = new FakeClock();
        var set = new ExpiringSet<uint>(TimeSpan.FromSeconds(60), () => clock.Now);
        set.Add(7);
        clock.Advance(TimeSpan.FromSeconds(60));

        Assert.Equal(0, set.Purge());
        Assert.True(set.Contains(7));
    }

    [Fact]
    public void ExpiringSet_Remove_ReturnsTrueOnlyWhenPresent()
    {
        var set = new ExpiringSet<uint>(TimeSpan.FromMinutes(2));
        set.Add(5);

        Assert.True(set.Remove(5));
        Assert.False(set.Remove(5));
        Assert.False(set.Remove(99));
    }

    [Fact]
    public void ExpiringSet_Add_RefreshesTimestamp()
    {
        var clock = new FakeClock();
        var set = new ExpiringSet<uint>(TimeSpan.FromSeconds(60), () => clock.Now);
        set.Add(3);
        clock.Advance(TimeSpan.FromSeconds(50));
        set.Add(3);
        clock.Advance(TimeSpan.FromSeconds(50)); // 100 s since first add, 50 s since refresh

        Assert.Equal(0, set.Purge());
        Assert.True(set.Contains(3));
    }

    [Fact]
    public void RequestThrottle_IsReadyBeforeAnyAttempt_AndBlocksUntilDelayPasses()
    {
        var clock = new FakeClock();
        var throttle = new RequestThrottle(TimeSpan.FromSeconds(60), () => clock.Now);
        Assert.True(throttle.IsReady);

        throttle.Delay();
        Assert.False(throttle.IsReady);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(throttle.IsReady);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(throttle.IsReady);
    }
}
