using Waypoint;
using Waypoint.Web;

namespace Waypoint.Web.Tests;

public sealed class ServerTimingsTests
{
    [Fact]
    public void Gateway_timing_tags_and_quantiles_parse_from_the_published_labels()
    {
        Assert.Equal(("Message", "0x0025"), OperationTimings.Tags("phase=Message,operation=0x0025"));
        Assert.Equal(("LevelGen", "all"), OperationTimings.Tags("phase=LevelGen"));
        Assert.Null(OperationTimings.Tags("operation=only"));
        Assert.Equal((3.4, 5.6), OperationTimings.Quantiles("0.5=1.2;0.95=3.4;0.99=5.6"));
        Assert.Null(OperationTimings.Quantiles("0.5=1.2"));
        Assert.Null(OperationTimings.Quantiles(""));
    }

    [Fact]
    public void Window_aggregates_calls_rates_percentiles_and_orders_by_server_time()
    {
        var timings = new OperationTimings();
        timings.Add(100, "Message", "0x0025", count: 2, sum: 10, p95: 6, p99: 9);
        timings.Add(101, "Message", "0x0025", count: 0, sum: 0, p95: 0, p99: 0);
        timings.Add(100, "LevelGen", "AreaOne", count: 4, sum: 80, p95: 30, p99: 45);
        timings.Add(50, "Message", "Old", count: 9, sum: 90, p95: 50, p99: 60);

        var rows = timings.Window(100, 102);
        Assert.Equal(["AreaOne", "0x0025"], rows.Select(r => r.Key.Operation));
        var life = rows.Single(r => r.Key.Operation == "0x0025");
        Assert.Equal(OperationTimings.Messages, life.Kind);
        Assert.Equal(1, life.PerSecond, 3);
        Assert.Equal(5, life.Average, 3);
        Assert.Equal(6, life.P95, 3);
        Assert.Equal(9, life.P99, 3);
        Assert.Equal(5, life.MsPerSecond, 3);
        var area = rows.Single(r => r.Key.Operation == "AreaOne");
        Assert.Equal(OperationTimings.LevelGen, area.Kind);
        Assert.Equal(2, area.PerSecond, 3);
        Assert.Equal(20, area.Average, 3);
        Assert.Equal(40, area.MsPerSecond, 3);
        Assert.DoesNotContain(rows, r => r.Label == "Old");

        var (p95, load) = timings.Series(life.Key);
        var p95Points = p95.Since(100);
        Assert.Equal([100d, 101d], p95Points.Select(p => p.T));
        Assert.Equal(6, p95Points[0].V);
        Assert.True(double.IsNaN(p95Points[1].V));
        Assert.Equal([10d, 0d], load.Since(100).Select(p => p.V));
    }

    [Fact]
    public void Timings_chart_builds_svg_paths_with_gaps_axis_labels_and_legend_values()
    {
        var chart = WebTimingsChartBuilder.Build([
            new WebTimingSeries("Message 0x0025", [new(0, 10), new(0.5, null), new(1, 20)]),
            new WebTimingSeries("Handler", [new(0, 5), new(1, 15)]),
        ]);
        Assert.Equal(20, chart.Top);
        Assert.Equal(["20", "15", "10", "5", "0"], chart.YLabels);
        Assert.Equal(2, chart.Series.Count);
        Assert.Equal("#e67e22", chart.Series[0].Color);
        Assert.Equal("#2e86de", chart.Series[1].Color);
        Assert.Equal("M0,80 M600,0", chart.Series[0].Path);
        Assert.Equal("M0,120 L600,40", chart.Series[1].Path);
        Assert.Equal("20", chart.Series[0].Latest);
        Assert.Equal("15", chart.Series[1].Latest);

        var empty = WebTimingsChartBuilder.Build([]);
        Assert.Equal(1, empty.Top);
        Assert.Equal(["1", "0.75", "0.5", "0.25", "0"], empty.YLabels);
        Assert.Empty(empty.Series);
        var noValues = WebTimingsChartBuilder.Build([new WebTimingSeries("Idle", [new(0.5, null)])]);
        Assert.Equal("—", noValues.Series[0].Latest);
        Assert.Equal("", noValues.Series[0].Path);
    }
}
