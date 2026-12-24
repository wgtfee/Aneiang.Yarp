using System.Text.Json;
using Aneiang.Yarp.Dashboard.Modules.Notification.Models;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Mvc;

namespace Aneiang.Yarp.Dashboard.Modules.Notification.Controllers;

/// <summary>Write-only webhook credentials with explicit, version-checked mutations.</summary>
[Route("api/notifications/v2")]
[ApiController]
public sealed class NotificationCredentialsV2Controller : ControllerBase
{
    private readonly INotificationRepository _repository;
    private readonly INotificationService _notificationService;

    public NotificationCredentialsV2Controller(INotificationRepository repository, INotificationService notificationService)
    {
        _repository = repository;
        _notificationService = notificationService;
    }

    private IVersionedNotificationChannels? Versioned => _repository as IVersionedNotificationChannels;

    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct)
    {
        if (Versioned is not { } versioned) return Unavailable();
        try
        {
            var channels = (await versioned.ReadChannelsStrictAsync(ct)).Select(Summary).ToArray();
            var map = channels.ToDictionary(c => c.Id, StringComparer.Ordinal);
            var rules = await _repository.GetRulesAsync(ct);
            var global = await _repository.GetGlobalSettingsAsync(ct);
            return Ok(new { code = 200, data = new
            {
                channels,
                rules = rules.Select(r => new
                {
                    id = r.Id, name = r.Name, eventTypes = r.EventTypes, channelIds = r.ChannelIds,
                    enabled = r.Enabled, cooldownSeconds = r.CooldownSeconds, recordToHistory = r.RecordToHistory,
                    targetRouteIds = r.TargetRouteIds, targetClusterIds = r.TargetClusterIds,
                    channels = r.ChannelIds.Where(map.ContainsKey).Select(id => map[id]).ToArray(),
                    createdAt = r.CreatedAt, updatedAt = r.UpdatedAt
                }).ToArray(),
                globalSettings = new GlobalSettingsResponse
                {
                    Enabled = global.Enabled, MaxHistoryRecords = global.MaxHistoryRecords,
                    DefaultTimeoutSeconds = global.DefaultTimeoutSeconds, DefaultRetryCount = global.DefaultRetryCount
                }
            }});
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Unavailable(); } // Never expose credential-bearing storage or model exceptions.
    }

    [HttpPost("channels")]
    public async Task<IActionResult> Create([FromBody] JsonElement request, CancellationToken ct)
    {
        if (!TryRead(request, null, true, out var change)) return Invalid();
        return await ApplyAsync([change], single: true, ct);
    }

    [HttpPut("channels/{id}")]
    public async Task<IActionResult> Update(string id, [FromBody] JsonElement request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || !TryRead(request, id, false, out var change)) return Invalid();
        return await ApplyAsync([change], single: true, ct);
    }

    /// <summary>Atomically applies explicit creates or edits. A failed member writes nothing.</summary>
    [HttpPut("channel-batch")]
    public async Task<IActionResult> Batch([FromBody] JsonElement request, CancellationToken ct)
    {
        if (request.ValueKind != JsonValueKind.Array || request.GetArrayLength() is < 1 or > 100) return Invalid();
        var batch = new List<Change>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in request.EnumerateArray())
        {
            if (!TryRead(item, null, false, out var change) || !ids.Add(change.Id))
                return Invalid();
            batch.Add(change);
        }
        return await ApplyAsync(batch, single: false, ct);
    }

    [HttpDelete("channels/{id}")]
    public async Task<IActionResult> Delete(string id, [FromQuery] string? expectedRevision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(expectedRevision)) return Invalid();
        if (Versioned is not { } versioned) return Unavailable();
        try
        {
            var code = await versioned.MutateChannelsAsync(rows =>
            {
                var index = rows.FindIndex(c => c.Id == id);
                if (index < 0) return (false, 404);
                if (!string.Equals(expectedRevision, rows[index].GetSettingsRevision(), StringComparison.Ordinal))
                    return (false, 409);
                rows.RemoveAt(index);
                return (true, 200);
            }, ct);
            if (code != 200) return Rejected(code);
            _notificationService.InvalidateCache();
            return Ok(new { code = 200, message = "Channel deleted" });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Unavailable(); }
    }

    // Global changes deliberately do not contain or replace channels.
    [HttpPut("global-settings")]
    public async Task<IActionResult> SaveGlobalSettings([FromBody] GlobalSettingsRequest request, CancellationToken ct)
    {
        if (Versioned is null) return Unavailable();
        try
        {
            await _repository.SaveGlobalSettingsAsync(new NotificationGlobalSettings
            {
                Enabled = request.Enabled,
                MaxHistoryRecords = request.MaxHistoryRecords > 0 ? request.MaxHistoryRecords : 500,
                DefaultTimeoutSeconds = request.DefaultTimeoutSeconds > 0 ? request.DefaultTimeoutSeconds : 10,
                DefaultRetryCount = request.DefaultRetryCount >= 0 ? request.DefaultRetryCount : 1
            }, ct);
            _notificationService.InvalidateCache();
            return Ok(new { code = 200, message = "Settings saved" });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Unavailable(); }
    }

    private async Task<IActionResult> ApplyAsync(IReadOnlyList<Change> changes, bool single, CancellationToken ct)
    {
        if (Versioned is not { } versioned) return Unavailable();
        try
        {
            var result = await versioned.MutateChannelsAsync<Outcome>(rows =>
            {
                var summaries = new List<ChannelSummary>();
                foreach (var change in changes)
                {
                    var index = rows.FindIndex(c => c.Id == change.Id);
                    if (change.Create && index >= 0) return (false, new Outcome(409, []));
                    if (!change.Create && index < 0) return (false, new Outcome(404, []));
                    var current = index < 0 ? null : rows[index];
                    if (current is not null && !string.Equals(current.GetSettingsRevision(), change.ExpectedRevision, StringComparison.Ordinal))
                        return (false, new Outcome(409, []));

                    var url = change.UrlOperation == "preserve" ? current!.Url : change.Url!;
                    if (string.IsNullOrWhiteSpace(url) && (change.Enabled || change.Create))
                        return (false, new Outcome(400, []));
                    var channel = new NotificationChannel
                    {
                        Id = change.Id, Name = change.Name, Type = change.Type, Enabled = change.Enabled,
                        Url = url, CreatedAt = current?.CreatedAt ?? DateTime.Now,
                        Secret = change.SecretOperation switch
                        {
                            "preserve" => current!.Secret,
                            "replace" => change.Secret,
                            _ => null
                        }
                    };
                    channel.MarkSettingsUpdated();
                    if (current is null) rows.Add(channel);
                    else rows[index] = channel;
                    summaries.Add(Summary(channel));
                }
                return (true, new Outcome(200, summaries));
            }, ct);
            if (result.Code != 200) return Rejected(result.Code);
            _notificationService.InvalidateCache();
            object data = single ? result.Channels[0] : new { channels = result.Channels };
            return Ok(new { code = 200, data });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return Unavailable(); }
    }

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "id", "name", "type", "enabled", "expectedRevision", "urlOperation", "url", "secretOperation", "secret"
    };

    private static bool TryRead(JsonElement json, string? routeId, bool createOnly, out Change change)
    {
        try { return TryReadCore(json, routeId, createOnly, out change); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // Invalid encoded strings must produce a generic client error without exposing the input.
            change = default!;
            return false;
        }
    }

    private static bool TryReadCore(JsonElement json, string? routeId, bool createOnly, out Change change)
    {
        change = default!;
        if (json.ValueKind != JsonValueKind.Object) return false;
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in json.EnumerateObject())
            if (!Allowed.Contains(property.Name) || !properties.TryAdd(property.Name, property.Value))
                return false;
        string? Text(string key) => properties.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

        var id = Text("id");
        if (properties.ContainsKey("id") && string.IsNullOrWhiteSpace(id)) return false;
        if (createOnly && id is not null) return false;
        if (routeId is not null && id is not null && !string.Equals(routeId, id, StringComparison.Ordinal)) return false;
        id = routeId ?? id;
        var creating = id is null;
        if (createOnly && !creating) return false;

        var revision = Text("expectedRevision");
        if (creating ? properties.ContainsKey("expectedRevision") : string.IsNullOrWhiteSpace(revision) || revision.Length > 80)
            return false;

        var name = Text("name");
        var typeText = Text("type");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256 ||
            !Enum.TryParse<NotificationChannelType>(typeText, true, out var type) || !Enum.IsDefined(type))
            return false;
        if (!properties.TryGetValue("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;

        var urlOp = Text("urlOperation");
        var url = Text("url");
        if (urlOp == "replace")
        {
            if (string.IsNullOrWhiteSpace(url) || url.Length > 8192 ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                string.IsNullOrWhiteSpace(uri.Host)) return false;
        }
        else if (urlOp != "preserve" || creating || properties.ContainsKey("url")) return false;

        var secretOp = Text("secretOperation");
        var secret = Text("secret");
        if (secretOp == "replace")
        {
            if (string.IsNullOrWhiteSpace(secret) || secret.Length > 8192) return false;
        }
        else if (secretOp is not ("preserve" or "clear") || (creating && secretOp == "preserve") || properties.ContainsKey("secret"))
            return false;

        change = new Change(id ?? Guid.NewGuid().ToString("N")[..12], creating, revision,
            name, type, enabled.GetBoolean(), urlOp!, url, secretOp!, secret);
        return true;
    }

    private static ChannelSummary Summary(NotificationChannel c) => new(c.Id, c.Name, c.Type.ToString(), c.Enabled,
        !string.IsNullOrEmpty(c.Url), !string.IsNullOrEmpty(c.Secret), c.GetSettingsRevision(), c.CreatedAt, c.UpdatedAt);

    private IActionResult Invalid() => BadRequest(new { code = 400, message = "Invalid channel operation or missing required field" });
    private IActionResult Unavailable() => StatusCode(503, new { code = 503, message = "Versioned notification settings unavailable" });
    private IActionResult Rejected(int code) => code switch
    {
        404 => NotFound(new { code, message = "Channel not found" }),
        409 => Conflict(new { code, message = "Channel changed; reload settings before editing" }),
        _ => Invalid()
    };

    private sealed record Change(string Id, bool Create, string? ExpectedRevision, string Name,
        NotificationChannelType Type, bool Enabled, string UrlOperation, string? Url,
        string SecretOperation, string? Secret);

    private sealed record Outcome(int Code, IReadOnlyList<ChannelSummary> Channels);

    // Explicit response projection: credentials never appear in this type, including batch and nested rule details.
    private sealed record ChannelSummary(string Id, string Name, string Type, bool Enabled, bool HasUrl,
        bool HasSecret, string Revision, DateTime CreatedAt, DateTime UpdatedAt);
}