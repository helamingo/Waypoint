using System.Text;
using Launcher.Core;
using Launcher.Core.BugReports;
using Waypoint.Pob;

namespace Waypoint.Web;

public sealed record WebBugReportsOverview(
    IReadOnlyList<BugReportDocument> Reports,
    int SkippedCount,
    string? Endpoint,
    string RelayInput,
    string DirectoryPath,
    string? Error = null);

public sealed record WebBugReportEdit(string Id, string Summary, string Description, string Category);

public sealed record WebBugReportResult(
    bool Ok,
    string Message,
    BugReportDocument? Report = null,
    string? IssueUrl = null,
    int? IssueNumber = null,
    string? Error = null);

/// <summary>Web presentation and report-factory helpers mirroring the desktop Bug reports tab: redaction previews,
/// localized labels and submission banner state, all backed by the shared <c>Launcher.Core.BugReports</c> store/client.</summary>
public static class WebBugReports
{
    public static BugReportDocument CreateNewReport(RuntimeSnapshot? state, string? serverVersion, string? clientVersion)
    {
        List<string> activeMods = [];
        if (state is not null)
        {
            try
            {
                activeMods = ModCatalog.Read(state)
                    .Where(m => m.Enabled)
                    .Select(m => m.Id)
                    .Order(StringComparer.Ordinal)
                    .ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
            {
                activeMods = [];
            }
        }

        return new BugReportDocument
        {
            SchemaVersion = BugReportLimits.SchemaVersion,
            Id = BugReportId.Generate(),
            CreatedUtc = DateTimeOffset.UtcNow,
            Status = BugReportStatus.Draft,
            Source = BugReportSource.Waypoint,
            Category = BugReportCategory.Gameplay,
            Summary = "",
            Description = "",
            Environment = new BugReportEnvironment
            {
                ServerVersion = serverVersion?.Trim() ?? "",
                ServerCommit = ShortCommit(state?.SourceCommit),
                ClientVersion = clientVersion?.Trim() ?? "",
                Os = Environment.OSVersion.ToString(),
                ActiveMods = activeMods,
            },
            Submission = new BugReportSubmission(),
        };
    }

    public static string FormatRedactedPobPreview(BugReportDocument report, IEnumerable<string> privateNames, IEnumerable<string> privatePaths)
    {
        var scrubbed = BugReportRedactor.RedactReport(report, privateNames, privatePaths);
        return string.IsNullOrWhiteSpace(scrubbed.PobCode)
            ? L.Text("(No PoB code attached)")
            : scrubbed.PobCode;
    }

    public static string FormatRedactedDiagnosticsPreview(BugReportDocument report, IEnumerable<string> privateNames, IEnumerable<string> privatePaths)
    {
        var scrubbed = BugReportRedactor.RedactReport(report, privateNames, privatePaths);
        var sb = new StringBuilder();

        if (scrubbed.Environment is { } env)
        {
            sb.AppendLine("=== Environment ===");
            if (!string.IsNullOrWhiteSpace(env.ServerVersion)) sb.AppendLine($"Server: {env.ServerVersion}");
            if (!string.IsNullOrWhiteSpace(env.ServerCommit)) sb.AppendLine($"Commit: {env.ServerCommit}");
            if (!string.IsNullOrWhiteSpace(env.ClientVersion)) sb.AppendLine($"Client: {env.ClientVersion}");
            if (!string.IsNullOrWhiteSpace(env.Os)) sb.AppendLine($"OS: {env.Os}");
            if (env.ActiveMods is { Count: > 0 }) sb.AppendLine($"Active mods: {string.Join(", ", env.ActiveMods)}");
            sb.AppendLine();
        }

        if (scrubbed.Area is { } area)
        {
            sb.AppendLine("=== Area ===");
            if (!string.IsNullOrWhiteSpace(area.WorldAreaName) || !string.IsNullOrWhiteSpace(area.WorldAreaId))
                sb.AppendLine($"Area: {area.WorldAreaName} ({area.WorldAreaId})");
            if (area.AreaLevel is { } level) sb.AppendLine($"Level: {level}");
            if (area.Seed is { } seed) sb.AppendLine($"Seed: {seed}");
            if (area.X is { } x && area.Y is { } y) sb.AppendLine($"Position: ({x}, {y})");
            sb.AppendLine();
        }

        if (scrubbed.Diagnostics is { } diag)
        {
            if (!string.IsNullOrWhiteSpace(diag.PacketHistory))
            {
                sb.AppendLine("=== Packet History ===");
                sb.AppendLine(diag.PacketHistory.TrimEnd());
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(diag.ServerTrace))
            {
                sb.AppendLine("=== Server Trace ===");
                sb.AppendLine(diag.ServerTrace.TrimEnd());
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(diag.ExtraLogs))
            {
                sb.AppendLine("=== Extra Logs ===");
                sb.AppendLine(diag.ExtraLogs.TrimEnd());
                sb.AppendLine();
            }
        }

        string text = sb.ToString().Trim();
        return text.Length > 0 ? text : L.Text("(No diagnostics attached)");
    }

    public static string StatusLabel(string status) => status switch
    {
        BugReportStatus.Reported => L.Text("Reported"),
        BugReportStatus.Failed => L.Text("Failed"),
        _ => L.Text("Draft"),
    };

    public static string StatusTone(string status) => status switch
    {
        BugReportStatus.Reported => "good",
        BugReportStatus.Failed => "bad",
        _ => "",
    };

    public static string SourceLabel(string source) => source switch
    {
        BugReportSource.InGame => L.Text("In-game"),
        BugReportSource.Crash => L.Text("Crash"),
        _ => L.Text("Waypoint"),
    };

    public static string CategoryLabel(string category) => category switch
    {
        BugReportCategory.Gameplay => L.Text("Gameplay"),
        BugReportCategory.Combat => L.Text("Combat"),
        BugReportCategory.Quest => L.Text("Quest"),
        BugReportCategory.Ui => L.Text("UI"),
        BugReportCategory.Crash => L.Text("Crash"),
        _ => L.Text("Other"),
    };

    public static string DisplaySummary(BugReportDocument report) =>
        string.IsNullOrWhiteSpace(report.Summary) ? L.Text("(Untitled)") : report.Summary;

    public static string ListMeta(BugReportDocument report)
    {
        string code = BugReportId.ShortCode(report.Id);
        string prefix = code.Length > 0 ? $"#{code} · " : "";
        string created = report.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return $"{prefix}{created} · {SourceLabel(report.Source)}";
    }

    public static string DetailMeta(BugReportDocument report) =>
        L.Text("{0} · Created {1:yyyy-MM-dd HH:mm}", SourceLabel(report.Source), report.CreatedUtc.ToLocalTime());

    public sealed record SubmissionDisplay(
        bool ShowBanner,
        bool IsError,
        string Headline,
        string? ValidatedIssueUrl,
        int? IssueNumber)
    {
        public bool HasValidIssueUrl => ValidatedIssueUrl is not null;
    }

    public static SubmissionDisplay GetSubmissionDisplay(BugReportDocument? report)
    {
        if (report is null)
            return new(false, false, "", null, null);

        if (string.Equals(report.Status, BugReportStatus.Reported, StringComparison.Ordinal))
        {
            string? validUrl = BugReportUrl.NormalizeValidGitHubIssueUrl(report.Submission?.IssueUrl);
            int? issueNumber = report.Submission?.IssueNumber is > 0 ? report.Submission.IssueNumber : null;
            string headline = issueNumber is > 0
                ? L.Text("Submitted as GitHub issue #{0}", issueNumber)
                : L.Text("Submitted successfully.");
            return new(true, false, headline, validUrl, issueNumber);
        }

        if (string.Equals(report.Status, BugReportStatus.Failed, StringComparison.Ordinal))
        {
            string err = string.IsNullOrWhiteSpace(report.Submission?.LastError)
                ? L.Text("Submission failed.")
                : report.Submission!.LastError!;
            return new(true, true, L.Text("Last upload failed: {0}", err), null, null);
        }

        return new(false, false, "", null, null);
    }

    public static string FormatSubmittedHeadline(BugReportSendResult result) =>
        result.IssueNumber is > 0
            ? L.Text("Created GitHub issue #{0}.", result.IssueNumber)
            : L.Text("Bug report submitted successfully.");

    static string ShortCommit(string? commit)
    {
        if (string.IsNullOrWhiteSpace(commit)) return "";
        string trimmed = commit.Trim();
        return trimmed.Length > 8 ? trimmed[..8] : trimmed;
    }
}

public sealed partial class WebRuntime
{
    readonly BugReportRelayClient _bugRelay = new();
    readonly SemaphoreSlim _bugReportGate = new(1, 1);
    readonly HashSet<string> _privateNames = new(StringComparer.OrdinalIgnoreCase);
    readonly object _privateNamesLock = new();
    readonly BugReportStore _bugReports;

    public string BugReportsDirectory => _bugReports.DirectoryPath;
    public string? BugRelaySetting => _webSettings.BugRelayUrl;
    public string? BugReportRelayEndpoint => BugReportRelayClient.ResolveEndpoint(_webSettings.BugRelayUrl);

    public WebBugReportsOverview BugReportsOverview()
    {
        var result = _bugReports.LoadAllWithStats();
        return new(result.Reports, result.SkippedCount, BugReportRelayEndpoint, _webSettings.BugRelayUrl ?? "", _bugReports.DirectoryPath);
    }

    void RememberPrivateNames(AccountInventory? inventory)
    {
        if (inventory is null) return;
        lock (_privateNamesLock)
        {
            foreach (var account in inventory.Accounts)
            {
                if (!string.IsNullOrWhiteSpace(account.Name)) _privateNames.Add(account.Name);
                foreach (var character in account.Characters)
                    if (!string.IsNullOrWhiteSpace(character.Name)) _privateNames.Add(character.Name);
            }
        }
    }

    void RememberPrivateNames(IReadOnlyList<PobAccountInfo> accounts)
    {
        lock (_privateNamesLock)
        {
            foreach (var account in accounts)
            {
                if (!string.IsNullOrWhiteSpace(account.Name)) _privateNames.Add(account.Name);
                foreach (var character in account.Characters)
                    if (!string.IsNullOrWhiteSpace(character.Name)) _privateNames.Add(character.Name);
            }
        }
    }

    IReadOnlyList<string> BugReportPrivateNames()
    {
        lock (_privateNamesLock) return [.. _privateNames];
    }

    IReadOnlyList<string> BugReportPrivatePaths()
    {
        var paths = new List<string> { RepoPath };
        if (Snapshot is { } snapshot)
        {
            if (!string.IsNullOrWhiteSpace(snapshot.Root)) paths.Add(snapshot.Root);
            if (!string.IsNullOrWhiteSpace(snapshot.SaveDatabase)) paths.Add(snapshot.SaveDatabase);
        }
        if (!string.IsNullOrWhiteSpace(Options.DataDirectory)) paths.Add(Options.DataDirectory);
        return [.. paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public string BugReportPobPreview(BugReportDocument report) =>
        WebBugReports.FormatRedactedPobPreview(report, BugReportPrivateNames(), BugReportPrivatePaths());

    public string BugReportDiagnosticsPreview(BugReportDocument report) =>
        WebBugReports.FormatRedactedDiagnosticsPreview(report, BugReportPrivateNames(), BugReportPrivatePaths());

    string BugReportServerVersion()
    {
        try { return LocalExileReleases.Installed(RepoPath)?.ToString() ?? ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return ""; }
    }

    string BugReportClientVersion()
    {
        try
        {
            string client = Path.Combine(RepoPath, "Client");
            if (!Directory.Exists(client)) return "";
            ClientLocator.Supported(RepoPath);
            return ClientLocator.BuildOf(client) ?? "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "";
        }
    }

    string? ValidateBugReportFields(WebBugReportEdit edit, BugReportDocument report)
    {
        string summary = edit.Summary ?? "";
        string description = edit.Description ?? "";
        if (summary.Length > BugReportLimits.MaxSummaryLength)
            return L.Text("The summary is too long (maximum {0} characters).", BugReportLimits.MaxSummaryLength);
        if (description.Length > BugReportLimits.MaxDescriptionLength)
            return L.Text("The description is too long (maximum {0} characters).", BugReportLimits.MaxDescriptionLength);
        report.Summary = summary.Trim();
        report.Description = description;
        report.Category = BugReportCategory.IsValid(edit.Category) ? edit.Category : BugReportCategory.Other;
        return null;
    }

    public async Task<WebBugReportResult> CreateBugReportAsync(string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _bugReportGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            var fresh = WebBugReports.CreateNewReport(Snapshot, BugReportServerVersion(), BugReportClientVersion());
            try
            {
                _bugReports.Save(fresh);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Audit.Write(user, null, "bug:create", "failed", e.Message);
                return new(false, L.Text("Could not create bug report") + ": " + e.Message);
            }
            Audit.Write(user, null, "bug:create", "ok", fresh.Id);
            return new(true, "", fresh.Clone());
        }
        finally { _bugReportGate.Release(); }
    }

    public async Task<WebBugReportResult> SaveBugReportAsync(WebBugReportEdit edit, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _bugReportGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!BugReportId.IsValid(edit.Id) || _bugReports.Load(edit.Id) is not { } report)
                return new(false, L.Text("The bug report was not found."));
            if (string.Equals(report.Status, BugReportStatus.Reported, StringComparison.Ordinal))
                return new(false, L.Text("This report has already been submitted."), report.Clone());
            if (ValidateBugReportFields(edit, report) is { } invalid)
                return new(false, invalid, report.Clone());
            try
            {
                _bugReports.Save(report);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Audit.Write(user, null, "bug:save", "failed", $"{report.Id}: {e.Message}");
                return new(false, L.Text("Could not save bug report") + ": " + e.Message, report.Clone());
            }
            Audit.Write(user, null, "bug:save", "ok", report.Id);
            string label = string.IsNullOrWhiteSpace(report.Summary) ? report.Id : report.Summary.Trim();
            return new(true, L.Text("Saved {0}", label), report.Clone());
        }
        finally { _bugReportGate.Release(); }
    }

    public async Task<WebBugReportResult> DeleteBugReportAsync(string? id, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _bugReportGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (string.IsNullOrWhiteSpace(id) || !BugReportId.IsValid(id))
                return new(false, L.Text("The bug report was not found."));
            if (!_bugReports.Delete(id))
            {
                Audit.Write(user, null, "bug:delete", "failed", id);
                return new(false, L.Text("The bug report file could not be deleted from disk."));
            }
            Audit.Write(user, null, "bug:delete", "ok", id);
            return new(true, L.Text("Deleted {0}", id));
        }
        finally { _bugReportGate.Release(); }
    }

    public async Task<WebBugReportResult> SendBugReportAsync(WebBugReportEdit edit, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _bugReportGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!BugReportId.IsValid(edit.Id) || _bugReports.Load(edit.Id) is not { } report)
                return new(false, L.Text("The bug report was not found."));
            if (string.Equals(report.Status, BugReportStatus.Reported, StringComparison.Ordinal))
                return new(false, L.Text("This report has already been submitted."), report.Clone());
            if (ValidateBugReportFields(edit, report) is { } invalid)
                return new(false, invalid, report.Clone());
            string summary = report.Summary.Trim();
            if (summary.Length < BugReportLimits.MinSummaryLength)
                return new(false, L.Text("Please enter a summary of at least {0} characters before sending.", BugReportLimits.MinSummaryLength), report.Clone());
            report.Summary = summary;
            string? endpoint = BugReportRelayEndpoint;
            if (endpoint is null)
                return new(false, L.Text("No bug report relay endpoint is configured. Set LOCALEXILE_BUG_RELAY_URL or configure it in settings."), report.Clone());
            try { _bugReports.Save(report); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                Audit.Write(user, null, "bug:send", "failed", $"{report.Id}: save: {e.Message}");
                return new(false, L.Text("Could not save bug report") + ": " + e.Message, report.Clone());
            }
            var sending = report.Clone();
            Audit.Write(user, null, "bug:send", "attempt", $"{report.Id}: {endpoint}");
            BugReportSendResult sent;
            try
            {
                sent = await _bugRelay.SendAsync(sending, endpoint, _bugReports, BugReportPrivateNames(), BugReportPrivatePaths(), cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Audit.Write(user, null, "bug:send", "cancelled", report.Id);
                return new(false, L.Text("The upload was cancelled."), _bugReports.Load(report.Id) ?? report.Clone());
            }
            var stored = _bugReports.Load(report.Id) ?? sending;
            if (!sent.Ok)
            {
                Audit.Write(user, null, "bug:send", "failed", $"{report.Id}: {sent.Error ?? ""}");
                return new(false,
                    string.IsNullOrWhiteSpace(sent.Error) ? L.Text("Submission failed.") : sent.Error!,
                    stored.Clone(), Error: sent.Error);
            }
            string? issueUrl = BugReportUrl.NormalizeValidGitHubIssueUrl(sent.IssueUrl);
            Audit.Write(user, null, "bug:send", "ok", $"{report.Id}: {(sent.IssueNumber is { } number ? $"#{number}" : sent.IssueUrl ?? "submitted")}");
            return new(true, WebBugReports.FormatSubmittedHeadline(sent), stored.Clone(), issueUrl, sent.IssueNumber);
        }
        finally { _bugReportGate.Release(); }
    }

    public async Task<WebOperationResult?> SaveBugRelayAsync(string? url, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _bugReportGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string raw = (url ?? "").Trim();
            if (raw.Length == 0)
            {
                _webSettings.BugRelayUrl = null;
            }
            else
            {
                bool disabled = raw.Equals("off", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("disabled", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("none", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("false", StringComparison.OrdinalIgnoreCase)
                    || raw.Equals("0", StringComparison.Ordinal);
                if (!disabled && BugReportRelayClient.ResolveEndpoint(raw, envOverride: "") is null)
                    return new(false, L.Text("Enter a valid HTTPS bug relay URL (or 'off' to disable uploads)."), Snapshot);
                _webSettings.BugRelayUrl = raw;
            }
            Audit.Write(user, null, "bug:relay", "ok", _webSettings.BugRelayUrl ?? "(default)");
            return new(true, L.Text("Relay endpoint saved."), Snapshot);
        }
        finally { _bugReportGate.Release(); }
    }
}
