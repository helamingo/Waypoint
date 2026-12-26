using System.Security.Cryptography;

namespace Waypoint.Web;

/// <summary>One-shot server-side confirmation tokens for destructive actions. A page asks for a token, shows the
/// consequence, then consumes the token with the same user, action and target before calling the adapter.</summary>
public sealed class PendingConfirmations(TimeProvider? clock = null)
{
    sealed record Entry(string Action, string? Target, string User, DateTimeOffset Expires);

    readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    readonly object _lock = new();
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    DateTimeOffset Now => _clock.GetUtcNow();

    public string Create(string action, string? target, string user)
    {
        lock (_lock)
        {
            Prune();
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            _entries[token] = new(action, target, user, Now.Add(Lifetime));
            return token;
        }
    }

    public bool Consume(string? token, string action, string? target, string user)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        lock (_lock)
        {
            if (!_entries.TryGetValue(token, out var entry)) return false;
            if (entry.Expires <= Now || entry.Action != action || entry.Target != target || entry.User != user) return false;
            _entries.Remove(token);
            return true;
        }
    }

    void Prune()
    {
        var now = Now;
        foreach (string key in _entries.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
            _entries.Remove(key);
    }
}
