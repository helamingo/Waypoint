using System.Collections.Concurrent;

namespace Waypoint.Web;

/// <summary>Per remote IP + user login throttling. Five consecutive failures lock the pair for five minutes.
/// State is in memory only; a restart clears it.</summary>
public sealed class LoginThrottle
{
    sealed class State
    {
        public int Failures;
        public DateTimeOffset FirstFailure;
        public DateTimeOffset LockedUntil;
    }

    const int MaxFailures = 5;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(5);
    readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);

    public static string Key(string? ip, string? user) => $"{(ip ?? "?")}|{(user ?? "").Trim().ToLowerInvariant()}";

    public TimeSpan? LockedFor(string key)
    {
        Prune();
        if (!_states.TryGetValue(key, out var state)) return null;
        lock (state)
        {
            if (state.LockedUntil <= DateTimeOffset.UtcNow) return null;
            return state.LockedUntil - DateTimeOffset.UtcNow;
        }
    }

    public void Fail(string key)
    {
        Prune();
        var state = _states.GetOrAdd(key, _ => new State { FirstFailure = DateTimeOffset.UtcNow });
        lock (state)
        {
            var now = DateTimeOffset.UtcNow;
            if (state.FirstFailure == default || now - state.FirstFailure > Window)
            {
                state.FirstFailure = now;
                state.Failures = 0;
            }
            state.Failures++;
            if (state.Failures >= MaxFailures)
            {
                state.LockedUntil = now.Add(LockDuration);
                state.Failures = 0;
                state.FirstFailure = now;
            }
        }
    }

    public void Succeed(string key) => _states.TryRemove(key, out _);

    void Prune()
    {
        if (_states.Count < 512) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, state) in _states)
        {
            bool expired;
            lock (state) expired = state.LockedUntil <= now && (state.FirstFailure == default || now - state.FirstFailure > Window);
            if (expired) _states.TryRemove(key, out _);
        }
    }
}
