namespace Industrial.Gateway.Host.Infrastructure;

public static class GatewayCutoverMode
{
    public static bool IsCentralized(string? configuredMode, bool production)
    {
        if (string.Equals(configuredMode, "Centralized", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(configuredMode, "Migration", StringComparison.OrdinalIgnoreCase) ||
            (configuredMode is null && !production))
            return false;

        throw new InvalidOperationException(
            "Set Gateway:Security:CutoverMode explicitly to Migration or Centralized.");
    }
}
