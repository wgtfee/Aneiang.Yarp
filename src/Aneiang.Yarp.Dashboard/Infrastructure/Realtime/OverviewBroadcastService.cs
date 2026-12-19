using System.Text.Json.Serialization;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Services;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Realtime;

/// <summary>
/// Background service that aggregates overview-level metrics (stat cards,
/// system health, top errors) and pushes them to all connected Overview
/// SignalR clients every 5 seconds.
/// </summary>
internal sealed class OverviewBroadcastService : BackgroundService
{
    private readonly IHubContext<OverviewHub> _hubContext;
    private readonly IDashboardClusterQueryService _clusterQuery;
    private readonly IDashboardRouteQueryService _routeQuery;
    private readonly IDashboardInfoQueryService _infoQuery;
    private readonly ProxyTrafficMetrics _metrics;
    private readonly ILogger<OverviewBroadcastService> _logger;

    private static readonly TimeSpan BroadcastInterval = TimeSpan.FromSeconds(5);

    public OverviewBroadcastService(
        IHubContext<OverviewHub> hubContext,
        IDashboardClusterQueryService clusterQuery,
        IDashboardRouteQueryService routeQuery,
        IDashboardInfoQueryService infoQuery,
        ProxyTrafficMetrics metrics,
        ILogger<OverviewBroadcastService> logger)
    {
        _hubContext = hubContext;
        _clusterQuery = clusterQuery;
        _routeQuery = routeQuery;
        _infoQuery = infoQuery;
        _metrics = metrics;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogDebug(
            "OverviewBroadcastService started — broadcasting every {Interval}s",
            BroadcastInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(BroadcastInterval, stoppingToken);
                await CollectAndBroadcastAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "OverviewBroadcastService iteration failed");
            }
        }
    }

    private async Task CollectAndBroadcastAsync(CancellationToken ct)
    {
        // --- Cluster + health distribution ---
        int clusterCount = 0, healthyCount = 0, unknownCount = 0, unhealthyCount = 0;
        try
        {
            var clusters = _clusterQuery.GetClusters();
            clusterCount = clusters.Count;
            foreach (var c in clusters)
            {
                healthyCount += c.HealthyCount;
                unknownCount += c.UnknownCount;
                unhealthyCount += c.UnhealthyCount;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query clusters for overview broadcast");
        }

        // --- Route count ---
        int routeCount = 0;
        try
        {
            routeCount = _routeQuery.GetRoutes().Count;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query routes for overview broadcast");
        }

        // --- System metrics ---
        double cpuUsage = 0;
        long memoryMb = 0;
        int gcCount = 0, threadCount = 0;
        try
        {
            var info = _infoQuery.GetInfo();
            cpuUsage = info.CpuUsage;
            memoryMb = (long)info.MemoryMb;
            gcCount = info.GcCount;
            threadCount = info.ThreadCount;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query system info for overview broadcast");
        }

        // Independent telemetry remains usable even with proxy logging disabled.
        var currentQps = Math.Round(_metrics.ReadGlobal().Count / (double)ProxyTrafficMetrics.WindowSeconds, 2);
        var routes = _metrics.ReadRoutes();
        var topErrorRoutes = routes
            .GroupBy(route => route.RouteId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new
            {
                RouteId = group.Key,
                ErrorCount = group.Sum(route => route.Stats.Errors),
                TotalCount = group.Sum(route => route.Stats.Count)
            })
            .Where(route => route.ErrorCount > 0)
            .OrderByDescending(route => route.ErrorCount)
            .Take(5)
            .Select(route => new OverviewErrorRoute
            {
                RouteId = route.RouteId,
                ErrorCount = (int)Math.Min(int.MaxValue, route.ErrorCount),
                ErrorRate = Math.Round(100d * route.ErrorCount / route.TotalCount, 1)
            })
            .ToList();

        var topSlowClusters = routes
            .GroupBy(route => route.ClusterId, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var stats = new ProxyWindowStats();
                foreach (var route in group) stats.Merge(route.Stats);
                return new OverviewSlowCluster
                {
                    ClusterId = group.Key,
                    AvgLatency = Math.Round(stats.AverageMs, 1),
                    P99Latency = Math.Round(stats.P99Ms, 1)
                };
            })
            .OrderByDescending(cluster => cluster.P99Latency)
            .Take(5)
            .ToList();

        var overviewSnapshot = new OverviewSnapshot
        {
            ClusterCount = clusterCount,
            RouteCount = routeCount,
            HealthyCount = healthyCount,
            UnknownCount = unknownCount,
            UnhealthyCount = unhealthyCount,
            CurrentQps = currentQps,
            CpuUsage = cpuUsage,
            MemoryMb = memoryMb,
            GcCount = gcCount,
            ThreadCount = threadCount,
            TopErrorRoutes = topErrorRoutes,
            TopSlowClusters = topSlowClusters,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        await _hubContext.Clients.Group("overview").SendCoreAsync(
            "OverviewUpdate",
            new object[] { overviewSnapshot },
            ct);
    }


}

// ─── Data models ─────────────────────────────────────────────────────────────

/// <summary>
/// Aggregated overview snapshot pushed to all connected Overview clients.
/// </summary>
public class OverviewSnapshot
{
    [JsonPropertyName("clusterCount")]
    public int ClusterCount { get; set; }

    [JsonPropertyName("routeCount")]
    public int RouteCount { get; set; }

    [JsonPropertyName("healthyCount")]
    public int HealthyCount { get; set; }

    [JsonPropertyName("unknownCount")]
    public int UnknownCount { get; set; }

    [JsonPropertyName("unhealthyCount")]
    public int UnhealthyCount { get; set; }

    [JsonPropertyName("currentQps")]
    public double CurrentQps { get; set; }

    [JsonPropertyName("cpuUsage")]
    public double CpuUsage { get; set; }

    [JsonPropertyName("memoryMb")]
    public long MemoryMb { get; set; }

    [JsonPropertyName("gcCount")]
    public int GcCount { get; set; }

    [JsonPropertyName("threadCount")]
    public int ThreadCount { get; set; }

    [JsonPropertyName("topErrorRoutes")]
    public List<OverviewErrorRoute> TopErrorRoutes { get; set; } = new();

    [JsonPropertyName("topSlowClusters")]
    public List<OverviewSlowCluster> TopSlowClusters { get; set; } = new();

    [JsonPropertyName("timestamp")]
    public long Timestamp { get; set; }
}

/// <summary>
/// A single error-route entry in the overview snapshot.
/// </summary>
public class OverviewErrorRoute
{
    [JsonPropertyName("routeId")]
    public string RouteId { get; set; } = string.Empty;

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("errorRate")]
    public double ErrorRate { get; set; }
}

/// <summary>
/// A single slow-cluster entry in the overview snapshot.
/// </summary>
public class OverviewSlowCluster
{
    [JsonPropertyName("clusterId")]
    public string ClusterId { get; set; } = string.Empty;

    [JsonPropertyName("avgLatency")]
    public double AvgLatency { get; set; }

    [JsonPropertyName("p99Latency")]
    public double P99Latency { get; set; }
}
