using System.Collections.Concurrent;
using System.Reflection;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class DynamicConfigStartupTests
{
    [Theory]
    [InlineData(nameof(IRouteRepository.GetAllRoutesAsync))]
    [InlineData(nameof(IClusterRepository.GetAllClustersAsync))]
    [InlineData(nameof(IClusterRepository.GetDestinationsAsync))]
    public async Task Incomplete_snapshot_prevents_host_start_without_reconciling_storage(string failingRead)
    {
        await using var store = await ConfigStore.CreateAsync();
        await store.SeedAsync();

        var failure = new IOException("Injected one-time startup storage read failure.");
        var writes = new ConcurrentQueue<string>();
        var failOnce = 0;
        object? BeforeInvocation(MethodInfo method)
        {
            if (method.Name == failingRead && Interlocked.Increment(ref failOnce) == 1)
                throw failure;
            if (method.Name.StartsWith("Save", StringComparison.Ordinal) ||
                method.Name.StartsWith("Delete", StringComparison.Ordinal))
                writes.Enqueue(method.Name);
            return null;
        }

        var provider = CreateProvider();
        var originalSnapshot = provider.GetConfig();
        using (var host = CreateHost(store, provider,
            RepositoryProbe<IRouteRepository>.Wrap(store.Routes, BeforeInvocation),
            RepositoryProbe<IClusterRepository>.Wrap(store.Clusters, BeforeInvocation)))
        {
            var error = await Record.ExceptionAsync(() => host.StartAsync());
            Assert.Empty(writes);
            Assert.Same(failure, error);
            Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>()
                .ApplicationStarted.IsCancellationRequested);
            Assert.Same(originalSnapshot, provider.GetConfig());
        }

        await AssertSeedSurvivedAsync(store);
        Assert.NotNull(await store.Routes.GetRouteAsync("stale-static"));

        // An ordinary restart after storage recovers can reconcile and publish normally.
        var recovered = CreateProvider();
        using var restarted = CreateHost(store, recovered, store.Routes, store.Clusters);
        await restarted.StartAsync();
        Assert.True(restarted.Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStarted.IsCancellationRequested);
        Assert.Equal(new[] { "configured-route", "saved-route" },
            recovered.GetConfig().Routes.Select(route => route.RouteId).OrderBy(id => id, StringComparer.Ordinal));
        Assert.Null(await store.Routes.GetRouteAsync("stale-static"));
        await AssertSeedSurvivedAsync(store);
        await restarted.StopAsync();
    }

    [Fact]
    public async Task Genuinely_empty_storage_can_start_and_persist_static_routes()
    {
        await using var store = await ConfigStore.CreateAsync();
        var provider = CreateProvider();
        var original = provider.GetConfig();
        using var host = CreateHost(store, provider, store.Routes, store.Clusters);

        await host.StartAsync();

        Assert.True(host.Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStarted.IsCancellationRequested);
        Assert.NotSame(original, provider.GetConfig());
        Assert.Equal("configured-route", Assert.Single(provider.GetConfig().Routes).RouteId);
        Assert.Equal("config", (await store.Routes.GetRouteAsync("configured-route"))?.Source);
        Assert.Equal("configured-target",
            Assert.Single(await store.Clusters.GetDestinationsAsync("configured-cluster")).DestinationId);
        await host.StopAsync();
    }

    [Fact]
    public async Task Startup_cancellation_after_storage_read_does_not_persist_or_signal_started()
    {
        await using var store = await ConfigStore.CreateAsync();
        await store.SeedAsync();
        using var startup = new CancellationTokenSource();
        var clusters = RepositoryProbe<IClusterRepository>.Wrap(store.Clusters, (method) =>
        {
            if (method.Name == nameof(IClusterRepository.GetDestinationsAsync))
                startup.Cancel();
            return null;
        });
        var provider = CreateProvider();
        var original = provider.GetConfig();
        using var host = CreateHost(store, provider, store.Routes, clusters);

        var error = await Record.ExceptionAsync(() => host.StartAsync(startup.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.False(host.Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStarted.IsCancellationRequested);
        Assert.Same(original, provider.GetConfig());
        Assert.Null(await store.Routes.GetRouteAsync("configured-route"));
        await AssertSeedSurvivedAsync(store);
    }

    private static async Task AssertSeedSurvivedAsync(ConfigStore store)
    {
        var route = await store.Routes.GetRouteAsync("saved-route");
        Assert.NotNull(route);
        Assert.Equal("saved-route-uid", route.RouteUid);
        Assert.Equal("/saved/{**rest}", route.MatchPath);
        var cluster = await store.Clusters.GetClusterAsync("saved-cluster");
        Assert.NotNull(cluster);
        Assert.Equal("saved-cluster-uid", cluster.ClusterUid);
        Assert.Equal("http://127.0.0.1:10242/",
            Assert.Single(await store.Clusters.GetDestinationsAsync("saved-cluster")).Address);
    }

    private static AneiangProxyConfigProvider CreateProvider() => new(
        [new RouteConfig
        {
            RouteId = "configured-route", ClusterId = "configured-cluster",
            Match = new RouteMatch { Path = "/configured/{**rest}" }
        }],
        [new ClusterConfig
        {
            ClusterId = "configured-cluster",
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["configured-target"] = new() { Address = "http://127.0.0.1:10243/" }
            }
        }]);

    private static IHost CreateHost(ConfigStore store, AneiangProxyConfigProvider provider,
        IRouteRepository routes, IClusterRepository clusters)
    {
        var builder = new HostBuilder().ConfigureLogging(logging => logging.ClearProviders());
        builder.ConfigureServices(services =>
        {
            var audit = new ConfigChangeAuditLog(new SqliteAuditLogRepository(store.Factory),
                NullLogger<ConfigChangeAuditLog>.Instance);
            services.AddHostedService(_ => new DynamicYarpConfigService(
                provider, routes, clusters, audit, NullLoggerFactory.Instance));
        });
        return builder.Build();
    }

    public class RepositoryProbe<T> : DispatchProxy where T : class
    {
        private T _target = null!;
        private Func<MethodInfo, object?> _beforeInvocation = null!;

        public static T Wrap(T target, Func<MethodInfo, object?> beforeInvocation)
        {
            var proxy = Create<T, RepositoryProbe<T>>();
            var probe = (RepositoryProbe<T>)(object)proxy;
            probe._target = target;
            probe._beforeInvocation = beforeInvocation;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            _beforeInvocation(targetMethod);
            return targetMethod.Invoke(_target, args);
        }
    }

    private sealed class ConfigStore(ServiceProvider services, SqliteConnection keeper, SqliteConnectionFactory factory)
        : IAsyncDisposable
    {
        public SqliteConnectionFactory Factory { get; } = factory;
        public SqliteRouteRepository Routes { get; } = new(factory);
        public SqliteClusterRepository Clusters { get; } = new(factory);

        public static async Task<ConfigStore> CreateAsync()
        {
            var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var cs = $"Data Source=y01-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            var factory = new SqliteConnectionFactory(
                Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
            var connection = new SqliteConnection(cs);
            try
            {
                await connection.OpenAsync(); // Retain the named in-memory database across repository connections.
                return new ConfigStore(services, connection, factory);
            }
            catch
            {
                await connection.DisposeAsync();
                await services.DisposeAsync();
                throw;
            }
        }

        public async Task SeedAsync()
        {
            await Clusters.SaveClusterAsync(new ClusterEntity
                { ClusterId = "saved-cluster", ClusterUid = "saved-cluster-uid" });
            await Clusters.SaveDestinationsAsync("saved-cluster",
                [new DestinationEntity
                {
                    ClusterId = "saved-cluster", DestinationId = "saved-target",
                    Address = "http://127.0.0.1:10242/"
                }]);
            await Routes.SaveRouteAsync(new RouteEntity
            {
                RouteId = "saved-route", RouteUid = "saved-route-uid", ClusterId = "saved-cluster",
                ClusterUid = "saved-cluster-uid", MatchPath = "/saved/{**rest}", Source = "dashboard"
            });
            await Routes.SaveRouteAsync(new RouteEntity
            {
                RouteId = "stale-static", ClusterId = "saved-cluster", MatchPath = "/old", Source = "config"
            });
        }

        public async ValueTask DisposeAsync()
        {
            await keeper.DisposeAsync();
            await services.DisposeAsync();
        }
    }
}
