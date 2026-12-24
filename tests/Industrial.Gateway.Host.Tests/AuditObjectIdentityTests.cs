using System.Net;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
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

public sealed class AuditObjectIdentityTests
{
    [Theory]
    [InlineData("repository-list")]
    [InlineData("repository-target")]
    [InlineData("service-target")]
    [InlineData("reloaded-http")]
    public async Task PersistedAuditPreservesObjectIdentity(string readPath)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=audit-identity-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var sqlite = new SqliteAuditLogRepository(factory);
        var observed = new ObservedRepository(sqlite);
        var live = new ConfigChangeAuditLog(observed, NullLogger<ConfigChangeAuditLog>.Instance);
        live.GetRecent();
        await observed.Loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var input = new ConfigChangeAudit
        {
            Id = "record-id", Action = "UpdateRoute", Target = "route-renamed", TargetType = "Route",
            TargetUid = "stable-uid", TargetKeySnapshot = "route-at-change",
            TargetDisplayNameSnapshot = "Display label at change", Operator = "tester",
            ClientIp = "127.0.0.1", Before = "{\"state\":\"old\"}", After = "{\"state\":\"new\"}",
            Success = false, ErrorMessage = "safe ordinary error", Timestamp = DateTime.UnixEpoch.AddMinutes(3)
        };
        live.Record(input);
        await observed.Saved.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Confirm actual SQL storage before exercising the read mappings.
        await using (var cmd = keeper.CreateCommand())
        {
            cmd.CommandText = "SELECT target_type,target_uid,target_key_snapshot,target_display_name_snapshot FROM config_audit_logs WHERE id='record-id'";
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(input.TargetType, reader.GetString(0));
            Assert.Equal(input.TargetUid, reader.GetString(1));
            Assert.Equal(input.TargetKeySnapshot, reader.GetString(2));
            Assert.Equal(input.TargetDisplayNameSnapshot, reader.GetString(3));
            Assert.False(await reader.ReadAsync());
        }

        if (readPath is "repository-list" or "repository-target")
        {
            var rows = readPath == "repository-list"
                ? await sqlite.GetAuditLogsAsync()
                : await sqlite.GetAuditLogsByTargetAsync(input.Target);
            var entity = Assert.Single(rows);
            Assert.Equal(input.TargetType, entity.TargetType);
            Assert.Equal(input.TargetUid, entity.TargetUid);
            Assert.Equal(input.TargetKeySnapshot, entity.TargetKeySnapshot);
            Assert.Equal(input.TargetDisplayNameSnapshot, entity.TargetDisplayNameSnapshot);
            Assert.Equal(input.ErrorMessage, entity.ErrorMessage);
            Assert.Equal(input.Timestamp, entity.Timestamp);
            return;
        }

        var reload = new ConfigChangeAuditLog(sqlite, NullLogger<ConfigChangeAuditLog>.Instance);
        if (readPath == "service-target")
        {
            var output = Assert.Single(await reload.GetByTargetAsync(input.Target));
            Assert.Equal(JsonSerializer.Serialize(input), JsonSerializer.Serialize(output));
            return;
        }

        var until = DateTime.UtcNow.AddSeconds(10);
        while (reload.GetRecent().Count < 1 && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.Single(reload.GetRecent());
        using var doc = await ReadHttpAsync(reload);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(1, data.GetProperty("total").GetInt32());
        var actual = Assert.Single(data.GetProperty("entries").EnumerateArray()).Deserialize<ConfigChangeAudit>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(JsonSerializer.Serialize(input), JsonSerializer.Serialize(actual));
    }

    [Fact]
    public async Task LegacyNullIdentityValuesAreNotSynthesizedOnRead()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=audit-identity-legacy-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var sqlite = new SqliteAuditLogRepository(factory);
        Assert.Empty(await sqlite.GetAuditLogsAsync());
        await using (var cmd = keeper.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO config_audit_logs (id,action,target,target_type,timestamp)
                VALUES ('legacy','UpdateRoute','legacy-route',NULL,@ts)
                """;
            cmd.Parameters.AddWithValue("@ts", DateTime.UnixEpoch.ToString("O"));
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        var store = new ConfigChangeAuditLog(sqlite, NullLogger<ConfigChangeAuditLog>.Instance);
        var entry = Assert.Single(await store.GetByTargetAsync("legacy-route"));
        Assert.Equal("legacy-route", entry.Target);
        Assert.Null(entry.TargetType);
        Assert.Null(entry.TargetUid);
        Assert.Null(entry.TargetKeySnapshot);
        Assert.Null(entry.TargetDisplayNameSnapshot);
    }

    private static async Task<JsonDocument> ReadHttpAsync(ConfigChangeAuditLog store)
    {
        var options = Options.Create(new DashboardOptions { AuthMode = DashboardAuthMode.ApiKey,
            ApiKey = "audit-identity-test", ApiKeyHeaderName = "X-Test-Key" });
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
        http.DefaultRequestHeaders.Add("X-Test-Key", "audit-identity-test");
        return JsonDocument.Parse(await http.GetByteArrayAsync("/api/audit-logs"));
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
        public Task DeleteOldAuditLogsAsync(int keepCount, CancellationToken ct = default) =>
            inner.DeleteOldAuditLogsAsync(keepCount, ct);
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