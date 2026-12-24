using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Auth;
using Aneiang.Yarp.Dashboard.Modules.Notification.Controllers;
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

public sealed class NotificationCredentialsV2Tests
{
    private const string Secret1 = "SYNTHETIC_ONLY_SECRET_ONE";
    private const string Secret2 = "SYNTHETIC_ONLY_SECRET_TWO";
    private const string Url1 = "https://example.invalid/hook?access_token=SYNTHETIC_ONLY_URL_ONE";
    private const string Url2 = "https://example.invalid/hook?access_token=SYNTHETIC_ONLY_URL_TWO";

    [Fact]
    public async Task V2SettingsNeverReturnsUrlOrSecretIncludingNestedRuleChannels()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("channel1");
        await fixture.Repository.SaveRuleAsync(new NotificationRule { Id = "rule1", Name = "rule", ChannelIds = ["channel1"] });
        using var denied = await fixture.Anonymous.GetAsync("/api/notifications/v2/settings");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var v2 = await fixture.Read("/api/notifications/v2/settings");
        var data = v2.RootElement.GetProperty("data");
        var channel = Assert.Single(data.GetProperty("channels").EnumerateArray());
        Safe(channel, true, true);
        var nested = Assert.Single(Assert.Single(data.GetProperty("rules").EnumerateArray()).GetProperty("channels").EnumerateArray());
        Safe(nested, true, true);
        Assert.DoesNotContain("SYNTHETIC_ONLY", v2.RootElement.GetRawText());
        using var old = await fixture.Read("/api/notifications/settings");
        var legacy = Assert.Single(old.RootElement.GetProperty("data").GetProperty("channels").EnumerateArray());
        Assert.Equal(Url1, legacy.GetProperty("url").GetString());
        Assert.Equal(Secret1, legacy.GetProperty("secret").GetString());
    }

    [Fact]
    public async Task ExplicitCreatePreserveReplaceClearAndStaleVersion()
    {
        await using var fixture = await Fixture.Create();
        using var create = await fixture.Send(HttpMethod.Post, "/api/notifications/v2/channels",
            new { name = "new", type = "Generic", enabled = true, urlOperation = "replace", url = Url1, secretOperation = "replace", secret = Secret1 }, HttpStatusCode.OK);
        var created = create.RootElement.GetProperty("data");
        Safe(created, true, true);
        var id = created.GetProperty("id").GetString()!;
        var rev1 = created.GetProperty("revision").GetString()!;
        Assert.True(Guid.TryParseExact(rev1, "N", out _));

        using var preserve = await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channels/" + id,
            Edit(rev1, "preserved", "preserve", null, "preserve", null), HttpStatusCode.OK);
        var rev2 = preserve.RootElement.GetProperty("data").GetProperty("revision").GetString()!;
        Assert.NotEqual(rev1, rev2);
        var stored = (await fixture.Repository.GetChannelAsync(id))!;
        Assert.Equal(Secret1, stored.Secret);
        Assert.Equal(Url1, stored.Url);
        Assert.Equal("preserved", stored.Name);

        using var replace = await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channels/" + id,
            Edit(rev2, "changed", "replace", Url2, "replace", Secret2), HttpStatusCode.OK);
        var replaced = replace.RootElement.GetProperty("data");
        Safe(replaced, true, true);
        var rev3 = replaced.GetProperty("revision").GetString()!;
        using var stale = await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channels/" + id,
            Edit(rev2, "stale", "preserve", null, "clear", null), HttpStatusCode.Conflict);
        stored = (await fixture.Repository.GetChannelAsync(id))!;
        Assert.Equal(Secret2, stored.Secret);
        Assert.Equal(Url2, stored.Url);

        using var clear = await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channels/" + id,
            Edit(rev3, "cleared", "preserve", null, "clear", null), HttpStatusCode.OK);
        Safe(clear.RootElement.GetProperty("data"), true, false);
        stored = (await fixture.Repository.GetChannelAsync(id))!;
        Assert.Null(stored.Secret);
        Assert.Equal(Url2, stored.Url);
        using var settings = await fixture.Read("/api/notifications/v2/settings");
        Assert.DoesNotContain("SYNTHETIC_ONLY", settings.RootElement.GetRawText());
    }

    [Fact]
    public async Task InvalidAndContradictoryOperationsNeverWrite()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("channel1");
        var rev = (await fixture.Repository.GetChannelAsync("channel1"))!.GetSettingsRevision();
        var badCreate = new object[]
        {
            new { name = "bad", type = "Generic", enabled = true, urlOperation = "preserve", secretOperation = "clear" },
            new { name = "bad", type = "Generic", enabled = true, urlOperation = "replace", url = Url1, secretOperation = "preserve" },
            new { name = "bad", type = "Generic", enabled = true, urlOperation = "replace", url = Url1, secretOperation = "replace" },
            new { name = "bad", type = "Generic", enabled = true, urlOperation = "replace", url = "file:///synthetic", secretOperation = "clear" }
        };
        foreach (var request in badCreate)
            using (await fixture.Send(HttpMethod.Post, "/api/notifications/v2/channels", request, HttpStatusCode.BadRequest)) { }
        var badEdit = new[]
        {
            Edit(rev,"a","preserve",Url2,"preserve",null),
            Edit(rev,"a","preserve",null,"clear",Secret2),
            Edit(rev,"a","preserve",null,"replace",null),
            Edit("","a","preserve",null,"preserve",null),
            Edit(rev,"a","replace",null,"preserve",null),
            Edit(rev,"a","clear",null,"preserve",null)
        };
        foreach (var request in badEdit)
            using (await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channels/channel1", request, HttpStatusCode.BadRequest)) { }
        var current = Assert.Single(await fixture.Repository.GetChannelsAsync());
        Assert.Equal(rev, current.GetSettingsRevision());
        Assert.Equal(Secret1, current.Secret);
        Assert.Equal(Url1, current.Url);
    }

    [Fact]
    public async Task BatchConflictRollsBackAllMembersAndSuccessfulBatchReturnsMetadataOnly()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("first");
        await fixture.Seed("second");
        var firstRev = (await fixture.Repository.GetChannelAsync("first"))!.GetSettingsRevision();
        var secondRev = (await fixture.Repository.GetChannelAsync("second"))!.GetSettingsRevision();
        var a = Edit(firstRev,"first changed","preserve",null,"replace",Secret2); a["id"] = "first";
        var b = Edit("stale","second changed","preserve",null,"clear",null); b["id"] = "second";
        using (await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channel-batch", new[] { a, b }, HttpStatusCode.Conflict)) { }
        Assert.Equal(Secret1, (await fixture.Repository.GetChannelAsync("first"))!.Secret);
        Assert.Equal(firstRev, (await fixture.Repository.GetChannelAsync("first"))!.GetSettingsRevision());
        Assert.Equal(Secret1, (await fixture.Repository.GetChannelAsync("second"))!.Secret);
        b["expectedRevision"] = secondRev;
        var c = new Dictionary<string, object?> { ["name"] = "third", ["type"] = "Generic", ["enabled"] = true,
            ["urlOperation"] = "replace", ["url"] = Url1, ["secretOperation"] = "clear" };
        using var ok = await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channel-batch", new[] { a, b, c }, HttpStatusCode.OK);
        Assert.Equal(3, ok.RootElement.GetProperty("data").GetProperty("channels").GetArrayLength());
        Assert.DoesNotContain("SYNTHETIC_ONLY", ok.RootElement.GetRawText());
        Assert.Equal(Secret2, (await fixture.Repository.GetChannelAsync("first"))!.Secret);
        Assert.Null((await fixture.Repository.GetChannelAsync("second"))!.Secret);
        Assert.Equal(3, (await fixture.Repository.GetChannelsAsync()).Count);
    }

    [Fact]
    public async Task CompetingRevisionsAndLegacyRuleGlobalWritesDoNotLoseCredentials()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("channel1");
        var rev = (await fixture.Repository.GetChannelAsync("channel1"))!.GetSettingsRevision();
        // Each real request resolves its own repository instance and connection.
        var replace = fixture.Http.PutAsJsonAsync("/api/notifications/v2/channels/channel1",
            Edit(rev,"replace won","replace",Url2,"replace",Secret2));
        var clear = fixture.Http.PutAsJsonAsync("/api/notifications/v2/channels/channel1",
            Edit(rev,"clear won","preserve",null,"clear",null));
        var rules = fixture.Http.PostAsJsonAsync("/api/notifications/rules",
            new { name = "rule", eventTypes = new[] { "AddRoute" }, channelIds = new[] { "channel1" }, enabled = true });
        var global = fixture.Http.PutAsJsonAsync("/api/notifications/settings",
            new { globalSettings = new { enabled = false, maxHistoryRecords = 42, defaultTimeoutSeconds = 5, defaultRetryCount = 0 } });
        await Task.WhenAll(replace, clear, rules, global);
        using var rr = await replace;
        using var cr = await clear;
        using var gr = await global;
        using var ur = await rules;
        Assert.Equal(HttpStatusCode.OK, gr.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ur.StatusCode);
        Assert.Contains(HttpStatusCode.OK, new[] { rr.StatusCode, cr.StatusCode });
        Assert.Contains(HttpStatusCode.Conflict, new[] { rr.StatusCode, cr.StatusCode });
        var stored = (await fixture.Repository.GetChannelAsync("channel1"))!;
        var won = rr.StatusCode == HttpStatusCode.OK;
        Assert.Equal(won ? Secret2 : null, stored.Secret);
        Assert.Equal(won ? Url2 : Url1, stored.Url);
        Assert.Equal(won ? "replace won" : "clear won", stored.Name);
        Assert.NotEqual(rev, stored.GetSettingsRevision());
        Assert.Equal(42, (await fixture.Repository.GetGlobalSettingsAsync()).MaxHistoryRecords);
        Assert.Equal("rule", Assert.Single(await fixture.Repository.GetRulesAsync()).Name);
    }

    [Fact]
    public async Task LegacyV1KeepAndWholeReplacementSemanticsRemainCompatible()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("channel1");
        // Existing V1 update preserves when secret absent/empty, unlike its batch full replacement.
        using (await fixture.Send(HttpMethod.Put, "/api/notifications/channels/channel1",
            new { name = "legacy", type = "Generic", url = Url2, enabled = true }, HttpStatusCode.OK)) { }
        Assert.Equal(Secret1, (await fixture.Repository.GetChannelAsync("channel1"))!.Secret);
        using (await fixture.Send(HttpMethod.Put, "/api/notifications/channels/channel1",
            new { name = "legacy", type = "Generic", url = Url2, enabled = true, secret = "" }, HttpStatusCode.OK)) { }
        Assert.Equal(Secret1, (await fixture.Repository.GetChannelAsync("channel1"))!.Secret);
        using (await fixture.Send(HttpMethod.Put, "/api/notifications/settings", new
        {
            channels = new[] { new { id = "channel1", name = "bulk", type = "Generic", url = Url1, enabled = true } }
        }, HttpStatusCode.OK)) { }
        Assert.Null((await fixture.Repository.GetChannelAsync("channel1"))!.Secret);
        using var created = await fixture.Send(HttpMethod.Post, "/api/notifications/channels",
            new { name = "legacy create", type = "Generic", url = Url2, enabled = true, secret = Secret2 }, HttpStatusCode.OK);
        Assert.Equal(Secret2, created.RootElement.GetProperty("data").GetProperty("secret").GetString());
        Assert.Equal(Url2, created.RootElement.GetProperty("data").GetProperty("url").GetString());
    }

    [Fact]
    public async Task LegacySinglePreserveAndV2ReplaceArbitrateWithoutStaleSecretOverwrite()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("channel1");
        var rev = (await fixture.Repository.GetChannelAsync("channel1"))!.GetSettingsRevision();
        var a = fixture.Http.PutAsJsonAsync("/api/notifications/v2/channels/channel1",
            Edit(rev, "v2", "preserve", null, "replace", Secret2));
        var b = fixture.Http.PutAsJsonAsync("/api/notifications/channels/channel1",
            new { name = "legacy", type = "Generic", url = Url1, enabled = true });
        await Task.WhenAll(a,b);
        using var ar = await a;
        using var br = await b;
        Assert.Equal(HttpStatusCode.OK, br.StatusCode);
        Assert.Contains(ar.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        Assert.Equal(ar.StatusCode == HttpStatusCode.OK ? Secret2 : Secret1,
            (await fixture.Repository.GetChannelAsync("channel1"))!.Secret);
    }

    [Fact]
    public async Task VersionedReadFailsClosedOnMalformedStoreAndMutationRollsBack()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("channel1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Repository.MutateChannelsAsync<bool>(rows =>
        {
            rows[0].Secret = Secret2;
            throw new InvalidOperationException("synthetic cancellation");
        }));
        Assert.Equal(Secret1, (await fixture.Repository.GetChannelAsync("channel1"))!.Secret);
        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        const string malformed = "[\"SYNTHETIC_ONLY_SECRET_BROKEN";
        command.CommandText = "UPDATE notification_settings SET channels=@raw WHERE id='notification_settings'";
        command.Parameters.AddWithValue("@raw", malformed);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        using var denied = await fixture.Send(HttpMethod.Get, "/api/notifications/v2/settings", null, HttpStatusCode.ServiceUnavailable);
        Assert.DoesNotContain("SYNTHETIC_ONLY", denied.RootElement.GetRawText());
        using (await fixture.Send(HttpMethod.Post, "/api/notifications/v2/channels",
            new { name = "new", type = "Generic", enabled = true, urlOperation = "replace", url = Url1, secretOperation = "clear" },
            HttpStatusCode.ServiceUnavailable)) { }
        command.CommandText = "SELECT channels FROM notification_settings WHERE id='notification_settings'";
        command.Parameters.Clear();
        Assert.Equal(malformed, await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task LegacyRevisionIsNotSecretDerivedAndStaleDeleteIsRejected()
    {
        await using var fixture = await Fixture.Create();
        // Directly simulate an existing pre-V2 channel with no stored version.
        var time=DateTime.UnixEpoch;
        var legacy=JsonSerializer.Serialize(new[] { new { id = "legacy", name = "legacy", type = 1,
            url=Url1, secret=Secret1, enabled=true, createdAt=time, updatedAt=time } });
        await fixture.Repository.SaveSettingsAsync(new NotificationSettingsEntity { Channels=legacy, Enabled=true });
        using var view = await fixture.Read("/api/notifications/v2/settings");
        var summary = Assert.Single(view.RootElement.GetProperty("data").GetProperty("channels").EnumerateArray());
        Safe(summary,true,true);
        var rev = summary.GetProperty("revision").GetString()!;
        Assert.StartsWith("legacy-",rev);
        using var update = await fixture.Send(HttpMethod.Put,"/api/notifications/v2/channels/legacy",
            Edit(rev,"changed","preserve",null,"replace",Secret2),HttpStatusCode.OK);
        var fresh = update.RootElement.GetProperty("data").GetProperty("revision").GetString()!;
        Assert.True(Guid.TryParseExact(fresh,"N",out _));
        using (await fixture.Send(HttpMethod.Delete,"/api/notifications/v2/channels/legacy?expectedRevision="+rev,null,HttpStatusCode.Conflict)) {}
        Assert.NotNull(await fixture.Repository.GetChannelAsync("legacy"));
        using (await fixture.Send(HttpMethod.Delete,"/api/notifications/v2/channels/legacy?expectedRevision="+fresh,null,HttpStatusCode.OK)) {}
        Assert.Null(await fixture.Repository.GetChannelAsync("legacy"));
    }

    [Fact]
    public async Task AmbiguousStoredFieldsAndInvalidRevisionFailClosed()
    {
        await using var fixture = await Fixture.Create();
        // Keep the required timestamps valid so each corrupt field is rejected for its own reason.
        const string times = "\"createdAt\":\"2026-01-01T00:00:00Z\",\"updatedAt\":\"2026-01-01T00:00:00Z\"";
        var malformed = new[] {
            "[{\"id\":\"x\"," + times + ",\"secret\":\"SYNTHETIC_ONLY_ONE\",\"Secret\":\"SYNTHETIC_ONLY_TWO\"}]",
            "[{\"id\":\"x\"," + times + ",\"settingsRevision\":\"SYNTHETIC_ONLY_INVALID_VERSION\"}]",
            "[{\"id\":\"x\"," + times + "},{\"id\":\"x\"," + times + "}]",
            "[{\"id\":\"x\"," + times + ",\"name\":\"\\uD800\"}]",
            ""
        };
        foreach (var raw in malformed)
        {
            await fixture.Repository.SaveSettingsAsync(new NotificationSettingsEntity { Channels = raw });
            using (await fixture.Send(HttpMethod.Get, "/api/notifications/v2/settings", null, HttpStatusCode.ServiceUnavailable)) { }
            using (await fixture.Send(HttpMethod.Post, "/api/notifications/v2/channels",
                new { name="new",type="Generic",enabled=true,urlOperation="replace",url=Url1,secretOperation="clear" },
                HttpStatusCode.ServiceUnavailable)) { }
            Assert.Equal(raw, (await fixture.Repository.LoadSettingsAsync())!.Channels);
        }
    }

    [Theory]
    [InlineData("id")]
    [InlineData("updatedAt")]
    [InlineData("createdAt")]
    [InlineData("validRevisionMissingUpdatedAt")]
    [InlineData("invalidUpdatedAt")]
    public async Task MissingPersistedIdentityOrTimeDoesNotGenerateValuesOrAllowOtherEdits(string missing)
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("valid");
        var valid = (await fixture.Repository.GetChannelAsync("valid"))!;
        var revision = valid.GetSettingsRevision();
        var malformed = new Dictionary<string, object?>
        {
            ["id"] = "legacy", ["name"] = "legacy", ["type"] = 1, ["url"] = Url1,
            ["secret"] = Secret1, ["enabled"] = true, ["createdAt"] = DateTime.UnixEpoch,
            ["updatedAt"] = DateTime.UnixEpoch
        };
        if (missing == "validRevisionMissingUpdatedAt")
        {
            malformed["settingsRevision"] = Guid.NewGuid().ToString("N");
            malformed.Remove("updatedAt");
        }
        else if (missing == "invalidUpdatedAt")
        {
            malformed["updatedAt"] = "bad-time";
        }
        else malformed.Remove(missing);

        var raw = JsonSerializer.Serialize(new object[] { valid, malformed },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await fixture.Repository.SaveSettingsAsync(new NotificationSettingsEntity { Channels = raw });
        using (await fixture.Send(HttpMethod.Get, "/api/notifications/v2/settings", null, HttpStatusCode.ServiceUnavailable)) { }
        using (await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channels/valid",
            Edit(revision, "must not persist", "preserve", null, "preserve", null), HttpStatusCode.ServiceUnavailable)) { }
        Assert.Equal(raw, (await fixture.Repository.LoadSettingsAsync())!.Channels);
    }

    [Fact]
    public async Task StoredBlobIsNotAnEmptyChannelListAndIsNeverOverwritten()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("valid");
        var raw = System.Text.Encoding.UTF8.GetBytes("[{\"id\":\"SYNTHETIC_ONLY_BLOB\"}]");
        await using var connection = new SqliteConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE notification_settings SET channels=@raw WHERE id='notification_settings'";
        command.Parameters.Add("@raw", SqliteType.Blob).Value = raw;
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        using (await fixture.Send(HttpMethod.Get, "/api/notifications/v2/settings", null, HttpStatusCode.ServiceUnavailable)) { }
        using (await fixture.Send(HttpMethod.Post, "/api/notifications/v2/channels", new
        {
            name = "new", type = "Generic", enabled = true, urlOperation = "replace", url = Url1, secretOperation = "clear"
        }, HttpStatusCode.ServiceUnavailable)) { }
        command.CommandText = "SELECT channels FROM notification_settings WHERE id='notification_settings'";
        command.Parameters.Clear();
        Assert.Equal(raw, Assert.IsType<byte[]>(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task ActualNullChannelStorageIsEmptyAndCanBeConfigured()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Repository.SaveSettingsAsync(new NotificationSettingsEntity { Channels = null });
        using var read = await fixture.Read("/api/notifications/v2/settings");
        Assert.Equal(0, read.RootElement.GetProperty("data").GetProperty("channels").GetArrayLength());
        using var create = await fixture.Send(HttpMethod.Post, "/api/notifications/v2/channels", new
        {
            name = "new", type = "Generic", enabled = true, urlOperation = "replace", url = Url1, secretOperation = "clear"
        }, HttpStatusCode.OK);
        Assert.Single(await fixture.Repository.GetChannelsAsync());
    }

    [Fact]
    public async Task IllFormedUnicodeInputReturnsControlledBadRequestWithoutWriting()
    {
        await using var fixture = await Fixture.Create();
        const string raw = """
            {"name":"\uD800","type":"Generic","enabled":true,"urlOperation":"replace","url":"https://example.invalid/","secretOperation":"replace","secret":"SYNTHETIC_ONLY_UNICODE"}
            """;
        using var body = new StringContent(raw, System.Text.Encoding.UTF8, "application/json");
        using var response = await fixture.Http.PostAsync("/api/notifications/v2/channels", body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("SYNTHETIC_ONLY", await response.Content.ReadAsStringAsync());
        Assert.Empty(await fixture.Repository.GetChannelsAsync());
    }

    [Fact]
    public async Task LegacyChannelNamedBatchCanBeEditedInV2()
    {
        await using var fixture = await Fixture.Create();
        await fixture.Seed("batch");
        var revision = (await fixture.Repository.GetChannelAsync("batch"))!.GetSettingsRevision();
        using var updated = await fixture.Send(HttpMethod.Put, "/api/notifications/v2/channels/batch",
            Edit(revision, "renamed", "preserve", null, "preserve", null), HttpStatusCode.OK);
        Safe(updated.RootElement.GetProperty("data"), true, true);
        Assert.Equal("renamed", (await fixture.Repository.GetChannelAsync("batch"))!.Name);
    }

    private static Dictionary<string,object?> Edit(string rev,string name,string urlOp,string? url,string secretOp,string? secret)
    {
        var result = new Dictionary<string,object?> { ["expectedRevision"]=rev,["name"]=name,["type"]="Generic",
            ["enabled"]=true,["urlOperation"]=urlOp,["secretOperation"]=secretOp };
        if (url is not null) result["url"] = url;
        if (secret is not null) result["secret"] = secret;
        return result;
    }

    private static void Safe(JsonElement channel,bool hasUrl,bool hasSecret)
    {
        Assert.Equal(hasUrl,channel.GetProperty("hasUrl").GetBoolean());
        Assert.Equal(hasSecret,channel.GetProperty("hasSecret").GetBoolean());
        Assert.False(channel.TryGetProperty("url",out _));
        Assert.False(channel.TryGetProperty("secret",out _));
        Assert.DoesNotContain("SYNTHETIC_ONLY",channel.GetRawText());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly ServiceProvider _services;
        private readonly string _db;
        public SqliteNotificationRepository Repository { get; }
        public HttpClient Http { get; }
        public HttpClient Anonymous { get; }
        public string ConnectionString { get; }

        private Fixture(WebApplication app,ServiceProvider services,string db,string cs,SqliteNotificationRepository repo)
        {
            _app=app;_services=services;_db=db;ConnectionString=cs;Repository=repo;
            var address=new Uri(app.Urls.Single());
            Anonymous=new HttpClient(new HttpClientHandler{UseProxy=false}){BaseAddress=address};
            Anonymous.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            Http=new HttpClient(new HttpClientHandler{UseProxy=false}){BaseAddress=address};
            Http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            Http.DefaultRequestHeaders.Add("X-Test-Key","v2-credential-test");
        }

        public static async Task<Fixture> Create()
        {
            var db=Path.Combine(Path.GetTempPath(),"notification-v2-"+Guid.NewGuid().ToString("N")+".db");
            var cs=new SqliteConnectionStringBuilder {DataSource=db,Pooling=false,DefaultTimeout=15}.ToString();
            var services=new ServiceCollection().AddLogging().BuildServiceProvider();
            var factory=new SqliteConnectionFactory(Options.Create(new StorageOptions{Sqlite=new(){ConnectionString=cs}}),services);
            var repo=new SqliteNotificationRepository(factory,NullLogger<SqliteNotificationRepository>.Instance);
            await repo.GetChannelsAsync();
            var options=Options.Create(new DashboardOptions{AuthMode=DashboardAuthMode.ApiKey,ApiKey="v2-credential-test",ApiKeyHeaderName="X-Test-Key"});
            var auth=new DashboardAuthorizationService(options,NullLogger<DashboardAuthorizationService>.Instance);
            var builder=WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0));
            builder.Services.AddControllers(m=>m.Filters.Add(new DashboardAuthFilter(auth,options.Value.RoutePrefix)))
                .AddApplicationPart(typeof(NotificationCredentialsV2Controller).Assembly)
                .ConfigureApplicationPartManager(m=>m.FeatureProviders.Add(new ControllersOnly()))
                .AddControllersAsServices();
            builder.Services.AddTransient<INotificationRepository>(_=>new SqliteNotificationRepository(factory,NullLogger<SqliteNotificationRepository>.Instance));
            builder.Services.AddSingleton<INotificationService>(NullNotificationService.Instance);
            var app=builder.Build();
            app.MapControllers();
            await app.StartAsync();
            return new Fixture(app,services,db,cs,repo);
        }

        public async Task Seed(string id) => await Repository.SaveChannelAsync(new NotificationChannel
        {
            Id=id,Name=id,Url=Url1,Secret=Secret1,Enabled=true,Type=NotificationChannelType.Generic
        });

        public async Task<JsonDocument> Read(string path)=>await Send(HttpMethod.Get,path,null,HttpStatusCode.OK);

        public async Task<JsonDocument> Send(HttpMethod method,string path,object? body,HttpStatusCode expected)
        {
            using var request=new HttpRequestMessage(method,path);
            if(body is not null)request.Content=JsonContent.Create(body);
            using var response=await Http.SendAsync(request);
            var raw=await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(expected,response.StatusCode);
            var document=JsonDocument.Parse(raw);
            if(path.StartsWith("/api/notifications/v2",StringComparison.Ordinal))
                Assert.DoesNotContain("SYNTHETIC_ONLY",document.RootElement.GetRawText());
            return document;
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();Anonymous.Dispose();await _app.DisposeAsync();await _services.DisposeAsync();
            foreach(var suffix in new[]{"","-wal","-shm","-journal"})
            {
                var path=_db+suffix;if(File.Exists(path))File.Delete(path);
            }
        }
    }

    private sealed class ControllersOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature feature)
        {
            foreach(var type in feature.Controllers.ToArray())
                if(type.AsType()!=typeof(NotificationCredentialsV2Controller)&&type.AsType()!=typeof(NotificationChannelsController)&&type.AsType()!=typeof(NotificationRulesController))
                    feature.Controllers.Remove(type);
        }
    }
}