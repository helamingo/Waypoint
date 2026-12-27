using System.Globalization;
using Launcher.Core;

namespace Waypoint;

/// <summary>One operation's numbers over the shown window, a row of the timings tab. <see cref="P95"/> and
/// <see cref="P99"/> are the worst second's: the runtime publishes quantiles per interval, not over the window.</summary>
public sealed record OperationRow((string Phase, string Operation) Key, string Kind, string Label, double PerSecond, double Average,
    double P95, double P99, double MsPerSecond)
{
    public string KindText => L.Text(Kind);
}

/// <summary>A named series of (seconds since collection started, value) points, the newest <see cref="Capacity"/> of
/// them. NaN marks a gap (an interval without calls, or a stopped process). Written by the sampler, read by the chart;
/// both lock it. Shared by desktop Waypoint (whose chart series adds a colour) and Waypoint Web.</summary>
public class TimingSeries(string name, int capacity = 3600)
{
    readonly (double T, double V)[] _points = new (double, double)[capacity];
    int _start, _count;

    public string Name { get; } = name;
    public int Capacity => _points.Length;

    public void Add(double t, double v)
    {
        lock (_points)
        {
            _points[(_start + _count) % _points.Length] = (t, v);
            if (_count < _points.Length) _count++;
            else _start = (_start + 1) % _points.Length;
        }
    }

    /// <summary>The points from <paramref name="from"/> on, oldest first.</summary>
    public List<(double T, double V)> Since(double from)
    {
        lock (_points)
        {
            var list = new List<(double, double)>();
            for (int i = 0; i < _count; i++)
            {
                var p = _points[(_start + i) % _points.Length];
                if (p.T >= from) list.Add(p);
            }
            return list;
        }
    }

    public double Last
    {
        get { lock (_points) return _count == 0 ? double.NaN : _points[(_start + _count - 1) % _points.Length].V; }
    }
}

/// <summary>
/// What each Gateway operation costs, from the server's <c>LocalExile.Gateway</c> meter: its
/// <c>localexile.gateway.duration</c> histogram (ms, tags <c>phase</c> and <c>operation</c>) as the runtime's
/// <c>System.Diagnostics.Metrics</c> event source publishes it once a second: per operation the interval's count, sum
/// and p50/p95/p99. Kept from the panel's or launcher's session start, across Gateway restarts. Shared by desktop
/// Waypoint and Waypoint Web; the optional series factory lets the desktop charts create their coloured series subclass.
/// </summary>
public sealed class OperationTimings
{
    public const string Meter = "LocalExile.Gateway", Instrument = "localexile.gateway.duration";
    public const string Messages = "Client messages", Phases = "Server phases", LevelGen = "Level generation";

    readonly record struct Interval(double T, double Count, double Sum, double P95, double P99);

    sealed class Operation
    {
        public readonly string Kind, Label;
        public readonly Queue<Interval> Intervals = new();
        public readonly TimingSeries P95, Load;

        public Operation(string phase, string operation, Func<string, TimingSeries> seriesFactory)
        {
            Kind = phase switch { "Message" => Messages, "LevelGen" => LevelGen, _ => Phases };
            // A message by its id, a generated area by its id, a phase by its name and, when it has one, its operation.
            Label = phase is "Message" or "LevelGen" ? operation : operation == "all" ? phase : $"{phase} ({operation})";
            P95 = seriesFactory(Label);
            Load = seriesFactory(Label);
        }
    }

    /// <summary>How far back the views can look: the longest window offered.</summary>
    const double KeptSeconds = 3600;

    readonly Dictionary<(string, string), Operation> _operations = [];
    readonly Func<string, TimingSeries> _seriesFactory;
    double _first = double.NaN;

    public OperationTimings(Func<string, TimingSeries>? seriesFactory = null)
    {
        _seriesFactory = seriesFactory ?? (name => new TimingSeries(name));
    }

    /// <summary>One interval of one operation, at <paramref name="t"/> seconds of the collector's clock. An interval without
    /// calls is a gap in its p95 line and zero load.</summary>
    public void Add(double t, string phase, string operation, double count, double sum, double p95, double p99)
    {
        lock (_operations)
        {
            if (double.IsNaN(_first)) _first = t;
            if (!_operations.TryGetValue((phase, operation), out var op)) _operations[(phase, operation)] = op = new(phase, operation, _seriesFactory);
            if (count > 0) op.Intervals.Enqueue(new(t, count, sum, p95, p99));
            while (op.Intervals.TryPeek(out var old) && old.T < t - KeptSeconds) op.Intervals.Dequeue();
            op.P95.Add(t, count > 0 ? p95 : double.NaN);
            op.Load.Add(t, count > 0 ? sum : 0);
        }
    }

    /// <summary>Every operation called in the window (<paramref name="from"/> to <paramref name="now"/>), busiest first.
    /// Rates are over the part of the window the collector has seen.</summary>
    public List<OperationRow> Window(double from, double now)
    {
        lock (_operations)
        {
            double seconds = Math.Max(1, now - Math.Max(from, double.IsNaN(_first) ? from : _first));
            var rows = new List<OperationRow>();
            foreach (var (key, op) in _operations)
            {
                double count = 0, sum = 0, p95 = 0, p99 = 0;
                foreach (var i in op.Intervals)
                {
                    if (i.T < from) continue;
                    count += i.Count;
                    sum += i.Sum;
                    p95 = Math.Max(p95, i.P95);
                    p99 = Math.Max(p99, i.P99);
                }
                if (count > 0) rows.Add(new(key, op.Kind, op.Label, count / seconds, sum / count, p95, p99, sum / seconds));
            }
            return [.. rows.OrderByDescending(r => r.MsPerSecond)];
        }
    }

    /// <summary>An operation's charted series: its p95 per second and its milliseconds per second.</summary>
    public (TimingSeries P95, TimingSeries Load) Series((string Phase, string Operation) key)
    {
        lock (_operations) return _operations.TryGetValue(key, out var op) ? (op.P95, op.Load) : throw new KeyNotFoundException();
    }

    /// <summary>The <c>phase</c> and <c>operation</c> of a published tag list ("phase=Message,operation=0x0025").</summary>
    public static (string Phase, string Operation)? Tags(string? tags)
    {
        string? phase = null, operation = null;
        foreach (string pair in (tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var (key, value) = (pair[..eq], pair[(eq + 1)..]);
            if (key == "phase") phase = value;
            else if (key == "operation") operation = value;
        }
        return phase is null ? null : (phase, operation ?? "all");
    }

    /// <summary>p95 and p99 of a published quantile list ("0.5=1.2;0.95=3.4;0.99=5.6"); null for an empty interval.</summary>
    public static (double P95, double P99)? Quantiles(string? quantiles)
    {
        double p95 = double.NaN, p99 = double.NaN;
        foreach (string pair in (quantiles ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0 || !double.TryParse(pair[(eq + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) continue;
            switch (pair[..eq])
            {
                case "0.95": p95 = v; break;
                case "0.99": p99 = v; break;
            }
        }
        return double.IsNaN(p95) || double.IsNaN(p99) ? null : (p95, p99);
    }
}
