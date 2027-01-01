using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebAutoBackupSaveResult(bool Ok, string Message);

public sealed record WebAutoBackupCheckResult(bool Ran, bool Ok, string Message);

public sealed partial class WebRuntime
{
    readonly SemaphoreSlim _autoBackupGate = new(1, 1);
    DateTimeOffset? _autoBackupAttemptUtc;

    public WebAutoBackupSettings AutoBackupSettings => _webSettings.AutoBackupSettings;

    public WebAutoBackupSaveResult SaveAutoBackupSettings(WebAutoBackupSettings settings, string? actor = null)
    {
        if (settings.IntervalHours is < 1 or > 720)
            return new(false, L.Text("Automatic backup interval must be between 1 and 720 hours."));
        _webSettings.SaveAutoBackupSettings(settings);
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        Audit.Write(user, null, "settings:auto-backup", "ok", $"enabled={settings.Enabled}, intervalHours={settings.IntervalHours}");
        return new(true, L.Text("Scheduled backup settings saved."));
    }

    /// <summary>
    /// Runs a backup when scheduled backups are enabled, the newest backup is older than the interval, and no other
    /// operation is busy. Called by the host's periodic background service; tests call it with an explicit time.
    /// </summary>
    public async Task<WebAutoBackupCheckResult> CheckDueAutoBackupAsync(DateTimeOffset? now = null, CancellationToken cancellation = default)
    {
        var settings = AutoBackupSettings;
        if (!settings.Enabled) return new(false, false, L.Text("Scheduled backups are off."));
        if (!await _autoBackupGate.WaitAsync(0, cancellation).ConfigureAwait(false))
            return new(false, false, L.Text("Another operation is already running."));
        try
        {
            if (IsBusy) return new(false, false, L.Text("Another operation is running."));
            if (Snapshot is not { } state) return new(false, false, L.Text("Refresh the checkout first."));
            var moment = now ?? DateTimeOffset.UtcNow;
            var interval = TimeSpan.FromHours(settings.IntervalHours);
            var backups = BackupCatalog.Read(state);
            DateTimeOffset? latest = backups.Length > 0 ? backups.Max(b => b.CreatedUtc) : null;
            bool due = latest is null || moment - latest >= interval;
            if (due && _autoBackupAttemptUtc is { } attempt && moment - attempt < interval) due = false;
            if (!due) return new(false, false, L.Text("The next scheduled backup is not due yet."));
            _autoBackupAttemptUtc = moment;
            var result = await OperateAsync("Backup", "Scheduled backup", cancellation: cancellation, actor: "auto-backup",
                displayTitle: L.Text("Scheduled backup"), auditAction: "backups:auto", auditDetail: L.Text("Scheduled backup")).ConfigureAwait(false);
            if (result is null)
            {
                _autoBackupAttemptUtc = null;
                return new(false, false, L.Text("Another operation is running."));
            }
            return new(true, result.Ok, result.Ok ? L.Text("Scheduled backup created.") : result.Message);
        }
        finally { _autoBackupGate.Release(); }
    }
}
