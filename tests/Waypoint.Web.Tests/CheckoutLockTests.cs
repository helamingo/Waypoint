using Launcher.Core;

namespace Waypoint.Web.Tests;

public sealed class CheckoutLockTests
{
    [Fact]
    public void Second_holder_is_refused_until_first_disposes()
    {
        using var temp = new TempDirectory();
        using (var first = CheckoutLock.TryAcquire(temp.Path))
        {
            Assert.NotNull(first);
            Assert.Null(CheckoutLock.TryAcquire(temp.Path));
            using var other = CheckoutLock.TryAcquire(Path.Combine(temp.Path, "other"));
            Assert.NotNull(other);
        }
        using var again = CheckoutLock.TryAcquire(temp.Path);
        Assert.NotNull(again);
    }
}
