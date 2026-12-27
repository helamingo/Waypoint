using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Globalization;
using Launcher.Core;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;

namespace Waypoint.Web;

/// <summary>One point of a timing series for the web charts: X normalized 0..1 across the shown window, Y the value
/// (null for a gap where the operation had no calls in an interval).</summary>
public sealed record WebTimingPoint(double X, double? Y);

public sealed record WebTimingSeries(string Label, IReadOnlyList<WebTimingPoint> Points);

/// <summary>One Gateway operation's numbers over the shown window. P95 and P99 are the worst second's quantiles
/// (the runtime publishes quantiles per interval), not percentiles recomputed over the whole window.</summary>
public sealed record OperationRow((string Phase, string Operation) Key, string Kind, string Label, double PerSecond, double Average,
    double P95, double P99, double MsPerSecond)
{
    public string KindText => L.Text(Kind);
}

public sealed record WebServerTimings(IReadOnlyList<OperationRow> Rows, IReadOnlyList<WebTimingSeries> SlowSeries,
    IReadOnlyList<WebTimingSeries> LoadSeries, string State, int WindowSeconds, bool GatewayRunning, string? Error = null);

public sealed record WebTimingsChartSeries(string Label, string Color, string Path, string Latest);

public sealed record WebTimingsChart(double Top, IReadOnlyList<string> YLabels, IReadOnlyList<WebTimingsChartSeries> Series);

/// <summary>Builds the SVG path, axis labels and legend values for a timings chart (p95 or server time).</summary>
public static class WebTimingsChartBuilder
{
    static readonly string[] Palette = ["#e67e22", "#2e86de", "#27ae60", "#c0392b", "#8e6cef"];

    public static WebTimingsChart Build(IReadOnlyList<WebTimingSeries> series)
    {
        double max = series.SelectMany(s => s.Points).Where(p => p.Y is not null).Select(p => Math.Max(0, p.Y!.Value)).DefaultIfEmpty(0).Max();
        double top = Math.Max(1, PerformanceMetrics.NiceCeiling(max));
        var rows = new List<WebTimingsChartSeries>();
        for (int i = 0; i < series.Count; i++)
        {
            var item = series[i];
            var path = new System.Text.StringBuilder();
            bool open = false;
            double? latest = null;
            foreach (var point in item.Points)
            {
                if (point.Y is not double value || double.IsNaN(value))
                {
                    open = false;
                    continue;
                }
                double x = Math.Clamp(point.X, 0, 1) * PerformanceMetrics.ChartWidth;
                double y = PerformanceMetrics.ChartHeight - Math.Clamp(value / top, 0, 1) * PerformanceMetrics.ChartHeight;
                path.Append(open ? " L" : " M").Append(Num(x)).Append(',').Append(Num(y));
                open = true;
                latest = value;
            }
            rows.Add(new WebTimingsChartSeries(item.Label, Palette[i % Palette.Length], path.ToString().Trim(),
                latest is double l ? Num(l, "0.##") : "—"));
        }
        var labels = Enumerable.Range(0, 5).Reverse().Select(i => Num(top * i / 4, "0.##")).ToList();
        return new WebTimingsChart(top, labels, rows);
    }

    static string Num(double value, string format = "0.##") => value.ToString(format, CultureInfo.InvariantCulture);
}

/// <summary>A named series of (seconds since collection started, value) points, the newest <see cref="Capacity"/> of
/// them. NaN marks a gap (an interval without calls). Written by the EventPipe reader, read by the page.</summary>
internal sealed class TimingSeries(string name, int capacity = 3600)
{
    readonly (double T, double V)[] _points = new (double, double)[capacity];
    int _start, _count;

    public string Name { get; } = name;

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
}

/// <summary>
/// What each Gateway operation costs, from the server's <c>LocalExile.Gateway</c> meter: its
/// <c>localexile.gateway.duration</c> histogram (ms, tags <c>phase</c> and <c>operation</c>) as the runtime's
/// <c>System.Diagnostics.Metrics</c> event source publishes it once a second: per operation the interval's count, sum
/// and p50/p95/p99. Kept from the panel's session start, across Gateway restarts.
/// </summary>
internal sealed class OperationTimings
{
    public const string Meter = "LocalExile.Gateway", Instrument = "localexile.gateway.duration";
    public const string Messages = "Client messages", Phases = "Server phases", LevelGen = "Level generation";

    readonly record struct Interval(double T, double Count, double Sum, double P95, double P99);

    sealed class Operation
    {
        public readonly string Kind, Label;
        public readonly Queue<Interval> Intervals = new();
        public readonly TimingSeries P95, Load;

        public Operation(string phase, string operation)
        {
            Kind = phase switch { "Message" => Messages, "LevelGen" => LevelGen, _ => Phases };
            // A message by its id, a generated area by its id, a phase by its name and, when it has one, its operation.
            Label = phase is "Message" or "LevelGen" ? operation : operation == "all" ? phase : $"{phase} ({operation})";
            P95 = new(Label);
            Load = new(Label);
        }
    }

    /// <summary>How far back the page can look: the longest window offered.</summary>
    const double KeptSeconds = 3600;

    readonly Dictionary<(string, string), Operation> _operations = [];
    double _first = double.NaN;

    /// <summary>One interval of one operation, at <paramref name="t"/> seconds of the panel's clock. An interval without
    /// calls is a gap in its p95 line and zero load.</summary>
    public void Add(double t, string phase, string operation, double count, double sum, double p95, double p99)
    {
        lock (_operations)
        {
            if (double.IsNaN(_first)) _first = t;
            if (!_operations.TryGetValue((phase, operation), out var op)) _operations[(phase, operation)] = op = new(phase, operation);
            if (count > 0) op.Intervals.Enqueue(new(t, count, sum, p95, p99));
            while (op.Intervals.TryPeek(out var old) && old.T < t - KeptSeconds) op.Intervals.Dequeue();
            op.P95.Add(t, count > 0 ? p95 : double.NaN);
            op.Load.Add(t, count > 0 ? sum : 0);
        }
    }

    /// <summary>Every operation called in the window (<paramref name="from"/> to <paramref name="now"/>), busiest first.
    /// Rates are over the part of the window the panel has seen.</summary>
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

    /// <summary>An operation's charted series: its p95 per interval and its milliseconds per interval.</summary>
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

/// <summary>
/// Reads the Gateway's duration histogram through its .NET diagnostics EventPipe port (the same data
/// <c>dotnet-counters</c> shows for the meter). Nothing in the server changes; a session only subscribes to the
/// <c>System.Diagnostics.Metrics</c> event source once a second. The Gateway process is discovered by PID from the
/// service snapshot by <see cref="WebRuntime"/>; starting a new session for a new PID keeps the history.
/// </summary>
internal sealed class GatewayTimingsSession : IDisposable
{
    readonly EventPipeSession? _session;
    readonly OperationTimings _timings;
    readonly Func<double> _clock;
    // The metrics event source serves several sessions at once (dotnet-counters beside the panel) and tags its events
    // with the session's id.
    readonly string _metricsSession = Guid.NewGuid().ToString();
    volatile string? _error, _timingsError;

    public int Pid { get; }
    public string? Error => _error;
    public string? TimingsError => _timingsError;

    public GatewayTimingsSession(int pid, OperationTimings timings, Func<double> clock)
    {
        Pid = pid;
        _timings = timings;
        _clock = clock;
        try
        {
            List<EventPipeProvider> providers =
            [
                new("System.Diagnostics.Metrics", EventLevel.Informational, 0x3, new Dictionary<string, string>
                {
                    ["SessionId"] = _metricsSession, ["Metrics"] = OperationTimings.Meter, ["RefreshInterval"] = "1",
                    ["MaxHistograms"] = "5000", ["MaxTimeSeries"] = "5000",
                }),
            ];
            _session = new DiagnosticsClient(pid).StartEventPipeSession(providers, requestRundown: false, circularBufferMB: 16);
            var thread = new Thread(Read) { IsBackground = true, Name = $"gateway timings {pid}" };
            thread.Start(_session);
        }
        catch (Exception e)
        {
            _error = e.Message;
        }
    }

    void Read(object? state)
    {
        try
        {
            using var source = new EventPipeEventSource(((EventPipeSession)state!).EventStream);
            source.Dynamic.All += e =>
            {
                if (e.ProviderName == "System.Diagnostics.Metrics") Metric(e);
            };
            source.Process();
        }
        // A Gateway that stops ends the stream anywhere, even inside a block; an exception left on this thread must not
        // end the panel.
        catch (Exception e)
        {
            _error ??= e.Message;
        }
    }

    void Metric(TraceEvent e)
    {
        string? Field(string name) => e.PayloadByName(name)?.ToString();
        string? session = Field("sessionId");
        if (session is not null && session.Length > 0 && session != _metricsSession) return;
        switch (e.EventName)
        {
            case "HistogramValuePublished" when Field("meterName") == OperationTimings.Meter && Field("instrumentName") == OperationTimings.Instrument:
                if (OperationTimings.Tags(Field("tags")) is not var (phase, operation)) return;
                double count = double.TryParse(Field("count"), NumberStyles.Float, CultureInfo.InvariantCulture, out double c) ? c : 0;
                double sum = double.TryParse(Field("sum"), NumberStyles.Float, CultureInfo.InvariantCulture, out double s) ? s : 0;
                var quantiles = OperationTimings.Quantiles(Field("quantiles"));
                _timings.Add(_clock(), phase, operation, quantiles is null ? 0 : count, sum, quantiles?.P95 ?? 0, quantiles?.P99 ?? 0);
                break;
            case "Error" or "MultipleSessionsNotSupportedError" or "MultipleSessionsConfiguredIncorrectlyError"
                or "HistogramLimitReached" or "TimeSeriesLimitReached" or "ObservableInstrumentCallbackError":
                _timingsError = Field("errorMessage") is { Length: > 0 } message ? $"{e.EventName}: {message}" : e.EventName;
                break;
        }
    }

    public void Dispose()
    {
        try
        {
            _session?.Stop();
            _session?.Dispose();
        }
        catch (Exception) { }
    }
}
