using System.Net.Http.Json;
using Industrial.Gateway.Host.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Aneiang.Yarp.Dashboard.Infrastructure.I18n;

namespace Industrial.Gateway.Host.Controllers;

[ApiExplorerSettings(IgnoreApi = true)]
[Route("platform/security")]
public sealed class PlatformSecurityController(IHttpClientFactory httpClientFactory, IConfiguration configuration) : Controller
{
    public const string DashboardCookieScheme = "GatewayDashboard";
    [HttpGet] public IActionResult Index() => SecurityView();
    [HttpGet("sso")] public IActionResult Sso()
    {
        var locale=Request.Cookies["dashboard_locale"]=="en-US"?"en-US":"zh-CN";
        ViewBag.Locale=locale;ViewBag.AllI18nJson=DashboardI18n.AllAsJson(locale);
        return View("~/Views/Platform/SsoLogin.cshtml");
    }
    [HttpGet("callback")] public IActionResult Callback() => SecurityView();
    private IActionResult SecurityView()
    {
        var locale=Request.Cookies["dashboard_locale"]=="en-US"?"en-US":"zh-CN";
        ViewBag.Locale=locale;ViewBag.AllI18nJson=DashboardI18n.AllAsJson(locale);
        ViewBag.ExternalLoginUrl="/platform/security";
        ViewBag.DashboardRoutePrefix=configuration["Gateway:Dashboard:RoutePrefix"]??"platform";
        ViewBag.EnableProxyLogging=configuration.GetValue<bool>("Gateway:Dashboard:EnableProxyLogging");
        return View("~/Views/Platform/Security.cshtml");
    }
    [HttpPost("login")] public Task<IActionResult> Login([FromBody] GatewayLoginRequest request, CancellationToken cancellationToken)
        => Proxy("/account/login", request, true, cancellationToken);
    [HttpPost("mfa/login")] public Task<IActionResult> MfaLogin([FromBody] GatewayMfaLoginRequest request, CancellationToken cancellationToken)
        => Proxy("/account/mfa/login", request, true, cancellationToken);
    [HttpPost("change-password")] public Task<IActionResult> ChangePassword([FromBody] GatewayPasswordChangeRequest request, CancellationToken cancellationToken)
        => Proxy("/account/change-password", request, false, cancellationToken);

    private async Task<IActionResult> Proxy<T>(string path, T payload, bool login, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        using var request = new HttpRequestMessage(HttpMethod.Post, GatewayDashboardSession.Authority(configuration) + path)
            { Content = JsonContent.Create(payload) };
        request.Headers.Add("X-Trace-Id", HttpContext.TraceIdentifier);
        try
        {
            using var upstream = await httpClientFactory.CreateClient(GatewayDashboardSession.HttpClientName).SendAsync(request, ct);
            var cookies = upstream.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
            foreach (var cookie in cookies) Response.Headers.Append("Set-Cookie", cookie);
            var content = await upstream.Content.ReadAsStringAsync(ct);
            if (login && upstream.IsSuccessStatusCode) await GatewayDashboardSession.EstablishAsync(HttpContext, configuration, content, cookies);
            else if (upstream.IsSuccessStatusCode) await HttpContext.SignOutAsync(DashboardCookieScheme);
            return new ContentResult { StatusCode = (int)upstream.StatusCode, ContentType = "application/json", Content = content };
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        { return StatusCode(502, new { error = "身份服务暂不可用，请稍后重试。", traceId = HttpContext.TraceIdentifier }); }
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct = default)
    {
        var session = await HttpContext.AuthenticateAsync(DashboardCookieScheme);
        using var request = new HttpRequestMessage(HttpMethod.Post, GatewayDashboardSession.Authority(configuration) + "/account/logout");
        var cookie = session.Properties?.GetTokenValue(GatewayDashboardSession.CookieToken);
        if (string.IsNullOrWhiteSpace(cookie) && Request.Cookies.TryGetValue(GatewayDashboardSession.CookieName, out var value))
            cookie = GatewayDashboardSession.CookieName + "=" + value;
        if (!string.IsNullOrWhiteSpace(cookie)) request.Headers.Add("Cookie", cookie);
        request.Headers.Add("X-Trace-Id", HttpContext.TraceIdentifier);
        Response.Headers.CacheControl = "no-store";
        try
        {
            using var upstream = await httpClientFactory.CreateClient(GatewayDashboardSession.HttpClientName).SendAsync(request, ct);
            if (upstream.Headers.TryGetValues("Set-Cookie", out var cookies)) foreach (var item in cookies) Response.Headers.Append("Set-Cookie", item);
            if (!upstream.IsSuccessStatusCode) return StatusCode(502, new { error = "本地已退出，IAM 会话撤销未确认，请重试。", traceId = HttpContext.TraceIdentifier });
            return NoContent();
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        { return StatusCode(502, new { error = "本地已退出，IAM 会话撤销未确认，请重试。", traceId = HttpContext.TraceIdentifier }); }
        finally
        {
            await HttpContext.SignOutAsync(DashboardCookieScheme);
            Response.Cookies.Delete(GatewayDashboardSession.CookieName);
            Response.Cookies.Delete("dashboard_token");
        }
    }
}
public sealed record GatewayLoginRequest(string UserName, string Password, string? Tenant = null);
public sealed record GatewayPasswordChangeRequest(string ChangeToken, string NewPassword);
public sealed record GatewayMfaLoginRequest(string ChallengeToken, string Code, bool UseRecoveryCode = false);
