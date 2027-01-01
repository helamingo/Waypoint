using System.Globalization;
using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebBackupRetentionPlan(int Keep, int Total, IReadOnlyList<SaveBackup> Remove, long BytesFreed)
{
    public IReadOnlyList<string> RemoveIds => [.. Remove.Select(b => b.Id)];
    public string Target => Keep.ToString(CultureInfo.InvariantCulture) + "|" + string.Join(",", RemoveIds);
}

public static class WebBackupRetention
{
    public const int MinKeep = 1;
    public const int MaxKeep = 1000;

    public static void ValidateKeep(int keep)
    {
        if (keep is < MinKeep or > MaxKeep)
            throw new ArgumentException(L.Text("Keep between {0} and {1} backups.", MinKeep, MaxKeep));
    }

    /// <summary>Newest <paramref name="keep"/> backups stay; every older one is listed for removal.</summary>
    public static WebBackupRetentionPlan Plan(IEnumerable<SaveBackup> backupsNewestFirst, int keep)
    {
        ValidateKeep(keep);
        var ordered = backupsNewestFirst.OrderByDescending(b => b.CreatedUtc).ToList();
        var remove = ordered.Skip(keep).ToList();
        return new(keep, ordered.Count, remove, remove.Sum(b => b.Bytes));
    }
}

public sealed partial class WebRuntime
{
    /// <summary>Test hook replacing the adapter's DeleteBackup process for retention tests.</summary>
    internal Func<string, CancellationToken, Task<BridgeResult>>? BackupDeleteOverride { get; set; }

    public WebBackupRetentionPlan PlanBackupRetention(int keep)
    {
        var state = Snapshot ?? throw new InvalidOperationException(L.Text("Refresh the checkout first."));
        return WebBackupRetention.Plan(BackupCatalog.Read(state), keep);
    }

    /// <summary>
    /// Deletes the backups older than the newest <paramref name="keep"/> through the adapter's validated DeleteBackup
    /// one by one under one busy/lock period. <paramref name="expectedRemoveIds"/> is the list the administrator
    /// previewed; when it no longer matches the catalog, nothing is removed. Audited as backups:prune.
    /// </summary>
    public async Task<WebOperationResult?> PruneBackupsAsync(int keep, IReadOnlyList<string>? expectedRemoveIds = null,
        string? actor = null, CancellationToken cancellation = default)
    {
        if (!HasLocalExile) return new(false, L.Text("LocalExile is not installed yet. Open Install & setup to download a release."), Snapshot);
        if (BackupDeleteOverride is null && !PowerShellAvailable) return new(false, PowerShellMissingMessage, Snapshot);
        if (Snapshot is not { } state) return new(false, L.Text("Refresh the checkout first."), Snapshot);
        WebBackupRetentionPlan plan;
        try { plan = WebBackupRetention.Plan(BackupCatalog.Read(state), keep); }
        catch (ArgumentException e) { return new(false, e.Message, Snapshot); }
        if (expectedRemoveIds is not null && !plan.RemoveIds.SequenceEqual(expectedRemoveIds, StringComparer.Ordinal))
            return new(false, L.Text("The backup list changed. Preview retention again."), Snapshot);
        if (plan.Remove.Count == 0) return new(true, L.Text("No backups to remove."), Snapshot);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), Snapshot, Busy: true);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!await EnterAsync(L.Text("Prune old backups")).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."), Snapshot, Busy: true);
        int removed = 0;
        try
        {
            AppendOutput($"> Prune old backups: keeping newest {keep} of {plan.Total}");
            foreach (var backup in plan.Remove)
            {
                cancellation.ThrowIfCancellationRequested();
                AppendOutput($"Deleting backup {backup.Id}…");
                var result = BackupDeleteOverride is { } delete
                    ? await delete(backup.Id, cancellation).ConfigureAwait(false)
                    : await _client.RunAsync(Settings, "DeleteBackup", log: AppendOutput, cancellation: cancellation,
                        backupId: backup.Id).ConfigureAwait(false);
                if (result.Snapshot is not null) Snapshot = result.Snapshot;
                if (result.Cancelled)
                {
                    Audit.Write(user, null, "backups:prune", "cancelled", $"removed {removed} of {plan.Remove.Count}");
                    AppendOutput("Prune old backups: cancelled");
                    return new(false, result.Message, Snapshot, Cancelled: true);
                }
                if (!result.Ok)
                {
                    LastFailure = result.Message;
                    Audit.Write(user, null, "backups:prune", "failed", $"removed {removed} of {plan.Remove.Count}: {result.Message}");
                    AppendOutput($"Prune old backups: failed: {result.Message}");
                    return new(false, result.Message, Snapshot);
                }
                removed++;
            }
            Audit.Write(user, null, "backups:prune", "ok",
                $"kept {keep}, removed {removed} backup(s), {plan.BytesFreed} bytes ({string.Join(", ", plan.RemoveIds)})");
            AppendOutput($"Prune old backups: done ({removed} removed)");
            return new(true, L.Text("Removed {0} old backup(s).", removed), Snapshot);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "backups:prune", "cancelled", $"removed {removed} of {plan.Remove.Count}");
            AppendOutput("Prune old backups: cancelled");
            return new(false, L.Text("Operation cancelled."), Snapshot, Cancelled: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException
            or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LastFailure = e.Message;
            Audit.Write(user, null, "backups:prune", "failed", $"removed {removed} of {plan.Remove.Count}: {e.Message}");
            AppendOutput($"Prune old backups: failed: {e.Message}");
            return new(false, e.Message, Snapshot);
        }
        finally { Leave(); }
    }
}
