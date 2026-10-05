using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace Industrial.Gateway.Host.Infrastructure;

public static class GatewayKeyRing
{
    public static void Configure(WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection("Gateway:DataProtection");
        var path = section["KeyRingPath"];
        if (string.IsNullOrWhiteSpace(path))
        {
            if (!builder.Environment.IsDevelopment()) throw new InvalidOperationException("生产 Gateway 必须配置 Gateway:DataProtection:KeyRingPath。多实例需共用受保护的密钥目录。");
            path = Path.Combine(builder.Environment.ContentRootPath, "data", "gateway-keyring");
        }
        var protection = builder.Services.AddDataProtection().SetApplicationName("Industrial.Gateway")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.GetFullPath(path)));
        var certificatePath = section["CertificatePath"];
        if (string.IsNullOrWhiteSpace(certificatePath))
        {
            if (!builder.Environment.IsDevelopment()) throw new InvalidOperationException("生产 Gateway 必须配置用于保护共享密钥的证书。");
            return;
        }
        var certificate = new X509Certificate2(certificatePath, section["CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet);
        if (!certificate.HasPrivateKey || certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow)
            throw new InvalidOperationException("Gateway 密钥保护证书必须有效且包含私钥。");
        var previous = section.GetSection("PreviousCertificatePaths").Get<string[]>() ?? [];
        var certificates = previous.Select(value => new X509Certificate2(value, section["CertificatePassword"], X509KeyStorageFlags.EphemeralKeySet)).Prepend(certificate).ToArray();
        if (certificates.Any(value => !value.HasPrivateKey)) throw new InvalidOperationException("保留的 Gateway 密钥保护证书必须包含私钥。");
        protection.ProtectKeysWithCertificate(certificate).UnprotectKeysWithAnyCertificate(certificates);
        builder.Services.AddSingleton(_ => new CertificateOwner(certificates));
    }
    private sealed class CertificateOwner(X509Certificate2[] certificates) : IDisposable
    {
        public void Dispose() { foreach (var certificate in certificates) certificate.Dispose(); }
    }
}
