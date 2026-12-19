using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Modules.Retry.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class ProxyRetryTests
{
    [Fact]
    public async Task TransientUncommittedResponseRetriesAndPreservesOuterHeaders()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Response.Headers["X-Trace-Id"] = "trace-fixture";
        int attempts = 0;
        await RequestRetryMiddleware.ExecuteAsync(context, http =>
        {
            attempts++;
            if (attempts == 1)
            {
                http.Response.Headers["X-Attempt-Result"] = "unavailable";
                http.Response.StatusCode = 503;
            }
            else
            {
                Assert.False(http.Response.Headers.ContainsKey("X-Attempt-Result"));
                Assert.Equal("trace-fixture", http.Response.Headers["X-Trace-Id"]);
                http.Response.StatusCode = 200;
            }
            return Task.CompletedTask;
        }, Enabled, () => false);

        Assert.Equal(2, attempts);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("1", context.Response.Headers["X-Retry-Count"]);
    }

    [Theory]
    [InlineData("text/event-stream")]
    [InlineData("application/octet-stream")]
    public async Task CommittedResponseKeepsOriginalBodyStreamAndIsNotRetried(string mediaType)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        var feature = new CommitResponseFeature();
        context.Features.Set<IHttpResponseFeature>(feature);
        using var output = new MemoryStream();
        context.Response.Body = output;
        int attempts = 0;
        await RequestRetryMiddleware.ExecuteAsync(context, async http =>
        {
            attempts++;
            Assert.Same(output, http.Response.Body);
            http.Response.StatusCode = 503;
            http.Response.ContentType = mediaType;
            feature.Committed = true;
            await http.Response.Body.WriteAsync(new byte[128 * 1024]);
        }, Enabled, () => false);

        Assert.Equal(1, attempts);
        Assert.Equal(128 * 1024, output.Length);
        Assert.Equal(503, context.Response.StatusCode);
    }

    [Fact]
    public async Task NoRetryOnStreamingRequestsOrWhenCircuitOpensDuringBackoff()
    {
        var streaming = new DefaultHttpContext();
        streaming.Request.Method = "GET";
        streaming.Request.Headers.Accept = "text/event-stream";
        int calls = 0;
        Task SetUnavailable(HttpContext http)
        {
            calls++;
            http.Response.StatusCode = 503;
            return Task.CompletedTask;
        }
        await RequestRetryMiddleware.ExecuteAsync(streaming, SetUnavailable, Enabled, () => false);
        Assert.Equal(1, calls);

        var ordinary = new DefaultHttpContext();
        ordinary.Request.Method = "GET";
        int circuitReads = 0;
        await RequestRetryMiddleware.ExecuteAsync(ordinary, SetUnavailable, Enabled, () => ++circuitReads > 1);
        Assert.Equal(2, calls);
        Assert.Equal(503, ordinary.Response.StatusCode);
    }

    private static RetryOptions Enabled => new()
    {
        DefaultMaxRetries = 2,
        BackoffBaseMs = 0,
        BackoffJitterMs = 0
    };

    private sealed class CommitResponseFeature : HttpResponseFeature
    {
        public bool Committed { get; set; }
        public override bool HasStarted => Committed;
    }
}
