using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Modules.AI.Tools;
using Aneiang.Yarp.Dashboard.Modules.Audit.Controllers;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class StructuredAuditRedactionTests
{
    private const string Synthetic = "SYNTHETIC_AUDIT_ONLY";
    private const string Marker = "***REDACTED***";
    private const string Raw = """
        {"Route":"普通","pa\u0073sword":"SYNTHETIC_AUDIT_ONLY-1","Password":"SYNTHETIC_AUDIT_ONLY-2","nested":[{"clientSecret":{"value":"SYNTHETIC_AUDIT_ONLY-3"},"API_key":123456,"enabled":true},{"pwd":"SYNTHETIC_AUDIT_ONLY-4","description":"token=SYNTHETIC_AUDIT_ONLY-5; retry","ordinaryUrl":"https://example.invalid/health?ready=1","matchPath":"{**rest}"}],"count":3,"null":null,"token":{"child":"SYNTHETIC_AUDIT_ONLY-6"}}
        """;
    private const string Ordinary = " {\n  \"path\": \"{**rest}\", \"description\":\"ordinary\", \"count\":3, \"url\":\"https://example.invalid/health?ready=1\"\n } ";

    [Theory]
    [InlineData("http")]
    [InlineData("recent")]
    [InlineData("ai")]
    public async Task StructuredAuditHttpRecentAndAiUseSafeSnapshot(string path)
    {
        var store = new ConfigChangeAuditLog(new EmptyRepo(), NullLogger<ConfigChangeAuditLog>.Instance);
        var input = new ConfigChangeAudit
        {
            Id = "structured", Action = "UpdateRoute", Target = "safe-route", Success = true,
            Before = Raw, After = Raw, ErrorMessage = "token=" + Synthetic + "; blocked"
        };
        store.Record(input);
        Assert.Equal(Raw, input.Before);
        Assert.Equal(Raw, input.After);
        Assert.Equal("token=" + Synthetic + "; blocked", input.ErrorMessage);
        if (path == "recent")
        {
            var current = Assert.Single(store.GetRecent());
            VerifyStructured(current.Before);
            VerifyStructured(current.After);
            Assert.DoesNotContain(Synthetic, current.ErrorMessage!);
            return;
        }
        if (path == "http")
        {
            using var doc = await ReadHttpAsync(store);
            var row = Assert.Single(doc.RootElement.GetProperty("data").GetProperty("entries").EnumerateArray());
            VerifyStructured(row.GetProperty("before").GetString());
            VerifyStructured(row.GetProperty("after").GetString());
            Assert.DoesNotContain(Synthetic, doc.RootElement.GetRawText());
            return;
        }

        var ai = new GatewayToolExecutor(null!, null!, null!, null!, null!, null!, null!,
            Options.Create(new RateLimitOptions()), Options.Create(new RetryOptions()), null!,
            store, null!, null!, null!, null!, null!, null!, null!, NullLogger<GatewayToolExecutor>.Instance);
        var result = await ai.ExecuteToolAsync("get_audit_log", "{\"count\":10}");
        Assert.True(result.Success);
        using var tool = JsonDocument.Parse(JsonSerializer.Serialize(result.Data));
        var output = Assert.Single(tool.RootElement.GetProperty("entries").EnumerateArray());
        Assert.False(output.TryGetProperty("before", out _));
        Assert.False(output.TryGetProperty("after", out _));
        Assert.Equal("token=" + Marker + "; blocked", output.GetProperty("error").GetString());
        Assert.DoesNotContain(Synthetic, tool.RootElement.GetRawText());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "   ")]
    [InlineData(Ordinary, Ordinary)]
    [InlineData(" 42 ", " 42 ")]
    [InlineData("null", "null")]
    [InlineData("\"ordinary string\"", "\"ordinary string\"")]
    [InlineData("plain diagnostic: token=SYNTHETIC_AUDIT_ONLY; retry", "plain diagnostic: token=***REDACTED***; retry")]
    [InlineData("\"token=SYNTHETIC_AUDIT_ONLY; retry\"", "\"token=***REDACTED***; retry\"")]
    [InlineData("{\"password\":\"SYNTHETIC_AUDIT_ONLY", "\"***REDACTED: malformed audit JSON***\"")]
    [InlineData("[{\"secret\":\"SYNTHETIC_AUDIT_ONLY\"}", "\"***REDACTED: malformed audit JSON***\"")]
    public void OrdinaryAndInvalidInputsKeepExplicitSemantics(string? input, string? expected)
    {
        var store = new ConfigChangeAuditLog(new EmptyRepo(), NullLogger<ConfigChangeAuditLog>.Instance);
        store.Record(new ConfigChangeAudit { Action = "UpdateRoute", Target = "test", Success = true, Before = input, After = input });
        var row = Assert.Single(store.GetRecent());
        Assert.Equal(expected, row.Before);
        Assert.Equal(expected, row.After);
        Assert.True(store.TryDequeuePendingNotification(out var pending));
        Assert.Equal(expected, pending.Details);
    }

    [Fact]
    public void DeclaredNestedBoundaryAndExcessiveDepthAreHandledWithoutRawLeak()
    {
        var store = new ConfigChangeAuditLog(new EmptyRepo(), NullLogger<ConfigChangeAuditLog>.Instance);
        var legal = new string('[', 32) + "{\"authorization\":\"" + Synthetic + "\"}" + new string(']', 32);
        var tooDeep = new string('[', 70) + "{\"authorization\":\"" + Synthetic + "\"}" + new string(']', 70);
        store.Record(new ConfigChangeAudit { Action = "UpdateRoute", Target = "test", Before = legal, After = tooDeep });
        var row = Assert.Single(store.GetRecent());
        using var parsed = JsonDocument.Parse(row.Before!);
        var inner = parsed.RootElement;
        for (var i = 0; i < 32; i++) inner = inner[0];
        Assert.Equal(Marker, inner.GetProperty("authorization").GetString());
        Assert.DoesNotContain(Synthetic, row.Before!);
        Assert.Equal("\"***REDACTED: malformed audit JSON***\"", row.After);
    }

    [Fact]
    public async Task DispatchProtectsAuditDerivedDetailsAndKeepsOrdinaryDetails()
    {
        var store = new ConfigChangeAuditLog(new EmptyRepo(), NullLogger<ConfigChangeAuditLog>.Instance);
        store.Record(new ConfigChangeAudit { Action = "UpdateRoute", Target = "safe", Success = true, After = Raw });
        store.Record(new ConfigChangeAudit { Action = "UpdateRoute", Target = "ordinary", Success = true, After = Ordinary });
        var capture = new NotificationCapture();
        var legacy = new ConcurrentDictionary<string, string?>();
        var events = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.OnConfigChanged += (_, target, _, details) => {
            legacy[target] = details as string;
            if (legacy.Count == 2) events.TrySetResult();
        };
        using var dispatcher = new ConfigChangeEventDispatcher(store, capture, NullLogger<ConfigChangeEventDispatcher>.Instance);
        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            await capture.Completed.Task.WaitAsync(TimeSpan.FromSeconds(12));
            await events.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
        VerifyStructured(capture.Details["safe"]);
        VerifyStructured(legacy["safe"]);
        Assert.Equal(Ordinary, capture.Details["ordinary"]);
        Assert.Equal(Ordinary, legacy["ordinary"]);
        Assert.Equal(2, capture.Details.Count);
    }

    [Fact]
    public async Task PersistedAndLegacyStructuredAuditReadsAreSafeAndLegacyBytesUnchanged()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=audit-json-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        await using var keep = new SqliteConnection(cs);
        await keep.OpenAsync();
        var sqlite = new SqliteAuditLogRepository(factory);
        await sqlite.SaveAuditLogAsync(new AuditLogEntity { Id = "legacy", Action = "UpdateRoute", Target = "legacy",
            BeforeData = Raw, AfterData = Raw, Timestamp = DateTime.UnixEpoch });
        var observed = new ObservedRepo(sqlite);
        var store = new ConfigChangeAuditLog(observed, NullLogger<ConfigChangeAuditLog>.Instance);
        store.GetRecent();
        await observed.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        store.Record(new ConfigChangeAudit { Id = "new", Action = "UpdateRoute", Target = "new",
            Before = Raw, After = Raw, Timestamp = DateTime.UnixEpoch.AddMinutes(1) });
        await observed.Saved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var stored = Assert.Single(await sqlite.GetAuditLogsByTargetAsync("new"));
        VerifyStructured(stored.BeforeData);
        VerifyStructured(stored.AfterData);

        var reload = new ConfigChangeAuditLog(sqlite, NullLogger<ConfigChangeAuditLog>.Instance);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (reload.GetRecent().Count < 2 && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.Equal(2, reload.GetRecent().Count);
        foreach (var row in reload.GetRecent())
        {
            VerifyStructured(row.Before);
            VerifyStructured(row.After);
        }
        var byTarget = Assert.Single(await reload.GetByTargetAsync("legacy"));
        VerifyStructured(byTarget.Before);
        VerifyStructured(byTarget.After);
        var unchanged = Assert.Single(await sqlite.GetAuditLogsByTargetAsync("legacy"));
        Assert.Equal(Raw, unchanged.BeforeData);
        Assert.Equal(Raw, unchanged.AfterData);
    }

    private static void VerifyStructured(string? value)
    {
        Assert.NotNull(value);
        Assert.DoesNotContain(Synthetic, value);
        using var document = JsonDocument.Parse(value);
        var root = document.RootElement;
        Assert.Equal("普通", root.GetProperty("Route").GetString());
        var passwords = root.EnumerateObject().Where(x => x.Name.Equals("password", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(2, passwords.Length);
        foreach (var item in passwords)
            Assert.Equal(Marker, item.Value.GetString());
        var rows = root.GetProperty("nested");
        Assert.Equal(Marker, rows[0].GetProperty("clientSecret").GetString());
        Assert.Equal(Marker, rows[0].GetProperty("API_key").GetString());
        Assert.True(rows[0].GetProperty("enabled").GetBoolean());
        Assert.Equal(Marker, rows[1].GetProperty("pwd").GetString());
        Assert.Equal("token=" + Marker + "; retry", rows[1].GetProperty("description").GetString());
        Assert.Equal("https://example.invalid/health?ready=1", rows[1].GetProperty("ordinaryUrl").GetString());
        Assert.Equal("{**rest}", rows[1].GetProperty("matchPath").GetString());
        Assert.Equal(3, root.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("null").ValueKind);
        Assert.Equal(Marker, root.GetProperty("token").GetString());
    }

    private static async Task<JsonDocument> ReadHttpAsync(ConfigChangeAuditLog store)
    {
        var options = Options.Create(new DashboardOptions { AuthMode = DashboardAuthMode.ApiKey, ApiKey = "audit-json-test", ApiKeyHeaderName = "X-Test-Key" });
        var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers(m => m.Filters.Add(new DashboardAuthFilter(auth, options.Value.RoutePrefix)))
            .AddApplicationPart(typeof(AuditLogController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new AuditOnly()))
            .AddControllersAsServices();
        builder.Services.AddSingleton(new AuditLogController(store));
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        using var denied = await http.GetAsync("/api/audit-logs");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        http.DefaultRequestHeaders.Add("X-Test-Key", "audit-json-test");
        return JsonDocument.Parse(await http.GetByteArrayAsync("/api/audit-logs"));
    }

    private sealed class EmptyRepo : IAuditLogRepository
    {
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsAsync(int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AuditLogEntity>>(Array.Empty<AuditLogEntity>());
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsByTargetAsync(string target, int limit = 50, CancellationToken ct = default) => GetAuditLogsAsync(limit, ct);
        public Task SaveAuditLogAsync(AuditLogEntity audit, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteOldAuditLogsAsync(int keepCount, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class ObservedRepo(IAuditLogRepository inner) : IAuditLogRepository
    {
        public TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsAsync(int limit = 200, CancellationToken ct = default)
        {
            var rows = await inner.GetAuditLogsAsync(limit, ct);
            Loaded.TrySetResult();
            return rows;
        }
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsByTargetAsync(string target, int limit = 50, CancellationToken ct = default) => inner.GetAuditLogsByTargetAsync(target, limit, ct);
        public async Task SaveAuditLogAsync(AuditLogEntity audit, CancellationToken ct = default)
        {
            await inner.SaveAuditLogAsync(audit, ct);
            Saved.TrySetResult();
        }
        public Task DeleteOldAuditLogsAsync(int keepCount, CancellationToken ct = default) => inner.DeleteOldAuditLogsAsync(keepCount, ct);
    }

    private sealed class NotificationCapture : INotificationService
    {
        public readonly ConcurrentDictionary<string, string?> Details = new();
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void NotifyConfigChange(string eventType, string target, string? name = null, object? details = null)
        {
            Details[target] = details as string;
            if (Details.Count == 2) Completed.TrySetResult();
        }
        public Task PreloadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void InvalidateCache() { }
        public Task NotifyAsync(NotificationEvent evt, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> TestChannelAsync(string channelId, CancellationToken ct = default) => Task.FromResult(false);
        public void NotifyCircuitBreakerOpen(string clusterId, string? destinationId = null) { }
        public void NotifyRetryExhausted(string clusterId, string routeId, int attempts, int statusCode) { }
        public void NotifyWafBlock(string clientIp, string blockReason, string? uri = null) { }
        public void NotifyProxyError(string clusterId, string? destinationId, string errorMessage) { }
        public void NotifyRateLimitExceeded(string clientIp, string? routeId = null) { }
        public void NotifyCustom(string eventType, string title, string message) { }
    }

    private sealed class AuditOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var type in feature.Controllers.ToArray())
                if (type.AsType() != typeof(AuditLogController)) feature.Controllers.Remove(type);
        }
    }
}