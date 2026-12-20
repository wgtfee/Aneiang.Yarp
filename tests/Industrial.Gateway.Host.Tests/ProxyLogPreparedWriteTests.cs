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

public sealed class ProxyLogPreparedWriteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alternating_nulls_are_rebound_in_both_insert_variants_and_in_bodies(bool olderMetaSchema)
    {
        await using var db = await TestStore.CreateAsync();
        if (olderMetaSchema)
            await db.ExecuteAsync("""
                ALTER TABLE proxy_logs_meta DROP COLUMN Method;
                ALTER TABLE proxy_logs_meta DROP COLUMN DownstreamUrl;
                ALTER TABLE proxy_logs_meta DROP COLUMN HasResponseBody;
                """);

        var meta = Enumerable.Range(0, 7).Select(i => MakeMeta(i, i is 0 or 1 or 4)).ToArray();
        var bodies = new[]
        {
            new ProxyLogBodyEntity
            {
                BatchIndex = 1, Message = "test", RequestBody = "request", ResponseBody = "response",
                RequestHeaders = "{}", ResponseHeaders = "[]", DownstreamBody = "downstream", Exception = "fixture"
            },
            new ProxyLogBodyEntity { BatchIndex = 3 },
            new ProxyLogBodyEntity { BatchIndex = 5, ResponseBody = "different" }
        };

        await db.Repository.WriteBatchAsync(meta, bodies);

        var (rows, total) = await db.Repository.SearchAsync(1, 10);
        Assert.Equal(meta.Length, total);
        for (var i = 0; i < meta.Length; i++)
        {
            var input = meta[i];
            var stored = Assert.Single(rows, r => r.TraceId == input.TraceId);
            Assert.Equal(input.Timestamp ?? "", stored.Timestamp);
            Assert.Equal(input.EventType ?? "", stored.EventType);
            Assert.Equal(input.Level ?? "", stored.Level);
            Assert.Equal(input.RouteId, stored.RouteId);
            Assert.Equal(input.ClusterId, stored.ClusterId);
            Assert.Equal(input.UpstreamPath, stored.UpstreamPath);
            Assert.Equal(input.StatusCode, stored.StatusCode);
            Assert.Equal(input.ElapsedMs, stored.ElapsedMs);
            Assert.Equal(input.HasRequestBody, stored.HasRequestBody);
            Assert.Equal(olderMetaSchema ? null : input.Method, stored.Method);
            Assert.Equal(olderMetaSchema ? null : input.DownstreamUrl, stored.DownstreamUrl);
            Assert.Equal(olderMetaSchema ? 0 : input.HasResponseBody, stored.HasResponseBody);

            var inputBody = bodies.SingleOrDefault(body => body.BatchIndex == i);
            var storedBody = await db.Repository.GetBodyByMetaIdAsync(stored.Id);
            if (inputBody is null)
            {
                Assert.Null(storedBody);
                continue;
            }
            Assert.NotNull(storedBody);
            Assert.Equal(stored.Id, inputBody.MetaId);
            Assert.Equal(inputBody.MetaId, storedBody.MetaId);
            Assert.Equal(inputBody.Message, storedBody.Message);
            Assert.Equal(inputBody.RequestBody, storedBody.RequestBody);
            Assert.Equal(inputBody.ResponseBody, storedBody.ResponseBody);
            Assert.Equal(inputBody.RequestHeaders, storedBody.RequestHeaders);
            Assert.Equal(inputBody.ResponseHeaders, storedBody.ResponseHeaders);
            Assert.Equal(inputBody.DownstreamBody, storedBody.DownstreamBody);
            Assert.Equal(inputBody.Exception, storedBody.Exception);
        }
    }

    [Fact]
    public async Task Cancellation_mid_batch_rolls_back_and_only_commit_assigns_ids()
    {
        await using var db = await TestStore.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        var bodies = new[]
        {
            new ProxyLogBodyEntity { BatchIndex = 0, MetaId = 701, Message = "first" },
            new ProxyLogBodyEntity { BatchIndex = 1, MetaId = 702, Message = "second" }
        };
        IEnumerable<ProxyLogMetaEntity> CancelAfterFirst()
        {
            yield return MakeMeta(0, true);
            cancellation.Cancel();
            yield return MakeMeta(1, false);
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            db.Repository.WriteBatchAsync(CancelAfterFirst(), bodies, cancellation.Token));
        Assert.Equal(0L, await db.CountAsync("SELECT COUNT(*) FROM proxy_logs_meta"));
        Assert.Equal(0L, await db.CountAsync("SELECT COUNT(*) FROM proxy_logs_body"));
        Assert.Equal(new long[] { 701, 702 }, bodies.Select(body => body.MetaId));

        await db.Repository.WriteBatchAsync([MakeMeta(0, true), MakeMeta(1, false)], bodies);
        Assert.Equal(2L, await db.CountAsync("SELECT COUNT(*) FROM proxy_logs_meta"));
        Assert.Equal(2L, await db.CountAsync("SELECT COUNT(*) FROM proxy_logs_body"));
        Assert.All(bodies, body => Assert.NotInRange(body.MetaId, 701, 702));
        Assert.Equal("second", (await db.Repository.GetBodyByMetaIdAsync(bodies[1].MetaId))?.Message);
    }

    [Fact]
    public async Task Plain_write_does_not_require_an_unused_body_table()
    {
        await using var db = await TestStore.CreateAsync();
        await db.ExecuteAsync("DROP TABLE proxy_logs_body");

        await db.Repository.WriteBatchAsync([MakeMeta(0, true), MakeMeta(1, false)], []);
        Assert.Equal(2L, await db.CountAsync("SELECT COUNT(*) FROM proxy_logs_meta"));
    }

    private static ProxyLogMetaEntity MakeMeta(int i, bool fill) => new()
    {
        Timestamp = fill ? "2026-12-20T10:00:00Z" : null!, EventType = fill ? "ProxyResponse" : null!,
        Level = fill ? "Information" : null!, TraceId = $"trace-{i}", RouteId = fill ? $"route-{i}" : null,
        ClusterId = fill ? $"cluster-{i}" : null, Method = fill ? "GET" : null,
        UpstreamPath = fill ? $"/{i}" : null, DownstreamUrl = fill ? $"http://fixture/{i}" : null,
        StatusCode = 200 + i, ElapsedMs = 0.125 + i, HasRequestBody = fill ? 1 : 0, HasResponseBody = fill ? 1 : 0
    };

    private sealed class TestStore(ServiceProvider services, SqliteConnection keeper, SqliteProxyLogRepository repository)
        : IAsyncDisposable
    {
        public SqliteProxyLogRepository Repository { get; } = repository;

        public static async Task<TestStore> CreateAsync()
        {
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cs = $"Data Source=y14-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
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

        public async Task<long> CountAsync(string sql)
        {
            await using var command = keeper.CreateCommand();
            command.CommandText = sql;
            return (long)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await keeper.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
