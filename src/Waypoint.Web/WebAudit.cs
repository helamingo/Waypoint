using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebAuditPrunePlan(int Days, DateTimeOffset Cutoff, int EntriesToRemove, int EntriesToKeep, int FilesToDelete, long BytesFreed);
public sealed record WebAuditPruneResult(bool Ok, string Message, AuditPruneResult? Result = null);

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
