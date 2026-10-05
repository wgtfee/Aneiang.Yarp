using System.Net;
using System.Security.Claims;
using Industrial.Gateway.Host.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

// Production controller with HTTP and authentication test doubles; no real IAM service.
public sealed class PlatformSecurityControllerTests
{
    [Theory]
    [InlineData("{\"authenticated\":true,\"passwordChangeRequired\":false}",false)]
    [InlineData("{\"authenticated\":false,\"passwordChangeRequired\":true,\"changeToken\":\"proof\"}",false)]
    [InlineData("{\"authenticated\":true,\"passwordChangeRequired\":true}",false)]
    [InlineData("{\"authenticated\":\"true\"}",false)]
    [InlineData("{}",false)]
    [InlineData("broken",false)]
    [InlineData("[]",false)]
    public async Task OnlyExplicitUnrestrictedLogin_CreatesDashboardSession(string body,bool expected)
    {
        var auth=new Sessions();var wire=new Wire(body);var controller=Create(auth,wire);
        var result=Assert.IsType<ContentResult>(await controller.Login(new("admin","fixture-password"),default));
        Assert.Equal(200,result.StatusCode);Assert.Equal(expected?1:0,auth.SignIns);Assert.Equal(expected?0:1,auth.SignOuts);
        Assert.Equal("/account/login",wire.Path);Assert.Equal("no-store",controller.Response.Headers.CacheControl.ToString());
    }
    [Fact]
    public async Task FailedLogin_DoesNotCreateDashboardSession()
    {
        var auth=new Sessions();var controller=Create(auth,new Wire("{}",HttpStatusCode.Unauthorized));
        Assert.Equal(401,Assert.IsType<ContentResult>(await controller.Login(new("admin","wrong"),default)).StatusCode);Assert.Equal(0,auth.SignIns);
    }
    [Fact]
    public async Task RequiredChange_ForwardsOnlyBodyProofAndClearsLocalSessionOnSuccess()
    {
        var auth=new Sessions();var wire=new Wire("{\"passwordChanged\":true,\"requiresLogin\":true}");var controller=Create(auth,wire);
        Assert.Equal(200,Assert.IsType<ContentResult>(await controller.ChangePassword(new("limited-proof","new-password"),default)).StatusCode);
        Assert.Equal("/account/change-password",wire.Path);Assert.Contains("limited-proof",wire.Body);Assert.Equal(0,auth.SignIns);Assert.Equal(1,auth.SignOuts);
    }
    [Fact]
    public async Task SwitchingToNonOperator_ClearsPreviousDashboardSession()
    {
        var auth=new Sessions();var controller=Create(auth,new Wire("{\"authenticated\":true}"));
        await controller.Login(new("ordinary-user","fixture-password"),default);
        Assert.Equal(0,auth.SignIns);Assert.Equal(1,auth.SignOuts);
    }
    private static PlatformSecurityController Create(Sessions auth,Wire wire)=>new(new Clients(wire),new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Iam:Authority","https://iam.test"}}).Build())
    {ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext{RequestServices=new ServiceCollection().AddSingleton<IAuthenticationService>(auth).BuildServiceProvider()}}};
    private sealed class Clients(Wire wire):IHttpClientFactory{public HttpClient CreateClient(string name)=>new(wire,false);}
    private sealed class Wire(string body,HttpStatusCode status=HttpStatusCode.OK):HttpMessageHandler
    {
        public string? Path,Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {Path=request.RequestUri!.AbsolutePath;Body=request.Content is null?null:await request.Content.ReadAsStringAsync(ct);return new(status){Content=new StringContent(body,System.Text.Encoding.UTF8,"application/json")};}
    }
    private sealed class Sessions:IAuthenticationService
    {
        public int SignIns,SignOuts;
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context,string? scheme)=>Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context,string? scheme,AuthenticationProperties? properties)=>Task.CompletedTask;
        public Task ForbidAsync(HttpContext context,string? scheme,AuthenticationProperties? properties)=>Task.CompletedTask;
        public Task SignInAsync(HttpContext context,string? scheme,ClaimsPrincipal principal,AuthenticationProperties? properties){SignIns++;return Task.CompletedTask;}
        public Task SignOutAsync(HttpContext context,string? scheme,AuthenticationProperties? properties){SignOuts++;return Task.CompletedTask;}
    }
}