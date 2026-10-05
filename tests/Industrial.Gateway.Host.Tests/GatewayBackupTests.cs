using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Industrial.Gateway.Host.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Industrial.Gateway.Host.Tests;
public sealed class GatewayBackupTests
{
    [Fact]
    public async Task SnapshotRestoresSQLiteAndEncryptedKeysWithoutChangingTheSource_AndRejectsCorruption()
    {
        var directory=Path.Combine(Path.GetTempPath(),"GatewayBackup_"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var source=Path.Combine(directory,"live.db");
            await using(var connection=new SqliteConnection("Data Source="+source+";Pooling=False")){await connection.OpenAsync();using var command=connection.CreateCommand();command.CommandText="CREATE TABLE Config(Id TEXT PRIMARY KEY,Value TEXT);INSERT INTO Config VALUES('fixture','preserved')";await command.ExecuteNonQueryAsync();}
            using var rsa=RSA.Create(2048);var request=new CertificateRequest("CN=fixture",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);using var certificate=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),DateTimeOffset.UtcNow.AddDays(30));var pfx=Path.Combine(directory,"fixture.pfx");File.WriteAllBytes(pfx,certificate.Export(X509ContentType.Pfx,"fixture-only"));
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Gateway:Storage:Sqlite:ConnectionString"]="Data Source="+source,["Gateway:DataProtection:KeyRingPath"]=Path.Combine(directory,"keys"),["Gateway:DataProtection:CertificatePath"]=pfx,["Gateway:DataProtection:CertificatePassword"]="fixture-only",["GATEWAY_BACKUP_DIRECTORY"]=Path.Combine(directory,"backup"),["GATEWAY_OPS_OPERATOR"]="fixture-operator",["GATEWAY_OPS_REASON"]="Isolation restore drill"}).Build();
            var before=File.ReadAllBytes(source);var output=new StringWriter();Assert.Equal(0,await GatewayBackupCommand.RunAsync("backup",config,output));Assert.Equal(0,await GatewayBackupCommand.RunAsync("restore-drill",config,output));Assert.Equal(before,File.ReadAllBytes(source));
            Assert.True(File.Exists(Path.Combine(directory,"backup","restore-drill-result.json")));Assert.DoesNotContain("fixture-only",output.ToString());
            File.AppendAllText(Path.Combine(directory,"backup","gateway.db"),"corrupted");Assert.Equal(1,await GatewayBackupCommand.RunAsync("restore-drill",config,output));Assert.Equal(before,File.ReadAllBytes(source));
            Assert.Equal(1,await GatewayBackupCommand.RunAsync("backup",config,output));
        }
        finally{SqliteConnection.ClearAllPools();Directory.Delete(directory,true);}
    }
}
