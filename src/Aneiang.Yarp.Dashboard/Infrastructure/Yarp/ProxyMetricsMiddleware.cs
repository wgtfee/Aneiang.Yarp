using System.Diagnostics;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Microsoft.AspNetCore.Http;
using Yarp.ReverseProxy.Model;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Yarp;

/// <summary>Measure completed YARP pipeline requests without depending on logging.</summary>
public sealed class ProxyMetricsMiddleware(RequestDelegate next, LockFreeStatistics totals, ProxyTrafficMetrics recent)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var start = Stopwatch.GetTimestamp();
        await next(context);
        if (context.RequestAborted.IsCancellationRequested)
            return;

        var route = context.Features.Get<IReverseProxyFeature>()?.Route?.Config;
        if (route is null)
            return;

        var micros = (long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        var status = context.Response.StatusCode;
        var clusterId = route.ClusterId ?? string.Empty;
        totals.RecordRequest(status, micros, JitOptimizedHotPaths.FastStringHash(route.RouteId),
            clusterId.Length == 0 ? 0 : JitOptimizedHotPaths.FastStringHash(clusterId));
        recent.Record(route.RouteId, clusterId, status, micros);
    }
}
