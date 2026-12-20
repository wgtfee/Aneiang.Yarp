using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Serialization;

/// <summary>Revision of the complete effective route, including policy metadata.</summary>
public static class RouteRevision
{
    public static string For(RouteConfig route) => HashCanonicalJson(YarpJsonConfig.SerializeRoute(route));

    /// <summary>
    /// Captures the native JSON and its revision from the same canonical serialization.
    /// </summary>
    public static (JsonElement NativeConfig, string Revision) Snapshot(RouteConfig route)
    {
        var native = JsonSerializer.SerializeToElement(route, YarpJsonConfig.Options);
        return (native, HashCanonicalJson(native.GetRawText()));
    }

    private static string HashCanonicalJson(string json) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(json)));
}
