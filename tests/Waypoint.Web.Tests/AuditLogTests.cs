using System.Text.Json;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class AuditLogTests
{
    [Fact]
    public void Writes_json_lines_without_failing_when_details_are_empty()
    {
        using var temp = new TempDirectory();
        var log = new AuditLog(temp.Path);
        log.Write("admin", "127.0.0.1", "login", "ok");
        log.Write("admin", "127.0.0.1", "server:start", "failed", "exit 1");

        string file = Path.Combine(log.DirectoryPath, $"audit-{DateTime.UtcNow:yyyy-MM}.jsonl");
        Assert.True(File.Exists(file));
        string[] lines = File.ReadAllLines(file);
        Assert.Equal(2, lines.Length);
        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("admin", first.RootElement.GetProperty("user").GetString());
        Assert.Equal("127.0.0.1", first.RootElement.GetProperty("ip").GetString());
        Assert.Equal("login", first.RootElement.GetProperty("action").GetString());
        Assert.Equal("ok", first.RootElement.GetProperty("result").GetString());
        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal("server:start", second.RootElement.GetProperty("action").GetString());
        Assert.Equal("failed", second.RootElement.GetProperty("result").GetString());
        Assert.Equal("exit 1", second.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public void Ambient_client_address_is_used_when_a_caller_passes_no_ip()
    {
        using var temp = new TempDirectory();
        var log = new AuditLog(temp.Path);
        using (AuditClientContext.Use("10.0.0.5"))
        {
            log.Write("admin", null, "server:start", "ok");
            log.Write("admin", "192.0.2.1", "login", "ok");
        }
        string[] lines = File.ReadAllLines(Path.Combine(log.DirectoryPath, $"audit-{DateTime.UtcNow:yyyy-MM}.jsonl"));
        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("10.0.0.5", first.RootElement.GetProperty("ip").GetString());
        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal("192.0.2.1", second.RootElement.GetProperty("ip").GetString());
    }

    [Fact]
    public void Reads_newest_first_skips_malformed_lines_and_reports_stats()
    {
        using var temp = new TempDirectory();
        var log = new AuditLog(temp.Path);
        File.WriteAllLines(Path.Combine(log.DirectoryPath, "audit-2026-01.jsonl"),
        [
            """{"at":"2026-01-10T10:00:00+00:00","user":"old","ip":"10.0.0.1","action":"old:action","result":"ok","detail":null}""",
            "not json",
        ]);
        File.WriteAllLines(Path.Combine(log.DirectoryPath, "audit-2026-02.jsonl"),
        [
            """{"at":"2026-02-10T10:00:00+00:00","user":"new","ip":"10.0.0.2","action":"new:action","result":"failed","detail":"boom"}""",
        ]);

        var entries = log.ReadRecent(10);
        Assert.Equal(["new", "old"], entries.Select(e => e.User));
        Assert.Equal("10.0.0.2", entries[0].RemoteIp);
        Assert.Equal("boom", entries[0].Detail);
        Assert.Null(entries[1].Detail);
        Assert.Equal(2, log.ReadRecent(2).Count);
        var stats = log.Stats();
        Assert.Equal(2, stats.Files);
        Assert.True(stats.Bytes > 0);
    }

    [Fact]
    public void Plan_and_prune_remove_only_old_entries_and_empty_files()
    {
        using var temp = new TempDirectory();
        var log = new AuditLog(temp.Path);
        string oldFile = Path.Combine(log.DirectoryPath, "audit-2026-01.jsonl");
        string mixedFile = Path.Combine(log.DirectoryPath, "audit-2026-02.jsonl");
        File.WriteAllLines(oldFile,
        [
            """{"at":"2026-01-10T10:00:00+00:00","user":"old","ip":null,"action":"old:action","result":"ok","detail":null}""",
        ]);
        File.WriteAllLines(mixedFile,
        [
            """{"at":"2026-02-01T10:00:00+00:00","user":"old","ip":null,"action":"old:action","result":"ok","detail":null}""",
            "not json",
            """{"at":"2026-03-01T10:00:00+00:00","user":"new","ip":null,"action":"new:action","result":"ok","detail":null}""",
        ]);
        var cutoff = new DateTimeOffset(2026, 2, 15, 0, 0, 0, TimeSpan.Zero);
        var plan = log.PlanPrune(cutoff);
        Assert.Equal(2, plan.EntriesToRemove);
        Assert.Equal(2, plan.EntriesToKeep);
        Assert.Equal(1, plan.FilesToDelete);
        Assert.True(plan.BytesFreed > 0);

        var result = log.Prune(cutoff);
        Assert.Equal(2, result.EntriesRemoved);
        Assert.Equal(1, result.FilesDeleted);
        Assert.False(File.Exists(oldFile));
        string[] remaining = File.ReadAllLines(mixedFile);
        Assert.Equal(2, remaining.Length);
        Assert.Contains("not json", remaining);
        Assert.Contains("new:action", remaining[1]);
        Assert.Equal(0, log.PlanPrune(cutoff).EntriesToRemove);
    }
}
