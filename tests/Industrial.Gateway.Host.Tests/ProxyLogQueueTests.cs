using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;
using Xunit;

namespace Industrial.Gateway.Host.Tests;

public sealed class ProxyLogQueueTests
{
    [Fact]
    public void BoundedQueueCountsDroppedWritesAndKeepsEarlierRecords()
    {
        var store = new ProxyLogStore(16, 2);
        for (int i = 0; i < 20; i++)
            store.Add(new LogEntry { RequestBody = $"reading-{i}" });

        Assert.Equal(18, store.DroppedCount);
        Assert.Equal(4, store.GetRecent().EvictedCount);
        Assert.True(store.PersistenceReader.TryRead(out var first));
        Assert.True(store.PersistenceReader.TryRead(out var second));
        Assert.Equal("reading-0", first.RequestBody);
        Assert.Equal("reading-1", second.RequestBody);
        Assert.False(store.PersistenceReader.TryRead(out _));
        Assert.Equal("reading-19", store.GetRecent(1).Entries.Single().RequestBody);
    }

    [Fact]
    public void DisabledPersistenceDoesNotQueueOrReportDrops()
    {
        var store = new ProxyLogStore(16, 2, persistenceEnabled: false);
        Parallel.For(0, 100, i => store.Add(new LogEntry { ResponseBody = $"reading-{i}" }));

        Assert.False(store.PersistenceReader.TryRead(out _));
        Assert.Equal(0, store.DroppedCount);
        Assert.Equal(16, store.GetRecent().Entries.Count);
        Assert.All(store.GetRecent().Entries, entry => Assert.NotNull(entry.ResponseBody));
        store.Clear();
        Assert.Empty(store.GetRecent().Entries);
    }
}
