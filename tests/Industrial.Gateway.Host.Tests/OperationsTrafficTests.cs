using System.Net;
using System.Reflection;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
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
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class OperationsTrafficTests
{
    private static LogEntry Row(DateTime when, int? status, LogEventType type = LogEventType.ProxyResponse) =>
        new() { Timestamp = when, EventType = type, StatusCode = status };

    [Fact]
    public void BucketsMatchOriginalRangeScanAtEveryMinuteSettingAndEdge()
    {
        var end = new DateTime(2026, 1, 1, 0, 13, 59).AddTicks(123);
        for (int minutes = 1; minutes <= 60; minutes++)
        {
            var width = TimeSpan.FromMinutes(Math.Max(1, minutes / 30));
            var start = end.AddMinutes(-minutes);
            List<LogEntry> rows = [Row(DateTime.MinValue, 500), Row(DateTime.MaxValue, 500)];
            for (var t = start; t <= end + width; t += width)
                rows.AddRange([Row(t.AddTicks(-1), null), Row(t, 399), Row(t, 400),
                    Row(t.AddTicks(1), 503), Row(t, 500, LogEventType.ProxyRequest)]);
            rows.Reverse();
            var actual = OperationsPerformanceController.BucketTraffic(rows, minutes, 2.5, end);
            var times = new List<DateTime>();
            for (var t = start; t <= end; t += width) times.Add(t);
            Assert.Equal(times.Select(t => t.ToString("HH:mm")), actual.Labels);
            Assert.Equal(times.Select(t => rows.Count(e => e.EventType == LogEventType.ProxyResponse &&
                e.Timestamp >= t && e.Timestamp < t + width)), actual.Qps);
            Assert.Equal(times.Select(t => rows.Count(e => e.EventType == LogEventType.ProxyResponse &&
                e.Timestamp >= t && e.Timestamp < t + width && e.StatusCode >= 400)), actual.Errors);
            Assert.Equal(2.5, actual.CurrentQps);
            Assert.Equal(minutes, actual.TimeRange);
        }
    }

    [Fact]
    public void NoResponsesAndNoResponsesInRangeRemainDistinct()
    {
        var end = DateTime.Now;
        var empty = OperationsPerformanceController.BucketTraffic([Row(end, 500, LogEventType.ProxyRequest)], 15, 1, end);
        Assert.Empty(empty.Qps);
        Assert.Empty(empty.Labels);
        Assert.Empty(empty.Errors);
        var outside = OperationsPerformanceController.BucketTraffic([Row(end.AddHours(-1), 500)], 15, 1, end);
        Assert.Equal(16, outside.Labels.Count);
        Assert.Equal(Enumerable.Repeat(0, 16), outside.Qps);
        Assert.Equal(outside.Qps, outside.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApiPreservesFallbackCacheClampingAndCounts(bool failedStorage)
    {
        var logs = Logs.Create(out var logProbe);
        var repo = Repo.Create((_, _) => throw new InvalidOperationException("fixture"), out var repoProbe);
        await using var host = await Host.Start(repo, logs, failedStorage);
        using var denied = await host.Client.GetAsync("/api/operations/traffic?minutes=120");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(0, repoProbe.Calls);
        Assert.Equal(0, logProbe.Calls);
        host.Client.DefaultRequestHeaders.Add("X-Test-Key", "synthetic-traffic");
        using var response = await host.Client.GetAsync("/api/operations/traffic?minutes=120");
        var bytes = await response.EnsureSuccessStatusCode().Content.ReadAsByteArrayAsync();
        using var body = JsonDocument.Parse(bytes);
        Assert.Equal(200, body.RootElement.GetProperty("code").GetInt32());
        var d = body.RootElement.GetProperty("data");
        Assert.Equal(new[] { "labels", "qps", "errors", "currentQps", "timeRange" }, d.EnumerateObject().Select(x => x.Name));
        Assert.Equal(60, d.GetProperty("timeRange").GetInt32());
        Assert.Equal(31, d.GetProperty("labels").GetArrayLength());
        Assert.Equal(2, d.GetProperty("qps").EnumerateArray().Sum(x => x.GetInt32()));
        Assert.Equal(1, d.GetProperty("errors").EnumerateArray().Sum(x => x.GetInt32()));
        Assert.Equal(bytes, await host.Client.GetByteArrayAsync("/api/operations/traffic?minutes=60"));
        Assert.Equal(failedStorage ? 1 : 0, repoProbe.Calls);
        Assert.Equal(1, logProbe.Calls);
    }

    [Fact]
    public async Task CancelledStorageWaitDoesNotFallbackOrPublishAndNextCallReadsSqlite()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=traffic-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        var db = new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance);
        await db.WriteBatchAsync([new ProxyLogMetaEntity { Timestamp = DateTime.Now.ToString("O"),
            EventType = "ProxyResponse", Level = "Warning", StatusCode = 503 }], []);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int first = 1;
        var repository = Repo.Create(async (start, ct) =>
        {
            if (Interlocked.Exchange(ref first, 0) == 1)
            {
                entered.SetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
                finally { abandoned.SetResult(); }
            }
            return await db.GetTrafficDataAsync(start, ct);
        }, out var probe);
        var logs = Logs.Create(out var logProbe);
        await using var host = await Host.Start(repository, logs, true);
        host.Client.DefaultRequestHeaders.Add("X-Test-Key", "synthetic-traffic");
        using var stop = new CancellationTokenSource();
        var slow = host.Client.GetAsync("/api/operations/traffic", stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(4));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow);
        await abandoned.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.False(host.App.Services.GetRequiredService<IMemoryCache>().TryGetValue("ops:traffic:15", out _));
        using var doc = JsonDocument.Parse(await host.Client.GetByteArrayAsync("/api/operations/traffic"));
        var d = doc.RootElement.GetProperty("data");
        Assert.Equal(new[] { 1 }, d.GetProperty("qps").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(new[] { 1 }, d.GetProperty("errors").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(0, logProbe.Calls);
        Assert.Equal(2, probe.Calls);
    }

    public class Repo : DispatchProxy
    {
        private Func<DateTime, CancellationToken, Task<List<ProxyLogTrafficBucket>>> _read = null!;
        public int Calls;
        public static IProxyLogRepository Create(Func<DateTime, CancellationToken, Task<List<ProxyLogTrafficBucket>>> read, out Repo probe)
        {
            var repo = Create<IProxyLogRepository, Repo>();
            probe = (Repo)(object)repo;
            probe._read = read;
            return repo;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IProxyLogRepository.GetTrafficDataAsync)) throw new NotSupportedException();
            Interlocked.Increment(ref Calls);
            return _read((DateTime)args![0]!, (CancellationToken)args[1]!);
        }
    }

    public class Logs : DispatchProxy
    {
        public int Calls;
        public static IDashboardLogQueryService Create(out Logs probe)
        {
            var logs = Create<IDashboardLogQueryService, Logs>();
            probe = (Logs)(object)logs;
            return logs;
        }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IDashboardLogQueryService.GetLogs)) throw new NotSupportedException();
            Interlocked.Increment(ref Calls);
            var now = DateTime.Now.AddSeconds(-20);
            return new ProxyLogStoreSnapshot { Entries = [Row(now, 200), Row(now, 500), Row(now, 501, LogEventType.ProxyRequest)] };
        }
    }

    private sealed record Host(WebApplication App, HttpClient Client) : IAsyncDisposable
    {
        public static async Task<Host> Start(IProxyLogRepository repo, IDashboardLogQueryService logs, bool persisted)
        {
            var options = Options.Create(new DashboardOptions { LogPersistenceEnabled = persisted,
                AuthMode = DashboardAuthMode.ApiKey, ApiKey = "synthetic-traffic", ApiKeyHeaderName = "X-Test-Key" });
            var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton(repo);
            builder.Services.AddSingleton(logs);
            builder.Services.AddSingleton(new ProxyTrafficMetrics());
            builder.Services.AddMemoryCache();
            builder.Services.AddMvcCore(m => m.Filters.Add(new DashboardAuthFilter(auth, options.Value.RoutePrefix)))
                .AddApplicationPart(typeof(OperationsPerformanceController).Assembly)
                .ConfigureApplicationPartManager(p => p.FeatureProviders.Add(new TrafficOnly()));
            var app = builder.Build();
            try
            {
                app.MapControllers();
                await app.StartAsync();
                var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
                client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                return new Host(app, client);
            }
            catch { await app.DisposeAsync(); throw; }
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await App.DisposeAsync(); }
    }

    private sealed class TrafficOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var info in feature.Controllers.ToArray())
                if (info.AsType() != typeof(OperationsPerformanceController)) feature.Controllers.Remove(info);
        }
    }
}
