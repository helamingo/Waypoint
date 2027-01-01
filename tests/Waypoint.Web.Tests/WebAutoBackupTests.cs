using System.Text.Json;
using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebAutoBackupTests
{
    static RuntimeSnapshot State(string repo) =>
        new(repo, "profile", Path.Combine(repo, "data", "characters.db"), "source", "main", "build", [], [], []);

    static void CreateBackup(string backupRoot, RuntimeSnapshot state, string id, DateTimeOffset created)
    {
        string folder = Path.Combine(backupRoot, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "backup.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["CreatedUtc"] = created.ToString("O"),
            ["SaveDatabase"] = state.SaveDatabase,
            ["SourceBranch"] = "main",
        }));
        File.WriteAllBytes(Path.Combine(folder, "saves.db"), new byte[16]);
    }

    [Fact]
    public async Task Settings_persist_and_validate_interval()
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
            using (var runtime = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data)))
            {
                Assert.Equal(new WebAutoBackupSettings(false, 24), runtime.AutoBackupSettings);
                var saved = runtime.SaveAutoBackupSettings(new WebAutoBackupSettings(true, 6), "admin");
                Assert.True(saved.Ok, saved.Message);
                Assert.Equal("Scheduled backup settings saved.", saved.Message);
                Assert.Equal(new WebAutoBackupSettings(true, 6), runtime.AutoBackupSettings);
                Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "settings:auto-backup" && e.Result == "ok"
                    && e.User == "admin" && e.Detail == "enabled=True, intervalHours=6");

                var invalid = runtime.SaveAutoBackupSettings(new WebAutoBackupSettings(true, 0), "admin");
                Assert.False(invalid.Ok);
                Assert.Contains("between 1 and 720", invalid.Message);
                Assert.Equal(new WebAutoBackupSettings(true, 6), runtime.AutoBackupSettings);
                Assert.False(runtime.SaveAutoBackupSettings(new WebAutoBackupSettings(true, 721), "admin").Ok);
            }
            Assert.Equal(new WebAutoBackupSettings(true, 6), new WebSettingsStore(data).AutoBackupSettings);
            using (var reopened = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data)))
            {
                Assert.Equal(new WebAutoBackupSettings(true, 6), reopened.AutoBackupSettings);
            }
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Due_check_runs_backup_at_interval_and_respects_disabled_busy_and_failure_states()
    {
        using var root = new TempDirectory();
        string repo = Path.Combine(root.Path, "repo");
        string data = Path.Combine(root.Path, "data");
        Directory.CreateDirectory(Path.Combine(repo, "scripts", "dev"));
        File.WriteAllText(Path.Combine(repo, "GameServer.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(repo, "scripts", "dev", "live.ps1"), "# test checkout\n");
        var state = State(repo);
        string previous = Directory.GetCurrentDirectory();
        try
        {
            using var runtime = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", data, "--listen", "http://127.0.0.1:0"]), new AuditLog(data));
            Assert.True(runtime.SaveAutoBackupSettings(new WebAutoBackupSettings(true, 6), "admin").Ok);
            Assert.False((await runtime.CheckDueAutoBackupAsync(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero))).Ran);
            runtime.RefreshInspectOverride = _ => Task.FromResult(new BridgeResult(true, "Environment checked.", state));
            Assert.True((await runtime.RefreshAsync())!.Ok);

            var offRuntime = await DisabledCheckAsync(root, repo, data);
            Assert.Contains("off", offRuntime.Message);

            var calls = new List<(string Action, string Service)>();
            DateTimeOffset? created = null;
            string backupRoot = BackupCatalog.DirectoryFor(state);
            runtime.AdapterRunOverride = (action, service, _) =>
            {
                calls.Add((action, service));
                if (created is { } at)
                    CreateBackup(backupRoot, state, $"{at.UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}", at);
                return Task.FromResult(new BridgeResult(true, "Backup created.", state));
            };
            var start = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
            // First attempt has no backup yet: due immediately; create a backup stamped at that moment.
            created = start;
            var first = await runtime.CheckDueAutoBackupAsync(start);
            Assert.True(first.Ran);
            Assert.True(first.Ok);
            Assert.Equal("Scheduled backup created.", first.Message);
            Assert.Equal([("Backup", "All")], calls);
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "backups:auto" && e.Result == "ok"
                && e.User == "auto-backup" && e.Detail == "Scheduled backup");

            var early = await runtime.CheckDueAutoBackupAsync(start.AddHours(1));
            Assert.False(early.Ran);
            Assert.Contains("not due yet", early.Message);
            Assert.Single(calls);

            Assert.True(await runtime.EnterAsync("Other operation"));
            var busy = await runtime.CheckDueAutoBackupAsync(start.AddHours(6));
            runtime.Leave();
            Assert.False(busy.Ran);
            Assert.Contains("Another operation", busy.Message);
            Assert.Single(calls);

            created = start.AddHours(6);
            var second = await runtime.CheckDueAutoBackupAsync(start.AddHours(6));
            Assert.True(second.Ran);
            Assert.True(second.Ok);
            Assert.Equal(2, calls.Count);
            Assert.Equal(2, BackupCatalog.Read(state).Length);

            created = null;
            runtime.AdapterRunOverride = (action, service, _) =>
            {
                calls.Add((action, service));
                return Task.FromResult(new BridgeResult(false, "adapter failed", state));
            };
            var failed = await runtime.CheckDueAutoBackupAsync(start.AddHours(12));
            Assert.True(failed.Ran);
            Assert.False(failed.Ok);
            Assert.Equal("adapter failed", failed.Message);
            Assert.Equal(3, calls.Count);
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "backups:auto" && e.Result == "failed"
                && e.User == "auto-backup" && e.Detail == "Scheduled backup");
            var afterFailure = await runtime.CheckDueAutoBackupAsync(start.AddHours(13));
            Assert.False(afterFailure.Ran);
            Assert.Contains("not due yet", afterFailure.Message);
            Assert.Equal(3, calls.Count);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    static async Task<WebAutoBackupCheckResult> DisabledCheckAsync(TempDirectory root, string repo, string data)
    {
        string previous = Directory.GetCurrentDirectory();
        string dir = Path.Combine(root.Path, "off-data");
        try
        {
            using var runtime = new WebRuntime(WebOptions.Parse(["--repo", repo, "--data", dir, "--listen", "http://127.0.0.1:0"]), new AuditLog(dir));
            return await runtime.CheckDueAutoBackupAsync(new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero));
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }
}
