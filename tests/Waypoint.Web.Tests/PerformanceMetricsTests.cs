using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class PerformanceMetricsTests
{
    [Fact]
    public void Polyline_and_area_scale_values_into_the_chart_viewbox()
    {
        Assert.Equal("0,160 300,80 600,0", PerformanceMetrics.Polyline([0, 50, 100], 100));
        Assert.Equal("0,160 0,160 300,80 600,0 600,160", PerformanceMetrics.Area([0, 50, 100], 100));
        Assert.Equal("0,80 600,80", PerformanceMetrics.Polyline([25], 50));
        Assert.Equal("0,160 0,0 600,0 600,160", PerformanceMetrics.Area([50], 50));
        Assert.Equal("", PerformanceMetrics.Polyline([], 100));
        Assert.Equal("", PerformanceMetrics.Area([], 100));
        Assert.Equal("0,160 600,0", PerformanceMetrics.Polyline([-20, 500], 100));
        Assert.Equal("0,160", PerformanceMetrics.Polyline([0], 100).Split(' ')[0]);
    }

    [Theory]
    [InlineData(0, 1, 4)]
    [InlineData(100, 50, 200)]
    [InlineData(708, 200, 800)]
    [InlineData(1700, 500, 2000)]
    [InlineData(32, 10, 40)]
    public void Memory_axis_is_a_nice_four_step_scale(double peak, double step, double max)
    {
        var axis = PerformanceMetrics.MemoryAxis(peak);
        Assert.Equal((step, max), axis);
        Assert.Equal(4, axis.Max / axis.Step);
    }

    [Fact]
    public void Formatting_helpers_cover_units_and_uptime()
    {
        Assert.Equal("708 MB", PerformanceMetrics.FormatMemory(708));
        Assert.Equal("1.5 GB", PerformanceMetrics.FormatMemory(1536));
        Assert.Equal("—", PerformanceMetrics.FormatUptime(TimeSpan.Zero));
        Assert.Equal("01:02:03", PerformanceMetrics.FormatUptime(new TimeSpan(1, 2, 3)));
        Assert.Equal("2d 03:04:05", PerformanceMetrics.FormatUptime(new TimeSpan(2, 3, 4, 5)));
        Assert.Equal(50, PerformanceMetrics.Average([0, 100]));
        Assert.Equal(100, PerformanceMetrics.Peak([0, 100, 20]));
        Assert.Equal(0, PerformanceMetrics.Average([]));
        Assert.Equal(1, PerformanceMetrics.NiceCeiling(0));
        Assert.Equal(1, PerformanceMetrics.NiceCeiling(double.NaN));
        Assert.Equal(0.5, PerformanceMetrics.NiceCeiling(0.5));
        Assert.Equal(2, PerformanceMetrics.NiceCeiling(1.3));
        Assert.Equal(20, PerformanceMetrics.NiceCeiling(12));
        Assert.Equal(500, PerformanceMetrics.NiceCeiling(420));
        Assert.Equal(1000, PerformanceMetrics.NiceCeiling(999));
        Assert.Equal(10000, PerformanceMetrics.NiceCeiling(10000));
    }
}
