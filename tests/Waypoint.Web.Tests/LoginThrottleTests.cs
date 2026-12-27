using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class LoginThrottleTests
{
    [Fact]
    public void Five_failures_lock_for_five_minutes_then_expire()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var throttle = new LoginThrottle(clock);
        string key = LoginThrottle.Key("127.0.0.1", "Admin");
        Assert.Null(throttle.LockedFor(key));

        for (int i = 0; i < 4; i++) throttle.Fail(key);
        Assert.Null(throttle.LockedFor(key));

        throttle.Fail(key);
        var locked = throttle.LockedFor(key);
        Assert.NotNull(locked);
        Assert.InRange(locked!.Value.TotalSeconds, 299, 300);

        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.NotNull(throttle.LockedFor(key));
        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Null(throttle.LockedFor(key));
    }

    [Fact]
    public void Success_clears_failures_and_keys_are_independent()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var throttle = new LoginThrottle(clock);
        string first = LoginThrottle.Key("127.0.0.1", "admin");
        string otherUser = LoginThrottle.Key("127.0.0.1", "other");
        string otherIp = LoginThrottle.Key("10.0.0.2", "admin");

        for (int i = 0; i < 4; i++) throttle.Fail(first);
        throttle.Succeed(first);
        for (int i = 0; i < 4; i++) throttle.Fail(first);
        Assert.Null(throttle.LockedFor(first));

        throttle.Fail(first);
        Assert.NotNull(throttle.LockedFor(first));
        Assert.Null(throttle.LockedFor(otherUser));
        Assert.Null(throttle.LockedFor(otherIp));
    }

    [Fact]
    public void Old_failures_outside_the_window_do_not_accumulate()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var throttle = new LoginThrottle(clock);
        string key = LoginThrottle.Key("127.0.0.1", "admin");
        for (int i = 0; i < 4; i++) throttle.Fail(key);
        clock.Advance(TimeSpan.FromMinutes(16));
        for (int i = 0; i < 4; i++) throttle.Fail(key);
        Assert.Null(throttle.LockedFor(key));
    }

    [Fact]
    public void State_is_bounded_and_evicts_the_oldest_keys()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var throttle = new LoginThrottle(clock);
        for (int i = 0; i < LoginThrottle.MaxEntries * 2; i++)
        {
            string key = LoginThrottle.Key("10.0.0.1", "guess" + i);
            throttle.Fail(key);
            if ((i & 1023) == 0) clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.InRange(throttle.Count, 1, LoginThrottle.MaxEntries);
        for (int i = 1; i <= 5; i++) throttle.Fail(LoginThrottle.Key("10.0.0.2", "admin"));
        Assert.NotNull(throttle.LockedFor(LoginThrottle.Key("10.0.0.2", "admin")));
        Assert.Null(throttle.LockedFor(LoginThrottle.Key("10.0.0.1", "guess0")));
    }
}
