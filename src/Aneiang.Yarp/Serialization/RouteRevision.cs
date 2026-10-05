using System.Security.Cryptography;
using System.Text;
using Yarp.ReverseProxy.Configuration;

namespace Aneiang.Yarp.Serialization;

/// <summary>Revision of the complete effective route, including policy metadata.</summary>
public static class RouteRevision
{
    public static string For(RouteConfig route) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(YarpJsonConfig.SerializeRoute(route))));
}
