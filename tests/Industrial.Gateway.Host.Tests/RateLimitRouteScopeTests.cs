using System.Net;
using System.Reflection;
using System.Threading.RateLimiting;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.State;
using Aneiang.Yarp.Dashboard.Modules.RateLimit.Middleware;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class RateLimitRouteScopeTests
{
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, "false", false)]
    [InlineData(false, "true", true)]
    [InlineData(true, null, true)]
    [InlineData(true, "not-a-boolean", true)]
    public async Task MatchedRouteOnlyResolvesItsPartitionScopeWhenEffectivePolicyIsEnabled(
        bool globalEnabled, string? routeEnabled, bool limited)
    {
        var sourceBuilder = Loopback();
        await using var source = sourceBuilder.Build();
        int events = 0;
        source.MapGet("/fixture", () => { Interlocked.Increment(ref events); return "forwarded"; });
        await source.StartAsync();

        var route = new RouteConfig
        {
            RouteId = "fixture", ClusterId = "loopback", Match = new RouteMatch { Path = "/fixture" },
            Metadata = routeEnabled == null ? null : new Dictionary<string, string> { ["RateLimit:Enabled"] = routeEnabled }
        };
        var cluster = new ClusterConfig
        {
            ClusterId = "loopback", Destinations = new Dictionary<string, DestinationConfig>
            {
                ["upstream"] = new() { Address = source.Urls.Single() }
            }
        };
        var dynamic = DispatchProxy.Create<IDynamicYarpConfigService, ConfigReads>();
        var reads = (ConfigReads)dynamic;
        reads.Config.Routes.Add(new DynamicRouteConfig { Config = route, RouteUid = "fixture-uid" });
        using var store = new RecordingStore();
        var proxyBuilder = Loopback();
        proxyBuilder.Services.AddReverseProxy().LoadFromMemory([route], [cluster]);
        await using var proxy = proxyBuilder.Build();
        proxy.MapReverseProxy(pipeline =>
        {
            pipeline.Use(next => new RateLimitMiddleware(next, NullLogger<RateLimitMiddleware>.Instance,
                Options.Create(new RateLimitOptions { Enabled = globalEnabled, PermitLimit = 1, Window = "5m", PartitionKey = "global" }),
                Options.Create(new DashboardOptions()), null!, store, yarpConfig: dynamic).InvokeAsync);
        });
        await proxy.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri(proxy.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
        Assert.Equal("forwarded", await client.GetStringAsync("/fixture"));
        using var nextResponse = await client.GetAsync("/fixture");
        Assert.Equal(limited ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK, nextResponse.StatusCode);
        Assert.Equal(limited ? 1 : 2, Volatile.Read(ref events));
        if (limited)
        {
            Assert.Equal(300, nextResponse.Headers.RetryAfter?.Delta?.TotalSeconds);
            Assert.Equal("fixture-uid:gateway-global", store.LastKey);
        }
        else
        {
            Assert.Null(nextResponse.Headers.RetryAfter);
            Assert.Null(store.LastKey);
        }
        Assert.Equal(limited ? 2 : 0, Volatile.Read(ref reads.Calls));
    }

    [Fact]
    public async Task LiveUidsAndFallbackKeepSeparateBudgetsAcrossUnpublishedEdits()
    {
        var matched = new RouteConfig { RouteId = "Fixture", ClusterId = "unused", Match = new RouteMatch { Path = "/fixture" } };
        var proxyBuilder = Loopback();
        proxyBuilder.Services.AddReverseProxy().LoadFromMemory([matched], [new ClusterConfig
        {
            ClusterId = "unused", Destinations = new Dictionary<string, DestinationConfig>
            {
                ["unused"] = new() { Address = "http://127.0.0.1/" }
            }
        }]);
        var dynamic = DispatchProxy.Create<IDynamicYarpConfigService, ConfigReads>();
        var reads = (ConfigReads)dynamic;
        using var store = new RecordingStore();
        await using var proxy = proxyBuilder.Build();
        proxy.MapReverseProxy(pipeline => pipeline.Use(next => new RateLimitMiddleware(
            ctx => { ctx.Response.StatusCode = StatusCodes.Status204NoContent; return Task.CompletedTask; },
            NullLogger<RateLimitMiddleware>.Instance,
            Options.Create(new RateLimitOptions { Enabled = true, PermitLimit = 1, Window = "5m", PartitionKey = "global" }),
            Options.Create(new DashboardOptions()), null!, store, yarpConfig: dynamic).InvokeAsync));
        await proxy.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            { BaseAddress = new Uri(proxy.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
        var fallback = StableUid.FromKey("route", "Fixture");
        async Task Check(bool allow, string expected)
        {
            using var res = await client.GetAsync("/fixture");
            Assert.Equal(allow ? HttpStatusCode.NoContent : HttpStatusCode.TooManyRequests, res.StatusCode);
            Assert.Equal(expected + ":gateway-global", store.LastKey);
        }

        await Check(true, fallback);
        var live = new DynamicRouteConfig { Config = matched with { RouteId = "fixture" }, RouteUid = "first-uid" };
        reads.Config.Routes.Add(live);
        reads.Config.Routes.Add(new DynamicRouteConfig { Config = matched, RouteUid = "second-uid" });
        await Check(true, "first-uid");
        await Check(false, "first-uid");
        live.RouteUid = " "; // First matching route wins even when the next one has a UID.
        await Check(false, fallback);
        reads.Config.Routes.RemoveAt(0);
        await Check(true, "second-uid");
        reads.Config.Routes.Insert(0, live);
        live.RouteUid = "first-uid";
        await Check(false, "first-uid");
        reads.Config.Routes.Clear();
        await Check(false, fallback);
        Assert.Equal(7, reads.Calls);
    }

    public class ConfigReads : DispatchProxy
    {
        public GatewayDynamicConfig Config { get; } = new();
        public int Calls;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IDynamicYarpConfigService.GetDynamicConfig))
                throw new NotSupportedException(method?.Name);
            Interlocked.Increment(ref Calls);
            return Config;
        }
    }

    private sealed class RecordingStore : IRateLimiterStore, IDisposable
    {
        private readonly InMemoryRateLimiterStore _inner = new();
        public string? LastKey { get; private set; }
        public int Count => _inner.Count;
        public RateLimiterEntry GetOrAdd(string key, Func<RateLimiter> factory)
        {
            LastKey = key;
            return _inner.GetOrAdd(key, factory);
        }
        public void Cleanup(TimeSpan staleThreshold, int maxCount) => _inner.Cleanup(staleThreshold, maxCount);
        public void Dispose() => _inner.Cleanup(TimeSpan.FromTicks(-1), 0);
    }

    private static WebApplicationBuilder Loopback()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return builder;
    }
}
