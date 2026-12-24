using System.Net;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Modules.Notification.Controllers;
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

public sealed class NotificationHistoryPagingTests
{
    [Theory]
    [InlineData(1, "notice-7,notice-5")]
    [InlineData(2, "notice-3,notice-1")]
    [InlineData(3, "")]
    [InlineData(1073741825, "")]
    [InlineData(int.MaxValue, "")]
    public async Task FilteredHistoryPagesKeepTotalAndNeverWrap(int page, string expectedIds)
    {
        var options = Options.Create(new DashboardOptions { AuthMode = DashboardAuthMode.ApiKey,
            ApiKey = "notification-page-test", ApiKeyHeaderName = "X-Test-Key" });
        var auth = new DashboardAuthorizationService(options, NullLogger<DashboardAuthorizationService>.Instance);
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var cs = $"Data Source=notices-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        var factory = new SqliteConnectionFactory(Options.Create(new StorageOptions { Sqlite = new() { ConnectionString = cs } }), services);
        await using var keeper = new SqliteConnection(cs);
        await keeper.OpenAsync();
        var repo = new SqliteNotificationRepository(factory, NullLogger<SqliteNotificationRepository>.Instance);
        for (int i = 0; i < 8; i++)
            await repo.RecordNotificationAsync(new NotificationHistory {
                Id = $"notice-{i}", EventType = i % 2 == 1 ? "alarm" : "other",
                Timestamp = DateTime.UnixEpoch.AddMinutes(i)
            });

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddControllers(m => m.Filters.Add(new DashboardAuthFilter(auth, options.Value.RoutePrefix)))
            .AddApplicationPart(typeof(NotificationRulesController).Assembly)
            .ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new NotificationOnly()))
            .AddControllersAsServices();
        builder.Services.AddSingleton(new NotificationRulesController(repo, null!, NullLogger<NotificationRulesController>.Instance));
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        const string url = "/api/notifications/history?eventType=alarm&pageSize=2&page=";
        using var denied = await http.GetAsync(url + page);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        http.DefaultRequestHeaders.Add("X-Test-Key", "notification-page-test");
        using var doc = JsonDocument.Parse(await http.GetByteArrayAsync(url + page));
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(4, data.GetProperty("total").GetInt32());
        Assert.Equal(page, data.GetProperty("page").GetInt32());
        Assert.Equal(2, data.GetProperty("pageSize").GetInt32());
        Assert.Equal(expectedIds.Split(',', StringSplitOptions.RemoveEmptyEntries),
            data.GetProperty("entries").EnumerateArray().Select(x => x.GetProperty("id").GetString()));
    }

    private sealed class NotificationOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var type in feature.Controllers.ToArray())
                if (type.AsType() != typeof(NotificationRulesController)) feature.Controllers.Remove(type);
        }
    }
}