using System.Net;
using System.Reflection;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Plugin;
using Aneiang.Yarp.Dashboard.Infrastructure.State;
using Aneiang.Yarp.Dashboard.Modules.CircuitBreaker.Middleware;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class CircuitBreakerLookupTests
{
    [Fact]
    public async Task LiveSingleClusterPolicyGatesOrdinaryRequestsAndKeepsItsFailureResponseAndIdentity()
    {
        await using var fixture = await Loopback.CreateAsync();

        await fixture.AssertForwardedAsync("/sample"); // No cluster policy by default.
        Assert.Empty(fixture.Circuits.GetAll());

        await fixture.SetPolicyAsync(new CircuitBreakerConfig { Enabled = false });
        await fixture.AssertForwardedAsync("/sample");
        Assert.Empty(fixture.Circuits.GetAll());

        await fixture.SetPolicyAsync(new CircuitBreakerConfig { FailureThreshold = 1, FailureStatusCodes = [418] });
        await fixture.AssertForwardedAsync("/apigateway/sample"); // Dashboard path bypass.
        fixture.Plugin.Enabled = false;
        await fixture.AssertForwardedAsync("/sample");
        fixture.Plugin.Enabled = true;
        Assert.Empty(fixture.Circuits.GetAll());

        await fixture.AssertForwardedAsync("/sample"); // Configured upstream 418 opens the circuit.
        var state = Assert.Single(fixture.Circuits.GetAll());
        var currentCluster = Assert.Single(fixture.Config.GetDynamicConfig()!.Clusters);
        Assert.True(StringComparer.OrdinalIgnoreCase.Equals("loopback", currentCluster.Config.ClusterId));
        Assert.Equal(currentCluster.ClusterUid, state.Value.ClusterUid);
        Assert.Equal(CircuitStatus.Open, state.Value.Status);

        var before = fixture.UpstreamCalls;
        using (var response = await fixture.SendAsync("/sample"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("ServiceUnavailable", body.RootElement.GetProperty("error").GetString());
            Assert.Contains("Circuit breaker open", body.RootElement.GetProperty("message").GetString());
            Assert.Equal(before, fixture.UpstreamCalls);
        }

        await fixture.SetPolicyAsync(new CircuitBreakerConfig { Enabled = false });
        await fixture.AssertForwardedAsync("/sample");
        await fixture.SetPolicyAsync(null);
        await fixture.AssertForwardedAsync("/sample");

        // Existing state resumes when the same live cluster is re-enabled, not a parallel key.
        await fixture.SetPolicyAsync(new CircuitBreakerConfig { FailureThreshold = 1, FailureStatusCodes = [418] });
        before = fixture.UpstreamCalls;
        using var resumed = await fixture.SendAsync("/sample");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resumed.StatusCode);
        Assert.Equal(before, fixture.UpstreamCalls);
        Assert.Same(state.Value, Assert.Single(fixture.Circuits.GetAll()).Value);
    }

    [Fact]
    public async Task OnlyOneLiveConfigReadWhenEligibleAndNoneWhenExplicitlyBypassed()
    {
        await using var fixture = await Loopback.CreateAsync();
        await fixture.AssertForwardedAsync("/apigateway/sample");
        Assert.Equal(0, fixture.ReadProbe.Reads);
        fixture.Plugin.Enabled = false;
        await fixture.AssertForwardedAsync("/sample");
        Assert.Equal(0, fixture.ReadProbe.Reads);
        fixture.Plugin.Enabled = true;

        await AssertOneLookupAsync(null);
        await AssertOneLookupAsync(new CircuitBreakerConfig { Enabled = false });
        await AssertOneLookupAsync(new CircuitBreakerConfig());
        Assert.Equal(5, Assert.Single(fixture.Circuits.GetAll()).Value.FailureThreshold);

        async Task AssertOneLookupAsync(CircuitBreakerConfig? policy)
        {
            await fixture.SetPolicyAsync(policy);
            var before = fixture.ReadProbe.Reads;
            await fixture.AssertForwardedAsync("/sample");
            Assert.Equal(1, fixture.ReadProbe.Reads - before);
        }
    }

    public class ConfigReadProbe : DispatchProxy
    {
        private IDynamicYarpConfigService _target = null!;
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);

        public static IDynamicYarpConfigService Wrap(IDynamicYarpConfigService target, out ConfigReadProbe probe)
        {
            var proxy = Create<IDynamicYarpConfigService, ConfigReadProbe>();
            probe = (ConfigReadProbe)(object)proxy;
            probe._target = target;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IDynamicYarpConfigService.GetDynamicConfig))
                throw new InvalidOperationException("This test records only the middleware's live config reads.");
            Interlocked.Increment(ref _reads);
            return _target.GetDynamicConfig();
        }
    }

    private sealed class TogglePlugin : IGatewayPluginManager
    {
        public volatile bool Enabled = true;
        public IReadOnlyList<IGatewayPlugin> GetAllPlugins() => [];
        public IGatewayPlugin? GetPlugin(string pluginId) => null;
        public bool IsPluginEnabled(string pluginId) => pluginId == "circuit-breaker" && Enabled;
        public void SetPluginEnabled(string pluginId, bool enabled) => throw new NotSupportedException();
        public void SaveState() => throw new NotSupportedException();
    }

    private sealed class Loopback : IAsyncDisposable
    {
        private WebApplication? _upstream;
        private WebApplication? _gateway;
        private SqliteConnection? _keeper;
        private ServiceProvider? _storageServices;
        private int _upstreamCalls;
        private int _requests;
        private int _completedRequests;
        public int UpstreamCalls => Volatile.Read(ref _upstreamCalls);
        private HttpClient Client { get; set; } = null!;
        public DynamicYarpConfigService Config { get; private set; } = null!;
        public ConfigReadProbe ReadProbe { get; private set; } = null!;
        public InMemoryCircuitStateStore Circuits { get; } = new();
        public TogglePlugin Plugin { get; } = new();

        public static async Task<Loopback> CreateAsync()
        {
            var fixture = new Loopback();
            try
            {
                var upstream = fixture._upstream = LocalBuilder().Build();
                upstream.MapGet("/{**path}", (HttpContext context) =>
                {
                    Interlocked.Increment(ref fixture._upstreamCalls);
                    context.Response.StatusCode = 418;
                    return context.Response.WriteAsync("upstream fixture");
                });
                await upstream.StartAsync();

                var provider = new AneiangProxyConfigProvider(
                    [new RouteConfig { RouteId = "fixture", ClusterId = "LOOPBACK", Match = new() { Path = "/{**path}" } }],
                    [new ClusterConfig
                    {
                        ClusterId = "loopback",
                        Destinations = new Dictionary<string, DestinationConfig>
                        { ["target"] = new() { Address = upstream.Urls.Single() } }
                    }]);

                fixture._storageServices = new ServiceCollection().AddLogging().BuildServiceProvider();
                var cs = $"Data Source=y07-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
                fixture._keeper = new SqliteConnection(cs);
                await fixture._keeper.OpenAsync();
                var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions
                    { Sqlite = new() { ConnectionString = cs } }), fixture._storageServices);
                fixture.Config = new DynamicYarpConfigService(provider, new SqliteRouteRepository(factory),
                    new SqliteClusterRepository(factory),
                    new ConfigChangeAuditLog(new SqliteAuditLogRepository(factory), NullLogger<ConfigChangeAuditLog>.Instance),
                    NullLoggerFactory.Instance);

                var builder = LocalBuilder();
                builder.Services.AddReverseProxy();
                builder.Services.AddSingleton<IProxyConfigProvider>(provider);
                builder.Services.AddSingleton<IHostedService>(fixture.Config);
                var observedConfig = ConfigReadProbe.Wrap(fixture.Config, out var probe);
                fixture.ReadProbe = probe;
                builder.Services.AddSingleton(observedConfig);
                builder.Services.AddSingleton<IGatewayPluginManager>(fixture.Plugin);
                builder.Services.AddSingleton<ICircuitStateStore>(fixture.Circuits);
                var gateway = fixture._gateway = builder.Build();
                gateway.MapReverseProxy(pipeline =>
                {
                    pipeline.Use(next => async context =>
                    {
                        try { await next(context); }
                        finally { Interlocked.Increment(ref fixture._completedRequests); }
                    });
                    pipeline.UseMiddleware<CircuitBreakerMiddleware>(
                        Options.Create(new CircuitBreakerOptions()), Options.Create(new DashboardOptions()));
                });
                await gateway.StartAsync();

                fixture.Client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                {
                    BaseAddress = new Uri(gateway.Urls.Single()), Timeout = TimeSpan.FromSeconds(10)
                };
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task SetPolicyAsync(CircuitBreakerConfig? config) =>
            Assert.True(await Config.UpdateClusterCircuitBreakerAsync("LOOPBACK", config));

        public async Task<HttpResponseMessage> SendAsync(string path)
        {
            var expected = Interlocked.Increment(ref _requests);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = await Client.GetAsync(path, deadline.Token);
            try
            {
                // The reverse proxy can finish after the client reads the response.
                while (Volatile.Read(ref _completedRequests) < expected)
                    await Task.Delay(10, deadline.Token);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }

        public async Task AssertForwardedAsync(string path)
        {
            var before = UpstreamCalls;
            using var response = await SendAsync(path);
            Assert.Equal((HttpStatusCode)418, response.StatusCode);
            Assert.Equal("upstream fixture", await response.Content.ReadAsStringAsync());
            Assert.Equal(before + 1, UpstreamCalls);
        }

        public async ValueTask DisposeAsync()
        {
            Client?.Dispose();
            if (_gateway is not null) await _gateway.DisposeAsync();
            if (_upstream is not null) await _upstream.DisposeAsync();
            if (_keeper is not null) await _keeper.DisposeAsync();
            if (_storageServices is not null) await _storageServices.DisposeAsync();
        }
    }

    private static WebApplicationBuilder LocalBuilder()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return builder;
    }
}
