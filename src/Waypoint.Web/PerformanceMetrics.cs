using System.Globalization;

namespace Waypoint.Web;

/// <summary>Chart math and number formatting shared by the Performance page: fixed-size SVG polylines/areas,
/// a 4-step nice memory scale and memory/uptime formatting. Pure functions, covered by unit tests.</summary>
public static class PerformanceMetrics
{
    public const double ChartWidth = 600, ChartHeight = 160;

    static string N(double value, string format = "0.#") => value.ToString(format, CultureInfo.InvariantCulture);

    /// <summary>A chart polyline in a 600×160 viewBox for values scaled to 0..max.</summary>
    public static string Polyline(IEnumerable<double> values, double max)
    {
        var list = values.ToList();
        if (list.Count == 0 || max <= 0) return "";
        double Y(double value) => ChartHeight - Math.Clamp(value / max, 0d, 1d) * ChartHeight;
        if (list.Count == 1) return $"0,{N(Y(list[0]))} {N(ChartWidth)},{N(Y(list[0]))}";
        return string.Join(" ", list.Select((value, index) => $"{N((double)index / (list.Count - 1) * ChartWidth)},{N(Y(value))}"));
    }

    /// <summary>The closed area polygon below a polyline, for a soft fill under the line.</summary>
    public static string Area(IEnumerable<double> values, double max)
    {
        string line = Polyline(values, max);
        if (line.Length == 0) return "";
        return $"0,{N(ChartHeight)} {line} {N(ChartWidth)},{N(ChartHeight)}";
    }

    /// <summary>A nice 4-step memory axis for a peak value (MB): step rounded to 1/2/5 × 10^k, max = 4 steps.</summary>
    public static (double Step, double Max) MemoryAxis(double peakMb)
    {
        double raw = Math.Max(1, peakMb * 1.05) / 4;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        double normal = raw / magnitude;
        double nice = normal <= 1 ? 1 : normal <= 2 ? 2 : normal <= 5 ? 5 : 10;
        double step = Math.Max(1, nice * magnitude);
        return (step, step * 4);
    }

    public static string FormatMemory(double megabytes) =>
        megabytes >= 1024 ? $"{(megabytes / 1024d).ToString("0.##", CultureInfo.InvariantCulture)} GB"
            : $"{megabytes.ToString("0", CultureInfo.InvariantCulture)} MB";

    public static string FormatUptime(TimeSpan uptime)
    {
        if (uptime <= TimeSpan.Zero) return "—";
        string clock = $"{uptime.Hours:00}:{uptime.Minutes:00}:{uptime.Seconds:00}";
        return uptime.TotalDays >= 1 ? $"{(int)uptime.TotalDays}d {clock}" : clock;
    }

    public static double Average(IReadOnlyList<double> values) => values.Count == 0 ? 0 : values.Average();
    public static double Peak(IReadOnlyList<double> values) => values.Count == 0 ? 0 : values.Max();

    /// <summary>1, 2, 5 or 10 times a power of ten, at least the value (1 for nothing to show).</summary>
    public static double NiceCeiling(double value)
    {
        if (value <= 0 || double.IsNaN(value)) return 1;
        double power = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (double step in (double[])[1, 2, 5, 10])
            if (value <= step * power * 1.0000001) return step * power;
        return 10 * power;
    }
}
