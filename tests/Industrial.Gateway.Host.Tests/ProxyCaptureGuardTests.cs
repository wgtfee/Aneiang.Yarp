using System.Text;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Performance;
using Aneiang.Yarp.Dashboard.Infrastructure.Yarp;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Services;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Industrial.Gateway.Host.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.IO;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class ProxyCaptureGuardTests
{
    [Theory]
    [InlineData("Migration", true, false)]
    [InlineData("Centralized", true, true)]
    [InlineData("centralized", false, true)]
    [InlineData(null, false, false)]
    public void CutoverModeSelectsOnlyKnownModes(string? value, bool production, bool expected) =>
        Assert.Equal(expected, GatewayCutoverMode.IsCentralized(value, production));

    [Theory]
    [InlineData("Unset", false)]
    [InlineData("", true)]
    [InlineData(null, true)]
    public void CutoverModeRejectsUnusableConfiguration(string? value, bool production) =>
        Assert.Throws<InvalidOperationException>(() => GatewayCutoverMode.IsCentralized(value, production));

    [Fact]
    public void JsonSanitizerPreservesOrdinaryDataAndCombinesFieldLists()
    {
        var sanitizer = new LogSanitizer(Options.Create(new DashboardOptions
        {
            LogJsonFieldSanitizeList = ["operatorNote"],
            LogHeaderBlacklist = ["X-Local-Only"]
        }));
        using var result = JsonDocument.Parse(sanitizer.SanitizeJsonBody(
            """{"readings":[{"value":1e100,"timestamp":null,"token":"fixture","operatorNote":"fixture"}]}""")!);
        var reading = result.RootElement.GetProperty("readings")[0];
        Assert.Equal(JsonValueKind.Null, reading.GetProperty("timestamp").ValueKind);
        Assert.Equal(1e100, reading.GetProperty("value").GetDouble());
        Assert.Equal("***REDACTED***", reading.GetProperty("token").GetString());
        Assert.Equal("***REDACTED***", reading.GetProperty("operatorNote").GetString());
        Assert.Null(sanitizer.SanitizeJsonBody("ordinary unstructured diagnostics"));
        var headers = sanitizer.SanitizeHeaders(new HeaderDictionary { ["Cookie"] = "fixture", ["X-Local-Only"] = "fixture" });
        Assert.Equal("***REDACTED***", headers!.FindValue("Cookie"));
        Assert.Equal("***REDACTED***", headers.FindValue("X-Local-Only"));
    }

    [Fact]
    public async Task MetadataAndJsonBodyLoggingProtectsOrdinaryRequestAndDoesNotChangeResponse()
    {
        var settings = Options.Create(new DashboardOptions
        {
            EnableProxyRequestBodyCapture = true,
            EnableProxyResponseBodyCapture = true
        });
        var sanitizer = new LogSanitizer(settings);
        var store = new ProxyLogStore();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/readings";
        context.Request.QueryString = new QueryString("?window=hour");
        var body = Encoding.UTF8.GetBytes("""{"value":42,"accessToken":"fixture"}""");
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = body.Length;
        using var output = new MemoryStream();
        context.Response.Body = output;
        const string response = """{"accepted":true}""";
        var middleware = new YarpRequestCaptureMiddleware(async http =>
        {
            Assert.Equal(0, http.Request.Body.Position);
            http.Items["DownstreamUrl"] = "https://example.test/service/readings?window=hour";
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(response);
        }, new IncludeFilter(), new ProxyLogCapture(store, sanitizer), sanitizer,
            new RecyclableMemoryStreamManager(), new LockFreeStatistics(), settings);

        await middleware.InvokeAsync(context);

        Assert.Same(output, context.Response.Body);
        Assert.Equal(response, Encoding.UTF8.GetString(output.ToArray()));
        var entries = store.GetRecent().Entries;
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal("/readings", e.UpstreamPath));
        Assert.Equal("https://example.test/service/readings", entries[0].DownstreamUrl);
        Assert.Equal(response, entries[0].ResponseBody);
        Assert.Equal("""{"value":42,"accessToken":"***REDACTED***"}""", entries[1].RequestBody);
    }

    private sealed class IncludeFilter : ILogFilter
    {
        public bool IsLoggingEnabled => true;
        public bool IsSkippedRequest(HttpContext context) => false;
        public bool ShouldLog(HttpContext context, string? routeId) => true;
    }
}
