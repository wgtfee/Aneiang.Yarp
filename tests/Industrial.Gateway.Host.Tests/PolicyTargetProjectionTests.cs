using System.Collections;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Aneiang.Yarp.Dashboard.Modules.Policy.Controllers;
using Aneiang.Yarp.Dashboard.Modules.Policy.Services;
using Aneiang.Yarp.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class PolicyTargetProjectionTests
{
    [Theory]
    [InlineData("route", "routes", "appliedRoutes")]
    [InlineData("cluster", "clusters", "appliedClusters")]
    public async Task ListEndpointPreservesTargetTypeOrderDuplicatesAndCase(string type, string path, string field)
    {
        var repo = DispatchProxy.Create<IPolicyRepository, Snapshot>();
        var fixture = (Snapshot)repo;
        string other = type == "cluster" ? "route" : "cluster";
        fixture.Policies = [Row("a", type), Row("other", other), Row("A", type), Row("empty", type), Row(null!, type)];
        fixture.Targets = new([Binding("A", type.ToUpperInvariant(), "z"), Binding("a", other, "wrong"),
            Binding("absent", type, "unbound"), Binding("a", type, "z"), Binding("A", type, "first"),
            Binding(null!, type, "null-key"), Binding("A", "unknown", "wrong")]);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<IGatewayPolicyService>(Service(repo));
        builder.Services.AddMvcCore().AddApplicationPart(typeof(PoliciesController).Assembly)
            .ConfigureApplicationPartManager(parts => parts.FeatureProviders.Add(new PolicyControllerOnly()));
        await using var host = builder.Build();
        host.MapControllers();
        await host.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri(host.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };
        using var response = await client.GetAsync($"/api/policies/{path}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(200, body.RootElement.GetProperty("code").GetInt32());
        var result = body.RootElement.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(new string?[] { "a", "A", "empty", null }, result.Select(x => x.GetProperty("policyId").GetString()));
        string?[] Keys(int i) => result[i].GetProperty(field).EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal(new[] { "z", "z", "first" }, Keys(0));
        Assert.Equal(Keys(0), Keys(1));
        Assert.Empty(Keys(2));
        Assert.Equal(new[] { "null-key" }, Keys(3));
        Assert.Equal(1, fixture.PolicyReads);
        Assert.Equal(1, fixture.TargetReads);
        Assert.Equal(1, fixture.Targets.Enumerations);
    }

    [Fact]
    public async Task DuplicatePoliciesHaveIndependentListsAndNextReadSeesNewBindings()
    {
        var repo = DispatchProxy.Create<IPolicyRepository, Snapshot>();
        var fixture = (Snapshot)repo;
        fixture.Policies = [Row("a", "route"), Row("A", "route")];
        fixture.Targets = new([Binding("A", "route", "old")]);
        var service = Service(repo);
        var first = await service.GetAllRoutePoliciesAsync();
        first[0].AppliedRoutes.Add("local");
        Assert.Equal(new[] { "old" }, first[1].AppliedRoutes);
        fixture.Targets = new([Binding("a", "route", "new")]);
        Assert.All(await service.GetAllRoutePoliciesAsync(), p => Assert.Equal(new[] { "new" }, p.AppliedRoutes));
        Assert.Empty(await service.GetAllClusterPoliciesAsync());
        Assert.Equal(3, fixture.PolicyReads);
        Assert.Equal(3, fixture.TargetReads);
        Assert.Equal(1, fixture.Targets.Enumerations);
    }

    private static PolicyEntity Row(string id, string type) => new() { PolicyId = id, PolicyType = type };
    private static PolicyTargetEntity Binding(string id, string type, string key) =>
        new() { PolicyId = id, TargetType = type, TargetKeySnapshot = key };
    private static GatewayPolicyService Service(IPolicyRepository repo) => new(
        new RoutePolicyService(repo, null!, null!, null!, NullLogger<RoutePolicyService>.Instance),
        new ClusterPolicyService(repo, null!, null!, null!, null!, NullLogger<ClusterPolicyService>.Instance));

    public class Snapshot : DispatchProxy
    {
        public IReadOnlyList<PolicyEntity> Policies = [];
        public CountedTargets Targets = new([]);
        public int PolicyReads, TargetReads;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case nameof(IPolicyRepository.GetAllPoliciesAsync):
                    ++PolicyReads;
                    return Task.FromResult(Policies);
                case nameof(IPolicyRepository.GetAllPolicyTargetsAsync):
                    ++TargetReads;
                    return Task.FromResult<IReadOnlyList<PolicyTargetEntity>>(Targets);
                default: throw new NotSupportedException(method?.Name);
            }
        }
    }

    public sealed class CountedTargets(PolicyTargetEntity[] data) : IReadOnlyList<PolicyTargetEntity>
    {
        public int Enumerations;
        public int Count => data.Length;
        public PolicyTargetEntity this[int index] => data[index];
        public IEnumerator<PolicyTargetEntity> GetEnumerator()
        { ++Enumerations; return ((IEnumerable<PolicyTargetEntity>)data).GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class PolicyControllerOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var c in feature.Controllers.Where(c => c != typeof(PoliciesController).GetTypeInfo()).ToList())
                feature.Controllers.Remove(c);
        }
    }
}
