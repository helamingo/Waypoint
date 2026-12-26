using System.Text.Json;

namespace Waypoint.Web;

/// <summary>Append-only audit trail under the web data folder, one JSON object per line. Callers must never pass
/// passwords, tokens or secret material in <paramref name="detail"/>.</summary>
public sealed class AuditLog
{
    readonly object _lock = new();
    public string DirectoryPath { get; }

    public AuditLog(string dataDirectory)
    {
        DirectoryPath = Path.Combine(dataDirectory, "audit");
        Directory.CreateDirectory(DirectoryPath);
        RestrictDirectory(DirectoryPath);
    }

    public void Write(string user, string? remoteIp, string action, string result, string? detail = null)
    {
        try
        {
            var entry = new
            {
                at = DateTimeOffset.UtcNow,
                user,
                ip = remoteIp,
                action,
                result,
                detail,
            };
            string file = Path.Combine(DirectoryPath, $"audit-{DateTime.UtcNow:yyyy-MM}.jsonl");
            string line = JsonSerializer.Serialize(entry) + Environment.NewLine;
            lock (_lock)
            {
                bool created = !File.Exists(file);
                File.AppendAllText(file, line);
                if (created) RestrictFile(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Audit failure must never break the operation being audited.
        }
    }

    static void RestrictDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void RestrictFile(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
