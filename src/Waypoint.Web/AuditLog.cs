using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Waypoint.Web;

public sealed record AuditEntry(DateTimeOffset At, string User, string? RemoteIp, string Action, string Result, string? Detail);
public sealed record AuditLogStats(int Files, long Bytes);
public sealed record AuditPrunePlan(DateTimeOffset Cutoff, int EntriesToRemove, int EntriesToKeep, int FilesToDelete, long BytesFreed);
public sealed record AuditPruneResult(int EntriesRemoved, int FilesDeleted, long BytesFreed);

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
                ip = remoteIp ?? AuditClientContext.CurrentIp,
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

    /// <summary>Newest entries first, across the monthly files.</summary>
    public IReadOnlyList<AuditEntry> ReadRecent(int maxEntries = 1000)
    {
        if (maxEntries <= 0) return [];
        lock (_lock)
        {
            var entries = new List<AuditEntry>();
            foreach (string file in FilesNewestFirst())
            {
                if (entries.Count >= maxEntries) break;
                string[] lines;
                try { lines = File.ReadAllLines(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                for (int i = lines.Length - 1; i >= 0 && entries.Count < maxEntries; i--)
                    if (TryParse(lines[i], out AuditEntry entry)) entries.Add(entry);
            }
            return entries;
        }
    }

    /// <summary>Every parsed entry across the monthly files, newest first.</summary>
    public IReadOnlyList<AuditEntry> ReadAll()
    {
        lock (_lock)
        {
            var entries = new List<AuditEntry>();
            foreach (string file in FilesNewestFirst())
            {
                string[] lines;
                try { lines = File.ReadAllLines(file); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                for (int i = lines.Length - 1; i >= 0; i--)
                    if (TryParse(lines[i], out AuditEntry entry)) entries.Add(entry);
            }
            return entries;
        }
    }

    public AuditLogStats Stats()
    {
        lock (_lock)
        {
            int files = 0;
            long bytes = 0;
            foreach (string file in FilesNewestFirst())
            {
                try { bytes += new FileInfo(file).Length; files++; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return new(files, bytes);
        }
    }

    public AuditPrunePlan PlanPrune(DateTimeOffset cutoff)
    {
        lock (_lock)
        {
            int remove = 0, keep = 0, filesToDelete = 0;
            long bytesFreed = 0;
            int newlineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
            foreach (string file in FilesNewestFirst())
            {
                string[] lines = File.ReadAllLines(file);
                int fileRemove = 0, fileKeep = 0;
                foreach (string line in lines)
                {
                    if (line.Length == 0) continue;
                    if (TryParse(line, out AuditEntry entry) && entry.At < cutoff)
                    {
                        fileRemove++;
                        bytesFreed += Encoding.UTF8.GetByteCount(line) + newlineBytes;
                    }
                    else
                    {
                        fileKeep++;
                    }
                }
                remove += fileRemove;
                keep += fileKeep;
                if (fileRemove > 0 && fileKeep == 0) filesToDelete++;
            }
            return new(cutoff, remove, keep, filesToDelete, bytesFreed);
        }
    }

    public AuditPruneResult Prune(DateTimeOffset cutoff)
    {
        lock (_lock)
        {
            int entriesRemoved = 0, filesDeleted = 0;
            long bytesFreed = 0;
            int newlineBytes = Encoding.UTF8.GetByteCount(Environment.NewLine);
            foreach (string file in FilesNewestFirst())
            {
                string[] lines = File.ReadAllLines(file);
                var kept = new List<string>();
                int removed = 0;
                long freed = 0;
                foreach (string line in lines)
                {
                    if (line.Length == 0) continue;
                    if (TryParse(line, out AuditEntry entry) && entry.At < cutoff)
                    {
                        removed++;
                        freed += Encoding.UTF8.GetByteCount(line) + newlineBytes;
                    }
                    else
                    {
                        kept.Add(line);
                    }
                }
                if (removed == 0) continue;
                entriesRemoved += removed;
                bytesFreed += freed;
                if (kept.Count == 0)
                {
                    File.Delete(file);
                    filesDeleted++;
                    continue;
                }
                string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, string.Join(Environment.NewLine, kept) + Environment.NewLine, new UTF8Encoding(false));
                    RestrictFile(temporary);
                    File.Move(temporary, file, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    throw;
                }
            }
            return new(entriesRemoved, filesDeleted, bytesFreed);
        }
    }

    IEnumerable<string> FilesNewestFirst()
    {
        if (!Directory.Exists(DirectoryPath)) return [];
        return Directory.EnumerateFiles(DirectoryPath, "audit-*.jsonl")
            .Select(path => (Path: path, Name: Path.GetFileName(path)))
            .OrderByDescending(x => x.Name, StringComparer.Ordinal)
            .Select(x => x.Path)
            .ToList();
    }

    static bool TryParse(string line, out AuditEntry entry)
    {
        entry = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("at", out var atElement) || atElement.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(atElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                return false;
            string? Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            entry = new AuditEntry(at, Text("user") ?? "", Text("ip"), Text("action") ?? "", Text("result") ?? "", Text("detail"));
            return true;
        }
        catch (JsonException)
        {
            return false;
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
