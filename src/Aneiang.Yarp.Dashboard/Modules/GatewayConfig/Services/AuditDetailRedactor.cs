using System.Buffers;
using System.Text;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Modules.Dashboard.Services;
using Aneiang.Yarp.Services;

namespace Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;

/// <summary>Applies the existing credential-field and assignment policies to audit details.</summary>
internal static class AuditDetailRedactor
{
    private const string Marker = "***REDACTED***";
    // Return a valid JSON string, not incomplete or guessed audit fields.
    private const string Malformed = "\"***REDACTED: malformed audit JSON***\"";

    public static string? Redact(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;

        // Legacy plaintext remains readable, subject to the existing assignment redaction.
        var first = value.AsSpan().TrimStart()[0];
        if (first is not ('{' or '[' or '"'))
            return SafeErrorMessages.Redact(value);

        try
        {
            using var doc = JsonDocument.Parse(value);
            if (!NeedsRedaction(doc.RootElement))
                return value; // Preserve the original bytes and formatting when no policy matches.

            var buffer = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(buffer);
            WriteRedacted(writer, doc.RootElement);
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (JsonException)
        {
            // Older text-level masking or a truncated/too-deep input can leave broken JSON.
            return Malformed;
        }
        catch (ArgumentException)
        {
            return Malformed;
        }
        catch (InvalidOperationException)
        {
            // For example, an invalid escaped Unicode string that cannot be decoded.
            return Malformed;
        }
    }

    private static bool IsSensitiveField(string name) =>
        LogSanitizer.IsDefaultSensitiveJsonField(name) ||
        name.Equals("pwd", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("api_key", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("access-token", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("refresh-token", StringComparison.OrdinalIgnoreCase);

    private static bool NeedsRedaction(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var field in value.EnumerateObject())
                {
                    if (IsSensitiveField(field.Name))
                    {
                        if (field.Value.ValueKind != JsonValueKind.String || field.Value.GetString() != Marker)
                            return true;
                    }
                    else if (NeedsRedaction(field.Value))
                        return true;
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    if (NeedsRedaction(item)) return true;
                return false;
            case JsonValueKind.String:
                var text = value.GetString()!;
                return !string.Equals(text, SafeErrorMessages.Redact(text), StringComparison.Ordinal);
            default:
                return false;
        }
    }

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var field in value.EnumerateObject())
                {
                    writer.WritePropertyName(field.Name);
                    if (IsSensitiveField(field.Name))
                        writer.WriteStringValue(Marker);
                    else
                        WriteRedacted(writer, field.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    WriteRedacted(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                // Decode the JSON value before text masking, then encode it as JSON again.
                writer.WriteStringValue(SafeErrorMessages.Redact(value.GetString()));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}