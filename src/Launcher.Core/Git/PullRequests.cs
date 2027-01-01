using Launcher.Core;
using System.Text.Json;

namespace Waypoint;

/// <summary>An open pull request of the server repository. <see cref="Source"/> is the repository its branch lives in
/// (owner/name); <see cref="FromFork"/> when that is not the server repository itself, or is gone.</summary>
public sealed record PullRequest(int Number, string Title, string Author, bool Draft, DateTimeOffset Updated, string Source,
    bool FromFork, string Page);

/// <summary>Whether a pull request's code may run without asking first: an upstream one is safe; a fork, or one whose
/// origin could not be read (not open any more, or GitHub unreachable), needs the player's trust once.</summary>
public enum PullRequestTrust { Trusted, Fork, Unverified }

/// <summary>The open pull requests, from GitHub's public API (no token: 60 requests an hour, so the list is kept for a
/// minute and read again only on Refresh).</summary>
public static class PullRequests
{
    static (string Repository, DateTime At, List<PullRequest> List)? _cache;

    /// <summary>The trust question for <paramref name="pull"/> (null when it was not in the open list): an already
    /// trusted number counts as trusted even when GitHub cannot be read.</summary>
    public static PullRequestTrust TrustState(PullRequest? pull, bool alreadyTrusted) =>
        alreadyTrusted ? PullRequestTrust.Trusted
        : pull is null ? PullRequestTrust.Unverified
        : pull.FromFork ? PullRequestTrust.Fork
        : PullRequestTrust.Trusted;

    public static async Task<List<PullRequest>> OpenAsync(string repository, bool refresh)
    {
        if (!refresh && _cache is { } c && c.Repository == repository && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(1)) return c.List;
        using var client = GitHubHttp.CreateClient("Waypoint/1.0", TimeSpan.FromSeconds(30));
        string json = await client.GetStringAsync($"https://api.github.com/repos/{repository}/pulls?state=open&per_page=100");
        var list = Parse(json, repository);
        _cache = (repository, DateTime.UtcNow, list);
        return list;
    }

    internal static List<PullRequest> Parse(string json, string repository)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<PullRequest>();
        foreach (var p in doc.RootElement.EnumerateArray())
        {
            string? source = p.GetProperty("head").TryGetProperty("repo", out var repo) && repo.ValueKind == JsonValueKind.Object
                ? repo.GetProperty("full_name").GetString() : null;
            DateTimeOffset.TryParse(p.GetProperty("updated_at").GetString(), out var updated);
            list.Add(new(
                p.GetProperty("number").GetInt32(),
                p.GetProperty("title").GetString() ?? "",
                p.GetProperty("user").GetProperty("login").GetString() ?? "",
                p.TryGetProperty("draft", out var draft) && draft.GetBoolean(),
                updated,
                source ?? "(deleted fork)",
                !string.Equals(source, repository, StringComparison.OrdinalIgnoreCase),
                p.GetProperty("html_url").GetString() ?? ""));
        }
        return [.. list.OrderByDescending(p => p.Updated)];
    }
}
