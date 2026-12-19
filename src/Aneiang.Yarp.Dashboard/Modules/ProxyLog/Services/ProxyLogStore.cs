using System.Numerics;
using System.Threading.Channels;
using Aneiang.Yarp.Dashboard.Modules.ProxyLog.Models;

namespace Aneiang.Yarp.Dashboard.Modules.ProxyLog.Services;

/// <summary>Bounded recent-event ring and independent, nonblocking persistence queue.</summary>
public sealed class ProxyLogStore : IProxyLogStore
{
    private readonly object _ringGate = new();
    private readonly LogEntry?[] _buffer;
    private readonly int _bufferMask;
    private int _head;
    private int _count;
    private long _evictedCount;

    private readonly bool _persistenceEnabled;
    private readonly Channel<LogEntry> _persistenceChannel;
    private long _droppedCount;

    public ProxyLogStore(int capacity = 50, int channelCapacity = 1000)
        : this(capacity, channelCapacity, persistenceEnabled: true)
    {
    }

    public ProxyLogStore(int capacity, int channelCapacity, bool persistenceEnabled)
    {
        var actualCapacity = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, capacity));
        _buffer = new LogEntry?[actualCapacity];
        _bufferMask = actualCapacity - 1;
        _persistenceEnabled = persistenceEnabled;
        _persistenceChannel = Channel.CreateBounded<LogEntry>(
            new BoundedChannelOptions(channelCapacity)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            },
            _ => Interlocked.Increment(ref _droppedCount));
    }

    public ChannelReader<LogEntry> PersistenceReader => _persistenceChannel.Reader;

    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    public void Add(LogEntry entry)
    {
        lock (_ringGate)
        {
            // Do not mutate evicted records: the persistence queue can still hold them.
            _buffer[_head] = entry;
            _head = (_head + 1) & _bufferMask;
            if (_count == _buffer.Length)
                _evictedCount++;
            else
                _count++;
        }

        if (_persistenceEnabled && !_persistenceChannel.Writer.TryWrite(entry))
            Interlocked.Increment(ref _droppedCount);

        ProxyLogStoreExtensions.NotifySubscribers(this, entry);
    }

    public ProxyLogStoreSnapshot GetRecent(int count = 200)
    {
        lock (_ringGate)
        {
            var take = Math.Min(_count, Math.Max(1, count));
            var entries = new List<LogEntry>(take);
            for (var i = 0; i < take; i++)
                entries.Add(_buffer[(_head - 1 - i) & _bufferMask]!);

            return new ProxyLogStoreSnapshot
            {
                Entries = entries,
                EvictedCount = _evictedCount,
                DroppedCount = DroppedCount,
                BufferSize = _count,
                BufferCapacity = _buffer.Length
            };
        }
    }

    public void Clear()
    {
        lock (_ringGate)
        {
            Array.Clear(_buffer);
            _head = 0;
            _count = 0;
            _evictedCount = 0;
        }
    }
}
