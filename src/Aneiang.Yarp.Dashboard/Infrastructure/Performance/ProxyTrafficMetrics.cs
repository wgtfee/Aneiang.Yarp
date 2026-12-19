using System.Collections.Concurrent;

namespace Aneiang.Yarp.Dashboard.Infrastructure.Performance;

/// <summary>
/// Per-node proxy telemetry, independent of diagnostic logs. Dashboard windows
/// consist of twelve five-second slices, including the active slice.
/// </summary>
public sealed class ProxyTrafficMetrics
{
    public const int WindowSeconds = 60;
    private const int SliceSeconds = 5;
    private const int SliceCount = WindowSeconds / SliceSeconds;
    private const int MaxRouteSeries = 1024;
    private const int GlobalStripes = 8;

    private readonly TimeProvider _time;
    private readonly long _start;
    private readonly Window[] _global = Enumerable.Range(0, GlobalStripes).Select(_ => new Window()).ToArray();
    private readonly object _seriesGate = new();
    private long _nextRetirementSlice;
    private readonly ConcurrentDictionary<(string Route, string Cluster), Window> _routes = new();

    public ProxyTrafficMetrics() : this(TimeProvider.System) { }

    public ProxyTrafficMetrics(TimeProvider time)
    {
        _time = time;
        _start = time.GetTimestamp();
    }

    private long CurrentSlice => (long)(_time.GetElapsedTime(_start).TotalSeconds / SliceSeconds);

    public void Record(string routeId, string clusterId, int statusCode, long latencyMicros)
    {
        var slice = CurrentSlice;
        latencyMicros = Math.Max(0, latencyMicros);
        var bucket = LatencyBuckets.Index(latencyMicros);
        var error = statusCode >= 400;
        _global[Thread.GetCurrentProcessorId() & (GlobalStripes - 1)].Add(slice, error, latencyMicros, bucket);

        var key = (routeId, clusterId);
        if (!_routes.TryGetValue(key, out var window))
        {
            // Once full, avoid serializing every miss on the registry lock.
            if (slice < Volatile.Read(ref _nextRetirementSlice))
                return;
            lock (_seriesGate)
            {
                if (!_routes.TryGetValue(key, out window))
                {
                    // Keep cardinality bounded. Retire only idle series, keeping totals in the independent global window.
                    if (_routes.Count >= MaxRouteSeries)
                    {
                        if (slice < _nextRetirementSlice)
                            return;
                        foreach (var stale in _routes)
                            if (stale.Value.TryRetire(slice - SliceCount))
                                _routes.TryRemove(stale.Key, out _);
                        if (_routes.Count >= MaxRouteSeries)
                        {
                            Volatile.Write(ref _nextRetirementSlice, slice + 1);
                            return;
                        }
                    }
                    window = new Window();
                    _routes[key] = window;
                }
            }
        }
        // A recording that obtained an old window immediately before retirement can safely
        // lose only per-route attribution. Its global count is always recorded above.
        window.Add(slice, error, latencyMicros, bucket);
    }

    public ProxyWindowStats ReadGlobal()
    {
        var now = CurrentSlice;
        var result = new ProxyWindowStats();
        foreach (var stripe in _global)
            stripe.Accumulate(now, result);
        return result;
    }

    public IReadOnlyList<ProxyRouteWindow> ReadRoutes()
    {
        var now = CurrentSlice;
        var result = new List<ProxyRouteWindow>();
        foreach (var (key, window) in _routes)
        {
            if (window.ReadActive(now) is { } stats)
                result.Add(new ProxyRouteWindow(key.Route, key.Cluster, stats));
        }
        return result;
    }

    private sealed class Window
    {
        private readonly object _gate = new();
        private readonly Slice?[] _slices = new Slice?[SliceCount];
        private long _latest = -SliceCount;
        private bool _retired;

        internal void Add(long epoch, bool error, long micros, int bucket)
        {
            lock (_gate)
            {
                if (_retired || epoch <= _latest - SliceCount) return;
                _latest = Math.Max(_latest, epoch);
                var slot = (int)(epoch % SliceCount);
                var current = _slices[slot] ??= new Slice();
                if (current.Epoch != epoch)
                {
                    current.Epoch = epoch;
                    current.Stats.Clear();
                }

                current.Stats.Add(error, micros, bucket);
            }
        }

        internal void Accumulate(long now, ProxyWindowStats target)
        {
            lock (_gate)
            {
                foreach (var slice in _slices)
                    if (slice is not null && slice.Epoch <= now && slice.Epoch > now - SliceCount)
                        target.Merge(slice.Stats);
            }
        }

        internal ProxyWindowStats? ReadActive(long now)
        {
            lock (_gate)
            {
                if (_latest <= now - SliceCount) return null;
                ProxyWindowStats? result = null;
                foreach (var slice in _slices)
                    if (slice is not null && slice.Epoch <= now && slice.Epoch > now - SliceCount)
                        (result ??= new ProxyWindowStats()).Merge(slice.Stats);
                return result;
            }
        }

        internal bool TryRetire(long cutoff)
        {
            lock (_gate)
            {
                if (_latest > cutoff) return false;
                _retired = true;
                return true;
            }
        }
    }

    private sealed class Slice
    {
        internal long Epoch = -1;
        internal ProxyWindowStats Stats { get; } = new();
    }
}

public sealed record ProxyRouteWindow(string RouteId, string ClusterId, ProxyWindowStats Stats);

public sealed class ProxyWindowStats
{
    private readonly long[] _counts = new long[LatencyBuckets.Count];

    public long Count { get; private set; }
    public long Errors { get; private set; }
    public long LatencyMicros { get; private set; }
    public double AverageMs => Count == 0 ? 0 : LatencyMicros / (1000d * Count);
    public double P99Ms => LatencyBuckets.PercentileMicros(_counts, 0.99) / 1000d;

    internal void Add(bool error, long micros, int bucket)
    {
        Count++;
        if (error) Errors++;
        LatencyMicros += micros;
        _counts[bucket]++;
    }

    internal void Merge(ProxyWindowStats other)
    {
        Count += other.Count;
        Errors += other.Errors;
        LatencyMicros += other.LatencyMicros;
        for (int i = 0; i < _counts.Length; i++)
            _counts[i] += other._counts[i];
    }

    internal void Clear()
    {
        Count = Errors = LatencyMicros = 0;
        Array.Clear(_counts);
    }
}

internal static class LatencyBuckets
{
    private static readonly long[] Thresholds = CreateThresholds();
    internal static int Count => Thresholds.Length;

    private static long[] CreateThresholds()
    {
        var limits = new long[100];
        limits[0] = 100; // microseconds
        for (int i = 1; i < limits.Length - 1; i++)
            limits[i] = limits[i - 1] + limits[i - 1] / 4;
        limits[^1] = long.MaxValue;
        return limits;
    }

    internal static int Index(long micros)
    {
        var index = Array.BinarySearch(Thresholds, micros);
        return index >= 0 ? index : ~index;
    }

    // Nearest rank using bucket upper bounds. The last, open-ended bucket reports
    // the preceding boundary instead of inventing a finite upper bound.
    internal static long PercentileMicros(ReadOnlySpan<long> counts, double percentile)
    {
        long count = 0;
        foreach (var value in counts) count += value;
        if (count == 0) return 0;
        var rank = (long)Math.Ceiling(count * percentile);
        for (int i = 0; i < counts.Length; i++)
        {
            rank -= counts[i];
            if (rank <= 0) return Thresholds[Math.Min(i, Thresholds.Length - 2)];
        }
        return 0;
    }
}
