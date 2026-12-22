using System.Net;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Controllers;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class ProxyLogPagingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PageBeyondSupportedDataReturnsEmptyInsteadOfFirstPage(bool history)
    {
        var options = Options.Create(new DashboardOptions { EnableProxyLogging = true, LogPersistenceEnabled = true,
            LogBufferCapacity = 16, AuthMode = DashboardAuthMode.ApiKey, ApiKey = "test-page", ApiKeyHeaderName = "X-Test-Key" });
        var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);
        var store = new ProxyLogStore(16, 4, false);
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=page-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        var repo = new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance);
        for (int i = 0; i < 8; i++)
        {
            var when = DateTime.UtcNow.Date.AddMinutes(i);
            store.Add(new LogEntry { Timestamp = when, TraceId = $"r{i}" });
            await repo.WriteBatchAsync([new ProxyLogMetaEntity { Timestamp = when.ToString("O"), TraceId = $"r{i}",
                EventType = "ProxyResponse", Level = "Information" }], []);
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers(m => m.Filters.Add(new DashboardAuthFilter(auth, options.Value.RoutePrefix)))
            .AddApplicationPart(typeof(DashboardLogController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new LogOnly()))
            .AddControllersAsServices();
        var query = new DashboardLogQueryService(store, repo, options);
        builder.Services.AddSingleton(new DashboardLogController(query, null!, null!, options));
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var url = history ? "/api/logs/history" : "/api/logs";
        using var denied = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        http.DefaultRequestHeaders.Add("X-Test-Key", "test-page");
        foreach (int page in new[] { 1, 2, 3, 1073741825, int.MaxValue })
        {
            using var doc = JsonDocument.Parse(await http.GetByteArrayAsync($"{url}?page={page}&pageSize=4"));
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(8, data.GetProperty(history ? "totalCount" : "total").GetInt32());
            Assert.Equal(page, data.GetProperty("page").GetInt32());
            var values = data.GetProperty(history ? "items" : "entries").EnumerateArray().Select(x => x.GetProperty("traceId").GetString());
            Assert.Equal(page == 1 ? new[] { "r7", "r6", "r5", "r4" } : page == 2 ? new[] { "r3", "r2", "r1", "r0" } : Array.Empty<string>(), values);
        }
    }

    [Fact]
    public async Task HistoryCountsSurvivingRowsAndHonorsActiveFilters()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=count-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        var repo = new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance);
        Assert.Equal(0, (await repo.SearchAsync(1, 2)).TotalCount);
        var rows = Enumerable.Range(0, 5).Select(i => new ProxyLogMetaEntity {
            Timestamp = $"2026-12-22T00:00:0{i}Z", TraceId = $"test-{i}",
            RouteId = i % 2 == 0 ? "even" : "odd", EventType = "ProxyResponse", Level = "Information"
        });
        await repo.WriteBatchAsync(rows, []);
        await using var delete = keeper.CreateCommand();
        delete.CommandText = "DELETE FROM proxy_logs_meta WHERE TraceId = 'test-2'";
        Assert.Equal(1, await delete.ExecuteNonQueryAsync());

        var full = await repo.SearchAsync(1, 2);
        Assert.Equal(4, full.TotalCount);
        Assert.Equal(new[] { "test-4", "test-3" }, full.Items.Select(x => x.TraceId));
        var filtered = await repo.SearchAsync(1, 2, routeId: "even");
        Assert.Equal(2, filtered.TotalCount);
        Assert.Equal(new[] { "test-4", "test-0" }, filtered.Items.Select(x => x.TraceId));
        var missing = await repo.SearchAsync(1, 2, routeId: "even", keyword: "test-1");
        Assert.Equal(0, missing.TotalCount);
        Assert.Empty(missing.Items);
    }

    [Fact]
    public void WraparoundReportsPhysicalBufferAndOnlyPagesVisibleRecords()
    {
        var opts = Options.Create(new DashboardOptions { EnableProxyLogging = true, LogBufferCapacity = 17 });
        var ring = new ProxyLogStore(17, 2, false);
        var query = new DashboardLogQueryService(ring, null!, opts);
        for (var n = 0; n < 40; n++) ring.Add(new LogEntry { Message = n.ToString() });
        var tail = query.GetLogsPage(3, 8);
        Assert.Equal("23", Assert.Single(tail.Entries).Message);
        Assert.Equal(32, tail.BufferCapacity);
        Assert.Equal(32, tail.BufferSize);
        Assert.Equal(8, tail.EvictedCount);
        Assert.Equal(17, tail.Total);
        Assert.Equal(3, tail.TotalPages);
        Assert.Empty(query.GetLogsPage(4, 8).Entries);
        ring.Clear();
        Assert.Single(tail.Entries);
        Assert.Empty(query.GetLogsPage(1, 8).Entries);
    }

    private sealed class LogOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var c in feature.Controllers.ToArray())
                if (c.AsType() != typeof(DashboardLogController)) feature.Controllers.Remove(c);
        }
    }
}