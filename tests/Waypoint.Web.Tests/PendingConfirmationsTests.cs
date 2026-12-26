using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class PendingConfirmationsTests
{
    [Fact]
    public void Token_is_bound_to_user_action_target_and_single_use()
    {
        var confirmations = new PendingConfirmations();
        string token = confirmations.Create("backup:Delete", "b1", "admin");

        Assert.False(confirmations.Consume(null, "backup:Delete", "b1", "admin"));
        Assert.False(confirmations.Consume(token, "backup:RestoreSaves", "b1", "admin"));
        Assert.False(confirmations.Consume(token, "backup:Delete", "b2", "admin"));
        Assert.False(confirmations.Consume(token, "backup:Delete", "b1", "other"));
        Assert.True(confirmations.Consume(token, "backup:Delete", "b1", "admin"));
        Assert.False(confirmations.Consume(token, "backup:Delete", "b1", "admin"));
    }

    [Fact]
    public void Token_expires_after_two_minutes()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var confirmations = new PendingConfirmations(clock);
        string token = confirmations.Create("account:Delete", "alice", "admin");
        clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        Assert.False(confirmations.Consume(token, "account:Delete", "alice", "admin"));
    }

    [Fact]
    public void Null_target_is_supported()
    {
        var confirmations = new PendingConfirmations();
        string token = confirmations.Create("server:StopAll", null, "admin");
        Assert.True(confirmations.Consume(token, "server:StopAll", null, "admin"));
    }
}
