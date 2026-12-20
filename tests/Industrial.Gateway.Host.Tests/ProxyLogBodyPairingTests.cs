using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class ProxyLogBodyPairingTests
{
    [Theory]
    [InlineData(".M.R.S.E.")] // Sparse bodies, including rows with HasRequestBody=HasResponseBody=0.
    [InlineData("MRSE")]
    [InlineData("....")]
    public async Task NewBatchKeepsEachDetailWithItsOwnRequest(string layout)
    {
        using var db = new Database();
        await db.Writer.WriteBatchAsync([Entry(0, 'M', "earlier")]);
        var entries = layout.Select((kind, i) => Entry(i, kind, "new")).ToArray();
        await db.Writer.WriteBatchAsync(entries);
        var (metas, total) = await db.Repo.SearchAsync(1, 100);
        Assert.Equal(layout.Length + 1, total);
        Assert.Equal(total, db.Writer.WrittenCount);
        foreach (var meta in metas)
        {
            var entry = meta.TraceId == "earlier-0" ? Entry(0, 'M', "earlier") :
                Assert.Single(entries, x => x.TraceId == meta.TraceId);
            var body = await db.Repo.GetBodyByMetaIdAsync(meta.Id);
            if (entry.Message == null && entry.RequestBody == null &&
                entry.ResponseBody == null && entry.Exception == null)
            {
                Assert.Null(body);
                continue;
            }
            Assert.NotNull(body);
            Assert.Equal(meta.Id, body.MetaId);
            Assert.Equal(entry.Message, body.Message);
            Assert.Equal(entry.RequestBody, body.RequestBody);
            Assert.Equal(entry.ResponseBody, body.ResponseBody);
            Assert.Equal(entry.Exception, body.Exception);
        }
    }

    [Fact]
    public async Task FailureOnLaterBodyRollsBackAllNewMetadataAndBodies()
    {
        using var db = new Database();
        await db.Writer.WriteBatchAsync([Entry(0, 'M', "earlier")]);
        using (var conn = db.Factory.CreateConnection())
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE UNIQUE INDEX fixture_unique_detail ON proxy_logs_body(Message)";
            cmd.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<SqliteException>(() => db.Writer.WriteBatchAsync(
            [Entry(0, '.', "fresh"), Entry(1, 'M', "fresh"), Entry(0, 'M', "earlier")]));
        var (metas, total) = await db.Repo.SearchAsync(1, 100);
        Assert.Equal(1, total);
        Assert.Equal(1, db.Writer.WrittenCount);
        var meta = Assert.Single(metas);
        Assert.Equal("earlier-0", meta.TraceId);
        Assert.Equal("M:earlier-0", (await db.Repo.GetBodyByMetaIdAsync(meta.Id))?.Message);
        using var verify = db.Factory.CreateConnection();
        verify.Open();
        using var count = verify.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM proxy_logs_body";
        Assert.Equal(1L, (long)count.ExecuteScalar()!);
    }

    [Fact]
    public async Task DirectLegacyDenseAndEmptyBodySequencesStillWork()
    {
        using var db = new Database();
        var a = new ProxyLogBodyEntity { Message = "one" };
        var b = new ProxyLogBodyEntity { RequestBody = "two" };
        await db.Repo.WriteBatchAsync([new(), new()], [a, b]);
        await db.Repo.WriteBatchAsync([new(), new()], []);
        var (metas, total) = await db.Repo.SearchAsync(1, 10);
        Assert.Equal(4, total);
        Assert.NotEqual(a.MetaId, b.MetaId);
        Assert.Equal("one", (await db.Repo.GetBodyByMetaIdAsync(a.MetaId))?.Message);
        Assert.Equal("two", (await db.Repo.GetBodyByMetaIdAsync(b.MetaId))?.RequestBody);
        foreach (var m in metas.Where(m => m.Id != a.MetaId && m.Id != b.MetaId))
            Assert.Null(await db.Repo.GetBodyByMetaIdAsync(m.Id));
    }

    [Fact]
    public async Task AmbiguousDirectLegacySparseBatchRefusesWithoutPartialCommit()
    {
        using var db = new Database();
        var body = new ProxyLogBodyEntity { Message = "not attributable" };
        await Assert.ThrowsAsync<ArgumentException>(() => db.Repo.WriteBatchAsync([new(), new()], [body]));
        Assert.Equal(0, (await db.Repo.SearchAsync(1, 10)).TotalCount);
        Assert.Equal(0, body.MetaId);
    }

    [Theory]
    [InlineData("mixed")]
    [InlineData("negative")]
    [InlineData("duplicate")]
    [InlineData("backward")]
    [InlineData("outside")]
    public async Task MalformedPositionsCannotCommitPartialBatch(string scenario)
    {
        using var db = new Database();
        int?[] positions = scenario switch
        {
            "mixed" => [0, null], "negative" => [-1], "duplicate" => [0, 0],
            "backward" => [1, 0], "outside" => [0, 2], _ => throw new ArgumentException()
        };
        var bodies = positions.Select(i => new ProxyLogBodyEntity { BatchIndex = i, Message = "fixture" }).ToArray();
        await Assert.ThrowsAsync<ArgumentException>(() => db.Repo.WriteBatchAsync([new(), new()], bodies));
        Assert.Equal(0, (await db.Repo.SearchAsync(1, 10)).TotalCount);
        Assert.All(bodies, body => Assert.Equal(0, body.MetaId));
    }


    private static LogEntry Entry(int i, char kind, string prefix)
    {
        var id = $"{prefix}-{i}";
        return new LogEntry { TraceId = id, Timestamp = DateTime.UnixEpoch.AddSeconds(i),
            Message = kind == 'M' ? $"M:{id}" : null, RequestBody = kind == 'R' ? $"R:{id}" : null,
            ResponseBody = kind == 'S' ? $"S:{id}" : null, Exception = kind == 'E' ? $"E:{id}" : null };
    }

    private sealed class Database : IDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
        private readonly SqliteConnection _anchor;
        public SqliteConnectionFactory Factory { get; }
        public SqliteProxyLogRepository Repo { get; }
        public SqliteProxyLogWriter Writer { get; }
        public Database()
        {
            var cs = $"Data Source=logpair-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            Factory = new SqliteConnectionFactory(Options.Create(new StorageOptions
                { Sqlite = new SqliteStorageOptions { ConnectionString = cs } }), _services);
            _anchor = new SqliteConnection(cs);
            _anchor.Open();
            Repo = new SqliteProxyLogRepository(Factory, NullLogger<SqliteProxyLogRepository>.Instance);
            Writer = new SqliteProxyLogWriter(Repo, NullLogger<SqliteProxyLogWriter>.Instance);
        }
        public void Dispose() { _anchor.Dispose(); _services.Dispose(); }
    }
}
