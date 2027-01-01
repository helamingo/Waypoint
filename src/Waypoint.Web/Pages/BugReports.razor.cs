using Launcher.Core;
using Launcher.Core.BugReports;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace Waypoint.Web.Pages;

public partial class BugReports
{
    sealed record PendingSend(string Token, string Endpoint);
    sealed record PendingDelete(string Token, string Id);

    IReadOnlyList<BugReportDocument> _reports = [];
    int _skippedCount;
    string? _endpoint;
    string _relayInput = "";
    string? _selectedId;
    BugReportDocument? _selected;
    string _summary = "";
    string _description = "";
    string _category = BugReportCategory.Gameplay;
    string _pobPreview = "";
    string _diagnosticsPreview = "";
    bool _busy;
    bool _savingRelay;
    string? _message;
    bool _messageOk;
    bool _copiedIssueLink;
    PendingSend? _pendingSend;
    PendingDelete? _pendingDelete;

    protected override void OnInitialized()
    {
        try
        {
            var overview = Runtime.BugReportsOverview();
            ApplyOverview(overview, null);
            if (overview.Error is not null) Fail(overview.Error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
    }

    string RelayStatus => _endpoint is not null
        ? L.Text("Relay endpoint: {0}", _endpoint)
        : L.Text("Local-only mode: no relay endpoint configured (set LOCALEXILE_BUG_RELAY_URL to enable uploads).");

    string CountText => _skippedCount > 0
        ? L.Text("{0} ({1} skipped)", _reports.Count, _skippedCount)
        : _reports.Count.ToString();

    string SendTitle => _selected is { } report && report.Status == BugReportStatus.Reported
        ? L.Text("This report has already been submitted.")
        : _endpoint is null
            ? L.Text("No relay endpoint configured. Save locally or set LOCALEXILE_BUG_RELAY_URL.")
            : L.Text("Preview and confirm upload to {0}", _endpoint);

    void ApplyOverview(WebBugReportsOverview overview, string? selectId)
    {
        _reports = overview.Reports;
        _skippedCount = overview.SkippedCount;
        _endpoint = overview.Endpoint;
        _relayInput = overview.RelayInput;
        BugReportDocument? match = selectId is not null
            ? _reports.FirstOrDefault(r => string.Equals(r.Id, selectId, StringComparison.Ordinal))
            : _selectedId is not null
                ? _reports.FirstOrDefault(r => string.Equals(r.Id, _selectedId, StringComparison.Ordinal))
                : null;
        match ??= _reports.FirstOrDefault();
        ShowReport(match?.Clone());
    }

    void ShowReport(BugReportDocument? report)
    {
        _selected = report;
        _selectedId = report?.Id;
        _pendingSend = null;
        _pendingDelete = null;
        _copiedIssueLink = false;
        if (report is null)
        {
            _summary = "";
            _description = "";
            _category = BugReportCategory.Gameplay;
            _pobPreview = "";
            _diagnosticsPreview = "";
            return;
        }
        _summary = report.Summary ?? "";
        _description = report.Description ?? "";
        _category = BugReportCategory.IsValid(report.Category) ? report.Category : BugReportCategory.Other;
        UpdatePreviews(report);
    }

    void UpdatePreviews(BugReportDocument report)
    {
        var preview = report.Clone();
        preview.Summary = _summary;
        preview.Description = _description;
        preview.Category = _category;
        _pobPreview = Runtime.BugReportPobPreview(preview);
        _diagnosticsPreview = Runtime.BugReportDiagnosticsPreview(preview);
    }

    WebBugReportEdit BuildEdit() =>
        new(_selected?.Id ?? "", _summary ?? "", _description ?? "", _category ?? BugReportCategory.Gameplay);

    async Task<string> User() => (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name ?? "web";

    void Fail(string text)
    {
        _messageOk = false;
        _message = text;
    }

    void SelectReport(BugReportDocument report)
    {
        if (_busy) return;
        _message = null;
        ShowReport(report.Clone());
    }

    void Refresh()
    {
        if (_busy) return;
        _message = null;
        try
        {
            var overview = Runtime.BugReportsOverview();
            ApplyOverview(overview, _selectedId);
            if (overview.Error is not null) Fail(overview.Error);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
    }

    async Task NewReportAsync()
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        _pendingSend = null;
        _pendingDelete = null;
        try
        {
            var result = await Runtime.CreateBugReportAsync(await User());
            if (!result.Ok)
            {
                Fail(result.Message);
                return;
            }
            var overview = Runtime.BugReportsOverview();
            ApplyOverview(overview, result.Report?.Id);
            _message = overview.Error;
            _messageOk = overview.Error is null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task SaveDraftAsync()
    {
        if (_busy || _selected is null) return;
        _busy = true;
        _message = null;
        _pendingSend = null;
        _pendingDelete = null;
        string id = _selected.Id;
        try
        {
            var result = await Runtime.SaveBugReportAsync(BuildEdit(), await User());
            if (!result.Ok)
            {
                Fail(result.Message);
                return;
            }
            var overview = Runtime.BugReportsOverview();
            ApplyOverview(overview, id);
            _messageOk = true;
            _message = result.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task RequestSendAsync()
    {
        if (_busy || _selected is null) return;
        _message = null;
        _pendingDelete = null;
        _pendingSend = null;
        string summary = (_summary ?? "").Trim();
        if (summary.Length < BugReportLimits.MinSummaryLength)
        {
            Fail(L.Text("Please enter a summary of at least {0} characters before sending.", BugReportLimits.MinSummaryLength));
            return;
        }
        if (_endpoint is null)
        {
            Fail(L.Text("No bug report relay endpoint is configured. Set LOCALEXILE_BUG_RELAY_URL or configure it in settings."));
            return;
        }
        string user = await User();
        string token = Confirmations.Create("bug:send", _selected.Id, user);
        _pendingSend = new PendingSend(token, _endpoint);
    }

    void CancelSend()
    {
        _pendingSend = null;
        _message = null;
    }

    async Task ConfirmSendAsync()
    {
        if (_busy || _pendingSend is not { } sending || _selected is null) return;
        _pendingSend = null;
        string user = await User();
        if (!Confirmations.Consume(sending.Token, "bug:send", _selected.Id, user))
        {
            Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
            return;
        }
        _busy = true;
        _message = null;
        string id = _selected.Id;
        try
        {
            var result = await Runtime.SendBugReportAsync(BuildEdit(), user);
            var overview = Runtime.BugReportsOverview();
            ApplyOverview(overview, id);
            if (result.Ok)
            {
                _messageOk = true;
                _message = result.Message;
            }
            else
            {
                _messageOk = false;
                _message = L.Text("Bug report upload failed") + ": " +
                    L.Text("The report was saved locally with Failed status so you can retry later.\n\n{0}", result.Message);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task CopyIssueLinkAsync()
    {
        string? url = BugReportUrl.NormalizeValidGitHubIssueUrl(_selected?.Submission?.IssueUrl);
        if (url is null) return;
        bool copied = false;
        try { copied = await JS.InvokeAsync<bool>("waypointCopy", url); }
        catch (Exception e) when (e is JSException or InvalidOperationException or TaskCanceledException) { }
        if (!copied)
        {
            Fail(L.Text("Could not copy to clipboard"));
            return;
        }
        _copiedIssueLink = true;
        _messageOk = true;
        _message = L.Text("Copied");
    }

    async Task RequestDeleteAsync()
    {
        if (_busy || _selected is null) return;
        _message = null;
        _pendingSend = null;
        _pendingDelete = null;
        string user = await User();
        string token = Confirmations.Create("bug:delete", _selected.Id, user);
        _pendingDelete = new PendingDelete(token, _selected.Id);
    }

    void CancelDelete()
    {
        _pendingDelete = null;
        _message = null;
    }

    async Task ConfirmDeleteAsync()
    {
        if (_busy || _pendingDelete is not { } deleting) return;
        _pendingDelete = null;
        string user = await User();
        if (!Confirmations.Consume(deleting.Token, "bug:delete", deleting.Id, user))
        {
            Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
            return;
        }
        _busy = true;
        _message = null;
        try
        {
            var result = await Runtime.DeleteBugReportAsync(deleting.Id, user);
            if (!result.Ok)
            {
                Fail(result.Message);
                return;
            }
            _selectedId = null;
            var overview = Runtime.BugReportsOverview();
            ApplyOverview(overview, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task SaveRelayAsync()
    {
        if (_busy || _savingRelay) return;
        _savingRelay = true;
        _message = null;
        _pendingSend = null;
        _pendingDelete = null;
        try
        {
            var result = await Runtime.SaveBugRelayAsync(_relayInput, await User());
            _messageOk = result?.Ok == true;
            _message = result?.Message ?? L.Text("Another operation is already running.");
            if (result?.Ok == true)
            {
                _endpoint = Runtime.BugReportRelayEndpoint;
                _relayInput = Runtime.BugRelaySetting ?? "";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _savingRelay = false; }
    }
}
