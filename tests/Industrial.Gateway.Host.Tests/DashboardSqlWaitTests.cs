using System.Net;
using System.Reflection;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
using Aneiang.Yarp.Dashboard.Modules.Operations.Controllers;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class DashboardSqlWaitTests
{
    private const string V1 = "/api/stats", V2 = "/api/stats/v2", Issues = "/api/operations/top-issues?count=3";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Each cold miss owns its cancellation: cancelling one must not publish its result
    // (including null/fallback) or abort another still-pending request to the same key.
    [Theory]
    [InlineData(V1, false)]
    [InlineData(V2, false)]
    [InlineData(Issues, false)]
    [InlineData(V1, true)]
    [InlineData(V2, true)]
    [InlineData(Issues, true)]
    public async Task DisconnectedCallerCannotPoisonCacheOrCancelPeer(string path, bool returnsAfterCancel)
    {
        var entered = Signal();
        var peerEntered = Signal();
        var releasePeer = Signal();
        using var cts = new CancellationTokenSource();
        var (repo, state) = Repository(async (call, ct) =>
        {
            Assert.True(ct.CanBeCanceled);
            if (call == 1)
            {
                entered.TrySetResult();
                if (returnsAfterCancel)
                {
                    var canceled = Signal();
                    using var reg = ct.Register(() => canceled.TrySetResult());
                    await canceled.Task.WaitAsync(Limit);
                }
                else
                {
                    await Task.Delay(Limit, ct);
                }
                return;
            }

            peerEntered.TrySetResult();
            await releasePeer.Task.WaitAsync(Limit, ct);
        });
        await using var h = await Host.Start(repo);
        using var denied = await h.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(0, state.Calls);
        h.Authorize();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Test-Aborted", "1");
        var first = h.Client.SendAsync(request, cts.Token);
        await entered.Task.WaitAsync(Limit);
        var peer = h.Client.GetAsync(path);
        try
        {
            await peerEntered.Task.WaitAsync(Limit);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await h.Finished.Task.WaitAsync(Limit);
            Assert.False(h.Cache.TryGetValue(path == Issues ? "ops:top-issues:3" : "dashboard:stats", out _));
            Assert.False(h.Cache.TryGetValue("dashboard:stats:mem", out _));
            Assert.Equal(0, h.Logs.Calls);
        }
        finally
        {
            releasePeer.TrySetResult();
        }
        using var success = await peer.WaitAsync(Limit);
        var bytes = await success.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync();
        using var json = JsonDocument.Parse(bytes);
        var data = json.RootElement.GetProperty("data");
        if (path == Issues)
        {
            Assert.Equal("r-sql", data.GetProperty("errorRoutes")[0].GetProperty("routeId").GetString());
            Assert.Empty(data.GetProperty("slowClusters").EnumerateArray());
        }
        else
        {
            Assert.Equal("7", data.GetProperty("totalRequests").ToString());
            Assert.Equal(path == V2 ? JsonValueKind.String : JsonValueKind.Number, data.GetProperty("totalRequests").ValueKind);
        }
        Assert.Equal(bytes, await h.Client.GetByteArrayAsync(path));
        Assert.Equal(2, state.Calls);
        Assert.Equal(0, h.Logs.Calls);
    }

    [Theory]
    [InlineData(V1)]
    [InlineData(V2)]
    [InlineData(Issues)]
    public async Task StorageFaultKeepsExistingMemoryFallbackAndCache(string path)
    {
        // A provider timeout with a live request is a storage fault, not a client disconnect.
        var (repo, state) = Repository((_, _) => Task.FromException(new OperationCanceledException("fixture timeout")));
        await using var h = await Host.Start(repo);
        h.Authorize();
        var bytes = await h.Client.GetByteArrayAsync(path);
        using var body = JsonDocument.Parse(bytes);
        var data = body.RootElement.GetProperty("data");
        if(path == Issues)
            Assert.Equal("r-mem", data.GetProperty("errorRoutes")[0].GetProperty("routeId").GetString());
        else
            Assert.Equal("1", data.GetProperty("totalRequests").ToString());
        Assert.Equal(bytes, await h.Client.GetByteArrayAsync(path));
        Assert.Equal(1, h.Logs.Calls);
        Assert.Equal(1, state.Calls);
    }

    [Theory]
    [InlineData(V1)]
    [InlineData(V2)]
    [InlineData(Issues)]
    public async Task RealSqliteInitWaitCancelsBeforeUnlockThenServesCachedAndFreshRows(string path)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=stats-wait-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite=new() { ConnectionString=cs } }), services);
        var db = new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance);
        // A second repository seeds actual rows without consuming the reader's private first-use gate.
        var seed = new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance);
        ProxyLogMetaEntity Row() => new() { Timestamp=DateTime.Now.ToString("O"), EventType="ProxyResponse", Level="Warning", RouteId="actual", StatusCode=503, ElapsedMs=5 };
        await seed.WriteBatchAsync([Row(), Row()], []);

        var writer = typeof(SqliteProxyLogRepository).GetField("_writer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(db)!;
        var gate = (SemaphoreSlim)writer.GetType().GetField("_initLock", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(writer)!;
        var forwarding = DispatchProxy.Create<IProxyLogRepository,Forwarder>();
        var state = (Forwarder)(object)forwarding;
        state.Database = db;
        await using var h = await Host.Start(forwarding);
        h.Authorize();
        using var cts = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Test-Aborted", "1");
        await gate.WaitAsync();
        var key = path == Issues ? "ops:top-issues:3" : "dashboard:stats";
        try
        {
            var first = h.Client.SendAsync(request, cts.Token);
            await state.Pending.Task.WaitAsync(Limit);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>first);
            await h.Finished.Task.WaitAsync(Limit); // Real repository returned even though the gate is still held.
            Assert.False(h.Cache.TryGetValue(key, out _));
            Assert.False(h.Cache.TryGetValue("dashboard:stats:mem", out _));
            Assert.Equal(0, h.Logs.Calls);
        }
        finally { gate.Release(); }

        async Task CheckCount(int expected)
        {
            using var body = JsonDocument.Parse(await h.Client.GetByteArrayAsync(path));
            var data = body.RootElement.GetProperty("data");
            if(path == Issues)
            {
                var row=data.GetProperty("errorRoutes")[0];
                Assert.Equal("actual", row.GetProperty("routeId").GetString());
                Assert.Equal(expected, row.GetProperty("errorCount").GetInt32());
                Assert.Equal(expected, row.GetProperty("totalCount").GetInt32());
            }
            else Assert.Equal(expected.ToString(), data.GetProperty("totalRequests").ToString());
        }
        await CheckCount(2);
        await seed.WriteBatchAsync([Row()], []);
        await CheckCount(2);
        h.Cache.Remove(key);
        await CheckCount(3);
        Assert.Equal(3, state.Calls);
        Assert.Equal(0, h.Logs.Calls);
    }

    [Fact]
    public async Task HttpRoutesOnlyExposeAsyncActionsWithOriginalActionNames()
    {
        var (repo, _) = Repository((_, _) => Task.CompletedTask);
        await using var h = await Host.Start(repo);
        var actions = h.App.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>().ToArray();
        var endpoints = ((IEndpointRouteBuilder)h.App).DataSources.SelectMany(s => s.Endpoints);
        foreach (var (route, type, method, target) in new[]
        {
            ("api/stats", typeof(DashboardStatsController), "GetStats", "GetStatsHttpAsync"),
            ("api/stats/v2", typeof(DashboardStatsController), "GetStatsV2", "GetStatsV2HttpAsync"),
            ("api/operations/top-issues", typeof(OperationsPerformanceController), "GetTopIssues", "GetTopIssuesHttpAsync")
        })
        {
            var legacy = type.GetMethod(method)!;
            Assert.Equal(typeof(IActionResult), legacy.ReturnType);
            Assert.NotNull(legacy.GetCustomAttribute<NonActionAttribute>());
            Assert.DoesNotContain(actions, a => a.MethodInfo == legacy);
            var action = Assert.Single(actions, a => a.AttributeRouteInfo?.Template == route);
            Assert.Equal(method, action.ActionName);
            Assert.Equal(target, action.MethodInfo.Name);
            Assert.Equal(typeof(ValueTask<IActionResult>), action.MethodInfo.ReturnType);
            var endpoint = Assert.Single(endpoints.OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == route);
            Assert.Equal(action, endpoint.Metadata.GetMetadata<ControllerActionDescriptor>());
        }
        var apiDescriptions = h.App.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(g => g.Items).ToArray();
        var issuesApi = Assert.Single(apiDescriptions, a => a.RelativePath == "api/operations/top-issues");
        Assert.Equal("GET", issuesApi.HttpMethod);
        Assert.Equal("GetTopIssues", issuesApi.ActionDescriptor.RouteValues["action"]);
        var count = Assert.Single(issuesApi.ParameterDescriptions);
        Assert.Equal("count", count.Name);
        Assert.Equal(BindingSource.Query.Id, count.Source.Id);
        Assert.Equal(typeof(int), count.Type);
        Assert.Equal(5, count.DefaultValue);
        Assert.False(count.IsRequired);
        Assert.DoesNotContain(apiDescriptions, a => a.ActionDescriptor is ControllerActionDescriptor ca
            && ca.MethodInfo.GetCustomAttribute<NonActionAttribute>() != null);
        h.Authorize();
        // Neither the original CLR names nor the new implementation names become alternate routes.
        foreach (var path in new[]
        {
            "/DashboardStats/GetStats", "/DashboardStats/GetStatsHttpAsync",
            "/api/operations/GetTopIssues", "/api/operations/GetTopIssuesHttpAsync"
        })
        {
            using var response = await h.Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublishedClrMethodsKeepDirectCallWithoutHttpContext(bool fail)
    {
        var (repo, state) = Repository((_, ct) =>
        {
            Assert.False(ct.CanBeCanceled);
            return fail ? Task.FromException(new OperationCanceledException("fixture timeout")) : Task.Delay(1);
        });
        var logs = DispatchProxy.Create<IDashboardLogQueryService, MemoryLogs>();
        var options = Options.Create(new DashboardOptions { LogPersistenceEnabled = true });
        using var cache = new MemoryCache(Options.Create(new MemoryCacheOptions()));
        var metrics = new ProxyTrafficMetrics();
        var stats = new DashboardStatsController(logs, cache, repo, new LockFreeStatistics(), options, metrics);
        var issues = new OperationsPerformanceController(logs, cache, repo, options, metrics);
        static JsonElement Data(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("data");
        var v1 = Data(Assert.IsType<JsonResult>(stats.GetStats()).Value!).GetProperty("totalRequests");
        var v2 = Data(Assert.IsType<JsonResult>(stats.GetStatsV2()).Value!).GetProperty("totalRequests");
        Assert.Equal(JsonValueKind.Number, v1.ValueKind);
        Assert.Equal(JsonValueKind.String, v2.ValueKind);
        Assert.Equal(fail ? "1" : "7", v1.ToString());
        Assert.Equal(v1.ToString(), v2.ToString());
        var route = Data(Assert.IsType<OkObjectResult>(issues.GetTopIssues(3)).Value!).GetProperty("errorRoutes")[0].GetProperty("routeId").GetString();
        Assert.Equal(fail ? "r-mem" : "r-sql", route);
        Assert.IsType<OkObjectResult>(issues.GetTopIssues(3));
        Assert.Equal(2, state.Calls);
        Assert.Equal(fail ? 2 : 0, ((MemoryLogs)(object)logs).Calls);
    }

    public class Forwarder : DispatchProxy
    {
        public TaskCompletionSource Pending { get; } = Signal();
        public SqliteProxyLogRepository Database = null!;
        public int Calls;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Interlocked.Increment(ref Calls);
            var task=(Task)method!.Invoke(Database,args)!;
            if(!task.IsCompleted) Pending.TrySetResult();
            return task;
        }
    }

    private static (IProxyLogRepository, Store) Repository(Func<int,CancellationToken,Task> wait)
    {
        var repo = DispatchProxy.Create<IProxyLogRepository,Store>();
        var store = (Store)(object)repo;
        store.Wait = wait;
        return (repo, store);
    }

    public class Store : DispatchProxy
    {
        public int Calls;
        public Func<int,CancellationToken,Task> Wait = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var i = Interlocked.Increment(ref Calls);
            var ct = (CancellationToken)args![^1]!;
            return method?.Name switch
            {
                nameof(IProxyLogRepository.GetStatsAsync) when (int)args[0]! == 5 => Stats(i, ct),
                nameof(IProxyLogRepository.GetTopIssuesAsync) when (int)args[1]! == 3 => IssuesData(i, ct),
                _ => throw new InvalidOperationException("Unexpected read")
            };
        }
        private async Task<ProxyLogStatsResult> Stats(int i, CancellationToken ct)
        {
            await Wait(i, ct);
            return new() { TotalRequests=7, SuccessCount=5, ErrorCount=2 };
        }
        private async Task<List<ProxyLogRouteIssue>> IssuesData(int i, CancellationToken ct)
        {
            await Wait(i, ct);
            return [new() { RouteId="r-sql", TotalCount=7, ErrorCount=2 }];
        }
    }

    public class MemoryLogs : DispatchProxy
    {
        public int Calls;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if(method?.Name != nameof(IDashboardLogQueryService.GetLogs)) throw new NotSupportedException();
            Interlocked.Increment(ref Calls);
            return new ProxyLogStoreSnapshot { Entries=[new() { RouteId="r-mem", ClusterId="c-mem", EventType=LogEventType.ProxyResponse, StatusCode=503, Timestamp=DateTime.Now, ElapsedMs=1 }] };
        }
    }

    private sealed record Host(WebApplication App, HttpClient Client, MemoryLogs Logs, TaskCompletionSource Finished) : IAsyncDisposable
    {
        public IMemoryCache Cache => App.Services.GetRequiredService<IMemoryCache>();
        public void Authorize() => Client.DefaultRequestHeaders.Add("X-Test-Key", "synthetic-sql-wait");
        public static async Task<Host> Start(IProxyLogRepository repo)
        {
            var options = Options.Create(new DashboardOptions { AuthMode=DashboardAuthMode.ApiKey, ApiKey="synthetic-sql-wait", ApiKeyHeaderName="X-Test-Key", LogPersistenceEnabled=true });
            var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);
            var logs = DispatchProxy.Create<IDashboardLogQueryService,MemoryLogs>();
            var finished = Signal();
            var b = WebApplication.CreateSlimBuilder();
            b.Logging.ClearProviders();
            b.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0));
            b.Services.AddMemoryCache();
            b.Services.AddSingleton(options);
            b.Services.AddSingleton(logs);
            b.Services.AddSingleton(repo);
            b.Services.AddSingleton(new ProxyTrafficMetrics());
            b.Services.AddSingleton(new LockFreeStatistics());
            b.Services.AddControllers(m=>m.Filters.Add(new DashboardAuthFilter(auth,options.Value.RoutePrefix)))
                .AddApplicationPart(typeof(DashboardStatsController).Assembly)
                .ConfigureApplicationPartManager(m=>m.FeatureProviders.Add(new Controllers()));
            var app=b.Build();
            app.Use(async (ctx,next) => {
                try { await next(ctx); }
                finally { if(ctx.Request.Headers.ContainsKey("X-Test-Aborted")) finished.TrySetResult(); }
            });
            app.MapControllers();
            await app.StartAsync();
            var client=new HttpClient(new HttpClientHandler { UseProxy=false }) { BaseAddress=new Uri(app.Urls.Single()), Timeout=Limit*3 };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return new(app, client, (MemoryLogs)(object)logs, finished);
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await App.DisposeAsync(); }
    }
    private sealed class Controllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach(var c in feature.Controllers.ToArray())
                if(c.AsType() != typeof(DashboardStatsController) && c.AsType() != typeof(OperationsPerformanceController))
                    feature.Controllers.Remove(c);
        }
    }
}
