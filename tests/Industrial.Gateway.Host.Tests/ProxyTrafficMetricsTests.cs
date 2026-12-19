using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class ProxyTrafficMetricsTests
{
    [Fact]
    public void WindowAndHistogramUseAllRecordedCompletionsRatherThanLogSamplesOrMax()
    {
        var clock = new ManualTime();
        var metrics = new ProxyTrafficMetrics(clock);
        var totals = new LockFreeStatistics();
        for (int i = 0; i < 100; i++)
        {
            var duration = i == 99 ? 1_000_000 : 5_000;
            metrics.Record("readings", "svc", 200, duration);
            totals.RecordRequest(200, duration, 1, 2);
        }
        metrics.Record("summary", "svc", 503, 4_000);

        var readings = metrics.ReadRoutes().Single(route => route.RouteId == "readings").Stats;
        Assert.Equal(100, readings.Count);
        Assert.InRange(readings.P99Ms, 5, 6.25);
        Assert.InRange(totals.GetSnapshot().P99Micros, 5_000, 6_250);
        Assert.Equal(101, metrics.ReadGlobal().Count);
        Assert.Equal(1, metrics.ReadGlobal().Errors);

        clock.Elapsed = TimeSpan.FromSeconds(60);
        Assert.Empty(metrics.ReadRoutes());
        Assert.Equal(0, metrics.ReadGlobal().Count);
        Assert.Equal(100, totals.GetSnapshot().TotalRequests);
    }

    [Fact]
    public void ConcurrentRecordsAndDetailBudgetPreserveGlobalTotals()
    {
        var metrics = new ProxyTrafficMetrics(new ManualTime());
        Parallel.For(0, 1100, i => metrics.Record($"route-{i}", "cluster", 200, 1000));
        Assert.Equal(1100, metrics.ReadGlobal().Count);
        Assert.Equal(1024, metrics.ReadRoutes().Count);
    }

    private sealed class ManualTime : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}
