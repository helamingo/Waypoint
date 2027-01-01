using System.Globalization;
using Launcher.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace Waypoint.Web.Pages;

public partial class Versions
{
    WebVersionSnapshot? _snapshot;
    bool _loading = true;
    bool _busy;
    bool _started;
    bool _disposed;
    bool _showPulls;
    bool _freshSaves;
    string _search = "";
    string _output = "";
    string? _runState;
    string? _message;
    bool _messageOk;
    WebVersionSwitchRequest? _pendingSwitch;
    WebVersionConfirmation? _pendingConfirm;
    string? _pendingSwitchToken;
    List<string>? _pendingCleanup;
    string? _pendingCleanupToken;
    LauncherStash? _restorePrompt;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _started) return;
        _started = true;
        Runtime.Changed += OnRuntimeChanged;
        Runtime.Output += OnRuntimeOutput;
        try
        {
            if (Runtime.IsCheckout && Runtime.Snapshot is null && !Runtime.IsBusy)
                await Runtime.RefreshAsync();
            await ReadSnapshotAsync(false);
        }
        finally
        {
            _loading = false;
            if (!_disposed) StateHasChanged();
        }
    }

    void OnRuntimeChanged()
    {
        if (!_disposed) _ = InvokeAsync(StateHasChanged);
    }

    void OnRuntimeOutput(string line)
    {
        if (!_disposed) _ = InvokeAsync(StateHasChanged);
    }

    static string StyleWidth(double fraction) =>
        $"width:{Math.Clamp(fraction * 100d, 0d, 100d).ToString("0.#", CultureInfo.InvariantCulture)}%";

    bool Busy => _busy || Runtime.IsBusy;

    async Task<string> User() => (await Auth.GetAuthenticationStateAsync()).User.Identity?.Name ?? "web";

    void Fail(string text)
    {
        _messageOk = false;
        _message = text;
    }

    async Task ReadSnapshotAsync(bool fetch, string? actor = null)
    {
        try
        {
            var snapshot = await Runtime.VersionsAsync(fetch, actor);
            _snapshot = snapshot;
            _output = snapshot.Output;
            _runState = snapshot.Message;
            if (snapshot.Message is not null && !snapshot.MessageOk) Fail(snapshot.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            _snapshot = null;
            Fail(e.Message);
        }
    }

    void ClearPending()
    {
        _pendingSwitch = null;
        _pendingConfirm = null;
        _pendingSwitchToken = null;
        _pendingCleanup = null;
        _pendingCleanupToken = null;
    }

    void CancelPending()
    {
        ClearPending();
        _message = null;
    }

    async Task FetchAsync()
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        ClearPending();
        try
        {
            await ReadSnapshotAsync(true, await User());
            if (_snapshot?.MessageOk == true) _messageOk = true;
            else if (_snapshot?.Message is { } error) Fail(error);
        }
        finally { _busy = false; }
    }

    void ShowBranches() => _showPulls = false;
    void ShowPulls() => _showPulls = true;

    async Task BackToDefaultAsync()
    {
        if (_snapshot is not { DefaultBranch: { Length: > 0 } branch }) return;
        await StartSwitchAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: branch));
    }

    async Task SwitchBranchAsync(string branch) =>
        await StartSwitchAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: branch));

    async Task SwitchPullAsync(int number) =>
        await StartSwitchAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.PullRequest, PullNumber: number));

    async Task UpdateAsync() =>
        await StartSwitchAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Update));

    static string SwitchKey(WebVersionSwitchRequest request) => $"{request.Kind}|{request.Branch}|{request.PullNumber}";

    async Task StartSwitchAsync(WebVersionSwitchRequest request)
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        _restorePrompt = null;
        ClearPending();
        try
        {
            string user = await User();
            var effective = request with { FreshSaves = request.FreshSaves || _freshSaves };
            var result = await Runtime.SwitchVersionAsync(effective, user);
            _output = Runtime.VersionOutput;
            if (result.NeedsConfirmation && result.Confirmation is { } confirmation)
            {
                _pendingSwitch = effective;
                _pendingConfirm = confirmation;
                _pendingSwitchToken = Confirmations.Create("versions:switch", SwitchKey(effective), user);
            }
            else
            {
                _messageOk = result.Ok && !result.FreshSavesFailed;
                _message = result.Message;
                await ReadSnapshotAsync(false);
                _output = Runtime.VersionOutput;
                if (result.Ok && effective.Kind != WebVersionSwitchKind.Update && _snapshot?.Current is { } currentBranch)
                    _restorePrompt = _snapshot.Stashes.FirstOrDefault(s => s.Branch == currentBranch);
                if (result.Ok && !result.FreshSavesFailed && effective.Kind != WebVersionSwitchKind.Update && effective.FreshSaves) _freshSaves = false;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task ConfirmSwitchAsync()
    {
        if (_busy || _pendingSwitch is not { } request || _pendingConfirm is not { } confirmation || _pendingSwitchToken is not { } token) return;
        string user = await User();
        if (!Confirmations.Consume(token, "versions:switch", SwitchKey(request), user))
        {
            ClearPending();
            Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
            return;
        }
        var confirmed = request with
        {
            AllowStash = confirmation.StashChanges,
            AllowStopServers = confirmation.StopServers,
            AllowForkPull = confirmation.ForkTrustRequired,
            AllowUnverifiedPull = confirmation.PullOriginUnverified,
            FreshSaves = _freshSaves,
        };
        await StartSwitchAsync(confirmed);
    }

    void DismissRestorePrompt() => _restorePrompt = null;

    async Task RestoreStashAsync(LauncherStash stash)
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        _restorePrompt = null;
        ClearPending();
        try
        {
            var result = await Runtime.RestoreVersionStashAsync(stash.Ref, await User());
            _output = Runtime.VersionOutput;
            _messageOk = result.Ok;
            _message = result.Message;
            await ReadSnapshotAsync(false);
            _output = Runtime.VersionOutput;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task RequestCleanupAsync()
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        ClearPending();
        try
        {
            var plan = await Runtime.StalePullRequestBranchesAsync();
            if (plan.Error is not null)
            {
                Fail(plan.Error);
            }
            else if (plan.Branches.Count == 0)
            {
                _messageOk = true;
                _message = L.Text("No branches of closed pull requests to delete.");
            }
            else
            {
                _pendingCleanup = [.. plan.Branches];
                _pendingCleanupToken = Confirmations.Create("versions:cleanup", "cleanup", await User());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task ConfirmCleanupAsync()
    {
        if (_busy || _pendingCleanup is not { } branches || _pendingCleanupToken is not { } token) return;
        string user = await User();
        _pendingCleanup = null;
        _pendingCleanupToken = null;
        if (!Confirmations.Consume(token, "versions:cleanup", "cleanup", user))
        {
            Fail(L.Text("The confirmation expired or belongs to another session. Request it again."));
            return;
        }
        _busy = true;
        _message = null;
        try
        {
            var result = await Runtime.CleanUpPullRequestBranchesAsync(branches, user);
            _output = Runtime.VersionOutput;
            _messageOk = result.Ok;
            _message = result.Message;
            await ReadSnapshotAsync(false);
            _output = Runtime.VersionOutput;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task BuildCheckoutAsync()
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        ClearPending();
        try
        {
            var result = await Runtime.BuildCheckoutAsync(await User());
            _messageOk = result?.Ok == true;
            _message = result?.Message ?? L.Text("Another operation is already running.");
            await ReadSnapshotAsync(false);
            _output = Runtime.VersionOutput;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    async Task ReloadGameDataAsync()
    {
        if (_busy) return;
        _busy = true;
        _message = null;
        ClearPending();
        try
        {
            var result = await Runtime.ReloadGameDataAsync(await User());
            _messageOk = result?.Ok == true;
            _message = result?.Message ?? L.Text("Another operation is already running.");
            await ReadSnapshotAsync(false);
            _output = Runtime.VersionOutput;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Fail(e.Message);
        }
        finally { _busy = false; }
    }

    void ClearOutputAsync()
    {
        Runtime.ClearVersionOutput();
        _output = "";
    }

    IReadOnlyList<RemoteBranch> FilteredBranches
    {
        get
        {
            if (_snapshot is null) return [];
            string q = _search.Trim();
            bool Has(string? value) => q.Length == 0 || value?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
            return [.. _snapshot.Branches
                .Where(b => Has(b.Name) || Has(b.Subject) || Has(b.Author))
                .OrderByDescending(b => b.Name == _snapshot.DefaultBranch)
                .ThenByDescending(b => b.Source)
                .ThenByDescending(b => b.Updated)];
        }
    }

    IReadOnlyList<PullRequest> FilteredPulls
    {
        get
        {
            if (_snapshot is null) return [];
            string q = _search.Trim();
            bool Has(string? value) => q.Length == 0 || value?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
            return [.. _snapshot.Pulls.Where(p => Has(p.Title) || Has(p.Author) || Has($"#{p.Number}") || Has(p.Number.ToString(CultureInfo.InvariantCulture)))];
        }
    }

    int? SearchNumber =>
        int.TryParse(_search.Trim().TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number > 0
            ? number : null;

    string EmptyText => !string.IsNullOrWhiteSpace(_search)
        ? L.Text("Nothing matches the search.")
        : _showPulls ? L.Text("No open pull requests.") : L.Text("No branches: Fetch reads them.");

    string CurrentName(WebVersionSnapshot snapshot)
    {
        if (snapshot.CurrentPullRequest is int number)
        {
            string? title = snapshot.CurrentPullTitle;
            return title is null ? L.Text("Pull request #{0}", number) : L.Text("Pull request #{0}: {1}", number, title);
        }
        return snapshot.Current ?? L.Text("(no branch)");
    }

    string CurrentDetail(WebVersionSnapshot snapshot)
    {
        string changes = snapshot.Changes.Count == 0 ? L.Text("no local changes") : L.Text("{0} uncommitted change(s)", snapshot.Changes.Count);
        string compared = "";
        if (snapshot.Ahead is int ahead && snapshot.Behind is int behind)
            compared = (ahead, behind) switch
            {
                (0, 0) => " · " + L.Text("up to date with LocalExile"),
                (0, _) => " · " + L.Text("{0} commit(s) behind LocalExile", behind),
                (_, 0) => " · " + L.Text("{0} commit(s) ahead of LocalExile", ahead),
                _ => " · " + L.Text("{0} ahead of LocalExile, {1} behind", ahead, behind),
            };
        return changes + compared;
    }

    string UpdateTitle(WebVersionSnapshot snapshot)
    {
        if (snapshot.CurrentPullRequest is int number)
            return L.Text("Fetches pull request #{0} again: its newest commits, also after a force-push", number);
        return snapshot.Ahead is null
            ? L.Text("git pull --ff-only: {0} as origin has it now", snapshot.Current ?? "")
            : L.Text("Fast-forwards {0} to LocalExile's; refused when it has commits of its own", snapshot.Current ?? "");
    }

    string ConfirmSwitchLabel(WebVersionSwitchRequest request, WebVersionConfirmation confirmation)
    {
        if ((confirmation.ForkTrustRequired || confirmation.PullOriginUnverified) && confirmation.PullNumber is int number)
            return L.Text("Switch to #{0}", number);
        if (confirmation.StopServers)
            return confirmation.Update ? L.Text("Stop and update") : L.Text("Stop and switch");
        if (confirmation.StashChanges)
            return L.Text("Stash and switch");
        return confirmation.Update ? L.Text("Update") : L.Text("Switch");
    }

    static string? SafePullUrl(PullRequest pull)
    {
        if (!Uri.TryCreate(pull.Page, UriKind.Absolute, out var uri)) return null;
        return uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith("/LocalExile/LocalExile/pull/", StringComparison.OrdinalIgnoreCase) ? uri.AbsoluteUri : null;
    }

    static string BuildIdentity(WebVersionSnapshot snapshot)
    {
        string commit = snapshot.SourceCommit ?? "";
        string built = string.Join("\n", (snapshot.BuildCommit ?? "")
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrEmpty(built) ? commit : $"{commit}\n{built}";
    }

    static string Ago(DateTimeOffset at)
    {
        if (at == default) return "";
        var age = DateTimeOffset.Now - at;
        return age.TotalMinutes < 1 ? L.Text("just now")
            : age.TotalHours < 1 ? L.Text("{0} min ago", (int)age.TotalMinutes)
            : age.TotalHours < 48 ? L.Text("{0} h ago", (int)age.TotalHours)
            : age.TotalDays < 60 ? L.Text("{0} d ago", (int)age.TotalDays)
            : at.LocalDateTime.ToString("d", CultureInfo.CurrentCulture);
    }

    public void Dispose()
    {
        _disposed = true;
        Runtime.Changed -= OnRuntimeChanged;
        Runtime.Output -= OnRuntimeOutput;
    }
}
