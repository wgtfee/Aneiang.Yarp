using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Industrial.Gateway.Host.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Industrial.Gateway.Host.Tests;
public sealed class GatewayKeyRingTests
{
    [Fact]
    public void ProductionRequiresProtectedSharedKeys_AndTwoInstancesCanReadBeforeAndAfterRotation()
    {
        var directory=Path.Combine(Path.GetTempPath(),"GatewayKeys_"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var missing=Builder(directory,[]);Assert.Throws<InvalidOperationException>(()=>GatewayKeyRing.Configure(missing));
            var unprotected=Builder(directory,new(){["Gateway:DataProtection:KeyRingPath"]=Path.Combine(directory,"keys")});Assert.Throws<InvalidOperationException>(()=>GatewayKeyRing.Configure(unprotected));
            var old=Certificate(directory,"old");var current=Certificate(directory,"current");
            using var first=Provider(directory,old,null);var proof=first.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture-cookie").Protect("fixture-session");
            using var second=Provider(directory,current,old);Assert.Equal("fixture-session",second.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture-cookie").Unprotect(proof));
            using var third=Provider(directory,old,null);Assert.Equal("fixture-session",third.GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture-cookie").Unprotect(proof));
            using var wrongPurpose=Provider(directory,current,old);Assert.Throws<CryptographicException>(()=>wrongPurpose.GetRequiredService<IDataProtectionProvider>().CreateProtector("another-app").Unprotect(proof));
        }
        finally{Directory.Delete(directory,true);}
    }
    private static WebApplicationBuilder Builder(string directory,Dictionary<string,string?> values){var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Production",ContentRootPath=directory});builder.Configuration.AddInMemoryCollection(values);return builder;}
    private static ServiceProvider Provider(string directory,string certificate,string? previous)
    {
        var builder=Builder(directory,new(){["Gateway:DataProtection:KeyRingPath"]=Path.Combine(directory,"keys"),["Gateway:DataProtection:CertificatePath"]=certificate,["Gateway:DataProtection:CertificatePassword"]="fixture-only",["Gateway:DataProtection:PreviousCertificatePaths:0"]=previous});GatewayKeyRing.Configure(builder);return builder.Services.BuildServiceProvider();
    }
    private static string Certificate(string directory,string name){using var rsa=RSA.Create(2048);var request=new CertificateRequest("CN="+name,rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(30));var path=Path.Combine(directory,name+".pfx");File.WriteAllBytes(path,certificate.Export(X509ContentType.Pfx,"fixture-only"));return path;}
}
