using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class StartupClusterSnapshotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Batch_preserves_provider_matching_empty_members_and_order(bool legacyCaseInsensitive)
    {
        await using var fixture = await SqliteFixture.CreateAsync(legacyCaseInsensitive);
        await fixture.Clusters.SaveClustersAsync(
        [
            new ClusterEntity { ClusterId = "LineA", ClusterUid = "uid-A" },
            new ClusterEntity { ClusterId = "linea", ClusterUid = "uid-a" },
            new ClusterEntity { ClusterId = "empty", ClusterUid = "uid-empty" }
        ]);
        await fixture.Routes.SaveRouteAsync(new RouteEntity
        {
            RouteId = "sample-route", RouteUid = "uid-route", ClusterId = "LineA", ClusterUid = "uid-A",
            MatchPath = "/sample/{**rest}"
        });
        await fixture.InsertDestinationAsync("LineA", "z", "http://z/");
        await fixture.InsertDestinationAsync("LineA", "a", "http://lower-a/");
        await fixture.InsertDestinationAsync("LineA", "A", "http://upper-A/");
        await fixture.InsertDestinationAsync(legacyCaseInsensitive ? "LINEA" : "linea", "other", "http://other/");
        await fixture.InsertDestinationAsync("not-a-cluster", "orphan", "http://orphan/");

        var legacy = new CountingLegacyRepository(fixture.Clusters);
        var oldShape = await fixture.Persister(legacy).LoadAsync(CancellationToken.None);
        Assert.Equal(1, legacy.ClusterReads);
        Assert.Equal(3, legacy.DestinationReads);

        var batch = new CountingBatchRepository(fixture.Clusters);
        var newShape = await fixture.Persister(batch).LoadAsync(CancellationToken.None);
        Assert.Equal(1, batch.SnapshotReads);
        Assert.Equal(0, batch.ClusterReads);
        Assert.Equal(0, batch.DestinationReads);
        Assert.Equal(RouteShapes(oldShape), RouteShapes(newShape));
        Assert.Equal(ClusterShapes(oldShape), ClusterShapes(newShape));

        var uppercase = Assert.Single(newShape.Clusters, c => c.Config.ClusterId == "LineA");
        Assert.Equal(legacyCaseInsensitive ? 4 : 3, uppercase.Config.Destinations!.Count);
        Assert.NotEqual(uppercase.Config.Destinations["a"].Address, uppercase.Config.Destinations["A"].Address);
        Assert.Empty(Assert.Single(newShape.Clusters, c => c.Config.ClusterId == "empty").Config.Destinations!);
        Assert.All(newShape.Clusters, cluster => Assert.DoesNotContain("orphan", cluster.Config.Destinations!.Keys));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    public async Task Startup_selects_one_snapshot_even_when_no_clusters_or_many_exist(int clusterCount)
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        var rows = Enumerable.Range(0, clusterCount)
            .Select(i => new ClusterEntity { ClusterId = $"cluster-{i:D4}", ClusterUid = $"uid-{i:D4}" }).ToArray();
        await fixture.Clusters.SaveClustersAsync(rows);
        foreach (var row in rows)
            await fixture.InsertDestinationAsync(row.ClusterId, "destination", "http://fixture/");

        var legacy = new CountingLegacyRepository(fixture.Clusters);
        var oldShape = await fixture.Persister(legacy).LoadAsync(CancellationToken.None);
        var batch = new CountingBatchRepository(fixture.Clusters);
        var newShape = await fixture.Persister(batch).LoadAsync(CancellationToken.None);

        Assert.Equal(1, legacy.ClusterReads);
        Assert.Equal(clusterCount, legacy.DestinationReads);
        Assert.Equal(1, batch.SnapshotReads);
        Assert.Equal(0, batch.ClusterReads);
        Assert.Equal(0, batch.DestinationReads);
        Assert.Equal(clusterCount, newShape.Clusters.Count);
        Assert.Equal(ClusterShapes(oldShape), ClusterShapes(newShape));
    }

    [Fact]
    public async Task Snapshot_failure_does_not_fall_back_to_an_untrusted_partial_read()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        var failure = new InvalidOperationException("Synthetic cluster snapshot read failed.");
        var batch = new CountingBatchRepository(fixture.Clusters) { SnapshotFailure = failure };
        var error = await Record.ExceptionAsync(() => fixture.Persister(batch).LoadAsync(CancellationToken.None));

        Assert.Same(failure, error);
        Assert.Equal(1, batch.SnapshotReads);
        Assert.Equal(0, batch.ClusterReads);
        Assert.Equal(0, batch.DestinationReads);
    }

    private static string[] RouteShapes(GatewayDynamicConfig config)
        => config.Routes.Select(r => $"{r.RouteUid}|{r.ClusterUid}|{r.Config.RouteId}|{r.Config.Match.Path}").ToArray();

    private static string[] ClusterShapes(GatewayDynamicConfig config)
        => config.Clusters.Select(c => $"{c.ClusterUid}|{c.Config.ClusterId}|" +
            string.Join(";", c.Config.Destinations!.Select(d => $"{d.Key}={d.Value.Address}"))).ToArray();

    private class CountingLegacyRepository(SqliteClusterRepository backend) : IClusterRepository
    {
        protected SqliteClusterRepository Backend { get; } = backend;

        public int ClusterReads { get; private set; }
        public int DestinationReads { get; private set; }

        public Task<IReadOnlyList<ClusterEntity>> GetAllClustersAsync(CancellationToken ct = default)
        {
            ClusterReads++;
            return Backend.GetAllClustersAsync(ct);
        }

        public Task<IReadOnlyList<DestinationEntity>> GetDestinationsAsync(string clusterId, CancellationToken ct = default)
        {
            DestinationReads++;
            return Backend.GetDestinationsAsync(clusterId, ct);
        }

        public Task<ClusterEntity?> GetClusterAsync(string clusterId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task SaveClusterAsync(ClusterEntity cluster, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task SaveClustersAsync(IEnumerable<ClusterEntity> clusters, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task DeleteClusterAsync(string clusterId, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task SaveDestinationsAsync(string clusterId, IEnumerable<DestinationEntity> destinations, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task DeleteDestinationsAsync(string clusterId, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    private sealed class CountingBatchRepository(SqliteClusterRepository backend)
        : CountingLegacyRepository(backend), IClusterSnapshotReader
    {
        public int SnapshotReads { get; private set; }
        public Exception? SnapshotFailure { get; init; }

        public Task<IReadOnlyList<ClusterReadSnapshot>> GetClustersWithDestinationsAsync(CancellationToken ct = default)
        {
            SnapshotReads++;
            return SnapshotFailure is null
                ? Backend.GetClustersWithDestinationsAsync(ct)
                : Task.FromException<IReadOnlyList<ClusterReadSnapshot>>(SnapshotFailure);
        }
    }

    private sealed class SqliteFixture(ServiceProvider services, SqliteConnection keeper, SqliteConnectionFactory factory)
        : IAsyncDisposable
    {
        public SqliteRouteRepository Routes { get; } = new(factory);
        public SqliteClusterRepository Clusters { get; } = new(factory);

        public static async Task<SqliteFixture> CreateAsync(bool legacyCaseInsensitive = false)
        {
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cs = $"Data Source=y10-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            var factory = new SqliteConnectionFactory(
                Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
            var connection = new SqliteConnection(cs);
            try
            {
                await connection.OpenAsync();
                if (legacyCaseInsensitive)
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = """
                        CREATE TABLE yarp_destinations (
                            destination_id TEXT NOT NULL, cluster_id TEXT COLLATE NOCASE NOT NULL,
                            address TEXT NOT NULL, host TEXT, healthy INTEGER DEFAULT 1, metadata TEXT,
                            PRIMARY KEY (cluster_id, destination_id))
                        """;
                    await command.ExecuteNonQueryAsync();
                }
                // Orphans should be ignored even if found in an older store.
                await using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA foreign_keys=OFF";
                    await command.ExecuteNonQueryAsync();
                }
                return new SqliteFixture(services, connection, factory);
            }
            catch
            {
                await connection.DisposeAsync();
                await services.DisposeAsync();
                throw;
            }
        }

        public DynamicConfigPersister Persister(IClusterRepository clusterRepository)
            => new(Routes, clusterRepository, NullLogger<DynamicConfigPersister>.Instance);

        public async Task InsertDestinationAsync(string clusterId, string destinationId, string address)
        {
            await using var command = keeper.CreateCommand();
            command.CommandText = """
                INSERT INTO yarp_destinations (destination_id, cluster_id, address) VALUES (@id,@cid,@addr)
                """;
            command.Parameters.AddWithValue("@id", destinationId);
            command.Parameters.AddWithValue("@cid", clusterId);
            command.Parameters.AddWithValue("@addr", address);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await keeper.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
