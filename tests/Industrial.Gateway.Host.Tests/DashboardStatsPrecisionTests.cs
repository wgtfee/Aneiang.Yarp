using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Industrial.Gateway.Host.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class DashboardStatsPrecisionTests
{
    private const string LegacyPath = "/api/stats";
    private const string ExactPath = "/api/stats/v2";
    private const string Key = "synthetic-stats-precision";
    private const long IntBoundary = (long)int.MaxValue + 1;
    private const long JsBoundary = 9_007_199_254_740_993L;

    // Seed the same counters used by RecordRequest, not a replacement controller or fabricated HTTP response.
    // Reflection in this fixture avoids generating billions of requests.
    private static LockFreeStatistics Seed(long total)
    {
        var stats = new LockFreeStatistics();
        SetCounter(stats, "_totalRequests", total);
        SetCounter(stats, "_successCount", total - 1);
        SetCounter(stats, "_errorCount", 1);
        SetSeries(stats, "_statusCodes", 200, total - 1);
        SetSeries(stats, "_statusCodes", 503, 1);
        SetSeries(stats, "_routeCounts", 11, 1);
        SetSeries(stats, "_routeCounts", 22, total - 1);
        SetSeries(stats, "_clusterCounts", 33, 1);
        SetSeries(stats, "_clusterCounts", 44, total - 1);
        return stats;
    }

    private static void SetCounter(LockFreeStatistics stats, string name, long value)
    {
        var field = typeof(LockFreeStatistics).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var boxed = field.GetValue(stats)!;
        boxed.GetType().GetField("Value")!.SetValue(boxed, value);
        field.SetValue(stats, boxed);
    }

    private static void SetSeries(LockFreeStatistics stats, string fieldName, int key, long value)
    {
        var series = (ConcurrentIntDictionary)typeof(LockFreeStatistics)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(stats)!;
        series.Increment(key); // Establish the real stripe/key.
        var stripes = (Dictionary<int, long>[])typeof(ConcurrentIntDictionary)
            .GetField("_stripes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(series)!;
        stripes.Single(x => x.ContainsKey(key))[key] = value;
    }

    [Theory]
    [InlineData(17L)]
    [InlineData(IntBoundary)]
    [InlineData(JsBoundary)]
    [InlineData(long.MaxValue)]
    public async Task LegacyNumericContractDoesNotWrapOrMisrank(long total)
    {
        await using var h = await Host.Start(Seed(total), Probe.Create(null, out _), [], false);
        using (var denied = await h.Client.GetAsync(LegacyPath))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        h.Authorize();
        using var body = await h.Read(LegacyPath);
        var d = body.RootElement.GetProperty("data");
        Assert.Equal(new[] { "hasData", "totalRequests", "successCount", "errorCount", "successRate", "errorRate",
            "avgLatency", "p50", "p90", "p99", "requestsPerMin", "statusCodes", "topRoutes", "topClusters", "computedAt" },
            d.EnumerateObject().Select(x => x.Name));
        Assert.Equal((int)Math.Min(total, int.MaxValue), d.GetProperty("totalRequests").GetInt32());
        Assert.Equal((int)Math.Min(total - 1, int.MaxValue), d.GetProperty("successCount").GetInt32());
        Assert.Equal(1, d.GetProperty("errorCount").GetInt32());
        Assert.Equal(200, d.GetProperty("statusCodes")[0].GetProperty("code").GetInt32());
        Assert.Equal("route:22", d.GetProperty("topRoutes")[0].GetProperty("name").GetString());
        Assert.Equal("cluster:44", d.GetProperty("topClusters")[0].GetProperty("name").GetString());
        Assert.Equal((int)Math.Min(total - 1, int.MaxValue), d.GetProperty("topRoutes")[0].GetProperty("count").GetInt32());
    }

    [Theory]
    [InlineData(17L, false)]
    [InlineData(IntBoundary, true)]
    [InlineData(JsBoundary, false)]
    [InlineData(long.MaxValue, true)]
    public async Task V2ExactCountsSameSnapshotSamePermissionsAndCorrectOrder(long total, bool exactFirst)
    {
        var stats = Seed(total);
        await using var h = await Host.Start(stats, Probe.Create(null, out _), [], false);
        using (var denied = await h.Client.GetAsync(ExactPath))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        h.Authorize();
        using var first = await h.Read(exactFirst ? ExactPath : LegacyPath);
        stats.Reset(); // A second projection must read the already cached source snapshot.
        using var second = await h.Read(exactFirst ? LegacyPath : ExactPath);
        var v1 = (exactFirst ? second : first).RootElement.GetProperty("data");
        var v2 = (exactFirst ? first : second).RootElement.GetProperty("data");
        Assert.Equal(v1.GetProperty("computedAt").GetString(), v2.GetProperty("computedAt").GetString());
        Assert.True(v2.GetProperty("hasData").GetBoolean());
        Assert.Equal(total.ToString(CultureInfo.InvariantCulture), v2.GetProperty("totalRequests").GetString());
        Assert.Equal((total - 1).ToString(CultureInfo.InvariantCulture), v2.GetProperty("successCount").GetString());
        Assert.Equal("1", v2.GetProperty("errorCount").GetString());
        Assert.Equal(v1.GetProperty("successRate").GetDouble(), v2.GetProperty("successRate").GetDouble());
        Assert.Equal(v1.GetProperty("requestsPerMin").GetInt32(), v2.GetProperty("requestsPerMin").GetInt32());
        Assert.Equal(new[] { 200, 503 }, v2.GetProperty("statusCodes").EnumerateArray().Select(x => x.GetProperty("code").GetInt32()));
        Assert.Equal(new[] { (total - 1).ToString(CultureInfo.InvariantCulture), "1" },
            v2.GetProperty("statusCodes").EnumerateArray().Select(x => x.GetProperty("count").GetString()));
        Assert.Equal(new[] { "route:22", "route:11" },
            v2.GetProperty("topRoutes").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        Assert.Equal(new[] { "cluster:44", "cluster:33" },
            v2.GetProperty("topClusters").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        Assert.Equal((total - 1).ToString(CultureInfo.InvariantCulture), v2.GetProperty("topRoutes")[0].GetProperty("count").GetString());
        Assert.Equal((total - 1).ToString(CultureInfo.InvariantCulture), v2.GetProperty("topClusters")[0].GetProperty("count").GetString());
    }

    [Theory]
    [InlineData(IntBoundary)]
    [InlineData(JsBoundary)]
    [InlineData(long.MaxValue)]
    public async Task PersistedAggregateLongValuesAreNotNarrowedInEitherProjection(long total)
    {
        // Provider contract fixture uses genuine long database result types; no billion-row allocation.
        var repo = Probe.Create(new ProxyLogStatsResult { TotalRequests = total, SuccessCount = total - 1,
            ErrorCount = 1, RequestsPerMinute = 7, AvgLatencyMs = 12.5 }, out var probe);
        await using var h = await Host.Start(new LockFreeStatistics(), repo, [], true);
        h.Authorize();
        using var old = await h.Read(LegacyPath);
        var l = old.RootElement.GetProperty("data");
        Assert.Equal((int)Math.Min(total, int.MaxValue), l.GetProperty("totalRequests").GetInt32());
        using var exact = await h.Read(ExactPath);
        var d = exact.RootElement.GetProperty("data");
        Assert.Equal(total.ToString(CultureInfo.InvariantCulture), d.GetProperty("totalRequests").GetString());
        Assert.Equal((total - 1).ToString(CultureInfo.InvariantCulture), d.GetProperty("successCount").GetString());
        Assert.Equal("1", d.GetProperty("errorCount").GetString());
        Assert.Equal(7, d.GetProperty("requestsPerMin").GetInt32());
        Assert.Equal(12.5, d.GetProperty("avgLatency").GetDouble());
        Assert.Empty(d.GetProperty("statusCodes").EnumerateArray());
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public async Task ActualSqliteSmallAggregateAndLegacyFieldsMatch()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=stats-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        var db = new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance);
        var now = DateTime.Now.ToString("O");
        await db.WriteBatchAsync([
            new ProxyLogMetaEntity { Timestamp=now, EventType="ProxyResponse", Level="Info", StatusCode=200, ElapsedMs=2 },
            new ProxyLogMetaEntity { Timestamp=now, EventType="ProxyResponse", Level="Info", StatusCode=302, ElapsedMs=3 },
            new ProxyLogMetaEntity { Timestamp=now, EventType="ProxyResponse", Level="Warning", StatusCode=503, ElapsedMs=5 }
        ], []);
        await using var h = await Host.Start(new LockFreeStatistics(), db, [], true);
        h.Authorize();
        using var legacy = await h.Read(LegacyPath);
        using var v2 = await h.Read(ExactPath);
        var a = legacy.RootElement.GetProperty("data");
        var b = v2.RootElement.GetProperty("data");
        Assert.Equal(3, a.GetProperty("totalRequests").GetInt32());
        Assert.Equal("3", b.GetProperty("totalRequests").GetString());
        Assert.Equal("2", b.GetProperty("successCount").GetString());
        Assert.Equal("1", b.GetProperty("errorCount").GetString());
        Assert.Equal(a.GetProperty("avgLatency").GetDouble(), b.GetProperty("avgLatency").GetDouble());
        Assert.Equal(a.GetProperty("p90").GetDouble(), b.GetProperty("p90").GetDouble());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(1024)]
    public async Task MemoryFallbackKeepsNoDataAndSequentialParallelCounts(int count)
    {
        var entries = Enumerable.Range(0, count).Select(i => new LogEntry {
            EventType=LogEventType.ProxyResponse, Timestamp=DateTime.Now,
            StatusCode=(i % 2 == 0 ? 200 : 503), ElapsedMs=1
        }).ToList();
        var repo=Probe.Create(null, out _);
        await using var h=await Host.Start(new LockFreeStatistics(), repo, entries, false);
        h.Authorize();
        using var legacy=await h.Read(LegacyPath);
        using var v2=await h.Read(ExactPath);
        var a=legacy.RootElement.GetProperty("data");
        var b=v2.RootElement.GetProperty("data");
        if(count==0)
        {
            Assert.Equal(a.GetRawText(), b.GetRawText());
            Assert.False(b.GetProperty("hasData").GetBoolean());
            Assert.Single(b.EnumerateObject());
        }
        else
        {
            Assert.Equal(count, a.GetProperty("totalRequests").GetInt32());
            Assert.Equal(count.ToString(CultureInfo.InvariantCulture), b.GetProperty("totalRequests").GetString());
            Assert.Equal((count/2).ToString(CultureInfo.InvariantCulture), b.GetProperty("successCount").GetString());
            Assert.Equal((count/2).ToString(CultureInfo.InvariantCulture), b.GetProperty("errorCount").GetString());
        }
    }

    [Fact]
    public void IamKeepsSameReadPermissionForBothVersions()
    {
        var type = typeof(GatewayDashboardSession).Assembly.GetType("Industrial.Gateway.Host.Infrastructure.GatewayIamPermissionAuthorizer")!;
        var permission = type.GetMethod("RequiresViewOnly", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach(var path in new[]{LegacyPath, ExactPath, "/apigateway"+ExactPath})
        {
            var context=new DefaultHttpContext();
            context.Request.Path=path;
            context.Request.Method="GET";
            Assert.True((bool)permission.Invoke(null, new object[]{context.Request})!);
            context.Request.Method="POST";
            Assert.False((bool)permission.Invoke(null, new object[]{context.Request})!);
        }
    }

    public class Probe : DispatchProxy
    {
        private ProxyLogStatsResult? _result;
        public int Calls;
        public static IProxyLogRepository Create(ProxyLogStatsResult? result, out Probe probe)
        {
            var instance=DispatchProxy.Create<IProxyLogRepository,Probe>();
            probe=(Probe)(object)instance;
            probe._result=result;
            return instance;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if(method?.Name == nameof(IProxyLogRepository.GetStatsAsync))
            {
                Calls++;
                return Task.FromResult(_result ?? new ProxyLogStatsResult());
            }
            throw new InvalidOperationException("Unexpected fixture repository call");
        }
    }

    private sealed class Logs(List<LogEntry> entries) : IDashboardLogQueryService
    {
        public ProxyLogStoreSnapshot GetLogs(int count=100) => new() { Entries=entries };
        public ProxyLogStoreSnapshot GetLogsPage(int page=1, int pageSize=100) => throw new NotSupportedException();
        public void ClearLogs() => throw new NotSupportedException();
        public Task<ProxyLogSearchResult> GetHistoryLogsAsync(ProxyLogSearchRequest request, CancellationToken ct=default) => throw new NotSupportedException();
        public Task<ProxyLogDetailResult?> GetLogDetailAsync(long metaId, CancellationToken ct=default) => throw new NotSupportedException();
    }

    private sealed class StatsOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach(var type in feature.Controllers.ToArray())
                if(type.AsType()!=typeof(DashboardStatsController)) feature.Controllers.Remove(type);
        }
    }

    public sealed class Host(WebApplication app,HttpClient client) : IAsyncDisposable
    {
        public WebApplication App { get; }=app;
        public HttpClient Client { get; }=client;
        public void Authorize()=>Client.DefaultRequestHeaders.Add("X-Test-Key",Key);
        public async Task<JsonDocument> Read(string path)=>JsonDocument.Parse(await Client.GetByteArrayAsync(path));
        public static async Task<Host> Start(LockFreeStatistics stats,IProxyLogRepository repo,List<LogEntry> rows,bool persist)
        {
            var options=Options.Create(new DashboardOptions { AuthMode=DashboardAuthMode.ApiKey,
                ApiKey=Key, ApiKeyHeaderName="X-Test-Key", LogPersistenceEnabled=persist, LogBufferCapacity=4096 });
            var auth=new DashboardAuthorizationService(options,NullLogger<DashboardAuthorizationService>.Instance);
            var builder=WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0));
            builder.Services.AddMemoryCache();
            builder.Services.AddControllers(m=>m.Filters.Add(new DashboardAuthFilter(auth,options.Value.RoutePrefix)))
                .AddApplicationPart(typeof(DashboardStatsController).Assembly)
                .ConfigureApplicationPartManager(m=>m.FeatureProviders.Add(new StatsOnly()))
                .AddControllersAsServices();
            builder.Services.AddSingleton(sp=>new DashboardStatsController(new Logs(rows),sp.GetRequiredService<IMemoryCache>(),
                repo,stats,options,new ProxyTrafficMetrics()));
            var app=builder.Build();
            app.MapControllers();
            await app.StartAsync();
            var client = new HttpClient(new HttpClientHandler { UseProxy=false }) { BaseAddress=new Uri(app.Urls.Single()) };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return new Host(app,client);
        }
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
        }
    }
}
