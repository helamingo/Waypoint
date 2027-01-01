using System.Text;
using System.Text.Json;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebAuditTests
{
    [Fact]
    public void Audit_export_filters_and_writes_csv_and_json_lines()
    {
        using var data = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(data.Path, "audit"));
        string file = Path.Combine(data.Path, "audit", "audit-2026-12.jsonl");
        File.WriteAllLines(file,
        [
            """{"at":"2026-12-01T10:00:00+00:00","user":"alice","ip":"10.0.0.5","action":"mods:install","result":"ok","detail":"mod, with comma"}""",
            """{"at":"2026-12-02T10:00:00+00:00","user":"bob","ip":"10.0.0.6","action":"backup:delete","result":"failed","detail":"=quote \"x\"\nline2"}""",
            "not json",
        ]);
        var audit = new AuditLog(data.Path);
        var entries = audit.ReadAll();
        Assert.Equal(2, entries.Count);
        Assert.Equal("bob", entries[0].User);
        Assert.Equal("alice", entries[1].User);

        var filtered = WebAuditExport.Filter(entries, "alice", "ok", new DateTime(2026, 12, 1), new DateTime(2026, 12, 1));
        Assert.Equal("mods:install", Assert.Single(filtered).Action);
        Assert.Single(WebAuditExport.Filter(entries, "10.0.0.5", null, null, null));
        Assert.Single(WebAuditExport.Filter(entries, null, "failed", null, null));
        Assert.Empty(WebAuditExport.Filter(entries, null, "ok", new DateTime(2026, 12, 2), null));
        Assert.Equal(2, WebAuditExport.Filter(entries, null, null, null, null).Count);

        byte[] csv = WebAuditExport.Csv(entries);
        Assert.Equal([0xEF, 0xBB, 0xBF], csv.Take(3).ToArray());
        string csvText = new UTF8Encoding(false).GetString(csv, 3, csv.Length - 3);
        var rows = csvText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("at,user,ip,action,result,detail", rows[0]);
        Assert.Equal(3, rows.Length);
        Assert.StartsWith("2026-12-02T10:00:00", rows[1]);
        Assert.Contains("bob,10.0.0.6,backup:delete,failed,\"'=quote \"\"x\"\"\nline2\"", rows[1]);
        Assert.Contains("alice,10.0.0.5,mods:install,ok,\"mod, with comma\"", rows[2]);

        byte[] jsonl = WebAuditExport.JsonLines(entries);
        Assert.False(jsonl.Length >= 3 && jsonl[0] == 0xEF && jsonl[1] == 0xBB && jsonl[2] == 0xBF);
        string[] jsonLines = new UTF8Encoding(false).GetString(jsonl).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, jsonLines.Length);
        using var first = JsonDocument.Parse(jsonLines[0]);
        Assert.Equal("bob", first.RootElement.GetProperty("user").GetString());
        Assert.Equal("10.0.0.6", first.RootElement.GetProperty("ip").GetString());
        Assert.Equal("failed", first.RootElement.GetProperty("result").GetString());
        Assert.Equal("=quote \"x\"\nline2", first.RootElement.GetProperty("detail").GetString());
        using var second = JsonDocument.Parse(jsonLines[1]);
        Assert.Equal("alice", second.RootElement.GetProperty("user").GetString());
        Assert.Equal("mods:install", second.RootElement.GetProperty("action").GetString());
    }

    [Fact]
    public void Plans_prunes_and_audits_retention()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        string previous = Directory.GetCurrentDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        using var runtime = new WebRuntime(options, new AuditLog(data.Path));
        try
        {
            string old = Path.Combine(runtime.Audit.DirectoryPath, "audit-2020-01.jsonl");
            File.WriteAllLines(old,
            [
                """{"at":"2020-01-01T00:00:00+00:00","user":"old","ip":null,"action":"old:action","result":"ok","detail":null}""",
            ]);
            Assert.Throws<ArgumentException>(() => runtime.PlanAuditPrune(0));
            var plan = runtime.PlanAuditPrune(30);
            Assert.Equal(1, plan.EntriesToRemove);
            var rejected = runtime.PruneAudit(DateTimeOffset.UtcNow, "admin");
            Assert.False(rejected.Ok);
            Assert.Contains("last day", rejected.Message);
            Assert.True(File.Exists(old));

            var result = runtime.PruneAudit(plan.Cutoff, "admin");
            Assert.True(result.Ok, result.Message);
            Assert.Equal(1, result.Result?.EntriesRemoved);
            Assert.False(File.Exists(old));
            var entries = runtime.RecentAuditEntries();
            Assert.DoesNotContain(entries, entry => entry.Action == "old:action");
            Assert.Contains(entries, entry => entry.Action == "audit:prune" && entry.Result == "ok" && entry.User == "admin");
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }
}
