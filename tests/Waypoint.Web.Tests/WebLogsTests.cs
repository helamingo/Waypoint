using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class WebLogsTests
{
    static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= end) throw new TimeoutException("Condition was not reached in time.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Hub_clear_clears_in_memory_views_not_files_and_notifies_open_pages()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(repo.Path, "logs"));
        string gatewayLog = Path.Combine(repo.Path, "logs", "live-gateway.log");
        File.WriteAllText(gatewayLog, "gateway line one\n");
        using var hub = new WebLogHub(repo.Path, data.Path);
        int cleared = 0;
        hub.Cleared += () => Interlocked.Increment(ref cleared);
        var gateway = hub.Sources.Single(s => s.Name == "Gateway");
        await WaitUntil(() => hub.Snapshot(gateway).Count == 1);

        hub.Clear(gateway);
        Assert.Empty(hub.Snapshot(gateway));
        Assert.True(cleared >= 1);
        Assert.True(File.Exists(gatewayLog));
        Assert.Contains("gateway line one", File.ReadAllText(gatewayLog));

        File.AppendAllText(gatewayLog, "gateway line two\n");
        await WaitUntil(() => hub.Snapshot(gateway).Any(l => l.Text.Contains("gateway line two")));
        Assert.Single(hub.Snapshot(gateway));

        File.AppendAllText(Path.Combine(repo.Path, "logs", "live-auth.err"), "auth error line\n");
        var auth = hub.Sources.Single(s => s.Name == "Auth");
        await WaitUntil(() => hub.Snapshot(hub.AllErrors).Count > 0);
        Assert.True(hub.HasAnyLines());
        int before = cleared;
        hub.ClearAll();
        Assert.True(cleared > before);
        Assert.False(hub.HasAnyLines());
        Assert.All(hub.Sources, source => Assert.Empty(hub.Snapshot(source)));
        Assert.True(File.Exists(gatewayLog));
        Assert.True(File.Exists(Path.Combine(repo.Path, "logs", "live-auth.err")));
    }
}
