using Launcher.Core;

namespace Waypoint.Web;

public sealed record WebGitHubStatus(
    bool HasSavedToken,
    bool HasEnvironmentToken,
    bool HasTokenFile,
    string Summary,
    string Tone);

public sealed record WebGitHubCheckResult(bool Ok, string Message, WebGitHubStatus Status);

public sealed record WebGitHubActionResult(bool Ok, string Message, WebGitHubStatus Status);

/// <summary>Web presentation for panel settings (GitHub token and observed API quota), matching desktop Waypoint.</summary>
public static class WebSettingsPresentation
{
    public static (string Summary, string Tone) DescribeGitHub(GitHubRateLimitSnapshot? snapshot, bool hasSaved, bool hasEnv)
    {
        string source = hasSaved ? L.Text("Personal access token saved")
            : hasEnv ? L.Text("Using WAYPOINT_GITHUB_TOKEN environment variable")
            : L.Text("No token saved (60 API requests/hour per IP)");

        if (snapshot is not null)
        {
            if (snapshot.IsBlocked(DateTimeOffset.UtcNow) && snapshot.BlockedUntilUtc is { } until)
                return (L.Text("{0} · rate limit reached (resets at {1:t})", source, until.ToLocalTime()), "bad");
            if (snapshot is { Remaining: { } rem, Limit: { } lim })
            {
                string quota = snapshot.ResetUtc is { } reset
                    ? L.Text("{0} · {1:N0} of {2:N0} requests remaining (resets at {3:t})", source, rem, lim, reset.ToLocalTime())
                    : L.Text("{0} · {1:N0} of {2:N0} requests remaining", source, rem, lim);
                string tone = rem == 0 ? "bad" : rem <= Math.Max(5, lim / 10) ? "warn" : "good";
                return (quota, tone);
            }
        }
        return (source, hasSaved || hasEnv ? "good" : "");
    }

    public static string DescribeCheck(GitHubRateLimitCheck result)
    {
        if (!result.Ok)
            return result.Error ?? L.Text("Could not reach GitHub.");
        if (result.Snapshot is { Remaining: { } rem, Limit: { } lim } snap)
        {
            return snap.ResetUtc is { } reset
                ? L.Text("Connected to GitHub: {0:N0} of {1:N0} requests remaining (resets at {2:t}).", rem, lim, reset.ToLocalTime())
                : L.Text("Connected to GitHub: {0:N0} of {1:N0} requests remaining.", rem, lim);
        }
        return L.Text("Connected to GitHub.");
    }
}

public sealed partial class WebRuntime
{
    readonly SemaphoreSlim _gitHubTokenGate = new(1, 1);

    /// <summary>Test hook for the token check; defaults to the shared GitHub rate-limit endpoint.</summary>
    internal Func<string?, bool, Task<GitHubRateLimitCheck>> GitHubTokenTester { get; set; } =
        (token, updateSharedTracker) => GitHubHttp.TestTokenAsync("Waypoint-Web", token, updateSharedTracker);

    public WebGitHubStatus GetGitHubStatus()
    {
        bool hasSaved = GitHubTokenStore.HasSavedToken;
        bool hasEnv = !hasSaved && GitHubTokenStore.ReadEnvironment() is { Length: > 0 };
        var (summary, tone) = WebSettingsPresentation.DescribeGitHub(GitHubRateLimit.Shared.Current, hasSaved, hasEnv);
        bool hasTokenFile;
        try { hasTokenFile = GitHubTokenStore.HasTokenFile; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { hasTokenFile = false; }
        return new(hasSaved, hasEnv, hasTokenFile, summary, tone);
    }

    public async Task<WebGitHubCheckResult> TestGitHubTokenAsync(string? typedToken, CancellationToken cancellation = default)
    {
        await _gitHubTokenGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string raw = (typedToken ?? "").Trim();
            bool usingTyped = raw.Length > 0;
            string? token = usingTyped ? raw : GitHubTokenStore.Read();
            try
            {
                var check = await GitHubTokenTester(token, !usingTyped).ConfigureAwait(false);
                return new(check.Ok, WebSettingsPresentation.DescribeCheck(check), GetGitHubStatus());
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException
                or System.Security.Cryptography.CryptographicException or HttpRequestException or TaskCanceledException)
            {
                return new(false, e.Message, GetGitHubStatus());
            }
        }
        finally { _gitHubTokenGate.Release(); }
    }

    public async Task<WebGitHubActionResult> SaveGitHubTokenAsync(string? rawToken, string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        string raw = (rawToken ?? "").Trim();
        if (raw.Length == 0)
            return new(false, L.Text("Paste a GitHub personal access token first, or click Clear to remove the saved token."), GetGitHubStatus());
        string? cleaned = GitHubTokenStore.Sanitize(raw);
        if (cleaned is null)
            return new(false, L.Text("That does not look like a valid GitHub token. Paste only the token itself, with no spaces or line breaks."), GetGitHubStatus());
        await _gitHubTokenGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            try
            {
                var check = await GitHubTokenTester(cleaned, false).ConfigureAwait(false);
                if (!check.Ok)
                {
                    Audit.Write(user, null, "settings:github-token", "failed", "check rejected");
                    return new(false, WebSettingsPresentation.DescribeCheck(check), GetGitHubStatus());
                }
                GitHubTokenStore.Save(cleaned);
                if (check.Snapshot is { } snapshot)
                    GitHubRateLimit.Shared.Apply(snapshot, GitHubRateLimit.Shared.Generation);
                Audit.Write(user, null, "settings:github-token", "ok", "saved");
                return new(true, L.Text("GitHub token saved."), GetGitHubStatus());
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException
                or System.Security.Cryptography.CryptographicException or HttpRequestException or TaskCanceledException)
            {
                Audit.Write(user, null, "settings:github-token", "failed", e.Message);
                return new(false, e.Message, GetGitHubStatus());
            }
        }
        finally { _gitHubTokenGate.Release(); }
    }

    public async Task<WebGitHubActionResult> ClearGitHubTokenAsync(string? actor = null, CancellationToken cancellation = default)
    {
        string user = string.IsNullOrWhiteSpace(actor) ? "web" : actor!;
        await _gitHubTokenGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            try
            {
                GitHubTokenStore.Clear();
                Audit.Write(user, null, "settings:github-token", "ok", "cleared");
                return new(true, L.Text("GitHub token cleared."), GetGitHubStatus());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Audit.Write(user, null, "settings:github-token", "failed", e.Message);
                return new(false, e.Message, GetGitHubStatus());
            }
        }
        finally { _gitHubTokenGate.Release(); }
    }
}
