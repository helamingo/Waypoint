using System.Text.Json;
using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebBackupRetentionTests
{
    static readonly DateTimeOffset Base = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    static SaveBackup Backup(string id, int day, long bytes = 100) =>
        new(id, "/backups/" + id, Base.AddDays(day), "", "main", "", "", bytes);

    static RuntimeSnapshot State(string repo) =>
        new(repo, "profile", Path.Combine(repo, "data", "characters.db"), "source", "main", "build", [], [], []);

    static string MakeBackup(string backupRoot, RuntimeSnapshot state, string id, DateTimeOffset created, int bytes)
    {
        string folder = Path.Combine(backupRoot, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "backup.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["CreatedUtc"] = created.ToString("O"),
            ["SaveDatabase"] = state.SaveDatabase,
            ["SourceBranch"] = "main",
        }));
        File.WriteAllBytes(Path.Combine(folder, "saves.db"), new byte[bytes]);
        return folder;
    }

    static string[] BackupIds(RuntimeSnapshot state) => [.. BackupCatalog.Read(state).Select(b => b.Id)];

    [Fact]
    public void Plan_keeps_newest_and_reports_removed_backups_and_bytes()
    {
        var backups = new[]
        {
            Backup("20260102-000000-00000002", 1, 100),
            Backup("20260104-000000-00000004", 3, 300),
            Backup("20260101-000000-00000001", 0, 100),
            Backup("20260103-000000-00000003", 2, 200),
        };
        var plan = WebBackupRetention.Plan(backups, 2);
        Assert.Equal(2, plan.Keep);
        Assert.Equal(4, plan.Total);
        Assert.Equal(["20260102-000000-00000002", "20260101-000000-00000001"], plan.RemoveIds);
        Assert.Equal(200, plan.BytesFreed);
        Assert.Equal("2|20260102-000000-00000002,20260101-000000-00000001", plan.Target);

        var all = WebBackupRetention.Plan(backups, 4);
        Assert.Empty(all.Remove);
        Assert.Equal(0, all.BytesFreed);
        Assert.Empty(WebBackupRetention.Plan(backups, 10).Remove);
        Assert.Throws<ArgumentException>(() => WebBackupRetention.Plan(backups, 0));
        Assert.Throws<ArgumentException>(() => WebBackupRetention.Plan(backups, -1));
        Assert.Throws<ArgumentException>(() => WebBackupRetention.Plan(backups, 1001));
    }

    [Fact]
    public async Task Runtime_plans_and_prunes_with_expected_ids_audit_and_failure_handling()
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
            Assert.Throws<InvalidOperationException>(() => runtime.PlanBackupRetention(1));

            string backupRoot = BackupCatalog.DirectoryFor(state);
            string b1 = MakeBackup(backupRoot, state, "20260101-000000-00000001", Base, 100);
            string b2 = MakeBackup(backupRoot, state, "20260102-000000-00000002", Base.AddDays(1), 200);
            string b3 = MakeBackup(backupRoot, state, "20260103-000000-00000003", Base.AddDays(2), 300);
            string b4 = MakeBackup(backupRoot, state, "20260104-000000-00000004", Base.AddDays(3), 400);
            runtime.RefreshInspectOverride = _ => Task.FromResult(new BridgeResult(true, "Environment checked.", state));
            var refreshed = await runtime.RefreshAsync();
            Assert.True(refreshed!.Ok);
            Assert.Throws<ArgumentException>(() => runtime.PlanBackupRetention(0));
            var plan = runtime.PlanBackupRetention(2);
            Assert.Equal(4, plan.Total);
            Assert.Equal(["20260102-000000-00000002", "20260101-000000-00000001"], plan.RemoveIds);
            Assert.Equal(300, plan.BytesFreed);

            var wrong = await runtime.PruneBackupsAsync(2, [plan.RemoveIds[1], plan.RemoveIds[0]], "admin");
            Assert.False(wrong!.Ok);
            Assert.Contains("backup list changed", wrong.Message);
            Assert.Equal(["20260104-000000-00000004", "20260103-000000-00000003", "20260102-000000-00000002", "20260101-000000-00000001"], BackupIds(state));

            var calls = new List<string>();
            runtime.BackupDeleteOverride = (id, _) =>
            {
                calls.Add(id);
                Directory.Delete(Path.Combine(backupRoot, id), true);
                return Task.FromResult(new BridgeResult(true, "Deleted backup.", state));
            };
            var result = await runtime.PruneBackupsAsync(2, plan.RemoveIds, "admin");
            Assert.True(result!.Ok, result.Message);
            Assert.Equal("Removed 2 old backup(s).", result.Message);
            Assert.Equal(plan.RemoveIds, calls);
            Assert.Equal(["20260104-000000-00000004", "20260103-000000-00000003"], BackupIds(state));
            Assert.False(Directory.Exists(b1));
            Assert.False(Directory.Exists(b2));
            Assert.True(Directory.Exists(b3) && Directory.Exists(b4));
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "backups:prune" && e.Result == "ok" && e.User == "admin"
                && e.Detail?.Contains("kept 2") == true && e.Detail.Contains("removed 2 backup(s)") == true && e.Detail.Contains("300 bytes") == true);

            string b5 = MakeBackup(backupRoot, state, "20260105-000000-00000005", Base.AddDays(4), 50);
            string b6 = MakeBackup(backupRoot, state, "20260106-000000-00000006", Base.AddDays(5), 60);
            var plan2 = runtime.PlanBackupRetention(2);
            Assert.Equal(["20260104-000000-00000004", "20260103-000000-00000003"], plan2.RemoveIds);
            int attempt = 0;
            calls.Clear();
            runtime.BackupDeleteOverride = (id, _) =>
            {
                attempt++;
                calls.Add(id);
                if (attempt == 2) return Task.FromResult(new BridgeResult(false, "extra files", state));
                Directory.Delete(Path.Combine(backupRoot, id), true);
                return Task.FromResult(new BridgeResult(true, "Deleted backup.", state));
            };
            var failed = await runtime.PruneBackupsAsync(2, plan2.RemoveIds, "admin");
            Assert.False(failed!.Ok);
            Assert.Equal("extra files", failed.Message);
            Assert.Equal("extra files", runtime.LastFailure);
            Assert.Equal(plan2.RemoveIds, calls);
            Assert.True(Directory.Exists(b3));
            Assert.False(Directory.Exists(b4));
            Assert.True(Directory.Exists(b5) && Directory.Exists(b6));
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "backups:prune" && e.Result == "failed"
                && e.Detail?.Contains("removed 1 of 2") == true && e.Detail.Contains("extra files") == true);

            var cancelPlan = runtime.PlanBackupRetention(2);
            Assert.Equal(["20260103-000000-00000003"], cancelPlan.RemoveIds);
            var cancelled = await runtime.PruneBackupsAsync(2, cancelPlan.RemoveIds, "admin", new CancellationToken(true));
            Assert.False(cancelled!.Ok);
            Assert.True(cancelled.Cancelled);
            Assert.True(Directory.Exists(b3));
            Assert.Contains(runtime.Audit.ReadRecent(), e => e.Action == "backups:prune" && e.Result == "cancelled" && e.Detail == "removed 0 of 1");
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }
}
