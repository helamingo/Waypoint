using System.Diagnostics;
using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebVersionsTests
{
    sealed class GitFixture : IDisposable
    {
        readonly TempDirectory _root = new();
        public string Root => _root.Path;
        public string Repo { get; }
        public string Data { get; }

        public GitFixture(bool serversRunning = false)
        {
            Repo = Path.Combine(_root.Path, "repo");
            Data = Path.Combine(_root.Path, "data");
            Directory.CreateDirectory(Repo);
            Directory.CreateDirectory(Path.Combine(Repo, "scripts", "dev"));
            Directory.CreateDirectory(Data);
            File.WriteAllText(Path.Combine(Repo, "GameServer.slnx"), "<Solution />");
            File.WriteAllText(Path.Combine(Repo, "scripts", "dev", "live.ps1"), "[switch]$Stop\n");
            File.WriteAllText(Path.Combine(Repo, ".gitignore"), "logs/\ndata/\n");
            RunGit(Repo, "init", "-b", "main");
            RunGit(Repo, "add", ".");
            RunGit(Repo, "commit", "-m", "initial");
            RunGit(Repo, "switch", "-c", "feature");
            File.WriteAllText(Path.Combine(Repo, "feature.txt"), "feature\n");
            RunGit(Repo, "add", "feature.txt");
            RunGit(Repo, "commit", "-m", "feature");
            RunGit(Repo, "switch", "main");
            FeatureCommit = RunGit(Repo, "rev-parse", "feature");
            Upstream = Path.Combine(_root.Path, "upstream.git");
            RunGit(Repo, "init", "--bare", Upstream);
            RunGit(Repo, "push", Upstream, $"{FeatureCommit}:refs/pull/7/head");
        }

        public string FeatureCommit { get; }
        public string Upstream { get; }

        public static string RunGit(string workingDirectory, params string[] args)
        {
            var info = new ProcessStartInfo("git")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = workingDirectory,
            };
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            info.Environment["GIT_AUTHOR_NAME"] = "Test";
            info.Environment["GIT_AUTHOR_EMAIL"] = "test@example.com";
            info.Environment["GIT_COMMITTER_NAME"] = "Test";
            info.Environment["GIT_COMMITTER_EMAIL"] = "test@example.com";
            foreach (string arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {output} {error}");
            return output.Trim();
        }

        public static RuntimeSnapshot Snapshot(string repo, bool serversRunning = false, bool gameRunning = false)
        {
            ServiceStatus[] services = serversRunning
                ? [new ServiceStatus("Gateway", "Ready", 123, "", "", [12995], 0, 0, "", 0)]
                : [];
            return new RuntimeSnapshot(repo, "profile", Path.Combine(repo, "saves.db"), "sourcecommit", "main", "buildcommit",
                [], services, []);
        }

        public void Dispose() => _root.Dispose();
    }

    static (WebRuntime Runtime, string Previous, List<string> AdapterActions) CreateRuntime(GitFixture fixture, RuntimeSnapshot? snapshot = null,
        bool backupOk = true, int stopCode = 0)
    {
        var previous = Directory.GetCurrentDirectory();
        var options = WebOptions.Parse(["--repo", fixture.Repo, "--data", fixture.Data, "--listen", "http://127.0.0.1:0"]);
        var runtime = new WebRuntime(options, new AuditLog(fixture.Data));
        var state = snapshot ?? GitFixture.Snapshot(fixture.Repo);
        var actions = new List<string>();
        runtime.VersionInspectOverride = _ => Task.FromResult(new WebInspection(true, state, null));
        runtime.VersionAdapterOverride = (action, _) =>
        {
            actions.Add(action);
            return Task.FromResult(new BridgeResult(backupOk || action != "Backup", action == "Backup" && !backupOk ? "saves busy" : action + " ok", state));
        };
        runtime.VersionStopOverride = _ => Task.FromResult(stopCode);
        runtime.VersionPullsOverride = _ => Task.FromResult(new List<PullRequest>());
        return (runtime, previous, actions);
    }

    [Fact]
    public async Task Switch_stashes_running_state_and_restores_uncommitted_changes()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, actions) = CreateRuntime(fixture);
        using var _ = runtime;
        try
        {
            File.WriteAllText(Path.Combine(fixture.Repo, "local-change.txt"), "uncommitted\n");
            var first = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
            Assert.False(first.Ok);
            Assert.True(first.NeedsConfirmation);
            var confirmation = Assert.IsType<WebVersionConfirmation>(first.Confirmation);
            Assert.True(confirmation.StashChanges);
            Assert.False(confirmation.StopServers);
            Assert.Contains("local-change.txt", confirmation.ChangedFiles.Single());
            Assert.Empty(actions);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));

            var switched = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature", AllowStash: true));
            Assert.True(switched.Ok, switched.Message);
            Assert.Equal(["Backup"], actions);
            Assert.Equal("feature", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
            Assert.False(File.Exists(Path.Combine(fixture.Repo, "local-change.txt")));
            string stashRef = (await Git.RunAsync(null, "stash", "list", "--format=%gd")).Output.Trim();
            Assert.False(string.IsNullOrWhiteSpace(stashRef));

            var back = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "main", AllowStash: true));
            Assert.True(back.Ok, back.Message);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));

            var restored = await runtime.RestoreVersionStashAsync(stashRef);
            Assert.True(restored.Ok, restored.Message);
            Assert.True(File.Exists(Path.Combine(fixture.Repo, "local-change.txt")));
            Assert.Equal("uncommitted", File.ReadAllText(Path.Combine(fixture.Repo, "local-change.txt")).Trim());
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Versions_reads_the_git_checkout_and_lists_its_branches()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, _) = CreateRuntime(fixture);
        using var _ = runtime;
        try
        {
            var snapshot = await runtime.VersionsAsync();
            Assert.True(snapshot.Supported, snapshot.Error);
            Assert.Equal("main", snapshot.Current);
            Assert.Equal("main", snapshot.DefaultBranch);
            Assert.Empty(snapshot.Changes);
            Assert.Empty(snapshot.Stashes);
            Assert.Contains(snapshot.Branches, b => b.Name == "feature" && b.LocalOnly);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Switch_to_trusted_fork_pull_request_records_trust_and_switch_cleans_closed_pr_branch()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, _) = CreateRuntime(fixture);
        var oldUpstream = Git.UpstreamUrl;
        Git.UpstreamUrl = fixture.Upstream.Replace('\\', '/');
        using var _ = runtime;
        try
        {
            runtime.VersionPullsOverride = _ => Task.FromResult(new List<PullRequest>
            {
                new(7, "Fork feature", "someone", false, DateTimeOffset.Now, "someone/LocalExile", true, "https://github.com/LocalExile/LocalExile/pull/7"),
            });
            var planned = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.PullRequest, PullNumber: 7));
            Assert.True(planned.NeedsConfirmation);
            Assert.True(Assert.IsType<WebVersionConfirmation>(planned.Confirmation).ForkTrustRequired);

            var switched = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.PullRequest, PullNumber: 7, AllowForkPull: true));
            Assert.True(switched.Ok, switched.Message);
            Assert.Equal("pr/7", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
            Assert.Equal(fixture.FeatureCommit, GitFixture.RunGit(fixture.Repo, "rev-parse", "HEAD"));
            Assert.True(new WebSettingsStore(fixture.Data).IsPullRequestTrusted(7));

            GitFixture.RunGit(fixture.Repo, "branch", "pr/9", "feature");
            runtime.VersionPullsOverride = _ => Task.FromResult(new List<PullRequest>());
            var stale = await runtime.StalePullRequestBranchesAsync();
            Assert.Null(stale.Error);
            Assert.Equal(["pr/9"], stale.Branches);
            var cleaned = await runtime.CleanUpPullRequestBranchesAsync(stale.Branches);
            Assert.True(cleaned.Ok, cleaned.Message);
            Assert.Contains("Deleted 1", cleaned.Message);
            Assert.DoesNotContain("pr/9", GitFixture.RunGit(fixture.Repo, "branch", "--format=%(refname:short)"));
        }
        finally
        {
            Git.UpstreamUrl = oldUpstream;
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public async Task Switch_guards_fork_pull_request_until_confirmed()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, actions) = CreateRuntime(fixture);
        using var _ = runtime;
        try
        {
            runtime.VersionPullsOverride = _ => Task.FromResult(new List<PullRequest>
            {
                new(7, "Fork feature", "someone", false, DateTimeOffset.Now, "someone/LocalExile", true, "https://github.com/LocalExile/LocalExile/pull/7"),
            });
            var result = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.PullRequest, PullNumber: 7));
            Assert.False(result.Ok);
            Assert.True(result.NeedsConfirmation);
            var confirmation = Assert.IsType<WebVersionConfirmation>(result.Confirmation);
            Assert.True(confirmation.ForkTrustRequired);
            Assert.Equal(7, confirmation.PullNumber);
            Assert.Equal("Fork feature", confirmation.PullTitle);
            Assert.False(confirmation.PullOriginUnverified);
            Assert.Empty(actions);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Switch_guards_pull_request_whose_origin_could_not_be_verified()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, _) = CreateRuntime(fixture);
        var oldUpstream = Git.UpstreamUrl;
        Git.UpstreamUrl = fixture.Upstream.Replace('\\', '/');
        using var _ = runtime;
        try
        {
            runtime.VersionPullsOverride = _ => throw new HttpRequestException("GitHub unavailable");
            var request = new WebVersionSwitchRequest(WebVersionSwitchKind.PullRequest, PullNumber: 7);
            var first = await runtime.SwitchVersionAsync(request);
            Assert.False(first.Ok);
            Assert.True(first.NeedsConfirmation);
            var confirmation = Assert.IsType<WebVersionConfirmation>(first.Confirmation);
            Assert.True(confirmation.PullOriginUnverified);
            Assert.False(confirmation.ForkTrustRequired);
            Assert.Equal(7, confirmation.PullNumber);
            Assert.Null(confirmation.PullTitle);
            Assert.Null(confirmation.PullSource);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));

            // Consent for a fork is not consent for an unknown origin.
            var forkOnly = await runtime.SwitchVersionAsync(request with { AllowForkPull = true });
            Assert.False(forkOnly.Ok);
            Assert.True(forkOnly.NeedsConfirmation);
            Assert.True(Assert.IsType<WebVersionConfirmation>(forkOnly.Confirmation).PullOriginUnverified);

            var switched = await runtime.SwitchVersionAsync(request with { AllowUnverifiedPull = true });
            Assert.True(switched.Ok, switched.Message);
            Assert.Equal("pr/7", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
            Assert.True(new WebSettingsStore(fixture.Data).IsPullRequestTrusted(7));

            // Once trusted, GitHub being unavailable no longer blocks the same pull request.
            var again = await runtime.SwitchVersionAsync(request);
            Assert.True(again.Ok, again.Message);
            Assert.False(again.NeedsConfirmation);
        }
        finally
        {
            Git.UpstreamUrl = oldUpstream;
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public async Task Switch_guards_stop_servers_backup_failure_and_fresh_saves()
    {
        using var fixture = new GitFixture();
        var running = GitFixture.Snapshot(fixture.Repo, serversRunning: true);
        var (runtime, previous, actions) = CreateRuntime(fixture, running, backupOk: false, stopCode: 1);
        using var _ = runtime;
        try
        {
            var plan = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
            Assert.False(plan.Ok);
            Assert.True(plan.NeedsConfirmation);
            Assert.True(Assert.IsType<WebVersionConfirmation>(plan.Confirmation).StopServers);

            var stopFailed = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature", AllowStopServers: true));
            Assert.False(stopFailed.Ok);
            Assert.Contains("live.ps1 -Stop failed", stopFailed.Message);
            Assert.Empty(actions);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));

            runtime.VersionStopOverride = _ => Task.FromResult(0);
            var backupFailed = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature", AllowStopServers: true));
            Assert.False(backupFailed.Ok);
            Assert.Contains("could not be backed up", backupFailed.Message);
            Assert.Equal(["Backup"], actions);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));

            runtime.VersionAdapterOverride = (action, _) =>
            {
                actions.Add(action);
                return Task.FromResult(new BridgeResult(true, action + " ok", GitFixture.Snapshot(fixture.Repo)));
            };
            var fresh = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature", AllowStopServers: true, FreshSaves: true));
            Assert.True(fresh.Ok, fresh.Message);
            Assert.False(fresh.FreshSavesFailed);
            Assert.Equal(["Backup", "Backup", "FreshSaves"], actions);
            Assert.Equal("feature", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Fresh_saves_failure_is_reported_after_a_successful_switch()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, actions) = CreateRuntime(fixture);
        using var _ = runtime;
        try
        {
            runtime.VersionAdapterOverride = (action, _) =>
            {
                actions.Add(action);
                return Task.FromResult(action == "FreshSaves"
                    ? new BridgeResult(false, "saves busy", GitFixture.Snapshot(fixture.Repo))
                    : new BridgeResult(true, action + " ok", GitFixture.Snapshot(fixture.Repo)));
            };
            var result = await runtime.SwitchVersionAsync(
                new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature", FreshSaves: true));
            Assert.True(result.Ok, result.Message);
            Assert.False(result.NeedsConfirmation);
            Assert.True(result.FreshSavesFailed);
            Assert.Contains("Switched to feature.", result.Message);
            Assert.Contains("Start with fresh saves failed: saves busy", result.Message);
            Assert.Equal(["Backup", "FreshSaves"], actions);
            Assert.Equal("feature", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
            Assert.Contains("Start with fresh saves failed: saves busy", runtime.VersionOutput);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Fresh_saves_exception_does_not_hide_a_completed_switch()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, _) = CreateRuntime(fixture);
        using var _ = runtime;
        try
        {
            runtime.VersionAdapterOverride = (action, _) => action == "FreshSaves"
                ? throw new IOException("adapter crashed")
                : Task.FromResult(new BridgeResult(true, action + " ok", GitFixture.Snapshot(fixture.Repo)));
            var result = await runtime.SwitchVersionAsync(
                new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature", FreshSaves: true));
            Assert.True(result.Ok, result.Message);
            Assert.True(result.FreshSavesFailed);
            Assert.Contains("Switched to feature.", result.Message);
            Assert.Contains("Start with fresh saves failed: adapter crashed", result.Message);
            Assert.Equal("feature", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Operation_gate_rejects_another_switch_and_recovers()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, actions) = CreateRuntime(fixture);
        using var _ = runtime;
        try
        {
            Assert.True(await runtime.EnterAsync("Test hold"));
            Assert.True(runtime.IsBusy);
            Assert.Equal("Test hold", runtime.BusyWith);
            var blocked = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
            Assert.False(blocked.Ok);
            Assert.Contains("Another operation is running.", blocked.Message);
            Assert.Empty(actions);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));

            runtime.Leave();
            Assert.False(runtime.IsBusy);
            Assert.Null(runtime.BusyWith);
            var switched = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
            Assert.True(switched.Ok, switched.Message);
            Assert.Equal("feature", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
        }
        finally
        {
            if (runtime.IsBusy) runtime.Leave();
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public async Task Running_switch_serializes_other_operations_and_clears_busy_state()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, actions) = CreateRuntime(fixture);
        using var _ = runtime;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WebVersionSwitchResult>? first = null;
        try
        {
            runtime.VersionAdapterOverride = async (action, _) =>
            {
                actions.Add(action);
                if (action == "Backup")
                {
                    entered.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                }
                return new BridgeResult(true, action + " ok", GitFixture.Snapshot(fixture.Repo));
            };
            first = runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(runtime.IsBusy);
            Assert.Equal("Switch checkout", runtime.BusyWith);
            Assert.True(runtime.CanCancel);

            var blocked = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "main"));
            Assert.False(blocked.Ok);
            Assert.Contains("Another Waypoint instance is using this checkout.", blocked.Message);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));

            release.TrySetResult();
            var done = await first.WaitAsync(TimeSpan.FromSeconds(10));
            first = null;
            Assert.True(done.Ok, done.Message);
            Assert.False(runtime.IsBusy);
            Assert.Null(runtime.BusyWith);
            Assert.False(runtime.CanCancel);
            Assert.Equal("feature", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
            Assert.Equal(["Backup"], actions);
        }
        finally
        {
            release.TrySetResult();
            if (first is not null) await first.WaitAsync(TimeSpan.FromSeconds(10));
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public async Task Cancelling_running_switch_releases_gate_and_leaves_checkout_unchanged()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, actions) = CreateRuntime(fixture);
        using var _ = runtime;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            runtime.VersionAdapterOverride = async (action, cancellation) =>
            {
                actions.Add(action);
                if (action == "Backup")
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellation).ConfigureAwait(false);
                }
                return new BridgeResult(true, action + " ok", GitFixture.Snapshot(fixture.Repo));
            };
            var running = runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(runtime.CanCancel);
            runtime.CancelCurrent();
            var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(result.Ok);
            Assert.Equal("The switch was cancelled.", result.Message);
            Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
            Assert.False(runtime.IsBusy);
            Assert.Null(runtime.BusyWith);
            Assert.False(runtime.CanCancel);
            var audit = new AuditLog(fixture.Data);
            Assert.Contains(audit.ReadRecent(), entry => entry.Action == "versions:switch" && entry.Result == "cancelled");
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Cross_instance_checkout_lock_rejects_switch_without_entering_gate()
    {
        using var fixture = new GitFixture();
        var (runtime, previous, actions) = CreateRuntime(fixture);
        using var _ = runtime;
        try
        {
            using (var held = CheckoutLock.TryAcquire(fixture.Repo))
            {
                Assert.NotNull(held);
                var blocked = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
                Assert.False(blocked.Ok);
                Assert.Contains("Another Waypoint instance is using this checkout.", blocked.Message);
                Assert.False(runtime.IsBusy);
                Assert.Null(runtime.BusyWith);
                Assert.Empty(actions);
                Assert.Equal("main", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
            }
            var switched = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Branch, Branch: "feature"));
            Assert.True(switched.Ok, switched.Message);
            Assert.Equal("feature", GitFixture.RunGit(fixture.Repo, "branch", "--show-current"));
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public async Task Versions_unsupported_on_a_non_checkout_folder()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var previous = Directory.GetCurrentDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        using var runtime = new WebRuntime(options, new AuditLog(data.Path));
        try
        {
            var snapshot = await runtime.VersionsAsync();
            Assert.False(snapshot.Supported);
            Assert.NotNull(snapshot.Error);
            var result = await runtime.SwitchVersionAsync(new WebVersionSwitchRequest(WebVersionSwitchKind.Update));
            Assert.False(result.Ok);
        }
        finally { Directory.SetCurrentDirectory(previous); }
    }

    [Fact]
    public void Web_settings_store_round_trips_trusted_pull_requests()
    {
        using var data = new TempDirectory();
        var store = new WebSettingsStore(data.Path);
        Assert.False(store.IsPullRequestTrusted(42));
        store.TrustPullRequest(42);
        store.TrustPullRequest(42);
        Assert.True(store.IsPullRequestTrusted(42));
        Assert.False(store.IsPullRequestTrusted(43));
        Assert.True(new WebSettingsStore(data.Path).IsPullRequestTrusted(42));
    }
}
