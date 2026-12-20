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

public sealed class SqliteHistoricalPercentileTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(100)]
    [InlineData(101)]
    public async Task Stats_preserve_truncating_offsets_positive_duration_and_response_filters(int positiveCount)
    {
        await using var db = await TestStore.CreateAsync();
        var now = DateTime.Now;
        var recent = now.AddMinutes(-1).ToString("O");
        var older = now.AddMinutes(-30).ToString("O");
        var ordered = Enumerable.Range(0, positiveCount).Select(i => i / 2 + 0.25).ToArray();
        var entries = ordered.Reverse().Select((elapsed, i) => Meta(recent, elapsed, $"d-{i}",
                status: (i % 5) switch { 0 => 100, 1 => 200, 2 => 399, 3 => 400, _ => 503 }))
            .Concat(
            [
                Meta(recent, 0, "zero", status: 204),
                Meta(recent, -3, "negative", status: 500),
                Meta(recent, 0, "null", status: 404),
                Meta(recent, 100001, "ignored-request", "ProxyRequest", 200),
                Meta(older, 100002, "ignored-old", status: 500)
            ]).ToArray();
        await db.Repository.WriteBatchAsync(entries, []);
        await db.ExecuteAsync("UPDATE proxy_logs_meta SET ElapsedMs = NULL WHERE TraceId = 'null'");

        var stats = await db.Repository.GetStatsAsync(5);

        var counted = entries.Where(e => e.EventType == "ProxyResponse" && e.Timestamp == recent).ToArray();
        Assert.Equal(positiveCount + 3, stats.TotalRequests);
        Assert.Equal(counted.Count(e => e.StatusCode is >= 200 and <= 399), stats.SuccessCount);
        Assert.Equal(counted.Count(e => e.StatusCode >= 400), stats.ErrorCount);
        Assert.Equal(counted.Length / 5, stats.RequestsPerMinute);
        Assert.Equal(positiveCount == 0 ? 0 : ordered.Average(), stats.AvgLatencyMs, precision: 10);
        Assert.Equal(Expected(ordered, 0.50), stats.P50LatencyMs);
        Assert.Equal(Expected(ordered, 0.90), stats.P90LatencyMs);
        Assert.Equal(Expected(ordered, 0.99), stats.P99LatencyMs);
    }

    [Fact]
    public async Task Legacy_schema_without_EventType_keeps_totals_but_no_percentiles()
    {
        await using var db = await TestStore.CreateAsync();
        await db.ExecuteAsync("""
            DROP INDEX ix_proxy_logs_meta_event;
            ALTER TABLE proxy_logs_meta DROP COLUMN EventType;
            """);
        var recent = DateTime.Now.AddMinutes(-1).ToString("O");
        await db.Repository.WriteBatchAsync(
            [Meta(recent, 10, "a"), Meta(recent, 100, "b", "ProxyRequest", 400)], []);

        var stats = await db.Repository.GetStatsAsync(5);
        Assert.Equal(2, stats.TotalRequests);
        Assert.Equal(55, stats.AvgLatencyMs);
        Assert.Equal(0, stats.P50LatencyMs);
        Assert.Equal(0, stats.P90LatencyMs);
        Assert.Equal(0, stats.P99LatencyMs);
    }

    [Fact]
    public async Task Empty_recent_scope_stays_a_successful_zero_result()
    {
        await using var db = await TestStore.CreateAsync();
        var stats = await db.Repository.GetStatsAsync(5);
        Assert.Equal(0, stats.TotalRequests);
        Assert.Equal(0, stats.SuccessCount);
        Assert.Equal(0, stats.ErrorCount);
        Assert.Equal(0, stats.RequestsPerMinute);
        Assert.Equal(0, stats.AvgLatencyMs);
        Assert.Equal(0, stats.P50LatencyMs);
        Assert.Equal(0, stats.P90LatencyMs);
        Assert.Equal(0, stats.P99LatencyMs);
    }

    private static double Expected(double[] ordered, double percentile)
        => ordered.Length == 0 ? 0 : ordered[(int)(ordered.Length * percentile)];

    private static ProxyLogMetaEntity Meta(string timestamp, double elapsed, string id,
        string eventType = "ProxyResponse", int status = 200)
        => new()
        {
            Timestamp = timestamp, ElapsedMs = elapsed, TraceId = id,
            EventType = eventType, Level = "Information", StatusCode = status
        };

    private sealed class TestStore(ServiceProvider services, SqliteConnection keeper, SqliteProxyLogRepository repository)
        : IAsyncDisposable
    {
        public SqliteProxyLogRepository Repository { get; } = repository;

        public static async Task<TestStore> CreateAsync()
        {
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cs = $"Data Source=y12-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            var factory = new SqliteConnectionFactory(
                Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
            var connection = new SqliteConnection(cs);
            try
            {
                await connection.OpenAsync();
                await using var migrated = factory.CreateConnection();
                return new TestStore(services, connection,
                    new SqliteProxyLogRepository(factory, NullLogger<SqliteProxyLogRepository>.Instance));
            }
            catch
            {
                await connection.DisposeAsync();
                await services.DisposeAsync();
                throw;
            }
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var command = keeper.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await keeper.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
