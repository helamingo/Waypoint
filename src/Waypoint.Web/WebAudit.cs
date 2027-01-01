using System.Globalization;
using System.Text;
using System.Text.Json;
using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebAuditPrunePlan(int Days, DateTimeOffset Cutoff, int EntriesToRemove, int EntriesToKeep, int FilesToDelete, long BytesFreed);
public sealed record WebAuditPruneResult(bool Ok, string Message, AuditPruneResult? Result = null);

/// <summary>Pure filtering and export formats for the audit page and its Admin export endpoint.</summary>
public static class WebAuditExport
{
    public static List<AuditEntry> Filter(IEnumerable<AuditEntry> entries, string? search, string? result, DateTime? from, DateTime? to)
    {
        IEnumerable<AuditEntry> query = entries;
        if (!string.IsNullOrWhiteSpace(result))
            query = query.Where(e => string.Equals(e.Result, result, StringComparison.OrdinalIgnoreCase));
        if (from is { } fromDate) query = query.Where(e => e.At.LocalDateTime.Date >= fromDate.Date);
        if (to is { } toDate) query = query.Where(e => e.At.LocalDateTime.Date <= toDate.Date);
        string q = (search ?? "").Trim();
        if (q.Length > 0)
        {
            bool Has(string? value) => value?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
            query = query.Where(e => Has(e.User) || Has(e.RemoteIp) || Has(e.Action) || Has(e.Result) || Has(e.Detail));
        }
        return [.. query];
    }

    /// <summary>UTF-8 CSV with a BOM for spreadsheets, ISO-8601 UTC timestamps and formula-injection neutralising.</summary>
    public static byte[] Csv(IEnumerable<AuditEntry> entries)
    {
        var text = new StringBuilder("at,user,ip,action,result,detail\r\n");
        foreach (var entry in entries)
        {
            text.Append(CsvField(entry.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))).Append(',')
                .Append(CsvField(entry.User)).Append(',')
                .Append(CsvField(entry.RemoteIp ?? "")).Append(',')
                .Append(CsvField(entry.Action)).Append(',')
                .Append(CsvField(entry.Result)).Append(',')
                .Append(CsvField(entry.Detail ?? "")).Append("\r\n");
        }
        byte[] body = new UTF8Encoding(false).GetBytes(text.ToString());
        byte[] preamble = Encoding.UTF8.GetPreamble();
        byte[] result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    /// <summary>UTF-8 JSON Lines in the audit file's own shape.</summary>
    public static byte[] JsonLines(IEnumerable<AuditEntry> entries)
    {
        var text = new StringBuilder();
        foreach (var entry in entries)
        {
            var row = new
            {
                at = entry.At.ToUniversalTime(),
                user = entry.User,
                ip = entry.RemoteIp,
                action = entry.Action,
                result = entry.Result,
                detail = entry.Detail,
            };
            text.Append(JsonSerializer.Serialize(row)).Append('\n');
        }
        return new UTF8Encoding(false).GetBytes(text.ToString());
    }

    static string CsvField(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        bool quote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        return quote ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}

public sealed partial class WebRuntime
{
    public IReadOnlyList<AuditEntry> RecentAuditEntries(int maxEntries = 1000) => Audit.ReadRecent(maxEntries);

    public AuditLogStats AuditDirectoryStats() => Audit.Stats();

    public WebAuditPrunePlan PlanAuditPrune(int days)
    {
        if (days is < 1 or > 3650)
            throw new ArgumentException(L.Text("Retention must be between {0} and {1} days.", 1, 3650));
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
        var plan = Audit.PlanPrune(cutoff);
        return new(days, cutoff, plan.EntriesToRemove, plan.EntriesToKeep, plan.FilesToDelete, plan.BytesFreed);
    }

    public WebAuditPruneResult PruneAudit(DateTimeOffset cutoff, string? actor = null)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        try
        {
            if (cutoff > DateTimeOffset.UtcNow.AddDays(-1))
                throw new ArgumentException(L.Text("Audit entries from the last day cannot be removed by retention."));
            var result = Audit.Prune(cutoff);
            Audit.Write(user, null, "audit:prune", "ok",
                $"cutoff {cutoff.ToUniversalTime():O}: removed {result.EntriesRemoved} entries, {result.FilesDeleted} file(s)");
            return new(true, L.Text("Removed {0} audit entries ({1} file(s)).", result.EntriesRemoved, result.FilesDeleted), result);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Audit.Write(user, null, "audit:prune", "failed", e.Message);
            return new(false, e.Message);
        }
    }
}
