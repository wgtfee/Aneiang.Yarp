using System.Diagnostics;
using System.Runtime.CompilerServices;
using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Infrastructure.Middleware;
using Aneiang.Yarp.Dashboard.Infrastructure.Plugin;
using Aneiang.Yarp.Dashboard.Infrastructure.State;
using Aneiang.Yarp.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.IO;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Model;

namespace Aneiang.Yarp.Dashboard.Modules.Retry.Middleware;

/// <summary>Retries expressly enabled routes only while the original response is uncommitted.</summary>
public sealed class RequestRetryMiddleware : GatewayMiddlewareBase
{
    private const int MaxReplayRequestBytes = 1024 * 1024;
    private readonly ILogger<RequestRetryMiddleware> _logger;
    private readonly RetryOptions _options;
    private readonly ICircuitStateStore _circuitStore;
    private readonly ConditionalWeakTable<RouteConfig, RetryOptions> _routeOptions = new();
    private readonly ConditionalWeakTable<RouteConfig, RetryOptions>.CreateValueCallback _parseRouteOptions;

    public RequestRetryMiddleware(
        RequestDelegate next,
        ILogger<RequestRetryMiddleware> logger,
        IOptions<RetryOptions> options,
        IOptions<DashboardOptions> dashOptions,
        IGatewayPluginManager pluginManager,
        RecyclableMemoryStreamManager memoryStreamManager,
        ICircuitStateStore circuitStore,
        IDynamicYarpConfigService? yarpConfig = null)
        : base(next, dashOptions, pluginManager, yarpConfig)
    {
        _logger = logger;
        _options = options.Value;
        _circuitStore = circuitStore;
        _parseRouteOptions = ParseRouteOptions;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var feature = context.Features.Get<IReverseProxyFeature>();
        var route = feature?.Route?.Config;
        if (IsDashboardRequest(context) || !IsPluginEnabled("request-retry") ||
            route?.Metadata is not { } metadata || !metadata.TryGetValue("Retry:Enabled", out var rawEnabled) ||
            !bool.TryParse(rawEnabled, out var enabled) || !enabled)
        {
            await Next(context);
            return;
        }
        var options = GetEffectiveOptions(route);
        var clusterId = route.ClusterId;
        var candidates = feature!.AvailableDestinations;
        try
        {
            await ExecuteAsync(context, Next, options,
                () => !string.IsNullOrEmpty(clusterId) &&
                    _circuitStore.IsCircuitOpen(clusterId, clusterUid: ResolveClusterUid(clusterId)),
                attempt =>
                {
                    if (options.UseDifferentDestination && feature.ProxiedDestination is { } previous)
                    {
                        var alternative = candidates.Where(destination => destination != previous).ToArray();
                        if (alternative.Length > 0)
                            feature.AvailableDestinations = alternative;
                    }
                    _logger.LogDebug("Retry {Attempt}/{MaxRetries} for route {RouteId}",
                        attempt, options.DefaultMaxRetries, route.RouteId);
                });
        }
        finally
        {
            if (options.UseDifferentDestination && !ReferenceEquals(feature.AvailableDestinations, candidates))
                feature.AvailableDestinations = candidates;
        }
    }

    // No response buffering: Kestrel's HasStarted is the response commitment boundary.
    internal static async Task ExecuteAsync(HttpContext context, RequestDelegate next, RetryOptions options,
        Func<bool> isCircuitOpen, Action<int>? beforeRetry = null)
    {
        var request = context.Request;
        var response = context.Response;
        var safeRead = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) ||
            HttpMethods.IsOptions(request.Method);
        var mayHaveBody = context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ??
            (request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding"));

        if (options.DefaultMaxRetries <= 0 || (!safeRead && !options.RetryNonIdempotent) ||
            (mayHaveBody && (request.ContentLength is null or <= 0 or > MaxReplayRequestBytes)) ||
            IsStreaming(context))
        {
            await next(context);
            return;
        }

        if (mayHaveBody)
            request.EnableBuffering(bufferThreshold: 64 * 1024, bufferLimit: MaxReplayRequestBytes);
        var requestStart = mayHaveBody ? request.Body.Position : 0;
        var initialHeaders = response.Headers.ToArray();
        var initialStatus = response.StatusCode;
        var start = Stopwatch.GetTimestamp();
        var retryWindow = TimeSpan.FromSeconds(options.TimeoutSeconds);

        for (var attempt = 0; ; attempt++)
        {
            await next(context);
            if (attempt >= options.DefaultMaxRetries || response.HasStarted ||
                response.StatusCode < 400 || !options.DefaultRetryStatusCodes.Contains(response.StatusCode) ||
                context.RequestAborted.IsCancellationRequested || isCircuitOpen())
                return;

            var delay = TimeSpan.FromMilliseconds((options.BackoffBaseMs << attempt) +
                Random.Shared.Next(options.BackoffJitterMs));
            if (Stopwatch.GetElapsedTime(start) + delay >= retryWindow)
                return;

            try
            {
                await Task.Delay(delay, context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return;
            }

            // Retain the last response if there is no next attempt, including a circuit
            // that opened during backoff or an elapsed retry budget.
            if (context.RequestAborted.IsCancellationRequested || response.HasStarted ||
                isCircuitOpen() || Stopwatch.GetElapsedTime(start) >= retryWindow)
                return;

            if (mayHaveBody)
                request.Body.Position = requestStart;
            beforeRetry?.Invoke(attempt + 1);
            response.StatusCode = initialStatus;
            response.Headers.Clear();
            foreach (KeyValuePair<string, StringValues> header in initialHeaders)
                response.Headers[header.Key] = header.Value;
            response.Headers["X-Retry-Count"] = (attempt + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            context.Features.Set<IForwarderErrorFeature>(null);
        }
    }

    private static bool IsStreaming(HttpContext context)
    {
        var request = context.Request;
        return context.WebSockets.IsWebSocketRequest ||
            request.Headers.ContainsKey("Upgrade") || request.Headers.ContainsKey("Range") ||
            request.Headers.Accept.Any(value => value?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true) ||
            request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;
    }

    private RetryOptions GetEffectiveOptions(RouteConfig route) =>
        // The publisher replaces RouteConfig and its policy metadata together on reload.
        // Do not cache by RouteId: the same ID can acquire a different policy.
        _routeOptions.GetValue(route, _parseRouteOptions);

    private RetryOptions ParseRouteOptions(RouteConfig route)
    {
        var statusCodes = new List<int>(_options.DefaultRetryStatusCodes);
        if (GetValue(route, "RetryOnStatusCodes") is { } configuredCodes)
        {
            var parsed = configuredCodes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(code => int.TryParse(code, out var status) ? status : 0)
                .Where(status => status is >= 400 and <= 599)
                .Distinct()
                .ToList();
            if (parsed.Count > 0)
                statusCodes = parsed;
        }

        return new RetryOptions
        {
            DefaultMaxRetries = GetInt(route, "MaxRetries", _options.DefaultMaxRetries, 0, 5),
            BackoffBaseMs = GetInt(route, "BackoffBaseMs", _options.BackoffBaseMs, 0, 5000),
            BackoffJitterMs = GetInt(route, "BackoffJitterMs", _options.BackoffJitterMs, 0, 1000),
            TimeoutSeconds = GetInt(route, "TimeoutSeconds", _options.TimeoutSeconds, 1, 300),
            UseDifferentDestination = GetBool(route, "UseDifferentDestination", _options.UseDifferentDestination),
            RetryNonIdempotent = GetBool(route, "RetryNonIdempotent", _options.RetryNonIdempotent),
            DefaultRetryStatusCodes = statusCodes
        };
    }

    private static string? GetValue(RouteConfig route, string name) =>
        route.Metadata is { } metadata && metadata.TryGetValue($"Retry:{name}", out var value) ? value : null;

    private static bool GetBool(RouteConfig route, string name, bool fallback) =>
        bool.TryParse(GetValue(route, name), out var value) ? value : fallback;

    private static int GetInt(RouteConfig route, string name, int fallback, int min, int max) =>
        Math.Clamp(int.TryParse(GetValue(route, name), out var value) ? value : fallback, min, max);
}
