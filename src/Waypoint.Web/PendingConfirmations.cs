using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Waypoint.Web;

/// <summary>One-shot server-side confirmation tokens for destructive actions. A page asks for a token, shows the
/// consequence, then consumes the token with the same user, action and target before calling the adapter.</summary>
public sealed class PendingConfirmations
{
    sealed record Entry(string Action, string? Target, string User, DateTimeOffset Expires);

    readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    public string Create(string action, string? target, string user)
    {
        Prune();
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _entries[token] = new(action, target, user, DateTimeOffset.UtcNow.Add(Lifetime));
        return token;
    }

    public bool Consume(string? token, string action, string? target, string user)
    {
        if (string.IsNullOrWhiteSpace(token) || !_entries.TryRemove(token, out var entry)) return false;
        return entry.Expires > DateTimeOffset.UtcNow
            && entry.Action == action && entry.Target == target && entry.User == user;
    }

    void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, entry) in _entries)
            if (entry.Expires <= now) _entries.TryRemove(key, out _);
    }
}
