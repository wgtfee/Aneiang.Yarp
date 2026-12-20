using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Infrastructure.Realtime;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Models;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Services;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Serialization;
using Aneiang.Yarp.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class OverviewRouteProjectionTests
{
    [Fact]
    public void SnapshotPreservesCanonicalNativeJsonAndTheExistingRevisionForEscapedAndAdvancedRoutes()
    {
        var fixtures = new[]
        {
            new RouteConfig { RouteId = "minimal" },
            Route("读数-🧪-quoted\"", 11) with
            {
                AuthorizationPolicy = "Policy",
                CorsPolicy = "Cors",
                OutputCachePolicy = "Cache",
                MaxRequestBodySize = 9_876_543_210L,
                TimeoutPolicy = "Timeout",
                RateLimiterPolicy = "Rate",
                Timeout = TimeSpan.FromSeconds(13),
                Match = new RouteMatch
                {
                    Path = "/fixture/读数",
                    Hosts = ["fixtures.example.test"],
                    Methods = ["GET", "HEAD"],
                    Headers = [new RouteHeader { Name = "X-Fixture", Values = ["a<b", "x\\y"], Mode = HeaderMatchMode.ExactHeader }],
                    QueryParameters = [new RouteQueryParameter { Name = "query", Values = ["x&y", "line\nbreak"], Mode = QueryParameterMatchMode.Exact }]
                }
            }
        };
        foreach (var fixture in fixtures)
        {
            var snapshot = RouteRevision.Snapshot(fixture);
            var expectedNative = JsonSerializer.SerializeToElement(fixture, YarpJsonConfig.Options).GetRawText();
            Assert.Equal(expectedNative, snapshot.NativeConfig.GetRawText());
            Assert.Equal(YarpJsonConfig.SerializeRoute(fixture), snapshot.NativeConfig.GetRawText());
            Assert.Equal(RouteRevision.For(fixture), snapshot.Revision);
        }
    }

    [Fact]
    public async Task SignalRCountAndFullRoutesFollowTheSameQueryAcrossReloadAndProjectionFailure()
    {
        var nativeCluster = new ClusterConfig
        {
            ClusterId = "fixture-cluster",
            Destinations = new Dictionary<string, DestinationConfig> { ["local"] = new() { Address = "http://127.0.0.1:1/" } }
        };
        var cluster = new DynamicClusterConfig { Config = nativeCluster, ClusterUid = "fixture-cluster-uid" };
        var provider = new AneiangProxyConfigProvider([], [nativeCluster]);
        var dynamic = new DynamicYarpConfigService(provider, null!, null!, null!, NullLoggerFactory.Instance);
        var working = dynamic.GetDynamicConfig()!;
        working.Clusters.Add(cluster);
        var first = DynamicRoute(Route("capture-first", 1));
        var second = DynamicRoute(Route("capture-second", 2));
        working.Routes.AddRange([first, second]);
        // The dashboard intentionally uses the working route list, not the provider's raw count.
        provider.ApplyFromDynamic([first], [cluster], 1);
        Assert.Single(provider.GetRoutes());
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var query = new DashboardRouteQueryService(dynamic, cache, NullLogger<DashboardRouteQueryService>.Instance);

        var options = Options.Create(new DashboardOptions
        {
            AuthMode = DashboardAuthMode.ApiKey, ApiKey = "test-only-overview", ApiKeyHeaderName = "X-Fixture-Key"
        });
        var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);
        var metrics = new ProxyTrafficMetrics();
        metrics.Record("fixture-error", "fixture-cluster", 503, 10_000);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<IDashboardAuthorizationService>(auth);
        builder.Services.AddSingleton<IDashboardRouteQueryService>(query);
        builder.Services.AddSingleton<IDashboardClusterQueryService, FixtureClusters>();
        builder.Services.AddSingleton<IDashboardInfoQueryService, FixtureInfo>();
        builder.Services.AddSingleton(metrics);
        builder.Services.AddHostedService<OverviewBroadcastService>();
        builder.Services.AddMvcCore(o => o.Filters.Add(new DashboardAuthFilter(auth, options.Value.RoutePrefix)))
            .AddApplicationPart(typeof(DashboardRouteController).Assembly)
            .ConfigureApplicationPartManager(parts => parts.FeatureProviders.Add(new RoutesOnly()));

        await using var app = builder.Build();
        app.MapControllers();
        app.MapHub<OverviewHub>("/hubs/overview");
        await app.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        http.DefaultRequestHeaders.Add("X-Fixture-Key", "test-only-overview");
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = new WebProxy();
        socket.Options.SetRequestHeader("X-Fixture-Key", "test-only-overview");
        await socket.ConnectAsync(new UriBuilder(app.Urls.Single()) { Scheme = "ws", Path = "/hubs/overview" }.Uri, deadline.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"),
            WebSocketMessageType.Text, true, deadline.Token);
        var signalr = new SignalRReader(socket);
        var initialRows = await GetRoutesAsync(http, deadline.Token);
        Assert.Equal(new[] { "capture-first", "capture-second" }, RouteIds(initialRows));
        AssertDto(initialRows[0], first.Config);
        AssertOverview(await signalr.GetUpdateAsync(deadline.Token), expectedRoutes: initialRows.Length);

        var changed = DynamicRoute(Route("重新加载-🧪", 7));
        working.Routes.Clear();
        working.Routes.Add(changed);
        provider.ApplyFromDynamic([changed], [cluster], 2);
        query.Invalidate();
        var changedRows = await GetRoutesAsync(http, deadline.Token);
        Assert.Equal(new[] { changed.Config.RouteId }, RouteIds(changedRows));
        AssertDto(changedRows[0], changed.Config);
        AssertOverview(await signalr.GetUpdateAsync(deadline.Token), expectedRoutes: changedRows.Length);

        // This fixture deliberately supplies two invalidly duplicated cluster keys to the projection.
        // Raw route count remains one. The existing query and broadcast semantics instead degrade to zero.
        var invalidDuplicate = new DynamicClusterConfig { Config = new ClusterConfig { ClusterId = "FIXTURE-CLUSTER" } };
        provider.ApplyFromDynamic([changed], [cluster, invalidDuplicate], 3);
        query.Invalidate();
        Assert.Single(provider.GetRoutes());
        using var failedRoutes = await http.GetAsync("/api/routes", deadline.Token);
        Assert.Equal(HttpStatusCode.InternalServerError, failedRoutes.StatusCode);
        AssertOverview(await signalr.GetUpdateAsync(deadline.Token), expectedRoutes: 0);
        socket.Abort();
    }

    private static void AssertDto(JsonElement dto, RouteConfig route)
    {
        Assert.Equal(RouteRevision.For(route), dto.GetProperty("revision").GetString());
        Assert.Equal(route.RouteId, dto.GetProperty("nativeConfig").GetProperty("RouteId").GetString());
        Assert.Equal(route.Match.Path, dto.GetProperty("match").GetProperty("path").GetString());
        Assert.Equal("fixture-source", dto.GetProperty("source").GetString());
        Assert.Equal("http://127.0.0.1:1/", dto.GetProperty("destinations")[0].GetProperty("address").GetString());
        Assert.Equal("值<&", dto.GetProperty("metadata").GetProperty("Fixture").GetString());
    }

    private static void AssertOverview(JsonElement payload, int expectedRoutes)
    {
        Assert.Equal(new[] { "clusterCount", "routeCount", "healthyCount", "unknownCount", "unhealthyCount",
            "currentQps", "cpuUsage", "memoryMb", "gcCount", "threadCount", "topErrorRoutes", "topSlowClusters", "timestamp" },
            payload.EnumerateObject().Select(x => x.Name));
        Assert.Equal(expectedRoutes, payload.GetProperty("routeCount").GetInt32());
        Assert.Equal(1, payload.GetProperty("clusterCount").GetInt32());
        Assert.Equal(2, payload.GetProperty("healthyCount").GetInt32());
        Assert.Equal(1, payload.GetProperty("unknownCount").GetInt32());
        Assert.Equal(1, payload.GetProperty("unhealthyCount").GetInt32());
        Assert.Equal(12.5, payload.GetProperty("cpuUsage").GetDouble());
        Assert.Equal(123, payload.GetProperty("memoryMb").GetInt64());
        Assert.Equal(4, payload.GetProperty("gcCount").GetInt32());
        Assert.Equal(8, payload.GetProperty("threadCount").GetInt32());
        Assert.Equal(0.02, payload.GetProperty("currentQps").GetDouble());
        var errors = Assert.Single(payload.GetProperty("topErrorRoutes").EnumerateArray());
        Assert.Equal("fixture-error", errors.GetProperty("routeId").GetString());
        Assert.Equal(1, errors.GetProperty("errorCount").GetInt32());
        Assert.Equal(100, errors.GetProperty("errorRate").GetDouble());
        var slow = Assert.Single(payload.GetProperty("topSlowClusters").EnumerateArray());
        Assert.Equal("fixture-cluster", slow.GetProperty("clusterId").GetString());
        Assert.Equal(10, slow.GetProperty("avgLatency").GetDouble());
        Assert.True(payload.GetProperty("timestamp").GetInt64() > 0);
    }

    private static async Task<JsonElement[]> GetRoutesAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync("/api/routes", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal(200, body.RootElement.GetProperty("code").GetInt32());
        return body.RootElement.GetProperty("data").EnumerateArray().Select(x => x.Clone()).ToArray();
    }

    private static string?[] RouteIds(JsonElement[] routes) => routes.Select(r => r.GetProperty("routeId").GetString()).ToArray();

    private static RouteConfig Route(string id, int order) => new()
    {
        RouteId = id, ClusterId = "fixture-cluster", Match = new() { Path = "/fixture/" + id },
        Order = order, Metadata = new Dictionary<string, string> { ["Fixture"] = "值<&" },
        Transforms = [new Dictionary<string, string> { ["PathPattern"] = "/fixture/变更\\next" }]
    };

    private static DynamicRouteConfig DynamicRoute(RouteConfig route) => new()
    {
        Config = route, RouteUid = "fixture-" + route.RouteId, ClusterUid = "fixture-cluster-uid", Source = "fixture-source"
    };

    private sealed class SignalRReader(ClientWebSocket socket)
    {
        private readonly Queue<string> _frames = new();

        public async Task<JsonElement> GetUpdateAsync(CancellationToken ct)
        {
            while (true)
            {
                if (_frames.Count == 0)
                    await ReceiveAsync(ct);
                if (!_frames.TryDequeue(out var frame))
                    continue;
                using var doc = JsonDocument.Parse(frame);
                if (doc.RootElement.TryGetProperty("target", out var target) && target.GetString() == "OverviewUpdate")
                    return doc.RootElement.GetProperty("arguments")[0].Clone();
            }
        }

        private async Task ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[4096];
            using var message = new MemoryStream();
            while (true)
            {
                var read = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (read.MessageType == WebSocketMessageType.Close)
                    throw new InvalidOperationException("Overview connection closed without the expected update.");
                message.Write(buffer, 0, read.Count);
                if (read.EndOfMessage)
                    break;
            }

            foreach (var frame in Encoding.UTF8.GetString(message.ToArray()).Split('\u001e', StringSplitOptions.RemoveEmptyEntries))
                _frames.Enqueue(frame);
        }
    }

    private sealed class FixtureClusters : IDashboardClusterQueryService
    {
        public IReadOnlyList<DashboardClusterResponse> GetClusters() =>
            [new() { ClusterId = "fixture-cluster", HealthyCount = 2, UnknownCount = 1, UnhealthyCount = 1 }];
    }

    private sealed class FixtureInfo : IDashboardInfoQueryService
    {
        public DashboardInfoResponse GetInfo() => new() { CpuUsage = 12.5, MemoryMb = 123, GcCount = 4, ThreadCount = 8 };
    }

    private sealed class RoutesOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.ToArray())
                if (controller.AsType() != typeof(DashboardRouteController))
                    feature.Controllers.Remove(controller);
        }
    }
}
