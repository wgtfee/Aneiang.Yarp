using Aneiang.Yarp.Models;
using Aneiang.Yarp.Serialization;
using Aneiang.Yarp.Services;
using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Dashboard.Modules.GatewayConfig.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Yarp.ReverseProxy.Configuration;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public class RouteRevisionTests
{
    [Fact]
    public async Task ClusterRenamePreservesNativeFieldsDestinationMetadataAndRouteReferences()
    {
        var cluster=new ClusterConfig{ClusterId="old",Destinations=new Dictionary<string,DestinationConfig>{{"primary",new(){Address="http://127.0.0.1:5000",Host="upstream.example",Metadata=new Dictionary<string,string>{{"weight","0"}}}}},HttpClient=new(){MaxConnectionsPerServer=123},HttpRequest=new(){AllowResponseBuffering=false},SessionAffinity=new(){Enabled=true,Policy="HashCookie"},Metadata=new Dictionary<string,string>{{"custom","preserved"}}};
        var state=new DynamicConfigState{Config=new(){Clusters=[new(){Config=cluster,ClusterUid="stable"}],Routes=[new(){Config=new(){RouteId="r",ClusterId="old",Match=new(){Path="/"}}}]}};
        using var gate=new SemaphoreSlim(1,1);var manager=new ClusterConfigManager(null!,state,gate,new Persistence(),new Publisher(),new ConfigChangeAuditLog(new AuditRepository(),NullLogger<ConfigChangeAuditLog>.Instance),NullLogger<ClusterConfigManager>.Instance);
        Assert.True((await manager.TryRenameCluster("old","new",new(){{"primary","http://127.0.0.1:5000"}},null,null,"dashboard","operator")).Success);
        var renamed=Assert.Single(state.Config.Clusters);Assert.Equal("stable",renamed.ClusterUid);Assert.Equal(123,renamed.Config.HttpClient!.MaxConnectionsPerServer);Assert.False(renamed.Config.HttpRequest!.AllowResponseBuffering);Assert.True(renamed.Config.SessionAffinity!.Enabled);Assert.Equal("preserved",renamed.Config.Metadata!["custom"]);Assert.Equal("upstream.example",renamed.Config.Destinations!["primary"].Host);Assert.Equal("0",renamed.Config.Destinations["primary"].Metadata!["weight"]);Assert.Equal("new",Assert.Single(state.Config.Routes).Config.ClusterId);
    }
    [Fact]
    public async Task ConcurrentDraftsCannotOverwriteOneAnotherAndAdvancedPropertiesSurvive()
    {
        var route=new RouteConfig{RouteId="r",ClusterId="c",Order=0,MaxRequestBodySize=null,Match=new(){Path="/original",Methods=["POST","GET"]},Transforms=[new Dictionary<string,string>{{"PathRemovePrefix","/api"}},new Dictionary<string,string>{{"PathPrefix","/v2"}}]};
        var state=new DynamicConfigState{Config=new(){Routes=[new(){Config=route,Metadata=new(){{"Retry:Enabled","true"}}}]}};
        var publisher=new Publisher();var persistence=new Persistence();
        using var gate=new SemaphoreSlim(1,1);
        var manager=new RouteConfigManager(state,gate,persistence,publisher,new ConfigChangeAuditLog(new AuditRepository(),NullLogger<ConfigChangeAuditLog>.Instance),NullLogger<RouteConfigManager>.Instance);
        var revision=RouteRevision.For(route with{Metadata=new Dictionary<string,string>{{"Retry:Enabled","true"}}});
        var results=await Task.WhenAll(Enumerable.Range(1,3).Select(index=>manager.TryAddRouteConfig(route with{Match=route.Match with{Path="/draft"+index}},"dashboard","operator",revision)));
        Assert.Single(results,result=>result.Success);Assert.Equal(2,results.Count(result=>result.Conflict));Assert.Equal(1,publisher.Count);Assert.Equal(1,persistence.Count);
        Assert.Equal(0,state.Config.Routes[0].Config.Order);Assert.Equal("POST",state.Config.Routes[0].Config.Match.Methods![0]);Assert.Equal("/api",state.Config.Routes[0].Config.Transforms![0]["PathRemovePrefix"]);
        var deleted=await manager.TryAddRouteConfig(route with{RouteId="deleted"},"dashboard","operator",revision);Assert.True(deleted.Conflict);Assert.Single(state.Config.Routes);
    }
    [Fact]
    public async Task APolicyChangeAlsoInvalidatesTheDraftRevision()
    {
        var route=new RouteConfig{RouteId="r",ClusterId="c",Match=new(){Path="/"}};var state=new DynamicConfigState{Config=new(){Routes=[new(){Config=route}]}};
        using var gate=new SemaphoreSlim(1,1);var publisher=new Publisher();var manager=new RouteConfigManager(state,gate,new Persistence(),publisher,new ConfigChangeAuditLog(new AuditRepository(),NullLogger<ConfigChangeAuditLog>.Instance),NullLogger<RouteConfigManager>.Instance);
        var revision=RouteRevision.For(route);await manager.UpdateRouteMetadataAsync("r",new(){{"Retry:Enabled","true"}});
        var saved=await manager.TryAddRouteConfig(route,"dashboard","operator",revision);Assert.True(saved.Conflict);
    }
    private sealed class Publisher:IDynamicConfigPublisher{public int Count;public void Publish(GatewayDynamicConfig config,long version)=>Count++;public ClusterConfig SanitizeCluster(ClusterConfig cluster)=>cluster;}
    private sealed class Persistence:IDynamicConfigPersister{public int Count;public Task<GatewayDynamicConfig> LoadAsync(CancellationToken cancellationToken)=>Task.FromResult(new GatewayDynamicConfig());public Task SaveAsync(GatewayDynamicConfig config,string operationName,string? targetName=null){Count++;return Task.CompletedTask;}}
    private sealed class AuditRepository:IAuditLogRepository{public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsAsync(int limit=200,CancellationToken ct=default)=>Task.FromResult<IReadOnlyList<AuditLogEntity>>([]);public Task<IReadOnlyList<AuditLogEntity>> GetAuditLogsByTargetAsync(string target,int limit=50,CancellationToken ct=default)=>GetAuditLogsAsync(limit,ct);public Task SaveAuditLogAsync(AuditLogEntity audit,CancellationToken ct=default)=>Task.CompletedTask;public Task DeleteOldAuditLogsAsync(int keepCount,CancellationToken ct=default)=>Task.CompletedTask;}
}
