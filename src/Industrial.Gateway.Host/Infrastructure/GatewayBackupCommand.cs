using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace Industrial.Gateway.Host.Infrastructure;

// Offline command: never starts proxying, workers or listeners. Restore drills use a new file.
public static class GatewayBackupCommand
{
    public static async Task<int> RunAsync(string operation,IConfiguration config,TextWriter output)
    {
        try
        {
            if(operation is not("backup" or "restore-drill")){await output.WriteLineAsync("用法：--gateway-ops backup | restore-drill");return 2;}
            var actor=Required(config,"GATEWAY_OPS_OPERATOR",100);var reason=Required(config,"GATEWAY_OPS_REASON",500);
            var directory=Path.GetFullPath(Required(config,"GATEWAY_BACKUP_DIRECTORY",2000));
            if(operation=="backup")
            {
                if(Directory.Exists(directory)&&Directory.EnumerateFileSystemEntries(directory).Any())throw new InvalidOperationException("备份目录必须为空。");
                var ring=Path.GetFullPath(Required(config,"Gateway:DataProtection:KeyRingPath",2000));
                if(directory.Equals(ring,StringComparison.OrdinalIgnoreCase)||directory.StartsWith(ring+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("备份不能写入正在使用的密钥目录。");
                var connection=Required(config,"Gateway:Storage:Sqlite:ConnectionString",4000);
                var sourceOptions=new SqliteConnectionStringBuilder(connection){Mode=SqliteOpenMode.ReadOnly,Pooling=false};
                if(!Path.IsPathRooted(sourceOptions.DataSource)||!File.Exists(sourceOptions.DataSource))throw new InvalidOperationException("联合备份必须明确现有 SQLite 数据库的绝对路径。");
                using var provider=Protection(config);Directory.CreateDirectory(directory);
                await using(var source=new SqliteConnection(sourceOptions.ConnectionString))
                await using(var target=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(directory,"gateway.db"),Pooling=false}.ConnectionString))
                {await source.OpenAsync();await target.OpenAsync();source.BackupDatabase(target);}
                var proofProvider=provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Gateway.BackupProbe.v1");
                var probe=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));var proof=proofProvider.Protect(probe);
                Directory.CreateDirectory(Path.Combine(directory,"keys"));
                foreach(var source in Directory.EnumerateFiles(ring,"*.xml")){NoLink(source);File.Copy(source,Path.Combine(directory,"keys",Path.GetFileName(source)),false);}
                var certificatePaths=new[]{Required(config,"Gateway:DataProtection:CertificatePath",2000)}.Concat(config.GetSection("Gateway:DataProtection:PreviousCertificatePaths").Get<string[]>()??[]).ToArray();
                var certificates=new List<string>();
                for(var index=0;index<certificatePaths.Length;index++){var source=certificatePaths[index];NoLink(source);var relative="certificate-"+index+".pfx";File.Copy(source,Path.Combine(directory,relative),false);certificates.Add(relative);}
                var schema=await Schema(Path.Combine(directory,"gateway.db"));
                var files=Directory.EnumerateFiles(directory,"*",SearchOption.AllDirectories).Select(file=>new FileProof(Path.GetRelativePath(directory,file),Hash(file))).ToArray();
                await File.WriteAllTextAsync(Path.Combine(directory,"manifest.json"),JsonSerializer.Serialize(new BackupManifest("Industrial.Gateway.Backup.v1",Hash(typeof(GatewayBackupCommand).Assembly.Location),schema,actor,reason,probe,proof,certificates.ToArray(),files),new JsonSerializerOptions{WriteIndented=true}));
                await output.WriteLineAsync("SQLite 一致性快照、共享密钥和受密码保护的证书已联合备份。请继续运行 restore-drill。");
            }
            else
            {
                var manifest=JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(Safe(directory,"manifest.json")))??throw new InvalidOperationException("清单无效。");
                if(manifest.Format!="Industrial.Gateway.Backup.v1"||manifest.BinaryHash!=Hash(typeof(GatewayBackupCommand).Assembly.Location))throw new InvalidOperationException("备份与当前发布不一致，拒绝跨版本恢复演练。");
                foreach(var item in manifest.Files)if(Hash(Safe(directory,item.Path))!=item.Hash)throw new InvalidOperationException("备份文件校验失败。");
                if(await Schema(Safe(directory,"gateway.db"))!=manifest.Schema)throw new InvalidOperationException("SQLite 结构校验失败。");
                var values=new Dictionary<string,string?>{["Gateway:DataProtection:KeyRingPath"]=Safe(directory,"keys"),["Gateway:DataProtection:CertificatePath"]=Safe(directory,manifest.Certificates[0]),["Gateway:DataProtection:CertificatePassword"]=config["Gateway:DataProtection:CertificatePassword"]};
                for(var index=1;index<manifest.Certificates.Length;index++)values["Gateway:DataProtection:PreviousCertificatePaths:"+(index-1)]=Safe(directory,manifest.Certificates[index]);
                using var provider=Protection(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
                if(provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Gateway.BackupProbe.v1").Unprotect(manifest.Proof)!=manifest.Probe)throw new InvalidOperationException("共享密钥解密校验失败。");
                await File.WriteAllTextAsync(Path.Combine(directory,"restore-drill-result.json"),JsonSerializer.Serialize(new{Operator=actor,Reason=reason,VerifiedAt=DateTimeOffset.UtcNow,DatabaseIntegrity=true,KeyRingVerified=true,LiveDatabaseReplaced=false}));
                await output.WriteLineAsync("备份库完整性、版本与共享密钥解密通过；结果已保存，未替换运行数据库。");
            }
            return 0;
        }
        catch(InvalidOperationException error){await output.WriteLineAsync(error.Message);return 1;}
        catch{await output.WriteLineAsync("Gateway 联合备份或恢复演练失败；未替换运行数据库，不输出连接或证书凭据。");return 1;}
    }
    private static ServiceProvider Protection(IConfiguration config)
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Production",ContentRootPath=AppContext.BaseDirectory});builder.Configuration.Sources.Clear();builder.Configuration.AddConfiguration(config);GatewayKeyRing.Configure(builder);return builder.Services.BuildServiceProvider();
    }
    private static async Task<string> Schema(string path)
    {
        await using var connection=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ConnectionString);await connection.OpenAsync();
        using var integrity=connection.CreateCommand();integrity.CommandText="PRAGMA integrity_check";if((string?)await integrity.ExecuteScalarAsync()!="ok")throw new InvalidOperationException("SQLite 完整性检查失败。");
        using var schema=connection.CreateCommand();schema.CommandText="SELECT group_concat(definition,char(10)) FROM (SELECT type||':'||name||':'||coalesce(sql,'') AS definition FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type,name)";
        var description=(string?)await schema.ExecuteScalarAsync()??throw new InvalidOperationException("数据库没有业务结构。");return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(description)));
    }
    private static string Required(IConfiguration config,string key,int maximum){var value=config[key];if(string.IsNullOrWhiteSpace(value)||value.Length>maximum||value.Any(char.IsControl))throw new InvalidOperationException("缺少或无效的配置："+key);return value;}
    private static string Hash(string file){using var stream=File.OpenRead(file);return Convert.ToHexString(SHA256.HashData(stream));}
    private static void NoLink(string path){if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("备份文件不能是链接。");}
    private static string Safe(string root,string relative){var path=Path.GetFullPath(Path.Combine(root,relative));if(!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("备份路径越界。");for(var current=path;current.Length>=root.Length;current=Path.GetDirectoryName(current)??""){NoLink(current);if(current==root)break;}return path;}
    private sealed record FileProof(string Path,string Hash);
    private sealed record BackupManifest(string Format,string BinaryHash,string Schema,string Operator,string Reason,string Probe,string Proof,string[] Certificates,FileProof[] Files);
}
