using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebServersTests
{
    static RuntimeSnapshot Snapshot(string repo, bool running = false) => new(
        repo, "profile", Path.Combine(repo, "data", "saves.db"), "source", "main", "build",
        [],
        [
            new ServiceStatus("Patch", running ? "Ready" : "Stopped", running ? 11 : 0, "", "", [12995], 0, 0, "", 0),
            new ServiceStatus("Auth", running ? "Ready" : "Stopped", running ? 12 : 0, "", "", [20493], 0, 0, "", 0),
            new ServiceStatus("Gateway", running ? "Ready" : "Stopped", running ? 13 : 0, "", "", [6112], 0, 0, "", 0),
        ], []);

    static WebRuntime Runtime(string repo, string data)
    {
        var options = WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]);
        return new WebRuntime(options, new AuditLog(data));
    }

    [Fact]
    public async Task Source_checkout_dispatches_single_server_actions_with_service_and_audit()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "dev"));
        File.WriteAllText(Path.Combine(repo, "GameServer.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(repo, "scripts", "dev", "live.ps1"), "# test checkout\n");
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = Runtime(repo, data);
            var calls = new List<(string Action, string Service)>();
            runtime.AdapterRunOverride = (action, service, _) =>
            {
                calls.Add((action, service));
                return Task.FromResult(new BridgeResult(true, $"{service} {action} done", Snapshot(repo, action != "Stop")));
            };

            var restart = await runtime.ServerActionAsync("gateway", WebServerAction.Restart, actor: "admin");
            Assert.True(restart!.Ok);
            Assert.Equal("Gateway", Assert.Single(calls).Service);
            Assert.Equal(("Restart", "Gateway"), calls[^1]);
            Assert.True(runtime.Snapshot!.Services.First(s => s.Name == "Gateway").IsRunning);
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "server:restart" && e.Result == "ok" && e.Detail == "Gateway" && e.User == "admin");

            var start = await runtime.ServerActionAsync("Auth", WebServerAction.Start, actor: "admin");
            Assert.True(start!.Ok);
            Assert.Equal(("Start", "Auth"), calls[^1]);
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "server:start" && e.Result == "ok" && e.Detail == "Auth");

            var stop = await runtime.ServerActionAsync("Patch", WebServerAction.Stop, actor: "admin");
            Assert.True(stop!.Ok);
            Assert.Equal(("Stop", "Patch"), calls[^1]);
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "server:stop" && e.Result == "ok" && e.Detail == "Patch");

            int before = calls.Count;
            var unknown = await runtime.ServerActionAsync("Database", WebServerAction.Restart, actor: "admin");
            Assert.False(unknown!.Ok);
            Assert.Contains("Unknown server", unknown.Message);
            Assert.Equal(before, calls.Count);

            runtime.AdapterRunOverride = (action, service, _) =>
                Task.FromResult(new BridgeResult(false, "port busy", Snapshot(repo)));
            var failed = await runtime.ServerActionAsync("Gateway", WebServerAction.Start, actor: "admin");
            Assert.False(failed!.Ok);
            Assert.Equal("port busy", failed.Message);
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "server:start" && e.Result == "failed" && e.Detail == "Gateway");
            Assert.Equal("port busy", runtime.LastFailure);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Single_server_actions_refuse_release_installs_and_missing_folders()
    {
        using var root = new TempDirectory();
        string empty = Path.Combine(root.Path, "empty");
        string release = Path.Combine(root.Path, "release");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(release);
        File.WriteAllText(Path.Combine(release, OperatingSystem.IsWindows() ? "LocalExile.exe" : "LocalExile"), "stub");
        File.WriteAllText(Path.Combine(release, "release.json"), """{"version":"0.10.0-beta","client":"3.29.3c"}""");
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using (var runtime = Runtime(empty, Path.Combine(root.Path, "data-empty")))
            {
                bool called = false;
                runtime.AdapterRunOverride = (_, _, _) => { called = true; return Task.FromResult(new BridgeResult(true, "", null)); };
                var result = await runtime.ServerActionAsync("Gateway", WebServerAction.Start, actor: "admin");
                Assert.False(result!.Ok);
                Assert.Contains("source checkouts only", result.Message);
                Assert.False(called);
            }
            using (var runtime = Runtime(release, Path.Combine(root.Path, "data-release")))
            {
                Assert.True(runtime.IsRelease);
                bool called = false;
                runtime.AdapterRunOverride = (_, _, _) => { called = true; return Task.FromResult(new BridgeResult(true, "", null)); };
                var result = await runtime.ServerActionAsync("Gateway", WebServerAction.Restart, actor: "admin");
                Assert.False(result!.Ok);
                Assert.Contains("source checkouts only", result.Message);
                Assert.False(called);
            }
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }
}
