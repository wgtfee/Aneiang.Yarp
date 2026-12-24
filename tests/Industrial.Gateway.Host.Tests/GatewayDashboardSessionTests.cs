using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Industrial.Gateway.Host.Controllers;
using Industrial.Gateway.Host.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
namespace Industrial.Gateway.Host.Tests;

public sealed class GatewayDashboardSessionTests
{
    private const string User="f93f8a4c-33c0-4e39-9c31-19077ab7fd8a", Sid="1596a40f8d8645e5b279f0d480a0b1c6";
    private static string Body(string userName="admin",string sid=Sid,long version=1)=>JsonSerializer.Serialize(new
        {authenticated=true,userId=User,userName,sessionId=sid,credentialVersion=version,sessionExpiresAt=DateTimeOffset.UtcNow.AddHours(2)});
    [Fact]
    public async Task Login_UsesTrustedIdentityAndKeepsIamCookieOnlyInsideGatewayTicket()
    {
        var auth=new Sessions();var config=Configuration();var context=Context(auth,new Wire(Body()));
        await GatewayDashboardSession.EstablishAsync(context,config,Body(),["industrial-iam-session=OpaqueFixture; HttpOnly; Path=/"]);
        Assert.Equal(User,auth.Principal!.FindFirst("sub")!.Value);Assert.Equal(Sid,auth.Principal.FindFirst("sid")!.Value);
        Assert.Equal("industrial-iam-session=OpaqueFixture",auth.Properties!.GetTokenValue(GatewayDashboardSession.CookieToken));
        Assert.True(auth.Properties.ExpiresUtc<=DateTimeOffset.UtcNow.AddHours(1));
        await GatewayDashboardSession.EstablishAsync(context,config,Body("ordinary"),["industrial-iam-session=OpaqueFixture"]);
        Assert.Equal(1,auth.SignIns);Assert.Equal(1,auth.SignOuts);
    }
    [Theory]
    [InlineData(200,Sid,1,true)]
    [InlineData(401,Sid,1,false)]
    [InlineData(200,"2596a40f8d8645e5b279f0d480a0b1c6",1,false)]
    [InlineData(200,Sid,2,false)]
    [InlineData(503,Sid,1,false)]
    public async Task Validation_RejectsRevokedChangedOrUnavailableIamSession(int status,string sid,long version,bool accepted)
    {
        var auth=new Sessions();var wire=new Wire(Body(sid:sid,version:version),(HttpStatusCode)status);var http=Context(auth,wire);
        var properties=new AuthenticationProperties();properties.StoreTokens([new AuthenticationToken{Name=GatewayDashboardSession.CookieToken,Value="industrial-iam-session=OpaqueFixture"}]);
        var principal=new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub",User),new Claim("sid",Sid),new Claim(GatewayDashboardSession.VersionClaim,"1")],"test"));
        var validation=new CookieValidatePrincipalContext(http,new AuthenticationScheme("GatewayDashboard",null,typeof(CookieAuthenticationHandler)),new(),new AuthenticationTicket(principal,properties,"GatewayDashboard"));
        await GatewayDashboardSession.ValidateAsync(validation);
        Assert.Equal(accepted,validation.Principal is not null);Assert.Equal(accepted?0:1,auth.SignOuts);
        Assert.Equal("/account/session",wire.Path);Assert.Equal("industrial-iam-session=OpaqueFixture",wire.Cookie);
    }
    [Fact]
    public async Task MfaProxy_EstablishesSessionAndLogoutAlwaysClearsLocalTicketWhenIamFails()
    {
        var auth=new Sessions();var wire=new Wire(Body());var context=Context(auth,wire);
        var controller=new PlatformSecurityController(new Clients(wire),Configuration()){ControllerContext=new(){HttpContext=context}};
        await controller.MfaLogin(new("challenge","123456"),default);Assert.Equal(1,auth.SignIns);Assert.Equal("/account/mfa/login",wire.Path);
        wire.Status=HttpStatusCode.ServiceUnavailable;auth.Result=AuthenticateResult.Success(new AuthenticationTicket(auth.Principal!,auth.Properties!,"GatewayDashboard"));
        await controller.Logout();Assert.Equal(1,auth.SignOuts);Assert.Equal("/account/logout",wire.Path);Assert.NotNull(wire.Cookie);
    }
    [Theory]
    [InlineData("GET",true,false,200,true)]
    [InlineData("POST",true,false,200,false)]
    [InlineData("DELETE",true,false,200,false)]
    [InlineData("PUT",true,true,200,true)]
    [InlineData("GET",false,false,200,false)]
    [InlineData("GET",true,true,401,false)]
    [InlineData("GET",true,true,503,false)]
    public async Task CookieAuthorization_ReReadsLiveViewAndEditCapabilities(string method,bool view,bool edit,int status,bool expected)
    {
        var wire=new Wire(JsonSerializer.Serialize(new{canView=view,canEdit=edit}),(HttpStatusCode)status);
        var http=Context(new Sessions(),wire);http.Request.Method=method;
        var properties=new AuthenticationProperties();properties.StoreTokens([new AuthenticationToken{Name=GatewayDashboardSession.CookieToken,Value="industrial-iam-session=OpaqueFixture"}]);
        Assert.Equal(expected,await GatewayDashboardSession.AuthorizeAsync(http,properties));
        Assert.Equal("/account/gateway-access",wire.Path);Assert.Equal("industrial-iam-session=OpaqueFixture",wire.Cookie);
        if(status==200)Assert.Equal(edit,http.Items["Gateway.CanEdit"]);
    }
    [Fact]
    public async Task CookieAuthorization_RejectsMissingCookieAndAcceptsReadOnlyHealthNegotiation()
    {
        var wire=new Wire("{\"canView\":true,\"canEdit\":false}");var http=Context(new Sessions(),wire);
        Assert.False(await GatewayDashboardSession.AuthorizeAsync(http,new()));Assert.Null(wire.Path);
        var properties=new AuthenticationProperties();properties.StoreTokens([new AuthenticationToken{Name=GatewayDashboardSession.CookieToken,Value="industrial-iam-session=OpaqueFixture"}]);
        http.Request.Method="POST";http.Request.Path="/platform/hubs/health/negotiate";
        Assert.True(await GatewayDashboardSession.AuthorizeAsync(http,properties));
    }
    [Theory]
    [InlineData("/platform/api/settings/database")]
    [InlineData("/platform/api/ai/settings")]
    [InlineData("/platform/api/notifications/settings")]
    [InlineData("/platform/api/notifications/v2/settings")]
    [InlineData("/platform/api/notifications/v2/settings/")]
    [InlineData("/platform/api/notifications/settings/")]
    [InlineData("/platform/api/config/export")]
    public async Task ViewOnlyCookie_CannotDownloadCredentialsOrRawConfiguration(string path)
    {
        var wire=new Wire("{\"canView\":true,\"canEdit\":false}");var http=Context(new Sessions(),wire);
        http.Request.Method="GET";http.Request.Path=path;
        var properties=new AuthenticationProperties();properties.StoreTokens([new AuthenticationToken{Name=GatewayDashboardSession.CookieToken,Value="industrial-iam-session=OpaqueFixture"}]);
        Assert.False(await GatewayDashboardSession.AuthorizeAsync(http,properties));
    }
    private static IConfiguration Configuration()=>new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Iam:Authority","https://iam.test"}}).Build();
    private static DefaultHttpContext Context(Sessions auth,Wire wire)=>new(){RequestServices=new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(Configuration()).AddSingleton<IAuthenticationService>(auth).AddSingleton<IHttpClientFactory>(new Clients(wire)).BuildServiceProvider()};
    private sealed class Clients(Wire wire):IHttpClientFactory{public HttpClient CreateClient(string name){Assert.Equal(GatewayDashboardSession.HttpClientName,name);return new(wire,false);}}
    private sealed class Wire(string body,HttpStatusCode status=HttpStatusCode.OK):HttpMessageHandler
    {
        public string? Path,Cookie;public HttpStatusCode Status=status;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Path=request.RequestUri!.AbsolutePath;Cookie=request.Headers.TryGetValues("Cookie",out var values)?values.Single():null;
            var response=new HttpResponseMessage(Status){Content=new StringContent(body,System.Text.Encoding.UTF8,"application/json")};
            response.Headers.Add("Set-Cookie","industrial-iam-session=OpaqueFixture; HttpOnly; Path=/");return Task.FromResult(response);
        }
    }
    private sealed class Sessions:IAuthenticationService
    {
        public int SignIns,SignOuts;public ClaimsPrincipal? Principal;public AuthenticationProperties? Properties;public AuthenticateResult Result=AuthenticateResult.NoResult();
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext c,string? s)=>Task.FromResult(Result);
        public Task ChallengeAsync(HttpContext c,string? s,AuthenticationProperties? p)=>Task.CompletedTask;
        public Task ForbidAsync(HttpContext c,string? s,AuthenticationProperties? p)=>Task.CompletedTask;
        public Task SignInAsync(HttpContext c,string? s,ClaimsPrincipal principal,AuthenticationProperties? properties){SignIns++;Principal=principal;Properties=properties;return Task.CompletedTask;}
        public Task SignOutAsync(HttpContext c,string? s,AuthenticationProperties? p){SignOuts++;return Task.CompletedTask;}
    }
}
