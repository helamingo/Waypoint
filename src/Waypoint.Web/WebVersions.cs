using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Launcher.Core;
using Waypoint;

namespace Waypoint.Web;

public enum WebVersionSwitchKind { Branch, PullRequest, Update }

public sealed record WebVersionSwitchRequest(
    WebVersionSwitchKind Kind,
    string? Branch = null,
    int? PullNumber = null,
    bool AllowStash = false,
    bool AllowStopServers = false,
    bool AllowForkPull = false,
    bool AllowUnverifiedPull = false,
    bool FreshSaves = false);

public sealed record WebVersionConfirmation(
    string TargetLabel,
    bool Update,
    bool StashChanges,
    IReadOnlyList<string> ChangedFiles,
    bool StopServers,
    bool GameRunning,
    bool ForkTrustRequired,
    bool PullOriginUnverified,
    int? PullNumber,
    string? PullTitle,
    string? PullSource);

public sealed record WebVersionSwitchResult(
    bool Ok,
    bool NeedsConfirmation,
    string Message,
    WebVersionConfirmation? Confirmation = null,
    string Output = "",
    bool FreshSavesFailed = false);

public sealed record WebVersionActionResult(bool Ok, string Message, string Output = "");

public sealed record WebVersionCleanupPlan(IReadOnlyList<string> Branches, string? Error = null);

public sealed record WebVersionSnapshot(
    bool Supported,
    string? Error,
    string? Message,
    bool MessageOk,
    string? Current,
    int? CurrentPullRequest,
    string? CurrentPullTitle,
    string? DefaultBranch,
    bool ForkAtOrigin,
    int? Ahead,
    int? Behind,
    IReadOnlyList<string> Changes,
    IReadOnlyList<LauncherStash> Stashes,
    IReadOnlyList<RemoteBranch> Branches,
    IReadOnlyList<PullRequest> Pulls,
    string? PullsError,
    string Output,
    string? SourceCommit,
    string? BuildCommit,
    bool ServersRunning,
    bool GameRunning,
    bool CanBuild,
    bool CanReloadGameData);

public sealed partial class WebRuntime
{
    readonly object _versionOutputLock = new();
    readonly StringBuilder _versionOutput = new();
    const int VersionOutputLimit = 200_000;

    /// <summary>Test hooks replacing external adapter/live/git-inspect work for Versions orchestration tests.</summary>
    internal Func<string, CancellationToken, Task<BridgeResult>>? VersionAdapterOverride { get; set; }
    internal Func<CancellationToken, Task<int>>? VersionStopOverride { get; set; }
    internal Func<CancellationToken, Task<WebInspection>>? VersionInspectOverride { get; set; }
    internal Func<bool, Task<List<PullRequest>>>? VersionPullsOverride { get; set; }

    public string VersionOutput
    {
        get { lock (_versionOutputLock) return _versionOutput.ToString(); }
    }

    public void ClearVersionOutput()
    {
        lock (_versionOutputLock) _versionOutput.Clear();
    }

    void VersionAppend(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        lock (_versionOutputLock)
        {
            if (_versionOutput.Length + line.Length + 1 > VersionOutputLimit)
                _versionOutput.Remove(0, _versionOutput.Length - VersionOutputLimit / 2);
            _versionOutput.AppendLine(line);
        }
    }

    void VersionLog(string line)
    {
        VersionAppend(line);
        Logs.Write($"git: {line}");
    }

    void VersionNote(string line)
    {
        VersionAppend(line);
        Logs.Write(line);
    }

    static string LastVersionLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault()
        ?? L.Text("git failed");

    bool HasGitCheckout =>
        IsCheckout && (Directory.Exists(Path.Combine(RepoPath, ".git")) || File.Exists(Path.Combine(RepoPath, ".git")));

    string? ReadVersionBranch()
    {
        try
        {
            string git = Path.Combine(RepoPath, ".git");
            if (File.Exists(git) && File.ReadAllText(git).Trim() is var link && link.StartsWith("gitdir:", StringComparison.Ordinal))
                git = Path.Combine(RepoPath, link["gitdir:".Length..].Trim());
            string head = Path.Combine(git, "HEAD");
            if (!File.Exists(head)) return null;
            string text = File.ReadAllText(head).Trim();
            const string Ref = "ref: refs/heads/";
            if (text.StartsWith(Ref, StringComparison.Ordinal)) return text[Ref.Length..];
            return text.Length >= 7 && text.All(Uri.IsHexDigit) ? text[..7] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    static bool ValidVersionBranch(string branch) =>
        branch.Length is > 0 and <= 200
        && !branch.StartsWith('-')
        && branch.IndexOfAny([' ', '\t', '\r', '\n', '~', '^', ':', '?', '*', '[', '\\']) < 0
        && !branch.Contains("..", StringComparison.Ordinal)
        && !branch.EndsWith(".lock", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the checkout branch/comparison/lists (Fetch runs git fetch and refreshes open pull requests).</summary>
    public async Task<WebVersionSnapshot> VersionsAsync(bool fetch = false, string? actor = null, CancellationToken cancellation = default)
    {
        if (!IsCheckout)
            return UnsupportedVersions(L.Text("Switching branches and pull requests needs a copy of LocalExile with git. This folder is a release. Open a git folder, or set up a new copy."));
        if (!HasGitCheckout)
            return UnsupportedVersions(L.Text("This folder is not a git checkout."));

        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string? message = null;
        bool messageOk = true;
        if (fetch)
        {
            using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
            if (checkoutLock is null)
            {
                message = L.Text("Another Waypoint instance is using this checkout.");
                messageOk = false;
            }
            else if (!await EnterAsync(L.Text("Fetch")).ConfigureAwait(false))
            {
                message = BusyWith is { Length: > 0 } busy
                    ? L.Text("{0} is running; the lists are what the checkout already knew.", busy)
                    : L.Text("Another operation is running.");
                messageOk = false;
            }
            else
            {
                try
                {
                    var fetched = await Git.FetchAsync(VersionLog).ConfigureAwait(false);
                    message = fetched.Ok ? L.Text("Ready.") : L.Text("git fetch failed: the lists are what the checkout already knew.");
                    messageOk = fetched.Ok;
                    Audit.Write(user, null, "versions:fetch", fetched.Ok ? "ok" : "failed",
                        fetched.Ok ? "fetched" : LastVersionLine(fetched.Output));
                }
                finally { Leave(); }
            }
        }

        try
        {
            string? current = ReadVersionBranch();
            bool fork = !await Git.OriginIsUpstreamAsync().ConfigureAwait(false);
            var compared = current is null ? null : await Git.CompareAsync(current).ConfigureAwait(false);
            string defaultBranch = await Git.DefaultBranchAsync().ConfigureAwait(false);
            var branches = await Git.BranchesAsync().ConfigureAwait(false);
            var stashes = await Git.StashesAsync().ConfigureAwait(false);
            var changes = await Git.ChangesAsync().ConfigureAwait(false);
            List<PullRequest> pulls = [];
            string? pullsError = null;
            try
            {
                pulls = await ReadVersionPullsAsync(fetch).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or IOException)
            {
                pullsError = e.Message;
                VersionNote($"pull requests: {e.Message}");
                if (message is null)
                {
                    message = L.Text("The pull requests could not be read from GitHub (see the output).");
                    messageOk = false;
                }
            }
            int? currentPull = Git.PullRequestOf(current);
            string? pullTitle = currentPull is int number ? pulls.FirstOrDefault(p => p.Number == number)?.Title : null;
            var state = Snapshot;
            bool serversRunning = state is { HasServers: true } || DirectServersRunning;
            bool gameRunning = state is { GameRunning: true };
            bool canBuild = state is not null && !state.HasServers && !DirectServersRunning && !IsBusy;
            bool canReload = state is { GameRunning: true } && state.Services.Any(s => s.Name == "Gateway" && s.Status == "Ready") && !IsBusy;
            return new WebVersionSnapshot(
                true, null, message, messageOk, current, currentPull, pullTitle, defaultBranch, fork,
                compared?.Ahead, compared?.Behind, changes, stashes, branches, pulls, pullsError,
                VersionOutput, state?.SourceCommit, state?.BuildCommit, serversRunning, gameRunning, canBuild, canReload);
        }
        catch (Win32Exception e)
        {
            return UnsupportedVersions(L.Text("git could not run: {0}. Install Git on the server and reload the page.", e.Message));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return UnsupportedVersions(e.Message);
        }
    }

    async Task<List<PullRequest>> ReadVersionPullsAsync(bool refresh) =>
        VersionPullsOverride is { } read
            ? await read(refresh).ConfigureAwait(false)
            : await PullRequests.OpenAsync(Git.UpstreamRepository, refresh: refresh).ConfigureAwait(false);

    WebVersionSnapshot UnsupportedVersions(string error) => new(
        false, error, null, false, null, null, null, null, false, null, null, [], [], [], [], null,
        VersionOutput, Snapshot?.SourceCommit, Snapshot?.BuildCommit, Snapshot is { HasServers: true } || DirectServersRunning,
        Snapshot is { GameRunning: true }, false, false);

    async Task<BridgeResult> RunVersionAdapterActionAsync(string action, CancellationToken cancellation)
    {
        BridgeResult result;
        if (VersionAdapterOverride is { } runner)
            result = await runner(action, cancellation).ConfigureAwait(false);
        else
            result = await _client.RunAsync(Settings, action, log: AppendOutput, cancellation: cancellation).ConfigureAwait(false);
        if (result.Snapshot is not null) Snapshot = result.Snapshot;
        return result;
    }

    async Task<int> StopServersForVersionsAsync(CancellationToken cancellation)
    {
        if (VersionStopOverride is { } stopper) return await stopper(cancellation).ConfigureAwait(false);
        return await RunSourceLiveAsync(WebLiveMode.StopAll, false, false, cancellation).ConfigureAwait(false);
    }

    /// <summary>Switches the checkout to a branch or pull request, or fast-forwards the current branch. Returns
    /// <see cref="WebVersionSwitchResult.NeedsConfirmation"/> when uncommitted changes, running servers/game or an
    /// untrusted fork pull request first need confirmation; the completed switch stops what runs, backs up saves,
    /// stashes uncommitted changes, and restores them if git refuses.</summary>
    public async Task<WebVersionSwitchResult> SwitchVersionAsync(WebVersionSwitchRequest request, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!IsCheckout)
            return new(false, false, L.Text("Switching branches and pull requests needs a copy of LocalExile with git. This folder is a release. Open a git folder, or set up a new copy."), Output: VersionOutput);
        if (!HasGitCheckout)
            return new(false, false, L.Text("This folder is not a git checkout."), Output: VersionOutput);
        if (!TryValidateVersionTarget(request, out string? branchTarget, out int? pullNumber, out string? targetLabel, out string? targetError))
            return new(false, false, targetError ?? "", Output: VersionOutput);

        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null)
            return new(false, false, L.Text("Another Waypoint instance is using this checkout."), Output: VersionOutput);
        string title = request.Kind == WebVersionSwitchKind.Update ? L.Text("Update checkout") : L.Text("Switch checkout");
        if (!await EnterAsync(title).ConfigureAwait(false))
            return new(false, false, L.Text("Another operation is running."), Output: VersionOutput);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Volatile.Write(ref _activeCancel, abort);
        Changed?.Invoke();
        try
        {
            var ct = abort.Token;
            string? current = ReadVersionBranch();
            bool update = request.Kind == WebVersionSwitchKind.Update;
            if (update && current is null)
                return new(false, false, L.Text("The checkout is on no branch."), Output: VersionOutput);
            if (update)
            {
                if (Git.PullRequestOf(current) is int currentPr)
                {
                    pullNumber = currentPr;
                    targetLabel = $"#{currentPr}";
                    branchTarget = Git.PullRequestBranch(currentPr);
                }
                else
                {
                    branchTarget = current;
                    targetLabel = current;
                }
            }

            PullRequest? pull = null;
            string? pullLookupError = null;
            if (pullNumber is int number)
            {
                try
                {
                    pull = (await ReadVersionPullsAsync(false).ConfigureAwait(false))
                        .FirstOrDefault(p => p.Number == number);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or IOException)
                {
                    pullLookupError = e.Message;
                }
            }
            if (pullLookupError is not null && pullNumber is int failedNumber)
                VersionNote($"pull request #{failedNumber}: {pullLookupError}");
            var trust = pullNumber is int lookupNumber
                ? PullRequests.TrustState(pull, _webSettings.IsPullRequestTrusted(lookupNumber))
                : PullRequestTrust.Trusted;
            bool forkTrustRequired = trust == PullRequestTrust.Fork;
            bool unverifiedTrustRequired = trust == PullRequestTrust.Unverified;

            var changes = await Git.ChangesAsync().ConfigureAwait(false);
            var inspection = VersionInspectOverride is { } inspect
                ? await inspect(ct).ConfigureAwait(false)
                : await InspectWithinGateAsync(ct).ConfigureAwait(false);
            if (!inspection.Ok || inspection.Snapshot is null)
            {
                string error = inspection.Error ?? InspectFailedMessage;
                VersionNote(error);
                Audit.Write(user, null, "versions:switch", "failed", $"{targetLabel}: {error}");
                return new(false, false, error, Output: VersionOutput);
            }
            var state = inspection.Snapshot;
            bool running = state.HasServers || state.GameRunning || DirectServersRunning;
            bool stashNeeded = changes.Count > 0;
            bool trustNeeds = (forkTrustRequired && !request.AllowForkPull)
                || (unverifiedTrustRequired && !request.AllowUnverifiedPull);
            bool stashNeeds = stashNeeded && !request.AllowStash;
            bool stopNeeds = running && !request.AllowStopServers;
            if (trustNeeds || stashNeeds || stopNeeds)
            {
                var confirmation = new WebVersionConfirmation(
                    targetLabel ?? "", update, stashNeeded, changes, running, state.GameRunning,
                    forkTrustRequired, unverifiedTrustRequired, pull?.Number ?? pullNumber, pull?.Title, pull?.Source);
                return new(false, true, "", confirmation, VersionOutput);
            }

            if (running)
            {
                VersionNote(L.Text("Stopping the servers and the game before the switch."));
                int stopped = await StopServersForVersionsAsync(ct).ConfigureAwait(false);
                if (stopped != 0)
                {
                    string error = L.Text("live.ps1 -Stop failed (exit {0}); the checkout was not switched.", stopped);
                    Audit.Write(user, null, "versions:switch", "failed", $"{targetLabel}: stop exit {stopped}");
                    return new(false, false, error, Output: VersionOutput);
                }
            }

            VersionNote(L.Text("Backing up saves before the switch."));
            var backup = await RunVersionAdapterActionAsync("Backup", ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!backup.Ok)
            {
                string error = L.Text("The saves could not be backed up, so the switch was not started: {0}", backup.Message ?? "");
                Audit.Write(user, null, "versions:switch", "failed", $"{targetLabel}: backup: {backup.Message}");
                return new(false, false, error, Output: VersionOutput);
            }

            bool stashDone = false;
            if (stashNeeded)
            {
                var stash = await Git.StashAsync(current ?? "detached HEAD", targetLabel ?? "", VersionLog).ConfigureAwait(false);
                if (!stash.Ok)
                {
                    string error = L.Text("git stash failed, nothing switched: {0}", LastVersionLine(stash.Output));
                    Audit.Write(user, null, "versions:switch", "failed", $"{targetLabel}: stash: {error}");
                    return new(false, false, error, Output: VersionOutput);
                }
                stashDone = true;
            }

            Git.Result result;
            if (update)
            {
                if (pullNumber is int pr)
                    result = await Git.SwitchToPullRequestAsync(pr, VersionLog).ConfigureAwait(false);
                else
                    result = await Git.UpdateAsync(current!, VersionLog).ConfigureAwait(false);
            }
            else if (pullNumber is int pr)
            {
                result = await Git.SwitchToPullRequestAsync(pr, VersionLog).ConfigureAwait(false);
            }
            else
            {
                result = await Git.SwitchToBranchAsync(branchTarget!, VersionLog).ConfigureAwait(false);
            }

            if (!result.Ok && stashDone)
            {
                await Git.RunAsync(VersionLog, "stash", "pop").ConfigureAwait(false);
                stashDone = false;
            }
            if (!result.Ok)
            {
                string last = LastVersionLine(result.Output);
                string error = update ? L.Text("Not updated: {0}", last) : L.Text("Not switched: {0}", last);
                Audit.Write(user, null, "versions:switch", "failed", $"{targetLabel}: {last}");
                return new(false, false, error, Output: VersionOutput);
            }

            if (pullNumber is int trustedNumber && (forkTrustRequired || unverifiedTrustRequired))
                _webSettings.TrustPullRequest(trustedNumber);

            string message = update ? L.Text("{0} is up to date.", targetLabel) : L.Text("Switched to {0}.", targetLabel);
            bool freshSavesFailed = false;
            if (!update && request.FreshSaves)
            {
                try
                {
                    var fresh = await RunVersionAdapterActionAsync("FreshSaves", ct).ConfigureAwait(false);
                    if (!fresh.Ok)
                    {
                        freshSavesFailed = true;
                        message += " " + L.Text("Start with fresh saves failed: {0}", fresh.Message ?? "");
                    }
                }
                catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
                {
                    freshSavesFailed = true;
                    message += " " + L.Text("Start with fresh saves failed: {0}", e.Message);
                }
            }
            try
            {
                var refreshed = await InspectWithinGateAsync(ct).ConfigureAwait(false);
                if (refreshed.Snapshot is not null) Snapshot = refreshed.Snapshot;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException) { }
            Audit.Write(user, null, "versions:switch", "ok", freshSavesFailed ? $"{targetLabel}: fresh saves failed" : targetLabel ?? "");
            VersionNote(message);
            return new(true, false, message, Output: VersionOutput, FreshSavesFailed: freshSavesFailed);
        }
        catch (OperationCanceledException)
        {
            Audit.Write(user, null, "versions:switch", "cancelled", targetLabel ?? "");
            return new(false, false, L.Text("The switch was cancelled."), Output: VersionOutput);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        {
            Audit.Write(user, null, "versions:switch", "failed", $"{targetLabel}: {e.Message}");
            return new(false, false, e.Message, Output: VersionOutput);
        }
        finally
        {
            Volatile.Write(ref _activeCancel, null);
            Leave();
        }
    }

    bool TryValidateVersionTarget(WebVersionSwitchRequest request, out string? branch, out int? pullNumber, out string? label, out string? error)
    {
        branch = null;
        pullNumber = null;
        label = null;
        error = null;
        if (request.Kind == WebVersionSwitchKind.PullRequest)
        {
            if (request.PullNumber is not > 0)
            {
                error = L.Text("Enter a pull request number first.");
                return false;
            }
            pullNumber = request.PullNumber;
            label = $"#{pullNumber}";
            return true;
        }
        if (request.Kind == WebVersionSwitchKind.Branch)
        {
            if (string.IsNullOrWhiteSpace(request.Branch) || !ValidVersionBranch(request.Branch.Trim()))
            {
                error = L.Text("That is not a valid branch name.");
                return false;
            }
            branch = request.Branch.Trim();
            label = branch;
            return true;
        }
        return true;
    }

    public async Task<WebVersionActionResult> RestoreVersionStashAsync(string stashRef, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!HasGitCheckout) return new(false, L.Text("This folder is not a git checkout."), VersionOutput);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), VersionOutput);
        if (!await EnterAsync(L.Text("Restore stashed changes")).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."), VersionOutput);
        try
        {
            var stash = (await Git.StashesAsync().ConfigureAwait(false)).FirstOrDefault(s => s.Ref == stashRef);
            if (stash is null)
            {
                string missing = L.Text("The stash was not found in this checkout.");
                Audit.Write(user, null, "versions:restore-stash", "failed", stashRef);
                return new(false, missing, VersionOutput);
            }
            var result = await Git.RestoreAsync(stash, VersionLog).ConfigureAwait(false);
            string message = result.Ok ? L.Text("Stashed changes restored.") : L.Text("Not restored (the stash is kept): {0}", LastVersionLine(result.Output));
            Audit.Write(user, null, "versions:restore-stash", result.Ok ? "ok" : "failed", stash.Ref);
            return new(result.Ok, message, VersionOutput);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Audit.Write(user, null, "versions:restore-stash", "failed", $"{stashRef}: {e.Message}");
            return new(false, e.Message, VersionOutput);
        }
        finally { Leave(); }
    }

    public async Task<WebVersionCleanupPlan> StalePullRequestBranchesAsync(CancellationToken cancellation = default)
    {
        if (!HasGitCheckout) return new([], L.Text("This folder is not a git checkout."));
        try
        {
            var open = (await ReadVersionPullsAsync(false).ConfigureAwait(false))
                .Select(p => p.Number).ToHashSet();
            string? current = ReadVersionBranch();
            var local = await Git.LocalBranchesAsync().ConfigureAwait(false);
            var stale = local.Where(b => Git.PullRequestOf(b) is int n && !open.Contains(n) && b != current)
                .Order(StringComparer.Ordinal).ToList();
            return new(stale);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or Win32Exception or IOException
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return new([], e.Message);
        }
    }

    public async Task<WebVersionActionResult> CleanUpPullRequestBranchesAsync(IReadOnlyList<string> branches, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        if (!HasGitCheckout) return new(false, L.Text("This folder is not a git checkout."), VersionOutput);
        using var checkoutLock = CheckoutLock.TryAcquire(RepoPath);
        if (checkoutLock is null) return new(false, L.Text("Another Waypoint instance is using this checkout."), VersionOutput);
        if (!await EnterAsync(L.Text("Clean up")).ConfigureAwait(false))
            return new(false, L.Text("Another operation is running."), VersionOutput);
        try
        {
            var open = (await ReadVersionPullsAsync(true).ConfigureAwait(false))
                .Select(p => p.Number).ToHashSet();
            string? current = ReadVersionBranch();
            int deleted = 0;
            foreach (string branch in branches.Distinct(StringComparer.Ordinal))
            {
                if (Git.PullRequestOf(branch) is not int number || open.Contains(number) || branch == current) continue;
                if ((await Git.DeletePullRequestAsync(number, VersionLog).ConfigureAwait(false)).Ok) deleted++;
            }
            string message = L.Text("Deleted {0} branch(es).", deleted);
            Audit.Write(user, null, "versions:cleanup", deleted > 0 ? "ok" : "failed", $"deleted {deleted}");
            return new(deleted > 0, message, VersionOutput);
        }
        catch (Exception e) when (e is Win32Exception or HttpRequestException or TaskCanceledException or JsonException
            or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Audit.Write(user, null, "versions:cleanup", "failed", e.Message);
            return new(false, e.Message, VersionOutput);
        }
        finally { Leave(); }
    }

    public Task<WebOperationResult?> BuildCheckoutAsync(string? actor = null, CancellationToken cancellation = default) =>
        OperateAsync("Build", "Build checkout", cancellation: cancellation, actor: actor, displayTitle: L.Text("Build checkout"));

    public Task<WebOperationResult?> ReloadGameDataAsync(string? actor = null, CancellationToken cancellation = default) =>
        OperateAsync("ReloadData", "Reload game data", cancellation: cancellation, actor: actor, displayTitle: L.Text("Reload game data"));
}
