using Launcher.Core;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

[Collection("web-host")]
public sealed class WebSettingsTests
{
    [Fact]
    public void GitHub_status_presentation_describes_token_source_and_rate_limit()
    {
        var (noToken, noneTone) = WebSettingsPresentation.DescribeGitHub(null, hasSaved: false, hasEnv: false);
        Assert.Contains("No token saved", noToken);
        Assert.Equal("", noneTone);

        var (saved, savedTone) = WebSettingsPresentation.DescribeGitHub(null, hasSaved: true, hasEnv: false);
        Assert.Contains("Personal access token saved", saved);
        Assert.Equal("good", savedTone);

        var (env, envTone) = WebSettingsPresentation.DescribeGitHub(null, hasSaved: false, hasEnv: true);
        Assert.Contains("WAYPOINT_GITHUB_TOKEN", env);
        Assert.Equal("good", envTone);

        var now = DateTimeOffset.UtcNow;
        var snapshot = new GitHubRateLimitSnapshot(5000, 4999, now.AddHours(1), null, true, now);
        var (remaining, remainingTone) = WebSettingsPresentation.DescribeGitHub(snapshot, hasSaved: true, hasEnv: false);
        Assert.Contains("4,999", remaining);
        Assert.Contains("5,000", remaining);
        Assert.Equal("good", remainingTone);

        var low = new GitHubRateLimitSnapshot(5000, 0, now.AddHours(1), now.AddMinutes(30), true, now);
        var (blocked, blockedTone) = WebSettingsPresentation.DescribeGitHub(low, hasSaved: true, hasEnv: false);
        Assert.Contains("rate limit reached", blocked);
        Assert.Equal("bad", blockedTone);

        Assert.Equal("Connected to GitHub.",
            WebSettingsPresentation.DescribeCheck(new GitHubRateLimitCheck(true, false, null)));
        Assert.Equal("Could not reach GitHub.",
            WebSettingsPresentation.DescribeCheck(new GitHubRateLimitCheck(false, false, null)));
        Assert.Contains("Connected to GitHub",
            WebSettingsPresentation.DescribeCheck(new GitHubRateLimitCheck(true, false, snapshot)));
    }

    [Fact]
    public async Task Web_runtime_github_token_save_test_clear_uses_tester_and_audits_without_secret()
    {
        using var repo = new TempDirectory();
        using var data = new TempDirectory();
        var options = WebOptions.Parse(["--repo", repo.Path, "--data", data.Path, "--listen", "http://127.0.0.1:0"]);
        string previous = Directory.GetCurrentDirectory();
        string? previousPath = GitHubTokenStore.PathOverride;
        string tokenPath = Path.Combine(data.Path, "private", "github-token.dat");
        GitHubTokenStore.PathOverride = tokenPath;
        GitHubRateLimit.Shared.Reset();
        try
        {
            using var runtime = new WebRuntime(options, new AuditLog(data.Path));
            var calls = new List<(string? Token, bool UpdateShared)>();
            bool accept = true;
            var snapshot = new GitHubRateLimitSnapshot(5000, 4999, DateTimeOffset.UtcNow.AddHours(1), null, true, DateTimeOffset.UtcNow);
            runtime.GitHubTokenTester = (token, updateShared) =>
            {
                calls.Add((token, updateShared));
                return Task.FromResult(accept
                    ? new GitHubRateLimitCheck(true, false, snapshot)
                    : new GitHubRateLimitCheck(false, true, null, "GitHub rejected this token"));
            };

            var empty = await runtime.SaveGitHubTokenAsync("   ", "admin");
            Assert.False(empty.Ok);
            Assert.Contains("Paste a GitHub personal access token first", empty.Message);

            var invalid = await runtime.SaveGitHubTokenAsync("short", "admin");
            Assert.False(invalid.Ok);
            Assert.Contains("does not look like a valid GitHub token", invalid.Message);
            Assert.Empty(calls);

            accept = false;
            var rejected = await runtime.SaveGitHubTokenAsync("ghp_validlooking1234567890", "admin");
            Assert.False(rejected.Ok);
            Assert.Contains("GitHub rejected this token", rejected.Message);
            Assert.False(runtime.GetGitHubStatus().HasSavedToken);
            Assert.False(File.Exists(tokenPath));

            accept = true;
            var saved = await runtime.SaveGitHubTokenAsync(" ghp_validlooking1234567890 ", "admin");
            Assert.True(saved.Ok, saved.Message);
            Assert.Equal("GitHub token saved.", saved.Message);
            Assert.True(saved.Status.HasSavedToken);
            Assert.True(File.Exists(tokenPath));
            Assert.NotNull(GitHubRateLimit.Shared.Current);
            Assert.Equal(("ghp_validlooking1234567890", false), calls[^1]);
            string auditText = File.ReadAllText(Path.Combine(data.Path, "audit", $"audit-{DateTime.UtcNow:yyyy-MM}.jsonl"));
            Assert.DoesNotContain("ghp_validlooking1234567890", auditText);
            Assert.Contains("settings:github-token", auditText);

            var tested = await runtime.TestGitHubTokenAsync("");
            Assert.True(tested.Ok, tested.Message);
            Assert.Equal(("ghp_validlooking1234567890", true), calls[^1]);

            var typed = await runtime.TestGitHubTokenAsync("ghp_typedtoken1234567890");
            Assert.True(typed.Ok, typed.Message);
            Assert.Equal(("ghp_typedtoken1234567890", false), calls[^1]);

            var cleared = await runtime.ClearGitHubTokenAsync("admin");
            Assert.True(cleared.Ok, cleared.Message);
            Assert.Equal("GitHub token cleared.", cleared.Message);
            Assert.False(cleared.Status.HasSavedToken);
            Assert.False(cleared.Status.HasTokenFile);
            Assert.False(File.Exists(tokenPath));
            Assert.Null(GitHubRateLimit.Shared.Current);
        }
        finally
        {
            GitHubTokenStore.PathOverride = previousPath;
            GitHubRateLimit.Shared.Reset();
            Directory.SetCurrentDirectory(previous);
        }
    }
}
