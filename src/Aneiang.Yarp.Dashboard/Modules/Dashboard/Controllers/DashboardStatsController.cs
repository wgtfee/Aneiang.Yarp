using System.Globalization;
using System.Runtime.InteropServices;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;

/// <summary>
/// Access statistics endpoints with multi-tier priority:
/// 1) LockFreeStatistics snapshot (zero-allocation) → 2) SQL aggregation → 3) in-memory fallback.
/// </summary>
public class DashboardStatsController : Controller
{
    private readonly IDashboardLogQueryService _logQuery;
    private readonly IMemoryCache _memoryCache;
    private readonly IProxyLogRepository _logRepository;
    private readonly LockFreeStatistics _statistics;
    private readonly ProxyTrafficMetrics _recent;
    private readonly DashboardOptions _options;

    public DashboardStatsController(
        IDashboardLogQueryService logQuery,
        IMemoryCache memoryCache,
        IProxyLogRepository logRepository,
        LockFreeStatistics statistics,
        IOptions<DashboardOptions> dashboardOptions,
        ProxyTrafficMetrics recent)
    {
        _logQuery = logQuery;
        _memoryCache = memoryCache;
        _logRepository = logRepository;
        _statistics = statistics;
        _recent = recent;
        _options = dashboardOptions.Value;
    }

    // Preserve the published CLR signatures for existing NuGet consumers. These
    // compatibility methods are not MVC actions and retain the original sync
    // contract (including calls without an HttpContext or request cancellation).
    [NonAction]
    public IActionResult GetStats() => GetStatsResponses().Legacy;

    [NonAction]
    public IActionResult GetStatsV2() => GetStatsResponses().Exact;

    [HttpGet("api/stats")]
    [ActionName(nameof(GetStats))]
    public ValueTask<IActionResult> GetStatsHttpAsync() => GetStatsAsync(exact: false);

    [HttpGet("api/stats/v2")]
    [ActionName(nameof(GetStatsV2))]
    public ValueTask<IActionResult> GetStatsV2HttpAsync() => GetStatsAsync(exact: true);

    private StatsResponses? GetLiveResponses()
    {
        // Prefer non-sampled telemetry once this process has handled traffic.
        return _memoryCache.GetOrCreate("dashboard:stats:lfs", entry =>
        {
            var snapshot = _statistics.GetSnapshot();
            entry.AbsoluteExpirationRelativeToNow = snapshot.TotalRequests == 0
                ? TimeSpan.FromSeconds(1)
                : TimeSpan.FromSeconds(10);
            if (snapshot.TotalRequests == 0) return null;
            var avgLatencyMs = snapshot.AvgLatencyMicros / 1000d;
            var requestsPerMin = (int)Math.Min(int.MaxValue, _recent.ReadGlobal().Count);
            return BuildResponses(new StatsData
                {
                    HasData = true,
                    TotalRequests = snapshot.TotalRequests,
                    SuccessCount = snapshot.SuccessCount,
                    ErrorCount = snapshot.ErrorCount,
                    SuccessRate = snapshot.SuccessRate,
                    ErrorRate = snapshot.ErrorRate,
                    AvgLatency = Math.Round(avgLatencyMs, 1),
                    P50 = Math.Round(snapshot.P50Micros / 1000d, 1),
                    P90 = Math.Round(snapshot.P90Micros / 1000d, 1),
                    P99 = Math.Round(snapshot.P99Micros / 1000d, 1),
                    RequestsPerMin = requestsPerMin,
                    StatusCodes = snapshot.StatusCodes.Select(g => new StatusCodeItem { Code = g.Key, Count = g.Value })
                        .OrderByDescending(x => x.Count).ToList(),
                    TopRoutes = snapshot.TopRoutes.Select(g => new TopItem { Name = $"route:{g.Key}", Count = g.Value })
                        .OrderByDescending(x => x.Count).Take(10).ToList(),
                    TopClusters = snapshot.TopClusters.Select(g => new TopItem { Name = $"cluster:{g.Key}", Count = g.Value })
                        .OrderByDescending(x => x.Count).Take(10).ToList(),
                    ComputedAt = snapshot.ComputedAt
                });
        });
    }

    private StatsResponses GetStatsResponses()
    {
        var cached = GetLiveResponses();
        if (cached != null) return cached;

        // Only legacy direct callers use this synchronous path.
        if (_options.LogPersistenceEnabled)
        {
            var sqlStats = _memoryCache.GetOrCreate("dashboard:stats", entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
                try
                {
                    return BuildSqlResponses(_logRepository.GetStatsAsync(5).GetAwaiter().GetResult());
                }
                catch { return null; }
            });
            if (sqlStats != null) return sqlStats;
        }

        return GetMemoryResponses(CancellationToken.None);
    }

    private async ValueTask<IActionResult> GetStatsAsync(bool exact)
    {
        var cached = GetLiveResponses();
        if (cached != null) return exact ? cached.Exact : cached.Legacy;

        var ct = HttpContext.RequestAborted;

        if (_options.LogPersistenceEnabled)
        {
            var sqlStats = await _memoryCache.GetOrCreateAsync("dashboard:stats", async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var result = await _logRepository.GetStatsAsync(5, ct);
                    ct.ThrowIfCancellationRequested();
                    var responses = BuildSqlResponses(result);
                    ct.ThrowIfCancellationRequested();
                    return responses;
                }
                catch
                {
                    ct.ThrowIfCancellationRequested();
                    return null;
                }
            });
            if (sqlStats != null) return exact ? sqlStats.Exact : sqlStats.Legacy;
        }

        var data = GetMemoryResponses(ct);
        return exact ? data.Exact : data.Legacy;
    }

    private StatsResponses BuildSqlResponses(ProxyLogStatsResult result)
    {
        if (result.TotalRequests == 0) return EmptyResponses();
        return BuildResponses(new StatsData
        {
            HasData = true,
            TotalRequests = result.TotalRequests,
            SuccessCount = result.SuccessCount,
            ErrorCount = result.ErrorCount,
            SuccessRate = result.TotalRequests > 0 ? Math.Round((double)result.SuccessCount / result.TotalRequests * 100, 1) : 0,
            ErrorRate = result.TotalRequests > 0 ? Math.Round((double)result.ErrorCount / result.TotalRequests * 100, 1) : 0,
            AvgLatency = Math.Round(result.AvgLatencyMs, 1),
            P50 = Math.Round(result.P50LatencyMs, 1),
            P90 = Math.Round(result.P90LatencyMs, 1),
            P99 = Math.Round(result.P99LatencyMs, 1),
            RequestsPerMin = result.RequestsPerMinute,
            ComputedAt = DateTime.Now
        });
    }

    private StatsResponses GetMemoryResponses(CancellationToken ct)
    {
        // Priority 3: Fallback: in-memory buffer traversal (last resort)
        return _memoryCache.GetOrCreate("dashboard:stats:mem", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10);
            ct.ThrowIfCancellationRequested();
            var logSnapshot = _logQuery.GetLogs(_options.LogBufferCapacity);
            const int ParallelThreshold = 1000;
            var responses = logSnapshot.Entries.Count >= ParallelThreshold
                ? ComputeStatsParallel(logSnapshot)
                : ComputeStatsSequential(logSnapshot);
            ct.ThrowIfCancellationRequested();
            return responses;
        })!;
    }

    private StatsResponses ComputeStatsSequential(ProxyLogStoreSnapshot snapshot)
    {
        var latencies = new List<double>(snapshot.Entries.Count / 2);
        var statusCodeCounts = new Dictionary<int, int>();
        var routeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var clusterCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int totalRequests = 0, successCount = 0, errorCount = 0;
        var recentThreshold = DateTime.Now.AddMinutes(-1);
        int recentCount = 0;

        foreach (var entry in snapshot.Entries)
        {
            if (entry.EventType == LogEventType.ProxyResponse)
            {
                totalRequests++;
                var statusCode = entry.StatusCode ?? 0;
                if (statusCode >= 200 && statusCode < 400) successCount++;
                else if (statusCode >= 400) errorCount++;
                if (entry.Timestamp >= recentThreshold) recentCount++;
                CollectionsMarshalHelper.AddOrIncrement(statusCodeCounts, statusCode);
                if (entry.ElapsedMs.HasValue) latencies.Add(entry.ElapsedMs.Value);
            }
            else if (entry.EventType == LogEventType.ProxyRequest)
            {
                CollectionsMarshalHelper.AddOrIncrement(routeCounts, entry.RouteId ?? "unknown");
                CollectionsMarshalHelper.AddOrIncrement(clusterCounts, entry.ClusterId ?? "unknown");
            }
        }

        return BuildStatsResponse(totalRequests, successCount, errorCount,
            latencies, statusCodeCounts, routeCounts, clusterCounts, recentCount);
    }

    private StatsResponses ComputeStatsParallel(ProxyLogStoreSnapshot snapshot)
    {
        var entries = snapshot.Entries;
        var processorCount = Environment.ProcessorCount;
        var partitionSize = Math.Max(1, entries.Count / processorCount);
        var partitions = Enumerable.Range(0, processorCount)
            .Select(i => { var start = i * partitionSize; var end = (i == processorCount - 1) ? entries.Count : Math.Min(start + partitionSize, entries.Count); return (start, end); })
            .ToArray();
        var recentThreshold = DateTime.Now.AddMinutes(-1);

        var results = partitions.AsParallel().Select(range =>
        {
            var localLatencies = new List<double>(range.end - range.start);
            var localStatusCodes = new Dictionary<int, int>();
            var localRoutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var localClusters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int localTotal = 0, localSuccess = 0, localError = 0, localRecent = 0;

            for (int i = range.start; i < range.end; i++)
            {
                var entry = entries[i];
                if (entry.EventType == LogEventType.ProxyResponse)
                {
                    localTotal++;
                    var statusCode = entry.StatusCode ?? 0;
                    if (statusCode >= 200 && statusCode < 400) localSuccess++;
                    else if (statusCode >= 400) localError++;
                    if (entry.Timestamp >= recentThreshold) localRecent++;
                    CollectionsMarshalHelper.AddOrIncrement(localStatusCodes, statusCode);
                    if (entry.ElapsedMs.HasValue) localLatencies.Add(entry.ElapsedMs.Value);
                }
                else if (entry.EventType == LogEventType.ProxyRequest)
                {
                    CollectionsMarshalHelper.AddOrIncrement(localRoutes, entry.RouteId ?? "unknown");
                    CollectionsMarshalHelper.AddOrIncrement(localClusters, entry.ClusterId ?? "unknown");
                }
            }
            return (localLatencies, localStatusCodes, localRoutes, localClusters, localTotal, localSuccess, localError, localRecent);
        }).ToArray();

        var allLatencies = new List<double>(entries.Count / 2);
        var mergedStatusCodes = new Dictionary<int, int>();
        var mergedRoutes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var mergedClusters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int totalRequests = 0, successCount = 0, errorCount = 0, recentCount = 0;

        foreach (var r in results)
        {
            allLatencies.AddRange(r.localLatencies);
            MergeDictionaries(mergedStatusCodes, r.localStatusCodes);
            MergeDictionaries(mergedRoutes, r.localRoutes);
            MergeDictionaries(mergedClusters, r.localClusters);
            totalRequests += r.localTotal;
            successCount += r.localSuccess;
            errorCount += r.localError;
            recentCount += r.localRecent;
        }

        return BuildStatsResponse(totalRequests, successCount, errorCount,
            allLatencies, mergedStatusCodes, mergedRoutes, mergedClusters, recentCount);
    }

    private static void MergeDictionaries<TKey>(Dictionary<TKey, int> target, Dictionary<TKey, int> source) where TKey : notnull
    {
        foreach (var kvp in source)
            CollectionsMarshalHelper.AddOrIncrement(target, kvp.Key, kvp.Value);
    }

    private StatsResponses BuildStatsResponse(
        int totalRequests, int successCount, int errorCount,
        List<double> latencies, Dictionary<int, int> statusCodeCounts,
        Dictionary<string, int> routeCounts, Dictionary<string, int> clusterCounts, int recentCount)
    {
        if (totalRequests == 0)
            return EmptyResponses();

        double avgLatency = 0, p50 = 0, p90 = 0, p99 = 0;
        if (latencies.Count > 0)
        {
            latencies.Sort();
            avgLatency = latencies.Average();
            p50 = CalculatePercentileSorted(latencies, 0.50);
            p90 = CalculatePercentileSorted(latencies, 0.90);
            p99 = CalculatePercentileSorted(latencies, 0.99);
        }

        var data = new StatsData
        {
            HasData = true,
            TotalRequests = totalRequests,
            SuccessCount = successCount,
            ErrorCount = errorCount,
            SuccessRate = totalRequests > 0 ? Math.Round((double)successCount / totalRequests * 100, 1) : 0,
            ErrorRate = totalRequests > 0 ? Math.Round((double)errorCount / totalRequests * 100, 1) : 0,
            AvgLatency = Math.Round(avgLatency, 1),
            P50 = Math.Round(p50, 1),
            P90 = Math.Round(p90, 1),
            P99 = Math.Round(p99, 1),
            RequestsPerMin = recentCount,
            StatusCodes = statusCodeCounts.Select(g => new StatusCodeItem { Code = g.Key, Count = g.Value })
                .OrderByDescending(x => x.Count).ToList(),
            TopRoutes = routeCounts.Select(g => new TopItem { Name = g.Key, Count = g.Value })
                .OrderByDescending(x => x.Count).Take(10).ToList(),
            TopClusters = clusterCounts.Select(g => new TopItem { Name = g.Key, Count = g.Value })
                .OrderByDescending(x => x.Count).Take(10).ToList(),
            ComputedAt = DateTime.Now
        };

        return BuildResponses(data);
    }

    // Preserve the legacy JSON shape and Int32 client range. Counts that previously
    // wrapped now saturate; the separately routed V2 projection carries exact Int64 text.
    // Both results are created from the same cached snapshot (not separate queries).
    private static int LegacyCount(long count) => (int)Math.Clamp(count, 0, int.MaxValue);
    private static string ExactCount(long count) => count.ToString(CultureInfo.InvariantCulture);

    private StatsResponses BuildResponses(StatsData data)
    {
        var legacy = Json(new { code = 200, data = new
        {
            data.HasData,
            TotalRequests = LegacyCount(data.TotalRequests),
            SuccessCount = LegacyCount(data.SuccessCount),
            ErrorCount = LegacyCount(data.ErrorCount),
            data.SuccessRate, data.ErrorRate, data.AvgLatency, data.P50, data.P90, data.P99,
            data.RequestsPerMin,
            StatusCodes = data.StatusCodes.Select(item => new { item.Code, Count = LegacyCount(item.Count) }).ToArray(),
            TopRoutes = data.TopRoutes.Select(item => new { item.Name, Count = LegacyCount(item.Count) }).ToArray(),
            TopClusters = data.TopClusters.Select(item => new { item.Name, Count = LegacyCount(item.Count) }).ToArray(),
            data.ComputedAt
        } });
        var exact = Json(new { code = 200, data = new
        {
            data.HasData,
            TotalRequests = ExactCount(data.TotalRequests),
            SuccessCount = ExactCount(data.SuccessCount),
            ErrorCount = ExactCount(data.ErrorCount),
            data.SuccessRate, data.ErrorRate, data.AvgLatency, data.P50, data.P90, data.P99,
            data.RequestsPerMin, // Existing window rate, not a cumulative count.
            StatusCodes = data.StatusCodes.Select(item => new { item.Code, Count = ExactCount(item.Count) }).ToArray(),
            TopRoutes = data.TopRoutes.Select(item => new { item.Name, Count = ExactCount(item.Count) }).ToArray(),
            TopClusters = data.TopClusters.Select(item => new { item.Name, Count = ExactCount(item.Count) }).ToArray(),
            data.ComputedAt
        } });
        return new StatsResponses(legacy, exact);
    }

    private StatsResponses EmptyResponses()
    {
        var empty = Json(new { code = 200, data = new { hasData = false } });
        return new StatsResponses(empty, empty);
    }

    private sealed record StatsResponses(IActionResult Legacy, IActionResult Exact);

    private static double CalculatePercentileSorted(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];
        var span = CollectionsMarshal.AsSpan(sorted);
        var idx = p * (span.Length - 1);
        var lower = (int)Math.Floor(idx);
        var upper = (int)Math.Ceiling(idx);
        if (lower == upper) return span[lower];
        return span[lower] + (span[upper] - span[lower]) * (idx - lower);
    }

    private class StatsData
    {
        public bool HasData { get; set; }
        public long TotalRequests { get; set; }
        public long SuccessCount { get; set; }
        public long ErrorCount { get; set; }
        public double SuccessRate { get; set; }
        public double ErrorRate { get; set; }
        public double AvgLatency { get; set; }
        public double P50 { get; set; }
        public double P90 { get; set; }
        public double P99 { get; set; }
        public int RequestsPerMin { get; set; }
        public List<StatusCodeItem> StatusCodes { get; set; } = new();
        public List<TopItem> TopRoutes { get; set; } = new();
        public List<TopItem> TopClusters { get; set; } = new();
        public DateTime ComputedAt { get; set; }
    }

    private class StatusCodeItem
    {
        public int Code { get; set; }
        public long Count { get; set; }
    }

    private class TopItem
    {
        public string Name { get; set; } = string.Empty;
        public long Count { get; set; }
    }
}
