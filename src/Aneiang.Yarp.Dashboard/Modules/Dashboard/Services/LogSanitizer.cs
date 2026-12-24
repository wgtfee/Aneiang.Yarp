using Aneiang.Yarp.Dashboard.Infrastructure;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace Aneiang.Yarp.Dashboard.Modules.Dashboard.Services;

/// <summary>
/// Service for sanitizing sensitive information from log entries.
/// Handles header blacklisting, query parameter filtering, and JSON field sanitization.
/// Optimized with cached HashSets and pre-allocated collections.
/// </summary>
public sealed class LogSanitizer
{
    private static readonly HashSet<string> _defaultHeaderBlacklist = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie",
        "X-Api-Key", "X-Auth-Token", "Location", "Content-Location", "Referer", "Link", "Refresh"
    };

    private static readonly HashSet<string> _defaultJsonFieldSanitizeList = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "token", "secret", "apikey", "api-key", "access_token", "refresh_token",
        "accessToken", "refreshToken", "clientSecret", "client_secret", "id_token", "idToken",
        "authorization", "credential", "cookie", "sessionId", "session_id", "private_key"
    };

    // Audit details share the declared default body-field policy, not custom proxy body settings.
    internal static bool IsDefaultSensitiveJsonField(string name) => _defaultJsonFieldSanitizeList.Contains(name);

    // Cached options values to avoid repeated property access
    private readonly int _maxBodyLength;
    private readonly HashSet<string> _headerBlacklist;
    private readonly HashSet<string> _jsonFieldSanitizeList;

    /// <summary>
    /// Initializes a new instance of LogSanitizer.
    /// Pre-computes and caches all hash sets for optimal performance.
    /// </summary>
    /// <param name="options">Dashboard options.</param>
    public LogSanitizer(IOptions<DashboardOptions> options)
    {
        var opt = options.Value;
        _maxBodyLength = opt.LogMaxBodyLength;

        _headerBlacklist = new HashSet<string>(_defaultHeaderBlacklist, StringComparer.OrdinalIgnoreCase);
        if (opt.LogHeaderBlacklist is not null)
            _headerBlacklist.UnionWith(opt.LogHeaderBlacklist);

        _jsonFieldSanitizeList = new HashSet<string>(_defaultJsonFieldSanitizeList, StringComparer.OrdinalIgnoreCase);
        if (opt.LogJsonFieldSanitizeList is not null)
            _jsonFieldSanitizeList.UnionWith(opt.LogJsonFieldSanitizeList);
    }

    /// <summary>
    /// Sanitizes request/response headers by removing blacklisted headers.
    /// Returns HeaderList (lightweight List of KeyValuePair) instead of Dictionary
    /// to eliminate Dictionary hash table overhead (buckets + entries arrays).
    /// For 5-10 headers, saves ~200-400 bytes per instance.
    /// </summary>
    /// <param name="headers">Original headers.</param>
    /// <returns>Sanitized headers as HeaderList.</returns>
    public HeaderList? SanitizeHeaders(IHeaderDictionary? headers)
    {
        if (headers == null)
            return null;

        var sanitized = new HeaderList(headers.Count);

        foreach (var header in headers)
        {
            sanitized.Add(header.Key, _headerBlacklist.Contains(header.Key)
                ? "***REDACTED***"
                : header.Value.ToString());
        }

        return sanitized;
    }

    /// <summary>Query strings are omitted from proxy logs, including unknown fields.</summary>
    public string? SanitizeQueryString(string? queryString) => string.IsNullOrEmpty(queryString) ? queryString : null;

    // Keep the destination address useful for diagnostics without persisting credentials, queries, or fragments.
    internal static string? SanitizeDownstreamUrl(string? value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        return null;
    }

    /// <summary>Sanitize complete structured JSON. Omit bodies that cannot be safely processed.</summary>
    public string? SanitizeJsonBody(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return body;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                return null;

            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            WriteSanitizedJson(writer, doc.RootElement);
            writer.Flush();
            return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            // Invalid or partial input is never recorded verbatim.
            return null;
        }
    }

    /// <summary>
    /// Truncates text to maximum allowed length.
    /// </summary>
    /// <param name="text">Original text.</param>
    /// <param name="truncated">Output indicating if text was truncated.</param>
    /// <returns>Truncated text.</returns>
    public string? TruncateText(string? text, out bool truncated)
    {
        truncated = false;

        if (string.IsNullOrEmpty(text))
            return text;

        if (text.Length <= _maxBodyLength)
            return text;

        truncated = true;
        return text.Substring(0, _maxBodyLength) + "\n... [TRUNCATED]";
    }

    private void WriteSanitizedJson(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (_jsonFieldSanitizeList.Contains(property.Name))
                    writer.WriteStringValue("***REDACTED***");
                else
                    WriteSanitizedJson(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
                WriteSanitizedJson(writer, item);
            writer.WriteEndArray();
        }
        else
        {
            element.WriteTo(writer);
        }
    }
}
