namespace Waypoint.Web;

/// <summary>Per-key (remote IP + user, or just IP) login/setup throttling. Five consecutive failures lock the key for
/// five minutes. State is in memory only and bounded: expired entries are swept at most once a minute and the least
/// recently used entries are evicted when the table is full, so a stream of distinct keys cannot grow it without limit
/// or make every attempt scan the whole table.</summary>
public sealed class LoginThrottle(TimeProvider? clock = null)
{
    sealed class State
    {
        public int Failures;
        public DateTimeOffset FirstFailure;
        public DateTimeOffset LockedUntil;
        public DateTimeOffset LastTouched;
        public LinkedListNode<string>? Node;
    }

    const int MaxFailures = 5;
    internal const int MaxEntries = 4096;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(5);
    static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    readonly LinkedList<string> _order = new();
    readonly object _gate = new();
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    DateTimeOffset Now => _clock.GetUtcNow();

    internal int Count
    {
        get { lock (_gate) return _states.Count; }
    }

    public static string Key(string? ip, string? user) => $"{(ip ?? "?")}|{(user ?? "").Trim().ToLowerInvariant()}";

    public TimeSpan? LockedFor(string key)
    {
        lock (_gate)
        {
            var now = Now;
            Sweep(now);
            if (!_states.TryGetValue(key, out var state) || state.LockedUntil <= now) return null;
            return state.LockedUntil - now;
        }
    }

    public void Fail(string key)
    {
        lock (_gate)
        {
            var now = Now;
            Sweep(now);
            if (!_states.TryGetValue(key, out var state))
            {
                if (_states.Count >= MaxEntries) EvictTo(MaxEntries - 1);
                state = new State { FirstFailure = now, Node = _order.AddLast(key) };
                _states[key] = state;
            }
            else
            {
                Touch(state, key);
            }
            if (state.FirstFailure == default || now - state.FirstFailure > Window)
            {
                state.FirstFailure = now;
                state.Failures = 0;
            }
            state.Failures++;
            state.LastTouched = now;
            if (state.Failures >= MaxFailures)
            {
                state.LockedUntil = now.Add(LockDuration);
                state.Failures = 0;
                state.FirstFailure = now;
            }
        }
    }

    public void Succeed(string key)
    {
        lock (_gate) Remove(key, _states.GetValueOrDefault(key));
    }

    void Touch(State state, string key)
    {
        if (state.Node is null) return;
        _order.Remove(state.Node);
        state.Node = _order.AddLast(key);
    }

    void Remove(string key, State? state)
    {
        _states.Remove(key);
        if (state?.Node is not null)
        {
            _order.Remove(state.Node);
            state.Node = null;
        }
    }

    void Sweep(DateTimeOffset now)
    {
        if (now - _lastSweep < SweepInterval) return;
        _lastSweep = now;
        foreach (var (key, state) in _states.ToArray())
            if (Expired(state, now)) Remove(key, state);
    }

    static bool Expired(State state, DateTimeOffset now) =>
        state.LockedUntil <= now && (state.FirstFailure == default || now - state.FirstFailure > Window);

    void EvictTo(int target)
    {
        while (_states.Count > target && _order.First is { } first)
        {
            string key = first.Value;
            _order.RemoveFirst();
            if (_states.TryGetValue(key, out var state))
            {
                state.Node = null;
                _states.Remove(key);
            }
        }
    }
}
