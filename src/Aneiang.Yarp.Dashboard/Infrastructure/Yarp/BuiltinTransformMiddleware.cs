using Aneiang.Yarp.Dashboard.Infrastructure.Middleware;
using Aneiang.Yarp.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Yarp;

/// <summary>
/// Built-in request/response transform middleware.
/// Adds common headers, removes security-sensitive headers, and applies global transforms.
/// Runs before YARP proxy pipeline.
/// </summary>
internal sealed class BuiltinTransformMiddleware : GatewayMiddlewareBase
{
    private readonly BuiltinTransformOptions _options;

    public BuiltinTransformMiddleware(RequestDelegate next, IOptions<BuiltinTransformOptions> options, IOptions<DashboardOptions> dashboardOptions)
        : base(next, dashboardOptions)
    {
        _options = options.Value;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (IsDashboardRequest(context))
            return Next(context);

        // Add X-Request-Id if not present
        if (_options.EnableRequestIdHeader &&
            !context.Request.Headers.ContainsKey("X-Request-Id"))
        {
            var requestId = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
            context.Request.Headers["X-Request-Id"] = requestId;
        }

        // Add X-Forwarded-For
        if (_options.EnableForwardedForHeader)
        {
            var remoteIp = context.Connection.RemoteIpAddress?.ToString();
            if (!string.IsNullOrEmpty(remoteIp))
            {
                var existing = context.Request.Headers["X-Forwarded-For"].ToString();
                context.Request.Headers["X-Forwarded-For"] =
                    string.IsNullOrEmpty(existing) ? remoteIp : $"{existing}, {remoteIp}";
            }
        }

        // A downstream handler can commit headers or flush a stream before it
        // returns. Register now; OnStarting runs after lower callbacks (LIFO).
        if (_options.RemoveServerHeader || _options.RemovePoweredByHeader || _options.AddResponseHeaders != null)
        {
            context.Response.OnStarting(static state =>
            {
                var (response, options) = ((HttpResponse, BuiltinTransformOptions))state;
                var headers = response.Headers;

                // Configured defaults never overwrite an existing value. Removals
                // come last, including if the configured defaults name those headers.
                if (options.AddResponseHeaders is { } additions)
                {
                    foreach (var (key, value) in additions)
                    {
                        if (!headers.ContainsKey(key))
                            headers[key] = value;
                    }
                }

                if (options.RemoveServerHeader)
                    headers.Remove("Server");
                if (options.RemovePoweredByHeader)
                    headers.Remove("X-Powered-By");

                return Task.CompletedTask;
            }, (context.Response, _options));
        }

        return Next(context);
    }
}

