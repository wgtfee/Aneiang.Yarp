using System.Net;
using System.Reflection;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class DashboardRouteProjectionTests
{
    [Fact]
    public async Task MvcReturnsTheCurrentNativeRouteProjectionInOrder()
    {
        using var fixture = new Fixture();
        fixture.Add("reading-A", "config", 10);
        fixture.Add("reading-B", "dashboard", 2);
        fixture.Add("reading-C", "auto-register", 5);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<IDashboardRouteQueryService>(fixture.Query);
        builder.Services.AddMvcCore()
            .AddApplicationPart(typeof(DashboardRouteController).Assembly)
            .ConfigureApplicationPartManager(parts => parts.FeatureProviders.Add(new RouteControllerOnly()));
        await using var host = builder.Build();
        host.MapControllers();
        await host.StartAsync();

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(host.Urls.Single()),
            Timeout = TimeSpan.FromSeconds(10)
        };
        using var response = await client.GetAsync("/api/routes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(200, json.RootElement.GetProperty("code").GetInt32());
        var routes = json.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(new[] { "reading-B", "reading-C", "reading-A" },
            routes.Select(r => r.GetProperty("routeId").GetString()));
        Assert.Equal(new[] { "dashboard", "auto-register", "config" },
            routes.Select(r => r.GetProperty("source").GetString()));
        var item = routes[0];
        Assert.Equal("uid-reading-B", item.GetProperty("routeUid").GetString());
        Assert.Equal("cluster-uid", item.GetProperty("clusterUid").GetString());
        Assert.Equal("Fixture reading-B", item.GetProperty("displayName").GetString());
        Assert.True(item.GetProperty("isEditable").GetBoolean());
        Assert.NotEmpty(item.GetProperty("revision").GetString()!);
        Assert.Equal("/fixture/reading-B", item.GetProperty("match").GetProperty("path").GetString());
        Assert.Equal("/data/reading-B", item.GetProperty("transforms")[0].GetProperty("PathPattern").GetString());
        Assert.Equal("synthetic", item.GetProperty("metadata").GetProperty("Fixture").GetString());
        Assert.Equal("http://127.0.0.1:1/", item.GetProperty("destinations")[0].GetProperty("address").GetString());
        Assert.Equal("reading-B", item.GetProperty("nativeConfig").GetProperty("RouteId").GetString());
    }

    [Theory]
    [InlineData("reading-A")]
    [InlineData("READING-a")]
    public void DuplicateKeysStillUseConfigFallbackRatherThanChoosingOneRecord(string duplicateKey)
    {
        using var fixture = new Fixture();
        fixture.Add("reading-A", "dashboard", 1);
        fixture.Add(duplicateKey, "dynamic", 2);
        var result = fixture.Query.GetRoutes();
        Assert.Equal(2, result.Count);
        Assert.All(result, route =>
        {
            Assert.Equal("config", route.Source);
            Assert.Null(route.RouteUid);
            Assert.True(route.IsEditable);
        });
    }

    [Fact]
    public void EmptyCatalogAndCacheInvalidationDoNotAliasNativeTransforms()
    {
        using var fixture = new Fixture();
        Assert.Empty(fixture.Query.GetRoutes());
        var dynamic = fixture.Add("reading-A", "dashboard", 1);
        fixture.Query.Invalidate();

        var before = fixture.Query.GetRoutes();
        var projected = Assert.Single(before);
        Assert.Equal("dashboard", projected.Source);
        Assert.Same(before, fixture.Query.GetRoutes());
        projected.Transforms![0]["PathPattern"] = "/projection-only";
        projected.Metadata!["Fixture"] = "projection-only";
        Assert.Equal("/data/reading-A", dynamic.Config.Transforms![0]["PathPattern"]);
        Assert.Equal("synthetic", dynamic.Config.Metadata!["Fixture"]);
        Assert.Equal("/data/reading-A", projected.NativeConfig.GetProperty("Transforms")[0].GetProperty("PathPattern").GetString());

        dynamic.Source = "dynamic";
        fixture.Query.Invalidate();
        var after = Assert.Single(fixture.Query.GetRoutes());
        Assert.Equal("dynamic", after.Source);
        Assert.Equal("/data/reading-A", after.Transforms![0]["PathPattern"]);
        Assert.Equal("synthetic", after.Metadata!["Fixture"]);
        Assert.Equal("dashboard", projected.Source);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());
        private readonly GatewayDynamicConfig _config;
        public DashboardRouteQueryService Query { get; }

        public Fixture()
        {
            var cluster = new ClusterConfig
            {
                ClusterId = "fixture-cluster",
                Destinations = new Dictionary<string, DestinationConfig>
                {
                    ["loopback"] = new() { Address = "http://127.0.0.1:1/" }
                }
            };
            var provider = new AneiangProxyConfigProvider([], [cluster]);
            // Projection only reads the in-memory configs, never starts storage or contacts the destination.
            var service = new DynamicYarpConfigService(provider, null!, null!, null!, NullLoggerFactory.Instance);
            _config = service.GetDynamicConfig()!;
            _config.Clusters.Add(new DynamicClusterConfig { Config = cluster, ClusterUid = "cluster-uid" });
            Query = new DashboardRouteQueryService(service, _cache, NullLogger<DashboardRouteQueryService>.Instance);
        }

        public DynamicRouteConfig Add(string key, string source, int order)
        {
            var route = new DynamicRouteConfig
            {
                Config = new RouteConfig
                {
                    RouteId = key,
                    ClusterId = "FIXTURE-cluster",
                    Order = order,
                    Match = new RouteMatch { Path = "/fixture/" + key },
                    Metadata = new Dictionary<string, string> { ["Fixture"] = "synthetic" },
                    Transforms = [new Dictionary<string, string> { ["PathPattern"] = "/data/" + key }]
                },
                RouteUid = "uid-" + key,
                DisplayName = "Fixture " + key,
                Source = source
            };
            _config.Routes.Add(route);
            return route;
        }

        public void Dispose() => _cache.Dispose();
    }

    private sealed class RouteControllerOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var other in feature.Controllers.Where(c => c != typeof(DashboardRouteController).GetTypeInfo()).ToArray())
                feature.Controllers.Remove(other);
        }
    }
}
