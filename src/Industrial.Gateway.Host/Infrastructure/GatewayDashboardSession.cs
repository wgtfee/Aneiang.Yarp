using System.Globalization;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Industrial.Gateway.Host.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Industrial.Gateway.Host.Infrastructure;

// The IAM cookie is held inside the encrypted Gateway ticket, never in browser storage.
public static class GatewayDashboardSession
{
    public const string HttpClientName = "Industrial.Gateway.Iam";
    public const string CookieName = "industrial-iam-session";
    public const string CookieToken = "iam_session_cookie";
    public const string VersionClaim = "iam_credential_version";
    public static bool IsOperator(IConfiguration configuration, string? name) => !string.IsNullOrWhiteSpace(name)
        && (configuration.GetSection("Gateway:Dashboard:AllowedUsers").Get<string[]>() ?? ["admin"])
            .Any(x => string.Equals(x?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    public static async Task EstablishAsync(HttpContext context, IConfiguration configuration, string body, IEnumerable<string> cookies)
    {
        SessionResponse? result = null;
        try { result = JsonSerializer.Deserialize<SessionResponse>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { }
        var cookie = cookies.Select(x => x.Split(';', 2)[0]).FirstOrDefault(x => x.StartsWith(CookieName + "=", StringComparison.Ordinal));
        if (result?.Authenticated != true || result.PasswordChangeRequired || result.MfaRequired
            || !IsOperator(configuration, result.UserName) || !Guid.TryParse(result.UserId, out _)
            || !Guid.TryParseExact(result.SessionId, "N", out _) || result.CredentialVersion < 1
            || result.SessionExpiresAt <= DateTimeOffset.UtcNow || !ValidCookie(cookie))
        {
            await context.SignOutAsync(PlatformSecurityController.DashboardCookieScheme);
            return;
        }
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.Name, result.UserName!), new Claim("sub", result.UserId!), new Claim("sid", result.SessionId!),
            new Claim(VersionClaim, result.CredentialVersion.ToString(CultureInfo.InvariantCulture)),
            new Claim("identity_source", "Platform"), new Claim("gateway_dashboard", "true")
        ], PlatformSecurityController.DashboardCookieScheme, ClaimTypes.Name, ClaimTypes.Role));
        var properties = new AuthenticationProperties { IsPersistent = false, AllowRefresh = false,
            ExpiresUtc = result.SessionExpiresAt < DateTimeOffset.UtcNow.AddHours(1) ? result.SessionExpiresAt : DateTimeOffset.UtcNow.AddHours(1) };
        properties.StoreTokens([new AuthenticationToken { Name = CookieToken, Value = cookie! }]);
        await context.SignInAsync(PlatformSecurityController.DashboardCookieScheme, principal, properties);
    }

    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var http = context.HttpContext;
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var cookie = context.Properties.GetTokenValue(CookieToken);
        var valid = false;
        if (ValidCookie(cookie))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Authority(configuration) + "/account/session");
                request.Headers.Add("Cookie", cookie);
                request.Headers.Add("X-Trace-Id", http.TraceIdentifier);
                using var response = await http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName)
                    .SendAsync(request, http.RequestAborted);
                if (response.IsSuccessStatusCode)
                {
                    var current = await response.Content.ReadFromJsonAsync<SessionResponse>(cancellationToken: http.RequestAborted);
                    valid = current is not null && context.Principal is not null && current.UserId == context.Principal.FindFirst("sub")?.Value
                        && current.SessionId == context.Principal.FindFirst("sid")?.Value
                        && current.CredentialVersion.ToString(CultureInfo.InvariantCulture) == context.Principal.FindFirst(VersionClaim)?.Value
                        && current.SessionExpiresAt > DateTimeOffset.UtcNow && IsOperator(configuration, current.UserName);
                }
            }
            catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
            { http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("GatewayDashboardSession").LogWarning("IAM session validation unavailable. TraceId: {TraceId}", http.TraceIdentifier); }
        }
        if (!valid)
        {
            context.RejectPrincipal();
            await http.SignOutAsync(PlatformSecurityController.DashboardCookieScheme);
        }
    }
    public static async Task<bool> AuthorizeAsync(HttpContext http, AuthenticationProperties properties)
    {
        var cookie = properties.GetTokenValue(CookieToken);
        if (!ValidCookie(cookie)) return false;
        try
        {
            var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
            using var request = new HttpRequestMessage(HttpMethod.Get, Authority(configuration) + "/account/gateway-access");
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("X-Trace-Id", http.TraceIdentifier);
            using var response = await http.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName)
                .SendAsync(request, http.RequestAborted);
            if (!response.IsSuccessStatusCode) return false;
            var access = await response.Content.ReadFromJsonAsync<GatewayAccess>(cancellationToken: http.RequestAborted);
            http.Items["Gateway.CanEdit"] = access?.CanEdit == true;
            return GatewayIamPermissionAuthorizer.RequiresViewOnly(http.Request) ? access?.CanView == true : access?.CanEdit == true;
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("GatewayDashboardSession")
                .LogWarning("IAM Gateway permission evaluation unavailable. TraceId: {TraceId}", http.TraceIdentifier);
            return false;
        }
    }
    private sealed record GatewayAccess(bool CanView, bool CanEdit);
    public static string Authority(IConfiguration configuration) => (configuration["Iam:Authority"] ?? "http://localhost:5100").TrimEnd('/');
    private static bool ValidCookie(string? value) => value is not null && value.StartsWith(CookieName + "=", StringComparison.Ordinal)
        && value.Length > CookieName.Length + 1 && value.Length <= 16000
        && value.All(c => c > 32 && c < 127 && c is not ';' and not ',');
    public sealed record SessionResponse(bool Authenticated, bool PasswordChangeRequired, bool MfaRequired, string? UserId,
        string? UserName, string? SessionId, long CredentialVersion, DateTimeOffset SessionExpiresAt);
}
