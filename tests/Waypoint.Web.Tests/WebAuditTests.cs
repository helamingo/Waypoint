using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebAuditTests
{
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
