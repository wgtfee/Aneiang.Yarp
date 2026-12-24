using System.Net;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Modules.Audit.Controllers;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Aneiang.Yarp.Models;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class AuditHistoryPagingTests
{
    [Theory]
    [InlineData("page=1&pageSize=4", 8, 1, 4, "a7,a6,a5,a4")]
    [InlineData("page=2&pageSize=4", 8, 2, 4, "a3,a2,a1,a0")]
    [InlineData("page=3&pageSize=4", 8, 3, 4, "")]
    [InlineData("count=3", 8, 1, 3, "a7,a6,a5")]
    [InlineData("page=0&pageSize=0", 8, 1, 1, "a7")]
    [InlineData("action=updateROUTE&page=2&pageSize=2", 4, 2, 2, "a3,a1")]
    [InlineData("page=1073741825&pageSize=4", 8, 1073741825, 4, "")]
    [InlineData("action=updateROUTE&page=2147483647&pageSize=2", 4, int.MaxValue, 2, "")]
    public async Task AuditHistoryPagingPreservesFiltersTotalAndOrder(
        string query, int total, int page, int pageSize, string expectedIds)
    {
        var options = Options.Create(new DashboardOptions { AuthMode = DashboardAuthMode.ApiKey,
            ApiKey = "audit-page-test", ApiKeyHeaderName = "X-Test-Key" });
        var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);

        var store = new ConfigChangeAuditLog(new EmptyAuditRepository(), NullLogger<ConfigChangeAuditLog>.Instance);
        for (var i = 0; i < 8; i++)
        {
            store.Record(new ConfigChangeAudit {
                Id = $"a{i}", Action = i % 2 == 1 ? "UpdateRoute" : "RemoveRoute",
                Target = $"test-route-{i}", Success = false, Timestamp = DateTime.UnixEpoch.AddMinutes(i)
            });
        }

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
        var url = "/api/audit-logs?" + query;
        using var denied = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        http.DefaultRequestHeaders.Add("X-Test-Key", "audit-page-test");
        using var doc = JsonDocument.Parse(await http.GetByteArrayAsync(url));
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(total, data.GetProperty("total").GetInt32());
        Assert.Equal(page, data.GetProperty("page").GetInt32());
        Assert.Equal(pageSize, data.GetProperty("pageSize").GetInt32());
        Assert.Equal((int)Math.Ceiling(total / (double)pageSize), data.GetProperty("totalPages").GetInt32());
        Assert.Equal(0, data.GetProperty("evicted").GetInt64());
        Assert.Equal(expectedIds.Split(',', StringSplitOptions.RemoveEmptyEntries),
            data.GetProperty("entries").EnumerateArray().Select(x => x.GetProperty("id").GetString()));
    }

    private sealed class EmptyAuditRepository : IAuditLogRepository
    {
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsAsync(int limit = 200, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AuditLogEntity>>(Array.Empty<AuditLogEntity>());
        public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsByTargetAsync(string target, int limit = 50, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AuditLogEntity>>(Array.Empty<AuditLogEntity>());
        public Task SaveAuditLogAsync(AuditLogEntity audit, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteOldAuditLogsAsync(int keepCount, CancellationToken ct = default) => Task.CompletedTask;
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