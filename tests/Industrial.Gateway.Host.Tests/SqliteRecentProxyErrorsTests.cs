using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class SqliteRecentProxyErrorsTests
{
    [Fact]
    public async Task Offset_wall_clock_must_not_make_an_old_error_look_recent()
    {
        await using var store = await LogStore.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var offset = TimeSpan.FromHours(14);
        await store.Repository.WriteBatchAsync(
        [
            Error(now.AddMinutes(-1).ToOffset(offset).ToString("O")),
            Error(now.AddMinutes(-7).ToOffset(offset).ToString("O"))
        ], []);

        Assert.Equal(1, await store.Repository.GetRecent5xxCountAsync(5));
    }


    [Theory]
    [InlineData("2026-12-20T07:57:03.2345000+08:00", 1)]
    [InlineData("2026-12-20T07:57:03.2344999+08:00", 0)]
    [InlineData("2026-12-20T07:57:03.2335000+08:00", 0)]
    [InlineData("2026-12-20T07:57:03.2355000+08:00", 1)]
    [InlineData("2026-12-20T13:57:03.2345000+14:00", 1)]
    [InlineData("2026-12-19T09:57:03.2345000-14:00", 1)]
    [InlineData("2026-12-19T23:57:03.2345000Z", 1)]
    [InlineData("2026-12-19T23:57:03.2344999Z", 0)]
    [InlineData("2026-12-19T23:56:03Z", 0)]
    [InlineData("2026-12-20T00:02:03.2345000Z", 1)]
    [InlineData("2026-12-20T00:02:03.2345001Z", 0)]
    [InlineData("2026-12-20T00:03:00Z", 0)]
    [InlineData("2026-12-20T00:05:00+08:00", 0)]
    [InlineData("2026-12-19T23:59:15", 1)]
    [InlineData("2026-12-19 23:57:03", 0)]
    [InlineData("2026-12-19 23:57:03.235", 1)]
    [InlineData("2026-12-20 00:01:00", 1)]
    [InlineData("2026-12-20 00:01:00Z", 1)]
    [InlineData("2026-12-20 05:31:00+05:30", 1)]
    [InlineData("2026-12-20T00:xx:00Z", 0)]
    [InlineData("2026-12-20T02:57:03.2345000+14:01", 0)]
    [InlineData("1760000000", 0)]
    public async Task Counts_only_recognized_instants_within_the_exact_utc_window(string timestamp, int expected)
    {
        await using var store = await LogStore.CreateAsync(new FrozenClock(Now));
        await store.Repository.WriteBatchAsync([Error(timestamp)], []);

        Assert.Equal(expected, await store.Repository.GetRecent5xxCountAsync(5));
    }

    [Fact]
    public async Task Recent_window_preserves_response_event_and_status_filters()
    {
        await using var store = await LogStore.CreateAsync(new FrozenClock(Now));
        const string stamp = "2026-12-20T00:00:02Z";
        await store.Repository.WriteBatchAsync(
        [
            Error(stamp),
            Error(stamp, 599),
            Error(stamp, 499),
            Error(stamp, 200),
            Error(stamp, 503, "ProxyRequest"),
            Error(stamp, 502, "WafBlocked")
        ], []);

        Assert.Equal(2, await store.Repository.GetRecent5xxCountAsync(5));
        Assert.Equal(6, (await store.Repository.SearchAsync(1, 10)).TotalCount);
    }

    [Fact]
    public async Task Window_inputs_do_not_cause_underflow_and_zero_only_includes_now()
    {
        await using var store = await LogStore.CreateAsync(new FrozenClock(Now));
        await store.Repository.WriteBatchAsync(
        [
            Error("2026-12-19T23:50:00Z"),
            Error("2026-12-20T00:02:03.2345000Z"),
            Error("2026-12-20T00:02:03.2345001Z")
        ], []);

        Assert.Equal(0, await store.Repository.GetRecent5xxCountAsync(-1));
        Assert.Equal(1, await store.Repository.GetRecent5xxCountAsync(0));
        Assert.Equal(2, await store.Repository.GetRecent5xxCountAsync(int.MaxValue));
    }

    [Fact]
    public async Task Adjacent_aggregations_and_log_search_still_use_their_original_scope()
    {
        await using var store = await LogStore.CreateAsync();
        var now = DateTime.Now;
        var recent = now.AddMinutes(-1).ToString("O");
        await store.Repository.WriteBatchAsync(
        [
            Error(recent),
            Error(recent, 200),
            Error(now.AddMinutes(-10).ToString("O"))
        ], []);

        Assert.Equal(1, await store.Repository.GetRecent5xxCountAsync(5));
        var stats = await store.Repository.GetStatsAsync(5);
        Assert.Equal(2, stats.TotalRequests);
        Assert.Equal(1, stats.ErrorCount);
        var issue = Assert.Single(await store.Repository.GetTopIssuesAsync(now.AddMinutes(-5), 10));
        Assert.Equal(2, issue.TotalCount);
        Assert.Equal(1, issue.ErrorCount);
        var bucket = Assert.Single(await store.Repository.GetTrafficDataAsync(now.AddMinutes(-5)));
        Assert.Equal(2, bucket.RequestCount);
        Assert.Equal(1, bucket.ErrorCount);
        Assert.Equal(3, (await store.Repository.SearchAsync(1, 10)).TotalCount);
    }

    private static readonly DateTimeOffset Now =
        new DateTimeOffset(2026, 12, 20, 0, 2, 3, TimeSpan.Zero).AddTicks(2_345_000);

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static ProxyLogMetaEntity Error(string timestamp, int statusCode = 500,
        string eventType = "ProxyResponse") => new()
    {
        Timestamp = timestamp, EventType = eventType, StatusCode = statusCode,
        Level = "Error", ElapsedMs = 10, RouteId = "fixture"
    };

    private sealed class LogStore(ServiceProvider services, SqliteConnection keeper, SqliteProxyLogRepository repository)
        : IAsyncDisposable
    {
        public SqliteProxyLogRepository Repository { get; } = repository;

        public static async Task<LogStore> CreateAsync(TimeProvider? clock = null)
        {
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cs = $"Data Source=y04-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            var options = Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } });
            var factory = new SqliteConnectionFactory(options, services);
            var connection = new SqliteConnection(cs);
            try
            {
                await connection.OpenAsync();
                var logger = NullLogger<SqliteProxyLogRepository>.Instance;
                var repository = clock is null
                    ? new SqliteProxyLogRepository(factory, logger)
                    : new SqliteProxyLogRepository(factory, logger, clock);
                return new LogStore(services, connection, repository);
            }
            catch
            {
                await connection.DisposeAsync();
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
}
