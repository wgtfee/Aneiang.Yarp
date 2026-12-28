using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Auth;

/// <summary>
/// Manages JWT signing key lifecycle: generates, persists, and retrieves the secret.
/// Ensures the signing key survives application restarts so issued tokens remain valid.
/// </summary>
public sealed class JwtSecretProvider
{
    private readonly string _filePath;
    private readonly ILogger<JwtSecretProvider> _logger;
    private readonly object _initializationGate = new();
    private string? _cachedSecret;

    public JwtSecretProvider(IWebHostEnvironment env, ILogger<JwtSecretProvider> logger)
    {
        _logger = logger;
        var dataDir = Path.Combine(env.ContentRootPath, "Data");
        Directory.CreateDirectory(dataDir);
        _filePath = Path.Combine(dataDir, ".jwt-secret");
    }

    /// <summary>
    /// Returns the JWT signing secret.
    /// Priority: configured value, persisted file, auto-generated and persisted.
    /// </summary>
    /// <param name="configuredSecret">Secret from configuration (null means "auto-generate if needed").</param>
    /// <returns>The active JWT signing secret.</returns>
    public string GetSecret(string? configuredSecret)
    {
        var cached = Volatile.Read(ref _cachedSecret);
        if (cached != null)
            return cached;

        lock (_initializationGate)
        {
            if (_cachedSecret != null)
                return _cachedSecret;

            string resolved;
            if (!string.IsNullOrWhiteSpace(configuredSecret))
            {
                resolved = configuredSecret;
                _logger.LogDebug("Using JWT secret from configuration");
            }
            else
            {
                resolved = LoadOrCreateSecret();
            }

            // Publish only a configured key or one confirmed in persistent storage.
            Volatile.Write(ref _cachedSecret, resolved);
            return resolved;
        }
    }

    private string LoadOrCreateSecret()
    {
        var persisted = TryLoadPersistedSecret();
        if (persisted != null)
            return persisted;

        return PublishGeneratedSecret(GenerateSecret());
    }

    private string? TryLoadPersistedSecret()
    {
        try
        {
            // Retain the original text/BOM handling and the "secret" JSON field.
            // Do not turn access errors into "missing" with File.Exists.
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // A no-clobber rename can make a complete file visible before its
            // DELETE-access handle closes. Do not share writes or retry failures.
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            using var doc = JsonDocument.Parse(reader.ReadToEnd());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("secret", out var secretProp) &&
                secretProp.ValueKind == JsonValueKind.String)
            {
                string? secret;
                try
                {
                    secret = secretProp.GetString();
                }
                catch (InvalidOperationException)
                {
                    // JsonDocument can accept a raw unpaired Unicode escape but
                    // extraction as a string can still fail. Never expose its value.
                    throw KeyStorageFailure("The persisted JWT signing key is empty or invalid.");
                }
                if (!string.IsNullOrWhiteSpace(secret))
                {
                    _logger.LogDebug("JWT secret loaded from {File}", _filePath);
                    return secret;
                }
            }

            throw KeyStorageFailure("The persisted JWT signing key is empty or invalid.");
        }
        catch (FileNotFoundException)
        {
            // Only a genuinely absent path is eligible for first creation.
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Do not attach parse/I/O exceptions: their messages can carry file
            // content or other details that must not enter application logs.
            throw KeyStorageFailure("The persisted JWT signing key cannot be read.");
        }
    }

    // The initial absence check and this method are intentionally separate: a
    // concurrent process can publish between them. Never overwrite the winner.
    internal string PublishGeneratedSecret(string proposedSecret)
    {
        if (string.IsNullOrWhiteSpace(proposedSecret))
            throw new ArgumentException("A generated signing key is required.", nameof(proposedSecret));
        var tempPath = Path.Combine(Path.GetDirectoryName(_filePath)!,
            $".jwt-secret.{Guid.NewGuid():N}.tmp");
        var ownsTemporaryFile = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            // The final path does not exist until the complete JSON payload has
            // been written and flushed. On Windows the file inherits Data ACLs.
            using (var stream = new FileStream(tempPath, options))
            {
                ownsTemporaryFile = true;
                JsonSerializer.Serialize(stream, new { secret = proposedSecret, generatedAt = DateTime.Now });
                stream.Flush(flushToDisk: true);
            }

            // Do not use File.Move(overwrite: false) for this invariant:
            // some .NET Unix versions check existence and then use rename,
            // or fall back to copy. Both can violate atomic no-clobber publication.
            var published = AtomicJwtKeyFile.TryPublish(tempPath, _filePath, out var temporaryRemoved);
            if (temporaryRemoved)
                ownsTemporaryFile = false;

            var persisted = TryLoadPersistedSecret()
                ?? throw KeyStorageFailure("The JWT signing key was not persisted.");
            if (published)
            {
                if (!StringComparer.Ordinal.Equals(persisted, proposedSecret))
                    throw KeyStorageFailure("The newly persisted JWT signing key could not be confirmed.");
                _logger.LogWarning(
                    "JWT signing key generated and persisted to {File}. " +
                    "Tokens signed with a different key cannot be validated. " +
                    "Set Gateway:Dashboard:JwtSecret explicitly in configuration for production.",
                    _filePath);
            }
            else
            {
                _logger.LogDebug("Using the existing persisted JWT signing key after concurrent initialization");
            }

            return persisted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw KeyStorageFailure("The JWT signing key could not be persisted.");
        }
        finally
        {
            // Only remove the unpredictable temp name that we successfully
            // created; never sweep another process's live temporary file.
            if (ownsTemporaryFile)
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError("A temporary JWT signing key file could not be removed");
                    throw KeyStorageFailure("Temporary JWT signing key cleanup failed.");
                }
            }
        }
    }

    private static InvalidOperationException KeyStorageFailure(string reason) =>
        new($"{reason} The existing key was not rotated. Restore valid private key storage or configure Gateway:Dashboard:JwtSecret explicitly.");

    private static string GenerateSecret()
    {
        var bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }
}