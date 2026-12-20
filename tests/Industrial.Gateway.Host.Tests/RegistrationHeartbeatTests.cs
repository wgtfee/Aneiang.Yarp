using System.Collections.Concurrent;
using System.Net;
using Aneiang.Yarp.Extensions;
using Aneiang.Yarp.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class RegistrationHeartbeatTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(15);
    private const string Fixture = "heartbeat-fixture";
    private const string FixtureUrl = "http://127.0.0.1:1";

    [Fact]
    public async Task SlowHeartbeatsCoalesceAndConcurrentStopsUnregisterOnceAfterTheDrain()
    {
        var time = new ManualHeartbeatTime();
        var entered = new[] { Signal(), Signal() };
        var released = new[] { Signal(), Signal() };
        var events = new ConcurrentQueue<string>();
        var sends = 0;
        using var services = CreateClient(time, FixtureUrl, new Handler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                events.Enqueue("unregister");
                return Ok();
            }
            if (!IsHeartbeat(request))
                return Ok();

            var i = Interlocked.Increment(ref sends) - 1;
            events.Enqueue($"start-{i}");
            if (i < entered.Length)
            {
                entered[i].SetResult();
                await released[i].Task;
            }
            events.Enqueue($"end-{i}");
            return Ok();
        }));
        var service = FindService(services);
        try
        {
            using var startup = new CancellationTokenSource();
            await service.StartAsync(startup.Token).WaitAsync(TestDeadline);
            startup.Cancel(); // The successful startup token no longer owns heartbeat lifetime.
            Assert.Equal(0, Volatile.Read(ref sends));
            Assert.Equal(TimeSpan.FromSeconds(30), time.Interval);
            time.Tick();
            await entered[0].Task.WaitAsync(TestDeadline);
            for (var i = 0; i < 12; i++) time.Tick();
            Assert.Equal(1, Volatile.Read(ref sends));
            released[0].SetResult();
            await entered[1].Task.WaitAsync(TestDeadline); // One coalesced tick, not twelve.
            var stop1 = service.StopAsync(CancellationToken.None);
            var stop2 = service.StopAsync(CancellationToken.None);
            Assert.Same(stop1, stop2);
            Assert.False(stop1.IsCompleted);
            time.Tick();
            released[1].SetResult();
            await stop1.WaitAsync(TestDeadline);
            Assert.Equal(new[] { "start-0", "end-0", "start-1", "end-1", "unregister" }, events);
            Assert.Equal(2, Volatile.Read(ref sends));
            Assert.True(time.Disposed);
        }
        finally
        {
            foreach (var signal in released) signal.TrySetResult();
            await service.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        }
    }

    [Fact]
    public async Task ShutdownDeadlineCancelsHungHeartbeatButDoesNotUnregisterAheadOfIt()
    {
        var time = new ManualHeartbeatTime();
        var heartbeat = Signal();
        var released = Signal();
        var canceled = Signal();
        var bodyExited = Signal();
        var deletes = 0;
        using var services = CreateClient(time, FixtureUrl, new Handler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Delete)
                Interlocked.Increment(ref deletes);
            if (IsHeartbeat(request))
            {
                using var registration = cancellationToken.Register(() => canceled.TrySetResult());
                heartbeat.SetResult();
                await released.Task; // Deliberately ignore cancellation until we release it.
                bodyExited.SetResult();
            }
            return Ok();
        }));
        var service = FindService(services);
        try
        {
            await service.StartAsync(CancellationToken.None).WaitAsync(TestDeadline);
            time.Tick();
            await heartbeat.Task.WaitAsync(TestDeadline);

            using var shutdown = new CancellationTokenSource();
            var stop = service.StopAsync(shutdown.Token);
            Assert.False(stop.IsCompleted);
            Assert.False(canceled.Task.IsCompleted);
            shutdown.Cancel();
            await stop.WaitAsync(TestDeadline);
            await canceled.Task.WaitAsync(TestDeadline);
            Assert.Equal(0, Volatile.Read(ref deletes));
            await time.TimerDisposed.Task.WaitAsync(TestDeadline); // No ticks survive a hung transport.
            released.SetResult();
            await bodyExited.Task.WaitAsync(TestDeadline);
            Assert.Equal(0, Volatile.Read(ref deletes));
        }
        finally
        {
            released.TrySetResult();
            await service.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        }
    }

    [Fact]
    public async Task ShutdownDoesNotStartHeartbeatWhileStartupRegistrationIsDraining()
    {
        var time = new ManualHeartbeatTime();
        var registerStarted = Signal();
        var releaseRegistration = Signal();
        var events = new ConcurrentQueue<string>();
        using var services = CreateClient(time, FixtureUrl, new Handler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Delete)
                events.Enqueue("unregister");
            else if (IsHeartbeat(request))
                events.Enqueue("heartbeat");
            else
            {
                events.Enqueue("register-start");
                registerStarted.SetResult();
                await releaseRegistration.Task;
                events.Enqueue("register-end");
            }
            return Ok();
        }));
        var service = FindService(services);
        var start = service.StartAsync(CancellationToken.None);
        try
        {
            await registerStarted.Task.WaitAsync(TestDeadline);
            var stop = service.StopAsync(CancellationToken.None);
            Assert.False(stop.IsCompleted);
            releaseRegistration.SetResult();
            await Task.WhenAll(stop, start).WaitAsync(TestDeadline);
            Assert.Equal(new[] { "register-start", "register-end", "unregister" }, events);
            Assert.Null(time.Interval);
        }
        finally
        {
            releaseRegistration.TrySetResult();
            await service.StopAsync(CancellationToken.None).WaitAsync(TestDeadline);
        }
    }

    [Theory]
    [InlineData(null, 30)]
    [InlineData(1, 5)]
    [InlineData(3601, 3600)]
    public async Task ExistingHeartbeatIntervalsAndDisabledOptionAreUnchanged(int? configured, int expected)
    {
        var time = new ManualHeartbeatTime();
        using (var services = CreateClient(time, FixtureUrl, new Handler((_, _) => Task.FromResult(Ok())),
            options => options.HeartbeatIntervalSeconds = configured))
        {
            var service = FindService(services);
            await service.StartAsync(CancellationToken.None).WaitAsync(TestDeadline);
            try { Assert.Equal(TimeSpan.FromSeconds(expected), time.Interval); }
            finally { await service.StopAsync(CancellationToken.None).WaitAsync(TestDeadline); }
        }

        var disabledTime = new ManualHeartbeatTime();
        using var disabled = CreateClient(disabledTime, FixtureUrl, new Handler((_, _) => Task.FromResult(Ok())),
            options => options.HeartbeatEnabled = false);
        var disabledService = FindService(disabled);
        await disabledService.StartAsync(CancellationToken.None).WaitAsync(TestDeadline);
        try { Assert.Null(disabledTime.Interval); }
        finally { await disabledService.StopAsync(CancellationToken.None).WaitAsync(TestDeadline); }
    }

    [Fact]
    public async Task RealKestrelRegistrySeesHeartbeatReplyBeforeUnregistration()
    {
        var events = new ConcurrentQueue<string>();
        var entered = Signal();
        var released = Signal();
        var deleteEntered = Signal();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var registry = builder.Build();
        registry.MapPost("/api/gateway/register-route", () =>
        {
            events.Enqueue("register");
            return Results.Ok();
        });
        registry.MapPost($"/api/gateway/{Fixture}/heartbeat", async (HttpContext context) =>
        {
            events.Enqueue("heartbeat-start");
            entered.TrySetResult();
            await released.Task.WaitAsync(context.RequestAborted);
            events.Enqueue("heartbeat-reply");
            context.Response.StatusCode = StatusCodes.Status200OK;
        });
        registry.MapDelete($"/api/gateway/{Fixture}", () =>
        {
            events.Enqueue("unregister");
            deleteEntered.TrySetResult();
            return Results.Ok();
        });
        await registry.StartAsync();
        using var services = CreateClient(TimeProvider.System, registry.Urls.Single(), null,
            options => options.HeartbeatIntervalSeconds = 5);
        var service = FindService(services);
        await service.StartAsync(CancellationToken.None).WaitAsync(TestDeadline);
        Task? stop = null;
        try
        {
            await entered.Task.WaitAsync(TestDeadline);
            stop = service.StopAsync(CancellationToken.None);
            var observed = await Task.WhenAny(deleteEntered.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
            Assert.NotSame(deleteEntered.Task, observed);
            released.SetResult();
            await stop.WaitAsync(TestDeadline);
            Assert.Equal(new[] { "register", "heartbeat-start", "heartbeat-reply", "unregister" }, events);
        }
        finally
        {
            released.TrySetResult();
            await (stop ?? service.StopAsync(CancellationToken.None)).WaitAsync(TestDeadline);
        }
    }

    private static ServiceProvider CreateClient(TimeProvider time, string registryUrl, Handler? handler,
        Action<GatewayRegistrationOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<TimeProvider>(time);
        services.AddAneiangYarpClient(options =>
        {
            options.GatewayUrl = registryUrl;
            options.RouteName = Fixture;
            options.AutoResolveIp = false;
            options.DestinationAddress = FixtureUrl;
            configure?.Invoke(options);
        });
        if (handler is not null)
            services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new FixedClientFactory(handler)));
        else
            services.AddHttpClient(string.Empty).ConfigurePrimaryHttpMessageHandler(
                () => new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        return services.BuildServiceProvider();
    }

    private static IHostedService FindService(IServiceProvider provider) => provider.GetServices<IHostedService>().Single();
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("") };
    private static bool IsHeartbeat(HttpRequestMessage req) => req.RequestUri!.AbsolutePath.EndsWith("/heartbeat", StringComparison.Ordinal);

    private sealed class FixedClientFactory(Handler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class ManualHeartbeatTime : TimeProvider
    {
        private ManualTimer? _timer;
        public TimeSpan? Interval => _timer?.Interval;
        public TaskCompletionSource TimerDisposed { get; } = Signal();
        public bool Disposed => TimerDisposed.Task.IsCompleted;
        public void Tick() => _timer!.Tick();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(dueTime, period);
            return _timer = new ManualTimer(callback, state, period, TimerDisposed);
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan period, TaskCompletionSource disposed) : ITimer
        {
            public TimeSpan Interval => period;
            public void Tick()
            {
                if (!disposed.Task.IsCompleted)
                    callback(state);
            }
            public void Dispose() => disposed.TrySetResult();
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }
    }
}
