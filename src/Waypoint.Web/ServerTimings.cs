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
    volatile bool _ended;

    public int Pid { get; }
    public string? Error => _error;
    public string? TimingsError => _timingsError;
    /// <summary>True when the session never attached or its reader has ended; the runtime then retries with a backoff.</summary>
    public bool NeedsRetry => _session is null || _ended;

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
            _ended = true;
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
        finally
        {
            _ended = true;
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
