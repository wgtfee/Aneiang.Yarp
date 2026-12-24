using System.Net;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Modules.AI.Tools;
using Aneiang.Yarp.Dashboard.Modules.Audit.Controllers;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Models;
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

public sealed class AuditErrorRedactionTests
{
    private const string Synthetic = "SYNTHETIC_TEST_ONLY_MARKER";
    private const string RawError = "Connection failed: token=" + Synthetic + "; retry denied";
    private const string MaskedError = "Connection failed: token=***REDACTED***; retry denied";
    private const string OrdinaryError = "Gateway at https://example.invalid/status refused connection (503): 重试";
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("http")]
    [InlineData("ai")]
    [InlineData("debug")]
    [InlineData("recent")]
    public async Task ActiveAuditReadersUseExistingRedaction(string path)
    {
        var capture = new CaptureLogger();
        var repo = new MemoryRepository();
        var store = new ConfigChangeAuditLog(repo, capture);
        var input = new ConfigChangeAudit {
            Id = "error", Action = "UpdateRoute", Target = "synthetic-route", TargetType = "Route",
            TargetUid = "uid-test", TargetKeySnapshot = "key-test", TargetDisplayNameSnapshot = "name-test",
            Operator = "tester", ClientIp = "127.0.0.1", Before = "{\"state\":\"old\"}",
            After = "{\"state\":\"new\"}", ErrorMessage = RawError, Success = false,
            Timestamp = DateTime.UnixEpoch.AddMinutes(2)
        };
        store.Record(input);
        store.Record(new ConfigChangeAudit { Id = "ordinary", Action = "UpdateRoute", Target = "ordinary-route",
            ErrorMessage = OrdinaryError, Timestamp = DateTime.UnixEpoch.AddMinutes(1) });
        store.Record(new ConfigChangeAudit { Id = "null", Target = "no-error",
            ErrorMessage = null, Timestamp = DateTime.UnixEpoch });
        Assert.Equal(RawError, input.ErrorMessage);

        if (path == "debug")
        {
            Assert.Contains(capture.Messages, x => x.Contains(MaskedError, StringComparison.Ordinal));
            Assert.DoesNotContain(capture.Messages, x => x.Contains(Synthetic, StringComparison.Ordinal));
            Assert.Contains(capture.Messages, x => x.Contains(OrdinaryError, StringComparison.Ordinal));
            return;
        }
        if (path == "ai")
        {
            var result = await CreateExecutor(store).ExecuteToolAsync("get_audit_log", "{\"count\":10}");
            Assert.True(result.Success);
            var serialized = JsonSerializer.Serialize(result.Data, WebJson);
            Assert.DoesNotContain(Synthetic, serialized);
            using var document = JsonDocument.Parse(serialized);
            var entries = document.RootElement.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(MaskedError, entries[0].GetProperty("error").GetString());
            Assert.Equal(OrdinaryError, entries[1].GetProperty("error").GetString());
            Assert.Equal(JsonValueKind.Null, entries[2].GetProperty("error").ValueKind);
            return;
        }
        if (path == "recent")
        {
            var records = store.GetRecent();
            Assert.Equal(MaskedError, records[0].ErrorMessage);
            Assert.Equal(OrdinaryError, records[1].ErrorMessage);
            Assert.Null(records[2].ErrorMessage);
            return;
        }

        using var documentHttp = await ReadHttpAsync(store);
        var data = documentHttp.RootElement.GetProperty("data");
        var items = data.GetProperty("entries").EnumerateArray().ToArray();
        Assert.Equal(3, data.GetProperty("total").GetInt32());
        Assert.Equal(MaskedError, items[0].GetProperty("errorMessage").GetString());
        Assert.Equal(OrdinaryError, items[1].GetProperty("errorMessage").GetString());
        Assert.Equal(JsonValueKind.Null, items[2].GetProperty("errorMessage").ValueKind);
        Assert.DoesNotContain(Synthetic, documentHttp.RootElement.GetRawText());
        Assert.Equal(input.Before, items[0].GetProperty("before").GetString());
        Assert.Equal(input.After, items[0].GetProperty("after").GetString());
        Assert.Equal(input.TargetUid, items[0].GetProperty("targetUid").GetString());
        Assert.Equal(input.TargetKeySnapshot, items[0].GetProperty("targetKeySnapshot").GetString());
        Assert.Equal(input.TargetDisplayNameSnapshot, items[0].GetProperty("targetDisplayNameSnapshot").GetString());
    }

    [Fact]
    public async Task ExistingStoredAndReloadedErrorsAreRedactedWithoutChangingDatabase()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=audit-redact-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var repo = new SqliteAuditLogRepository(factory);
        await repo.SaveAuditLogAsync(new AuditLogEntity { Id = "legacy", Action = "UpdateRoute",
            Target = "legacy-route", ErrorMessage = RawError, Timestamp = DateTime.UnixEpoch });
        await repo.SaveAuditLogAsync(new AuditLogEntity { Id = "legacy-null", Action = "UpdateRoute",
            Target = "legacy-null-route", ErrorMessage = null, Timestamp = DateTime.UnixEpoch.AddSeconds(1) });

        var store = new ConfigChangeAuditLog(repo, NullLogger<ConfigChangeAuditLog>.Instance);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (store.GetRecent().Count < 2 && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.Equal(2, store.GetRecent().Count);
        var byTarget = await store.GetByTargetAsync("legacy-route");
        Assert.Equal(MaskedError, Assert.Single(byTarget).ErrorMessage);
        Assert.Null(Assert.Single(await store.GetByTargetAsync("legacy-null-route")).ErrorMessage);
        Assert.Equal(MaskedError, store.GetRecent().Single(x => x.Id == "legacy").ErrorMessage);
        Assert.Equal(RawError, Assert.Single(await repo.GetAuditLogsByTargetAsync("legacy-route")).ErrorMessage);
    }

    [Fact]
    public async Task NewAuditWritesKeepExistingPersistenceAndReloadSemantics()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=audit-write-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var sqlite = new SqliteAuditLogRepository(factory);
        var observed = new ObservedRepository(sqlite);
        var store = new ConfigChangeAuditLog(observed, NullLogger<ConfigChangeAuditLog>.Instance);
        store.GetRecent();
        await observed.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        store.Record(new ConfigChangeAudit { Id = "new", Action = "UpdateRoute", Target = "new-route",
            ErrorMessage = RawError, Timestamp = DateTime.UnixEpoch });
        await observed.Saved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var persisted = Assert.Single(await sqlite.GetAuditLogsByTargetAsync("new-route"));
        Assert.Equal(MaskedError, persisted.ErrorMessage);
        var reload = new ConfigChangeAuditLog(sqlite, NullLogger<ConfigChangeAuditLog>.Instance);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (reload.GetRecent().Count < 1 && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.Equal(MaskedError, Assert.Single(reload.GetRecent()).ErrorMessage);
    }

    private static GatewayToolExecutor CreateExecutor(ConfigChangeAuditLog store) =>
        new GatewayToolExecutor(null!, null!, null!, null!, null!, null!, null!,
            Options.Create(new RateLimitOptions()), Options.Create(new RetryOptions()), null!,
            store, null!, null!, null!, null!, null!, null!, null!, NullLogger<GatewayToolExecutor>.Instance);

    private static async Task<JsonDocument> ReadHttpAsync(ConfigChangeAuditLog store)
    {
        var options = Options.Create(new DashboardOptions { AuthMode = DashboardAuthMode.ApiKey,
            ApiKey = "audit-redaction-test", ApiKeyHeaderName = "X-Test-Key" });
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
        http.DefaultRequestHeaders.Add("X-Test-Key", "audit-redaction-test");
        return JsonDocument.Parse(await http.GetByteArrayAsync("/api/audit-logs"));
    }

    private sealed class CaptureLogger : ILogger<ConfigChangeAuditLog>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }

    private sealed class MemoryRepository : IAuditLogRepository
    {
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsAsync(int limit = 200, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AuditLogEntity>>(Array.Empty<AuditLogEntity>());
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsByTargetAsync(string target, int limit = 50, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AuditLogEntity>>(Array.Empty<AuditLogEntity>());
        public Task SaveAuditLogAsync(AuditLogEntity audit, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteOldAuditLogsAsync(int keepCount, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class ObservedRepository(IAuditLogRepository inner) : IAuditLogRepository
    {
        public TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsAsync(int limit = 200, CancellationToken ct = default)
        {
            var rows = await inner.GetAuditLogsAsync(limit, ct);
            Loaded.TrySetResult();
            return rows;
        }
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsByTargetAsync(string target, int limit = 50, CancellationToken ct = default) =>
            inner.GetAuditLogsByTargetAsync(target, limit, ct);
        public async Task SaveAuditLogAsync(AuditLogEntity audit, CancellationToken ct = default)
        {
            await inner.SaveAuditLogAsync(audit, ct);
            Saved.TrySetResult();
        }
        public Task DeleteOldAuditLogsAsync(int keepCount, CancellationToken ct = default) => inner.DeleteOldAuditLogsAsync(keepCount,ct);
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