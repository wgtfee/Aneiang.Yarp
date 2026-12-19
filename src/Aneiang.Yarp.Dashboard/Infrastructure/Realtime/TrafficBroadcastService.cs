using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Realtime;

/// <summary>
/// Background service that reads the proxy telemetry window
/// and broadcasts them to connected SignalR clients for live topology animation.
/// Uses sliding time buckets to compute per-route traffic statistics
/// (RPS, error rate, latency) and pushes updates every 2 seconds.
/// </summary>
internal sealed class TrafficBroadcastService : BackgroundService
{
    private readonly IHubContext<TrafficHub> _hubContext;
    private readonly ProxyTrafficMetrics _metrics;
    private readonly ILogger<TrafficBroadcastService> _logger;

    private readonly TimeSpan _broadcastInterval = TimeSpan.FromSeconds(2);

    public TrafficBroadcastService(
        IHubContext<TrafficHub> hubContext,
        ProxyTrafficMetrics metrics,
        ILogger<TrafficBroadcastService> logger)
    {
        _hubContext = hubContext;
        _metrics = metrics;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogDebug(
            "TrafficBroadcastService started — broadcasting every {Interval}s",
            _broadcastInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_broadcastInterval, stoppingToken);
                await CollectAndBroadcastAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "TrafficBroadcastService iteration failed");
            }
        }
    }

    private async Task CollectAndBroadcastAsync(CancellationToken ct)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var broadcasts = _metrics.ReadRoutes().Select(route =>
        {
            var stats = route.Stats;
            var errorRate = Math.Round(100d * stats.Errors / stats.Count, 1);
            return new RealTimeTrafficData
            {
                RouteId = route.RouteId,
                ClusterId = route.ClusterId,
                RequestsPerSecond = Math.Round(stats.Count / (double)ProxyTrafficMetrics.WindowSeconds, 2),
                RequestsPerMinute = (int)Math.Min(int.MaxValue, stats.Count),
                ErrorRate = errorRate,
                AvgLatencyMs = Math.Round(stats.AverageMs, 1),
                P99LatencyMs = Math.Round(stats.P99Ms, 1),
                Status = errorRate > 10 ? "degraded" : "normal",
                Timestamp = timestamp
            };
        }).ToList();

        if (broadcasts.Count > 0)
        {
            await _hubContext.Clients.Group("traffic").SendCoreAsync(
                "TrafficUpdate",
                new object[] { broadcasts },
                ct);
        }
    }

}
