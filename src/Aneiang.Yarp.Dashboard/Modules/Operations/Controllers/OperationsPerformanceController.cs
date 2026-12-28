using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Modules.Operations.Controllers;

/// <summary>
/// Performance metrics — traffic time series and top issues.
/// </summary>
[Route("api/operations")]
[ApiController]
public class OperationsPerformanceController : ControllerBase
{
    private readonly IDashboardLogQueryService _logQuery;
    private readonly IMemoryCache _memoryCache;
    private readonly IProxyLogRepository _logRepository;
    private readonly DashboardOptions _options;
    private readonly ProxyTrafficMetrics _metrics;

    public OperationsPerformanceController(
        IDashboardLogQueryService logQuery,
        IMemoryCache memoryCache,
        IProxyLogRepository logRepository,
        IOptions<DashboardOptions> options,
        ProxyTrafficMetrics metrics)
    {
        _logQuery = logQuery;
        _memoryCache = memoryCache;
        _logRepository = logRepository;
        _options = options.Value;
        _metrics = metrics;
    }

    [HttpGet("traffic")]
    public ValueTask<IActionResult> GetTrafficData([FromQuery] int minutes = 15)
    {
        minutes = Math.Clamp(minutes, 1, 60);
        var key = $"ops:traffic:{minutes}";
        if (_memoryCache.TryGetValue<TrafficData>(key, out var cached))
            return new ValueTask<IActionResult>(Ok(new { code = 200, data = cached }));

        return GetUncachedTrafficAsync(minutes, key, HttpContext.RequestAborted);
    }

    private async ValueTask<IActionResult> GetUncachedTrafficAsync(int minutes, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var entry = _memoryCache.CreateEntry(key);
        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
        var data = await ComputeTrafficDataAsync(minutes, ct);
        ct.ThrowIfCancellationRequested();
        entry.Value = data;
        return Ok(new { code = 200, data });
    }

    private async ValueTask<TrafficData> ComputeTrafficDataAsync(int minutes, CancellationToken ct)
    {
        var currentQps = Math.Round(_metrics.ReadGlobal().Count / (double)ProxyTrafficMetrics.WindowSeconds, 2);
        if (_options.LogPersistenceEnabled)
        {
            try
            {
                var sqlStartTime = DateTime.Now.AddMinutes(-minutes);
                var buckets = await _logRepository.GetTrafficDataAsync(sqlStartTime, ct);
                if (buckets.Count == 0)
                    return new TrafficData { Labels = new(), Qps = new(), Errors = new(), CurrentQps = currentQps, TimeRange = minutes };

                return new TrafficData
                {
                    Labels = buckets.Select(b => b.TimeBucket.ToString("HH:mm")).ToList(),
                    Qps = buckets.Select(b => b.RequestCount).ToList(),
                    Errors = buckets.Select(b => b.ErrorCount).ToList(),
                    CurrentQps = currentQps,
                    TimeRange = minutes
                };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { /* fall back to in-memory */ }
        }

        ct.ThrowIfCancellationRequested();
        var snapshot = _logQuery.GetLogs(_options.LogBufferCapacity);
        return BucketTraffic(snapshot.Entries, minutes, currentQps, DateTime.Now);
    }

    internal static TrafficData BucketTraffic(List<LogEntry> entries, int minutes, double currentQps, DateTime end)
    {
        var start = end.AddMinutes(-minutes);
        var width = TimeSpan.FromMinutes(Math.Max(1, minutes / 30));
        // The original chart includes a final bucket that starts at end when aligned.
        var bucketCount = (int)((end.Ticks - start.Ticks) / width.Ticks) + 1;
        var data = new TrafficData { CurrentQps = currentQps, TimeRange = minutes };

        foreach (var e in entries)
        {
            if (e.EventType != LogEventType.ProxyResponse) continue;
            // No responses: return empty arrays. Responses outside the window: show zero-filled buckets.
            if (data.Labels.Count == 0)
            {
                data.Labels.EnsureCapacity(bucketCount);
                data.Qps.EnsureCapacity(bucketCount);
                data.Errors.EnsureCapacity(bucketCount);
                for (var i = 0; i < bucketCount; i++)
                {
                    data.Labels.Add(start.AddTicks(i * width.Ticks).ToString("HH:mm"));
                    data.Qps.Add(0);
                    data.Errors.Add(0);
                }
            }

            var delta = e.Timestamp.Ticks - start.Ticks;
            if (delta < 0) continue;
            var bucket = delta / width.Ticks;
            if (bucket >= bucketCount) continue;
            data.Qps[(int)bucket]++;
            if (e.StatusCode >= 400) data.Errors[(int)bucket]++;
        }
        return data;
    }

    // NuGet CLR compatibility only; the route always invokes the async action.
    [NonAction]
    public IActionResult GetTopIssues([FromQuery] int count = 5)
    {
        var data = _memoryCache.GetOrCreate($"ops:top-issues:{count}", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            if (_options.LogPersistenceEnabled)
            {
                try
                {
                    var startTime = DateTime.Now.AddMinutes(-15);
                    return BuildSqlTopIssues(_logRepository.GetTopIssuesAsync(startTime, count).GetAwaiter().GetResult());
                }
                catch { /* Preserve fallback for legacy direct callers. */ }
            }

            return ComputeMemoryTopIssues(count);
        })!;
        return Ok(new { code = 200, data });
    }

    [HttpGet("top-issues")]
    [ActionName(nameof(GetTopIssues))]
    public ValueTask<IActionResult> GetTopIssuesHttpAsync([FromQuery] int count = 5)
    {
        var key = $"ops:top-issues:{count}";
        if (_memoryCache.TryGetValue<TopIssuesData>(key, out var cached))
            return new ValueTask<IActionResult>(Ok(new { code = 200, data = cached }));

        return GetUncachedTopIssuesAsync(count, key, HttpContext.RequestAborted);
    }

    private async ValueTask<IActionResult> GetUncachedTopIssuesAsync(int count, string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var entry = _memoryCache.CreateEntry(key);
        entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
        var data = await ComputeTopIssuesAsync(count, ct);
        ct.ThrowIfCancellationRequested();
        entry.Value = data;
        return Ok(new { code = 200, data });
    }

    private async ValueTask<TopIssuesData> ComputeTopIssuesAsync(int count, CancellationToken ct)
    {
        if (_options.LogPersistenceEnabled)
        {
            try
            {
                var startTime = DateTime.Now.AddMinutes(-15);
                var issues = await _logRepository.GetTopIssuesAsync(startTime, count, ct);
                return BuildSqlTopIssues(issues);
            }
            catch { /* Cancellation must not take the in-memory fallback below. */ }
        }

        ct.ThrowIfCancellationRequested();
        return ComputeMemoryTopIssues(count);
    }

    private static TopIssuesData BuildSqlTopIssues(List<ProxyLogRouteIssue> issues)
    {
        var errorRoutes = issues.Select(i => new ErrorRouteItem
        {
            RouteId = i.RouteId ?? "unknown",
            ErrorCount = i.ErrorCount,
            TotalCount = i.TotalCount,
            RecentErrors = i.ErrorCount
        }).ToList();

        return new TopIssuesData { ErrorRoutes = errorRoutes, SlowClusters = new() };
    }

    private TopIssuesData ComputeMemoryTopIssues(int count)
    {
        var logSnapshot = _logQuery.GetLogs(_options.LogBufferCapacity);
        var entries = logSnapshot.Entries.Where(e => e.EventType == LogEventType.ProxyResponse).ToList();

        if (entries.Count == 0)
            return new TopIssuesData { ErrorRoutes = new(), SlowClusters = new() };

        var routeErrors = entries
            .Where(e => e.StatusCode >= 400)
            .GroupBy(e => e.RouteId ?? "unknown")
            .Select(g => new ErrorRouteItem
            {
                RouteId = g.Key,
                ErrorCount = g.Count(),
                TotalCount = entries.Count(e => e.RouteId == g.Key),
                RecentErrors = g.Count(e => e.Timestamp >= DateTime.Now.AddMinutes(-5))
            })
            .Where(r => r.ErrorCount > 0)
            .OrderByDescending(r => r.ErrorCount)
            .Take(count)
            .ToList();

        var clusterLatencies = entries
            .Where(e => e.ElapsedMs.HasValue)
            .GroupBy(e => e.ClusterId ?? "unknown")
            .Select(g =>
            {
                var latencies = g.Select(e => e.ElapsedMs!.Value).OrderBy(x => x).ToList();
                return new SlowClusterItem
                {
                    ClusterId = g.Key,
                    AvgLatency = Math.Round(latencies.Average(), 1),
                    P50Latency = CalculatePercentileSorted(latencies, 0.50),
                    P90Latency = CalculatePercentileSorted(latencies, 0.90),
                    P99Latency = CalculatePercentileSorted(latencies, 0.99),
                    RequestCount = g.Count()
                };
            })
            .OrderByDescending(c => c.P99Latency)
            .Take(count)
            .ToList();

        return new TopIssuesData { ErrorRoutes = routeErrors, SlowClusters = clusterLatencies };
    }

    private static double CalculatePercentileSorted(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];
        var idx = p * (sorted.Count - 1);
        var lower = (int)Math.Floor(idx);
        var upper = (int)Math.Ceiling(idx);
        if (lower == upper) return sorted[lower];
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (idx - lower);
    }

    internal class TrafficData
    {
        public List<string> Labels { get; set; } = new();
        // Compatibility field: historical diagnostic-log counts per chart bucket, not a live rate.
        public List<int> Qps { get; set; } = new();
        public List<int> Errors { get; set; } = new();
        public double CurrentQps { get; set; }
        public int TimeRange { get; set; }
    }

    private class ErrorRouteItem
    {
        public string RouteId { get; set; } = string.Empty;
        public int ErrorCount { get; set; }
        public int TotalCount { get; set; }
        public int RecentErrors { get; set; }
        public double ErrorRate => TotalCount > 0 ? Math.Round((double)ErrorCount / TotalCount * 100, 1) : 0;
    }

    private class SlowClusterItem
    {
        public string ClusterId { get; set; } = string.Empty;
        public double AvgLatency { get; set; }
        public double P50Latency { get; set; }
        public double P90Latency { get; set; }
        public double P99Latency { get; set; }
        public int RequestCount { get; set; }
    }

    private class TopIssuesData
    {
        public List<ErrorRouteItem> ErrorRoutes { get; set; } = new();
        public List<SlowClusterItem> SlowClusters { get; set; } = new();
    }
}
