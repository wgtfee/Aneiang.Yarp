using System.Net;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Yarp;
using Aneiang.Yarp.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace Industrial.Gateway.Host.Tests;

public sealed class BuiltinResponseHeadersTests
{
    [Fact]
    public async Task Started_response_keeps_body_and_applies_defaults_after_lower_callback()
    {
        await using var fixture = await ProxyFixture.StartAsync(Enabled());
        using var request = new HttpRequestMessage(HttpMethod.Get, "/ordinary");
        request.Headers.Add("X-Request-Id", "existing-request-id");
        using var response = await fixture.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ordinary body", await response.Content.ReadAsStringAsync());
        AssertTransformed(response);
        Assert.Equal("existing-request-id", Assert.Single(response.Headers.GetValues("X-Upstream-Request-Id")));
    }

    [Fact]
    public async Task Stream_receives_transforms_before_the_first_chunk_without_buffering()
    {
        await using var fixture = await ProxyFixture.StartAsync(Enabled());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var response = await fixture.Client.GetAsync("/stream", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            AssertTransformed(response);
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(body);
            Assert.Equal("data: first", await reader.ReadLineAsync(timeout.Token));
            Assert.False(fixture.FinishStream.Task.IsCompleted);

            fixture.FinishStream.TrySetResult();
            Assert.Equal("", await reader.ReadLineAsync(timeout.Token));
            Assert.Equal("data: second", await reader.ReadLineAsync(timeout.Token));
        }
        finally
        {
            fixture.FinishStream.TrySetResult();
        }
    }

    [Fact]
    public async Task No_content_response_receives_the_same_header_rules()
    {
        await using var fixture = await ProxyFixture.StartAsync(Enabled());
        using var response = await fixture.Client.GetAsync("/empty");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync());
        AssertTransformed(response);
    }

    [Theory]
    [InlineData("/dash/summary")]
    [InlineData("/_content/Aneiang.Yarp.Dashboard/fixture")]
    public async Task Dashboard_and_static_asset_paths_bypass_builtin_transforms(string path)
    {
        await using var fixture = await ProxyFixture.StartAsync(Enabled());
        using var response = await fixture.Client.GetAsync(path);

        AssertUntransformed(response);
        Assert.False(response.Headers.Contains("X-Upstream-Request-Id"));
    }

    [Fact]
    public async Task Disabled_options_preserve_response_and_do_not_add_request_id()
    {
        await using var fixture = await ProxyFixture.StartAsync(new BuiltinTransformOptions
        {
            EnableRequestIdHeader = false, EnableForwardedForHeader = false
        });
        using var response = await fixture.Client.GetAsync("/ordinary");

        AssertUntransformed(response);
        Assert.False(response.Headers.Contains("X-Upstream-Request-Id"));
    }

    [Fact]
    public async Task Disabled_pipeline_does_not_apply_enabled_transform_options()
    {
        await using var fixture = await ProxyFixture.StartAsync(Enabled(), useBuiltin: false);
        using var response = await fixture.Client.GetAsync("/ordinary");

        AssertUntransformed(response);
        Assert.False(response.Headers.Contains("X-Upstream-Request-Id"));
    }

    [Fact]
    public async Task Proxy_response_server_value_is_distinct_from_kestrels_own_optional_header()
    {
        await using var fixture = await ProxyFixture.StartAsync(Enabled(), gatewayServerHeader: true);
        using var response = await fixture.Client.GetAsync("/ordinary");

        Assert.Equal("Kestrel", Assert.Single(response.Headers.GetValues("Server")));
        Assert.False(response.Headers.Contains("X-Powered-By"));
        Assert.Equal("configured", Assert.Single(response.Headers.GetValues("X-Configured")));
    }

    private static BuiltinTransformOptions Enabled() => new()
    {
        RemoveServerHeader = true, RemovePoweredByHeader = true,
        AddResponseHeaders = new Dictionary<string, string>
        {
            ["server"] = "default-server", ["x-powered-by"] = "default-runtime",
            ["x-lower"] = "default-lower", ["X-Upstream"] = "default-upstream", ["X-Configured"] = "configured"
        }
    };

    private static void AssertTransformed(HttpResponseMessage response)
    {
        Assert.False(response.Headers.Contains("Server"));
        Assert.False(response.Headers.Contains("X-Powered-By"));
        Assert.Equal("upstream", Assert.Single(response.Headers.GetValues("X-Upstream")));
        Assert.Equal("lower-callback", Assert.Single(response.Headers.GetValues("X-Lower")));
        Assert.Equal("configured", Assert.Single(response.Headers.GetValues("X-Configured")));
    }

    private static void AssertUntransformed(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("X-Configured"));
        Assert.Equal("fixture-proxy", Assert.Single(response.Headers.GetValues("Server")));
        Assert.Equal("fixture-runtime", Assert.Single(response.Headers.GetValues("X-Powered-By")));
        Assert.Equal("upstream", Assert.Single(response.Headers.GetValues("X-Upstream")));
        Assert.Equal("lower-callback", Assert.Single(response.Headers.GetValues("X-Lower")));
    }

    private sealed class ProxyFixture(WebApplication source, WebApplication proxy, HttpClient client,
        TaskCompletionSource finishStream) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;
        public TaskCompletionSource FinishStream { get; } = finishStream;

        public static async Task<ProxyFixture> StartAsync(BuiltinTransformOptions options,
            bool useBuiltin = true, bool gatewayServerHeader = false)
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var source = Loopback(serverHeader: false).Build();
            WebApplication? proxy = null;
            try
            {
                source.MapGet("/{**path}", async (HttpContext context) =>
                {
                    context.Response.Headers["X-Upstream"] = "upstream";
                    if (context.Request.Headers.TryGetValue("X-Request-Id", out var requestId))
                        context.Response.Headers["X-Upstream-Request-Id"] = requestId;
                    if (context.Request.Path == "/empty")
                    {
                        context.Response.StatusCode = StatusCodes.Status204NoContent;
                        return;
                    }
                    if (context.Request.Path == "/stream")
                    {
                        context.Response.ContentType = "text/event-stream";
                        await context.Response.WriteAsync("data: first\n\n", context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                        await release.Task.WaitAsync(context.RequestAborted);
                        await context.Response.WriteAsync("data: second\n\n", context.RequestAborted);
                        return;
                    }
                    await context.Response.WriteAsync("ordinary body", context.RequestAborted);
                });
                await source.StartAsync();

                var proxyBuilder = Loopback(gatewayServerHeader);
                proxyBuilder.Services.AddSingleton(Options.Create(options));
                proxyBuilder.Services.AddSingleton(Options.Create(new DashboardOptions { RoutePrefix = "dash" }));
                proxyBuilder.Services.AddReverseProxy().LoadFromMemory(
                    [new RouteConfig
                    {
                        RouteId = "fixture", ClusterId = "loopback",
                        Match = new RouteMatch { Path = "/{**path}" }
                    }],
                    [new ClusterConfig
                    {
                        ClusterId = "loopback",
                        Destinations = new Dictionary<string, DestinationConfig>
                            { ["source"] = new() { Address = source.Urls.Single() } }
                    }]);
                proxy = proxyBuilder.Build();
                proxy.MapReverseProxy(pipeline =>
                {
                    if (useBuiltin) pipeline.UseMiddleware<BuiltinTransformMiddleware>();
                    pipeline.Use(next => context =>
                    {
                        context.Response.OnStarting(() =>
                        {
                            context.Response.Headers["X-Lower"] = "lower-callback";
                            context.Response.Headers.Server = "fixture-proxy";
                            context.Response.Headers["X-Powered-By"] = "fixture-runtime";
                            return Task.CompletedTask;
                        });
                        return next(context);
                    });
                });
                await proxy.StartAsync();
                var client = new HttpClient(new HttpClientHandler { UseProxy = false })
                    { BaseAddress = new Uri(proxy.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
                return new ProxyFixture(source, proxy, client, release);
            }
            catch
            {
                release.TrySetResult();
                if (proxy is not null) await proxy.DisposeAsync();
                await source.DisposeAsync();
                throw;
            }
        }

        private static WebApplicationBuilder Loopback(bool serverHeader)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(IPAddress.Loopback, 0);
                options.AddServerHeader = serverHeader;
            });
            return builder;
        }

        public async ValueTask DisposeAsync()
        {
            FinishStream.TrySetResult();
            Client.Dispose();
            await proxy.DisposeAsync();
            await source.DisposeAsync();
        }
    }
}
