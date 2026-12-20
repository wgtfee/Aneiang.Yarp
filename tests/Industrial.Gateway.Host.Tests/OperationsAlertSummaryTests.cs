using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Infrastructure.State;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Models;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Dashboard.Modules.Operations.Controllers;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class OperationsAlertSummaryTests
{
    [Fact]
    public async Task AuthorizedSqliteResponseAndCacheAreUnchangedAndDeniedRequestsDoNotQuery()
    {
        await using var sqlite = await SqliteFixture.CreateAsync();
        await sqlite.Repository.WriteBatchAsync([SqlRow(501), SqlRow(502), SqlRow(200)], []);
        var repository = LogProbe.Create((minutes, ct) => sqlite.Repository.GetRecent5xxCountAsync(minutes, ct), out var probe);
        await using var host = await AlertHost.StartAsync(repository, true);

        using (var unauthorized = await host.SendAsync(false))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using (var forbidden = await host.SendAsync(false, identified: true))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(0, probe.Calls);

        using var first = await host.SendAsync();
        var contents = await AssertSummaryAsync(first, errors: 2);
        await sqlite.Repository.WriteBatchAsync([SqlRow(503)], []);
        using var warm = await host.SendAsync();
        Assert.Equal(contents, await AssertSummaryAsync(warm, errors: 2));
        Assert.Equal(1, probe.Calls);

        host.Cache.Remove("ops:alert-summary");
        using var refreshed = await host.SendAsync();
        await AssertSummaryAsync(refreshed, errors: 3);
        Assert.Equal(2, probe.Calls);
        Assert.Equal(5, probe.LastMinutes);
    }

    [Theory]
    [InlineData(true, 3)]
    [InlineData(false, 1)]
    public async Task PersistenceFailureAndDisabledPersistenceKeepTheirDifferentFallbacks(bool persisted, int errors)
    {
        // A provider-side cancellation that is unrelated to the request is still a normal failure.
        var repository = LogProbe.Create((_, _) => Task.FromCanceled<int>(new CancellationToken(true)), out var probe);
        await using var host = await AlertHost.StartAsync(repository, persisted);
        using var result = await host.SendAsync();
        var contents = await AssertSummaryAsync(result, errors);
        using var warm = await host.SendAsync();
        Assert.Equal(contents, await AssertSummaryAsync(warm, errors));
        Assert.Equal(persisted ? 1 : 0, probe.Calls);
    }

    [Fact]
    public async Task RealRequestCancellationEscapesTheSqliteInitializationGateWithoutCachingFallback()
    {
        await using var sqlite = await SqliteFixture.CreateAsync();
        // Own this semaphore only in the isolated fixture, to deterministically simulate
        // a concurrent log caller holding the repository's first-use gate.
        var writer = typeof(SqliteProxyLogRepository).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(sqlite.Repository)!;
        var gate = (SemaphoreSlim)writer.GetType().GetField("_initLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(writer)!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var repository = LogProbe.Create(async (minutes, ct) =>
        {
            var pending = sqlite.Repository.GetRecent5xxCountAsync(minutes, ct);
            if (Interlocked.Increment(ref requests) != 1)
                return await pending;

            entered.TrySetResult();
            try
            {
                return await pending;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                exited.TrySetResult();
                throw;
            }
        }, out var probe);
        await using var host = await AlertHost.StartAsync(repository, true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var requested = new CancellationTokenSource();
        await gate.WaitAsync(deadline.Token);
        try
        {
            var response = host.SendAsync(ct: requested.Token);
            await entered.Task.WaitAsync(deadline.Token);
            requested.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await response);
            await exited.Task.WaitAsync(deadline.Token); // This happened before releasing the real gate.
            Assert.False(host.Cache.TryGetValue("ops:alert-summary", out _));
        }
        finally
        {
            gate.Release();
        }

        using var accepted = await host.SendAsync(ct: deadline.Token);
        await AssertSummaryAsync(accepted, errors: 0);
        Assert.Equal(2, probe.Calls);
    }

    private static ProxyLogMetaEntity SqlRow(int status) => new()
    {
        Timestamp = DateTimeOffset.UtcNow.ToString("O"), Level = "Information",
        EventType = "ProxyResponse", StatusCode = status
    };

    private static async Task<string> AssertSummaryAsync(HttpResponseMessage message, int errors)
    {
        Assert.Equal(HttpStatusCode.OK, message.StatusCode);
        Assert.Equal("application/json", message.Content.Headers.ContentType?.MediaType);
        var json = await message.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(json);
        Assert.Equal(new[] { "code", "data" }, body.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(200, body.RootElement.GetProperty("code").GetInt32());
        var data = body.RootElement.GetProperty("data");
        Assert.Equal(new[] { "unhealthyCount", "unhealthyTotal", "circuitBreakerCount", "recentErrors", "unhandledEvents", "lastUpdated" },
            data.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, data.GetProperty("unhealthyCount").GetInt32());
        Assert.Equal(2, data.GetProperty("unhealthyTotal").GetInt32());
        Assert.Equal(0, data.GetProperty("circuitBreakerCount").GetInt32());
        Assert.Equal(errors, data.GetProperty("recentErrors").GetInt32());
        Assert.Equal(errors + 1, data.GetProperty("unhandledEvents").GetInt32());
        Assert.True(data.GetProperty("lastUpdated").TryGetDateTime(out _));
        return json;
    }

    public class LogProbe : DispatchProxy
    {
        private Func<int, CancellationToken, Task<int>> _count = null!;
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public int LastMinutes { get; private set; }

        public static IProxyLogRepository Create(Func<int, CancellationToken, Task<int>> count, out LogProbe probe)
        {
            var repository = Create<IProxyLogRepository, LogProbe>();
            probe = (LogProbe)(object)repository;
            probe._count = count;
            return repository;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IProxyLogRepository.GetRecent5xxCountAsync))
                throw new InvalidOperationException("Alert-summary must read the recent count only.");
            LastMinutes = (int)args![0]!;
            Interlocked.Increment(ref _calls);
            return _count(LastMinutes, (CancellationToken)args[1]!);
        }
    }

    private sealed class SqliteFixture(ServiceProvider services, SqliteConnection keeper, SqliteProxyLogRepository repository) : IAsyncDisposable
    {
        public SqliteProxyLogRepository Repository { get; } = repository;
        public static async Task<SqliteFixture> CreateAsync()
        {
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cs = $"Data Source=y11-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
            var keeper = new SqliteConnection(cs);
            try
            {
                await keeper.OpenAsync();
                return new SqliteFixture(services, keeper, new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance));
            }
            catch
            {
                await keeper.DisposeAsync();
                await services.DisposeAsync();
                throw;
            }
        }
        public async ValueTask DisposeAsync()
        {
            await keeper.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    public sealed class AlertHost(WebApplication app, HttpClient client, IMemoryCache cache) : IAsyncDisposable
    {
        public IMemoryCache Cache { get; } = cache;

        public static async Task<AlertHost> StartAsync(IProxyLogRepository repo, bool persisted)
        {
            var options = Options.Create(new DashboardOptions
            {
                LogPersistenceEnabled = persisted,
                AuthMode = DashboardAuthMode.ApiKey,
                ApiKey = "synthetic-alert-test",
                ApiKeyHeaderName = "X-Fixture-Key"
            });
            var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);
            var filterType = typeof(DashboardAuthorizationService).Assembly.GetType("Aneiang.Yarp.Dashboard.Infrastructure.Auth.DashboardAuthFilter", true)!;
            var filter = (IFilterMetadata)Activator.CreateInstance(filterType, auth, options.Value.RoutePrefix)!;
            var statistics = new LockFreeStatistics();
            for (int i = 0; i < 3; i++) statistics.RecordRequest(503, 100, 0, 0);

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton(repo);
            builder.Services.AddSingleton(statistics);
            builder.Services.AddMemoryCache();
            builder.Services.AddSingleton<IDashboardLogQueryService, Logs>();
            builder.Services.AddSingleton<IDashboardClusterQueryService, Clusters>();
            builder.Services.AddSingleton<ICircuitStateStore, InMemoryCircuitStateStore>();
            builder.Services.AddMvcCore(mvc => mvc.Filters.Add(filter))
                .AddApplicationPart(typeof(OperationsAlertController).Assembly)
                .ConfigureApplicationPartManager(parts => parts.FeatureProviders.Add(new AlertControllerOnly()));
            var app = builder.Build();
            try
            {
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.ContainsKey("X-Fixture-Identified"))
                        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "fixture")], "fixture"));
                    await next();
                });
                app.MapControllers();
                await app.StartAsync();
                var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                    { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
                return new AlertHost(app, client, app.Services.GetRequiredService<IMemoryCache>());
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }

        public async Task<HttpResponseMessage> SendAsync(bool authorized = true, bool identified = false, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/operations/alert-summary");
            req.Headers.Accept.ParseAdd("application/json");
            if (authorized) req.Headers.Add("X-Fixture-Key", "synthetic-alert-test");
            if (identified) req.Headers.Add("X-Fixture-Identified", "1");
            return await client.SendAsync(req, ct);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    private sealed class AlertControllerOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in feature.Controllers.ToArray())
                if (controller.AsType() != typeof(OperationsAlertController))
                    feature.Controllers.Remove(controller);
        }
    }

    private sealed class Clusters : IDashboardClusterQueryService
    {
        public IReadOnlyList<DashboardClusterResponse> GetClusters() =>
            [new() { Destinations = [new() { Health = "Unhealthy" }, new() { Health = "Healthy" }] }];
    }

    private sealed class Logs : IDashboardLogQueryService
    {
        public ProxyLogStoreSnapshot GetLogs(int count = 100) =>
            new() { Entries = [
                new() { Timestamp = DateTime.Now, EventType = LogEventType.ProxyResponse, StatusCode = 503 },
                new() { Timestamp = DateTime.Now.AddMinutes(-6), EventType = LogEventType.ProxyResponse, StatusCode = 503 },
                new() { Timestamp = DateTime.Now, EventType = LogEventType.ProxyRequest, StatusCode = 503 }
            ] };
        public ProxyLogStoreSnapshot GetLogsPage(int page = 1, int pageSize = 100) => throw new NotSupportedException();
        public void ClearLogs() => throw new NotSupportedException();
        public Task<ProxyLogSearchResult> GetHistoryLogsAsync(ProxyLogSearchRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<ProxyLogDetailResult?> GetLogDetailAsync(long metaId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
