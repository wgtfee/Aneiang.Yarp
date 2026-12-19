using System.Net;
using System.Reflection;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Plugin;
using Aneiang.Yarp.Dashboard.Infrastructure.State;
using Aneiang.Yarp.Dashboard.Modules.Retry.Middleware;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IO;
using Xunit;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Model;

namespace Industrial.Gateway.Host.Tests;

public sealed class RetryPolicyReloadTests
{
    [Fact]
    public void ConcurrentFirstReadersReuseOneParsedPolicy()
    {
        var middleware = new RequestRetryMiddleware(_ => Task.CompletedTask,
            NullLogger<RequestRetryMiddleware>.Instance, Options.Create(new RetryOptions()),
            Options.Create(new DashboardOptions()), null!, new RecyclableMemoryStreamManager(),
            new InMemoryCircuitStateStore());
        var resolve = typeof(RequestRetryMiddleware).GetMethod("GetEffectiveOptions",
            BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<RouteConfig, RetryOptions>>(middleware);
        var route = new RouteConfig
        {
            RouteId = "fixture", ClusterId = "loopback",
            Metadata = new Dictionary<string, string>
            {
                ["Retry:Enabled"] = "true", ["Retry:MaxRetries"] = "2",
                ["Retry:RetryOnStatusCodes"] = "503, 502,503"
            }
        };

        var policies = new RetryOptions[64];
        Parallel.For(0, policies.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 },
            i => policies[i] = resolve(route));
        Assert.All(policies, policy => Assert.Same(policies[0], policy));
        Assert.Equal(2, policies[0].DefaultMaxRetries);
        Assert.Equal(new[] { 503, 502 }, policies[0].DefaultRetryStatusCodes);
    }

    [Fact]
    public async Task RealPublisherReloadsSameRouteWithoutRetainingThePreviousRetryPolicy()
    {
        var sourceBuilder = LocalBuilder();
        await using var source = sourceBuilder.Build();
        var calls = 0;
        source.MapGet("/readings", (HttpContext context) =>
        {
            Interlocked.Increment(ref calls);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ContentLength = 0;
            return Task.CompletedTask;
        });
        await source.StartAsync();

        var dynamicRoute = new DynamicRouteConfig
        {
            Config = new RouteConfig
            {
                RouteId = "fixture", ClusterId = "loopback", Match = new RouteMatch { Path = "/readings" }
            },
            Metadata = new Dictionary<string, string> { ["Fixture:Generation"] = "one" }
        };
        var state = new GatewayDynamicConfig
        {
            Routes = [dynamicRoute],
            Clusters = [new DynamicClusterConfig { Config = new ClusterConfig
            {
                ClusterId = "loopback",
                Destinations = new Dictionary<string, DestinationConfig> { ["local"] = new() { Address = source.Urls.Single() } }
            }}]
        };
        var provider = new AneiangProxyConfigProvider([], []);
        var publisher = new DynamicConfigPublisher(provider, NullLogger<DynamicConfigPublisher>.Instance);
        publisher.Publish(state, 1);
        var firstSnapshot = provider.GetConfig().Routes.Single();

        var proxyBuilder = LocalBuilder();
        proxyBuilder.Services.AddReverseProxy();
        proxyBuilder.Services.AddSingleton<IProxyConfigProvider>(provider);
        await using var proxy = proxyBuilder.Build();
        proxy.MapReverseProxy(pipeline =>
        {
            pipeline.Use(async (context, next) =>
            {
                var route = context.Features.Get<IReverseProxyFeature>()!.Route.Config;
                context.Response.Headers["X-Fixture-Generation"] = route.Metadata!["Fixture:Generation"];
                await next();
            });
            pipeline.UseMiddleware<RequestRetryMiddleware>(Options.Create(new RetryOptions()),
                Options.Create(new DashboardOptions()), new RetryEnabledPlugin(), new RecyclableMemoryStreamManager(),
                new InMemoryCircuitStateStore());
        });
        await proxy.StartAsync();

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(proxy.Urls.Single()), Timeout = TimeSpan.FromSeconds(10)
        };
        await AssertRoundAsync("one", expectedAttempts: 1);

        dynamicRoute.Metadata["Fixture:Generation"] = "two";
        dynamicRoute.Metadata["Retry:Enabled"] = "true";
        dynamicRoute.Metadata["Retry:MaxRetries"] = "1";
        dynamicRoute.Metadata["Retry:BackoffBaseMs"] = "0";
        dynamicRoute.Metadata["Retry:BackoffJitterMs"] = "0";
        publisher.Publish(state, 2);
        var secondSnapshot = provider.GetConfig().Routes.Single();
        Assert.NotSame(firstSnapshot, secondSnapshot);
        Assert.False(firstSnapshot.Metadata!.ContainsKey("Retry:Enabled"));
        await AssertRoundAsync("two", expectedAttempts: 2);

        dynamicRoute.Metadata["Fixture:Generation"] = "three";
        dynamicRoute.Metadata["Retry:MaxRetries"] = "0";
        publisher.Publish(state, 3);
        var thirdSnapshot = provider.GetConfig().Routes.Single();
        Assert.NotSame(secondSnapshot, thirdSnapshot);
        Assert.Equal("1", secondSnapshot.Metadata!["Retry:MaxRetries"]);
        Assert.Equal("0", thirdSnapshot.Metadata!["Retry:MaxRetries"]);
        await AssertRoundAsync("three", expectedAttempts: 1);

        async Task AssertRoundAsync(string generation, int expectedAttempts)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var before = Volatile.Read(ref calls);
                using var response = await client.GetAsync("/readings", deadline.Token);
                var current = response.Headers.TryGetValues("X-Fixture-Generation", out var values)
                    ? values.Single()
                    : string.Empty;
                if (current == generation)
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                    Assert.Equal(expectedAttempts, Volatile.Read(ref calls) - before);
                    if (expectedAttempts == 1)
                        Assert.False(response.Headers.Contains("X-Retry-Count"));
                    else
                        Assert.Equal("1", response.Headers.GetValues("X-Retry-Count").Single());
                    return;
                }
                await Task.Delay(20, deadline.Token);
            }
        }
    }

    private sealed class RetryEnabledPlugin : IGatewayPluginManager
    {
        public IReadOnlyList<IGatewayPlugin> GetAllPlugins() => [];
        public IGatewayPlugin? GetPlugin(string pluginId) => null;
        public bool IsPluginEnabled(string pluginId) => pluginId == "request-retry";
        public void SetPluginEnabled(string pluginId, bool enabled) => throw new NotSupportedException();
        public void SaveState() => throw new NotSupportedException();
    }

    private static WebApplicationBuilder LocalBuilder()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        return builder;
    }
}
