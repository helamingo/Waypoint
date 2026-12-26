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
}
