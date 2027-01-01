using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebLaunchSettingsTests
{
    [Fact]
    public void Launch_settings_default_and_round_trip_through_web_settings_json()
    {
        using var temp = new TempDirectory();
        var store = new WebSettingsStore(temp.Path);
        Assert.Equal(new WebLaunchSettings(true, true, true, false, false, false), store.LaunchSettings);

        var saved = new WebLaunchSettings(false, false, false, true, true, true);
        store.SaveLaunchSettings(saved);
        Assert.Equal(saved, store.LaunchSettings);

        var reloaded = new WebSettingsStore(temp.Path);
        Assert.Equal(saved, reloaded.LaunchSettings);
        string json = File.ReadAllText(Path.Combine(temp.Path, "web-settings.json"));
        Assert.Contains("\"NoBuild\": true", json);
        Assert.Contains("\"NoExtract\": true", json);
        Assert.Contains("\"CaptureAreaLayouts\": true", json);
        Assert.Contains("\"UseLocalProfile\": false", json);
        Assert.Contains("\"AutomaticBackups\": false", json);
        Assert.Contains("\"HotReload\": false", json);
    }

    [Fact]
    public void Older_settings_without_launch_fields_load_defaults()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "web-settings.json"), """{"Language":"ru"}""");
        var store = new WebSettingsStore(temp.Path);
        Assert.Equal("ru", store.Language);
        Assert.Equal(new WebLaunchSettings(true, true, true, false, false, false), store.LaunchSettings);
    }

    [Fact]
    public async Task Runtime_applies_persisted_launch_settings_updates_adapter_settings_and_audits_saves()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "dev"));
        File.WriteAllText(Path.Combine(repo, "GameServer.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(repo, "scripts", "dev", "live.ps1"), "# test checkout\n");
        Directory.CreateDirectory(data);
        var persisted = new WebLaunchSettings(false, false, false, true, true, true);
        new WebSettingsStore(data).SaveLaunchSettings(persisted);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using (var runtime = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data)))
            {
                Assert.True(runtime.CanConfigureSourceLaunch);
                Assert.Equal(persisted, runtime.LaunchSettings);
                Assert.False(runtime.Settings.UseLocalProfile);
                Assert.False(runtime.Settings.AutomaticBackups);
                Assert.False(runtime.Settings.HotReload);
                Assert.True(runtime.Settings.CaptureAreaLayouts);

                var updated = new WebLaunchSettings(true, true, false, false, true, false);
                var result = runtime.SaveLaunchSettings(updated, "admin");
                Assert.True(result.Ok);
                Assert.Equal(updated, runtime.LaunchSettings);
                Assert.True(runtime.Settings.UseLocalProfile);
                Assert.True(runtime.Settings.AutomaticBackups);
                Assert.False(runtime.Settings.HotReload);
                Assert.True(runtime.LaunchSettings.NoExtract);
                Assert.False(runtime.Settings.CaptureAreaLayouts);
                Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "settings:launch" && e.Result == "ok" && e.User == "admin"
                    && e.Detail?.Contains("skipBuild=False") == true && e.Detail.Contains("skipDataCheck=True") == true
                    && e.Detail.Contains("hotReload=False") == true && e.Detail.Contains("automaticBackups=True") == true);
            }
            using (var reopened = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data)))
            {
                Assert.Equal(new WebLaunchSettings(true, true, false, false, true, false), reopened.LaunchSettings);
                Assert.True(reopened.Settings.UseLocalProfile);
                Assert.True(reopened.Settings.AutomaticBackups);
                Assert.False(reopened.Settings.HotReload);
                Assert.True(reopened.LaunchSettings.NoExtract);
                Assert.False(reopened.Settings.CaptureAreaLayouts);
            }
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public void Source_live_arguments_follow_switches_and_script_support()
    {
        Assert.Equal(["-NoClient"], WebRuntime.SourceLiveArguments(WebLiveMode.StartServers, false, false, true, true, false, true));
        Assert.Equal(["-NoClient", "-NoBuild", "-NoExtract", "-NoHotReload", "-Walkmaps"],
            WebRuntime.SourceLiveArguments(WebLiveMode.StartServers, true, true, false, true, true, true));
        Assert.Equal(["-NoClient"], WebRuntime.SourceLiveArguments(WebLiveMode.StartServers, false, false, false, false, true, false));
        Assert.Equal(["-Stop"], WebRuntime.SourceLiveArguments(WebLiveMode.StopAll, true, true, false, true, true, true));
    }
}
