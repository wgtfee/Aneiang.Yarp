using System.Net;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Controllers;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Models;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class ConfigHistoryPageTests
{
    [Fact]
    public async Task HistoryDoesNotProjectFilteredSnapshotsTwiceAndPreservesResultShape()
    {
        var options = Options.Create(new DashboardOptions { AuthMode = DashboardAuthMode.ApiKey,
            ApiKey = "history-page-test", ApiKeyHeaderName = "X-Test-Key" });
        var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);

        var cfg = JsonSerializer.Deserialize<JsonElement>("""
            {"ReverseProxy":{"Routes":{"route1":{"ClusterId":"c1","Match":{"Path":"/{**rest}"}}},"Clusters":{"c1":{"Destinations":{"d":{"Address":"http://127.0.0.1:12345"}}}}}}
            """);
        var rows = new[] {
            new ConfigSnapshot { VersionId = "v1", Description = "Saved alpha", Timestamp = DateTime.UnixEpoch.AddMinutes(1), Config = cfg },
            new ConfigSnapshot { VersionId = "v4", Description = "Import ALPHA", Timestamp = DateTime.UnixEpoch.AddMinutes(4), Config = cfg },
            new ConfigSnapshot { VersionId = "v2", Description = "Updated Alpha", Timestamp = DateTime.UnixEpoch.AddMinutes(2), Config = cfg, ClientIp = "test-client" },
            new ConfigSnapshot { VersionId = "v3", Description = "Saved other", Timestamp = DateTime.UnixEpoch.AddMinutes(3), Config = cfg, ClientIp = "test-client" },
            new ConfigSnapshot { VersionId = "v0", Description = null, Timestamp = DateTime.UnixEpoch, Config = default }
        };
        var diffs = new CountingDiffs();
        var controller = new ConfigHistoryController(new HistorySource(rows), null!,
            NullLogger<ConfigHistoryController>.Instance, null!, null!, null!, diffs);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers(m => m.Filters.Add(new DashboardAuthFilter(auth, options.Value.RoutePrefix)))
            .AddApplicationPart(typeof(ConfigHistoryController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new HistoryOnly()))
            .AddControllersAsServices();
        builder.Services.AddSingleton(controller);
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using var denied = await http.GetAsync("/api/config/history");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        http.DefaultRequestHeaders.Add("X-Test-Key", "history-page-test");

        var cases = new (string Query,int Total,string Ids,bool Filtered)[] {
            ("page=1&pageSize=2", 5, "v4,v3", false),
            ("page=2&pageSize=2&q=AlPhA", 3, "v1", true),
            ("page=1&pageSize=2&q=ALPHA&changeType=UPDATE", 2, "v2,v1", true),
            ("page=2&pageSize=1&q=test-client", 2, "v2", true),
            ("page=1&pageSize=2&q=missing", 0, "", true),
            ("page=1&pageSize=2&changeType=manual", 1, "v0", true),
            ("page=1&pageSize=0&q=v0", 1, "v0", true)
        };
        foreach (var test in cases)
        {
            diffs.Reset();
            using var doc = JsonDocument.Parse(await http.GetByteArrayAsync("/api/config/history?" + test.Query));
            var root = doc.RootElement;
            Assert.Equal(test.Total,root.GetProperty("pagination").GetProperty("total").GetInt32());
            var expected=test.Ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var items=root.GetProperty("data").EnumerateArray().ToArray();
            Assert.Equal(expected,items.Select(x=>x.GetProperty("versionId").GetString()));
            Assert.Equal(expected.Length,root.GetProperty("count").GetInt32());
            foreach(var item in items)
            {
                var id=item.GetProperty("versionId").GetString();
                Assert.Equal(id=="v0"?0:1,item.GetProperty("routeCount").GetInt32());
                Assert.Equal(id=="v0"?0:1,item.GetProperty("clusterCount").GetInt32());
                Assert.Equal(id=="v0"?0:2,item.GetProperty("totalItems").GetInt32());
                Assert.Equal(id=="v0"?0:cfg.GetRawText().Length,item.GetProperty("configSize").GetInt32());
                Assert.Equal(id=="v4",item.GetProperty("isLatest").GetBoolean());
            }
            if(test.Filtered)
            {
                Assert.Equal(rows.Length,diffs.RouteCalls);
                Assert.Equal(rows.Length,diffs.ClusterCalls);
            }
        }
    }

    [Theory]
    [InlineData(1073741825,4)]
    [InlineData(int.MaxValue,2)]
    public async Task OutOfRangePageReturnsEmpty(int page,int size)
    {
        var controller = new ConfigHistoryController(new HistorySource(new[]{new ConfigSnapshot{VersionId="first"}}), null!,
            NullLogger<ConfigHistoryController>.Instance, null!, null!, null!, new ConfigDiffService());
        var response=Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.GetConfigHistory(page,size));
        using var result=JsonDocument.Parse(JsonSerializer.Serialize(response.Value,new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(1,result.RootElement.GetProperty("pagination").GetProperty("total").GetInt32());
        Assert.Equal(0,result.RootElement.GetProperty("data").GetArrayLength());
    }

    private sealed class CountingDiffs : IConfigDiffService
    {
        private readonly ConfigDiffService inner = new();
        public int RouteCalls { get; private set; }
        public int ClusterCalls { get; private set; }
        public void Reset() { RouteCalls=0;ClusterCalls=0; }
        public string ResolveHistoryChangeType(string? description)=>inner.ResolveHistoryChangeType(description);
        public List<ConfigDiffService.SnapshotRoute> ParseSnapshotRoutes(JsonElement cfg){RouteCalls++;return inner.ParseSnapshotRoutes(cfg);}
        public List<ConfigDiffService.SnapshotCluster> ParseSnapshotClusters(JsonElement cfg){ClusterCalls++;return inner.ParseSnapshotClusters(cfg);}
        public List<object> BuildRouteDiffs(List<ConfigDiffService.SnapshotRoute> r,IReadOnlyList<RouteConfig> c)=>inner.BuildRouteDiffs(r,c);
        public List<object> BuildClusterDiffs(List<ConfigDiffService.SnapshotCluster> r,IReadOnlyList<ClusterConfig> c)=>inner.BuildClusterDiffs(r,c);
    }
    internal sealed class HistorySource(IReadOnlyList<ConfigSnapshot> snapshots) : IConfigPersistenceService
    {
        public Task<IReadOnlyList<ConfigSnapshot>> GetHistoryAsync()=>Task.FromResult(snapshots);
        public IReadOnlyList<ConfigSnapshot> GetHistory()=>snapshots;
        public Task<JsonElement> ExportFullConfigAsync()=>throw new NotSupportedException();
        public Task<ImportResult> ImportFullConfigAsync(JsonElement config,string? clientIp=null)=>throw new NotSupportedException();
        public Task<ConfigSnapshot> SaveSnapshotAsync(string? description=null,string? clientIp=null)=>throw new NotSupportedException();
        public Task<bool> RollbackAsync(string versionId,string? clientIp=null)=>throw new NotSupportedException();
        public Task ClearHistoryAsync()=>throw new NotSupportedException();
        public ValidationResult ValidateConfig(JsonElement config)=>throw new NotSupportedException();
    }
    private sealed class HistoryOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature feature)
        {
            foreach(var type in feature.Controllers.ToArray())
                if(type.AsType()!=typeof(ConfigHistoryController))feature.Controllers.Remove(type);
        }
    }
}