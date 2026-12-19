using System.Net;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Infrastructure.Yarp;
using Aneiang.Yarp.Dashboard.Modules.Retry.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class GatewayDataPlaneIntegrationTests
{
    [Fact]
    public async Task LoopbackForwardingMeasuresFinalResultsAndDoesNotBufferLargeResponses()
    {
        var sourceBuilder = LocalBuilder();
        await using var source = sourceBuilder.Build();
        var transientCalls = 0;
        var streamedCalls = 0;
        var payload = Enumerable.Repeat((byte)42, 256 * 1024).ToArray();
        source.MapGet("/readings", (HttpContext http) =>
        {
            if (Interlocked.Increment(ref transientCalls) == 1)
            {
                http.Response.StatusCode = 503;
                http.Response.ContentLength = 0;
                return Task.CompletedTask;
            }
            return http.Response.WriteAsync("reading available");
        });
        source.MapGet("/series", async (HttpContext http) =>
        {
            Interlocked.Increment(ref streamedCalls);
            http.Response.StatusCode = 503;
            http.Response.ContentType = "application/octet-stream";
            await http.Response.Body.WriteAsync(payload);
        });
        await source.StartAsync();

        var proxyBuilder = LocalBuilder();
        proxyBuilder.Services.AddSingleton<LockFreeStatistics>();
        proxyBuilder.Services.AddSingleton<ProxyTrafficMetrics>();
        proxyBuilder.Services.AddReverseProxy().LoadFromMemory(
            [new RouteConfig { RouteId = "fixture", ClusterId = "fixture", Match = new RouteMatch { Path = "/{**all}" } }],
            [new ClusterConfig { ClusterId = "fixture", Destinations = new Dictionary<string, DestinationConfig>
            {
                ["local"] = new() { Address = source.Urls.Single() }
            }}]);
        await using var proxy = proxyBuilder.Build();
        var retry = new RetryOptions { DefaultMaxRetries = 1, BackoffBaseMs = 0, BackoffJitterMs = 0 };
        proxy.MapReverseProxy(pipeline =>
        {
            pipeline.UseMiddleware<ProxyMetricsMiddleware>();
            pipeline.Use((http, next) => RequestRetryMiddleware.ExecuteAsync(http, _ => next(), retry, () => false));
        });
        await proxy.StartAsync();

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(proxy.Urls.Single()),
            Timeout = TimeSpan.FromSeconds(10)
        };
        using var recovered = await client.GetAsync("/readings");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal("reading available", await recovered.Content.ReadAsStringAsync());
        Assert.Equal(2, transientCalls);

        using var streamed = await client.GetAsync("/series");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, streamed.StatusCode);
        Assert.Equal(payload.Length, (await streamed.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(1, streamedCalls);

        // Server middleware can finish just after the client reads the last response bytes.
        var metrics = proxy.Services.GetRequiredService<ProxyTrafficMetrics>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (metrics.ReadGlobal().Count != 2)
            await Task.Delay(10, deadline.Token);
        var snapshot = metrics.ReadGlobal();
        Assert.Equal(1, snapshot.Errors);
        Assert.Equal(2, metrics.ReadRoutes().Single().Stats.Count);
    }

    private static WebApplicationBuilder LocalBuilder()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return builder;
    }
}
