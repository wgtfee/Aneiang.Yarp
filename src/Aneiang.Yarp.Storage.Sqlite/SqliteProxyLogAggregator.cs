using Aneiang.Yarp.Storage;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Handles statistical aggregation queries on proxy_logs_meta:
/// stats, traffic data, top issues, recent 5xx counts.
/// </summary>
internal sealed class SqliteProxyLogAggregator
{
    private readonly SqliteConnectionFactory _connections;
    private readonly SqliteProxyLogBatchWriter _writer;
    private readonly TimeProvider _timeProvider;
    private static readonly string[] AlertTimestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
        "yyyy-MM-dd HH:mm:ss.FFFFFFFK"
    ];
    private const long MaxTimestampOffsetTicks = 14 * TimeSpan.TicksPerHour;

    public SqliteProxyLogAggregator(SqliteConnectionFactory connections, SqliteProxyLogBatchWriter writer, TimeProvider timeProvider)
    {
        _connections = connections;
        _writer = writer;
        _timeProvider = timeProvider;
    }

    private bool HasColumn(string name) => _writer.MetaColumns.Contains(name);

    public async Task<ProxyLogStatsResult> GetStatsAsync(int recentMinutes, CancellationToken ct)
    {
        if (!HasColumn("StatusCode"))
            return new ProxyLogStatsResult();

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var fromTime = DateTime.Now.AddMinutes(-recentMinutes).ToString("O");
        var hasEventType = HasColumn("EventType");
        var eventFilter = hasEventType ? "AND EventType = 'ProxyResponse'" : "";
        // Keep totals, rank offsets and the sorted duration range in the same
        // read view even if ingestion commits after the aggregate is read.
        await using var tx = conn.BeginTransaction(deferred: true);
        ProxyLogStatsResult result;
        long validDurations;
        await using (var statsCmd = conn.CreateCommand())
        {
            statsCmd.Transaction = tx;
            statsCmd.CommandText = $"""
                SELECT
                    COUNT(*) as total,
                    SUM(CASE WHEN StatusCode BETWEEN 200 AND 399 THEN 1 ELSE 0 END) as success,
                    SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) as errors,
                    AVG(CASE WHEN ElapsedMs > 0 THEN ElapsedMs ELSE NULL END) as avg_latency,
                    COUNT(CASE WHEN ElapsedMs > 0 THEN 1 END) as valid_durations
                FROM proxy_logs_meta
                WHERE Timestamp >= @from {eventFilter}
                """;
            statsCmd.Parameters.AddWithValue("@from", fromTime);
            await using var reader = await statsCmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);

            result = new ProxyLogStatsResult
            {
                TotalRequests = reader.IsDBNull(0) ? 0 : reader.GetInt64(0),
                SuccessCount = reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
                ErrorCount = reader.IsDBNull(2) ? 0 : reader.GetInt64(2),
                AvgLatencyMs = reader.IsDBNull(3) ? 0 : reader.GetDouble(3)
            };
            validDurations = reader.GetInt64(4);
        }

        var recentMinutesSpan = recentMinutes > 0 ? recentMinutes : 1;
        result.RequestsPerMinute = result.TotalRequests > 0 ? (int)(result.TotalRequests / recentMinutesSpan) : 0;

        if (validDurations > 0 && HasColumn("ElapsedMs") && hasEventType)
            await ReadPercentilesAsync(conn, tx, fromTime, validDurations, result, ct);

        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<List<ProxyLogTrafficBucket>> GetTrafficDataAsync(DateTime startTime, CancellationToken ct)
    {
        if (!HasColumn("StatusCode")) return [];

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        cmd.CommandText = $"""
            SELECT
                strftime('%Y-%m-%d %H:%M', Timestamp, 'localtime') as time_bucket,
                COUNT(*) as request_count,
                SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) as error_count
            FROM proxy_logs_meta
            WHERE Timestamp >= @from {eventFilter}
            GROUP BY time_bucket
            ORDER BY time_bucket
            """;
        cmd.Parameters.AddWithValue("@from", startTime.ToString("O"));

        var result = new List<ProxyLogTrafficBucket>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new ProxyLogTrafficBucket
            {
                TimeBucket = DateTime.Parse(reader.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                RequestCount = reader.GetInt32(1),
                ErrorCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2)
            });
        }
        return result;
    }

    public async Task<List<ProxyLogRouteIssue>> GetTopIssuesAsync(DateTime startTime, int count, CancellationToken ct)
    {
        if (!HasColumn("StatusCode") || !HasColumn("RouteId")) return [];

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        cmd.CommandText = $"""
            SELECT
                RouteId,
                COUNT(*) as total_count,
                SUM(CASE WHEN StatusCode >= 400 THEN 1 ELSE 0 END) as error_count
            FROM proxy_logs_meta
            WHERE Timestamp >= @from {eventFilter}
            GROUP BY RouteId
            ORDER BY error_count DESC
            LIMIT @lim
            """;
        cmd.Parameters.AddWithValue("@from", startTime.ToString("O"));
        cmd.Parameters.AddWithValue("@lim", count);

        var result = new List<ProxyLogRouteIssue>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new ProxyLogRouteIssue
            {
                RouteId = reader.IsDBNull(0) ? null : reader.GetString(0),
                TotalCount = reader.GetInt32(1),
                ErrorCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2)
            });
        }
        return result;
    }

    public async Task<int> GetRecent5xxCountAsync(int minutes, CancellationToken ct)
    {
        if (!HasColumn("StatusCode") || minutes < 0) return 0;

        var toTicks = _timeProvider.GetUtcNow().UtcTicks;
        var fromTicks = Math.Max(DateTime.MinValue.Ticks, toTicks - TimeSpan.TicksPerMinute * minutes);

        // ISO strings are sortable by wall-clock date, not by instant when offsets differ.
        // First bound the candidate dates so the timestamp index remains usable. The
        // supported offsets are at most +/-14 hours, so this coarse range cannot omit
        // any instant in the exact window. 'Z' sorts after the accepted space/'T'.
        var firstDate = new DateTime(Math.Max(DateTime.MinValue.Ticks, fromTicks - MaxTimestampOffsetTicks));
        var lastDate = new DateTime(Math.Min(DateTime.MaxValue.Ticks, toTicks + MaxTimestampOffsetTicks));

        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        conn.CreateFunction<string?, long?>("gateway_alert_utc_ticks", ParseAlertTimestampTicks, isDeterministic: true);

        await using var cmd = conn.CreateCommand();
        var eventFilter = HasColumn("EventType") ? "AND EventType = 'ProxyResponse'" : "";
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM proxy_logs_meta
            WHERE Timestamp >= @firstDate AND Timestamp < @afterLastDate
              AND StatusCode >= 500
              {eventFilter}
              AND gateway_alert_utc_ticks(Timestamp) BETWEEN @fromTicks AND @toTicks
            """;
        cmd.Parameters.AddWithValue("@firstDate", firstDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@afterLastDate", lastDate.ToString("yyyy-MM-dd'Z'", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@fromTicks", fromTicks);
        cmd.Parameters.AddWithValue("@toTicks", toTicks);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    // The old SQLite UTC window treated offsetless timestamp text as UTC. Keep that
    // convention; retain explicit offsets, and exclude rows with unrecognized text.
    private static long? ParseAlertTimestampTicks(string? value)
        => DateTimeOffset.TryParseExact(value, AlertTimestampFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var instant)
            ? instant.UtcTicks
            : null;

    private static async Task ReadPercentilesAsync(SqliteConnection conn, SqliteTransaction tx,
        string fromTime, long positiveDurationCount, ProxyLogStatsResult result, CancellationToken ct)
    {
        // Preserve the existing zero-based truncating offsets. SQLite treats
        // a negative OFFSET as zero, so keep that behavior on cast overflow too.
        var p50 = Math.Max(0, (int)(positiveDurationCount * 0.50));
        var p90 = Math.Max(0, (int)(positiveDurationCount * 0.90));
        var p99 = Math.Max(0, (int)(positiveDurationCount * 0.99));
        var first = Math.Min(p50, Math.Min(p90, p99));
        var last = Math.Max(p50, Math.Max(p90, p99));

        // A single bounded SQLite sort preserves the largest prior LIMIT/OFFSET
        // sort bound, rather than ranking/materializing the whole input again.
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT ElapsedMs FROM proxy_logs_meta
            WHERE Timestamp >= @from AND EventType = 'ProxyResponse' AND ElapsedMs > 0
            ORDER BY ElapsedMs
            LIMIT @count OFFSET @first
            """;
        cmd.Parameters.AddWithValue("@from", fromTime);
        cmd.Parameters.AddWithValue("@count", (long)last - first + 1);
        cmd.Parameters.AddWithValue("@first", first);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        for (long offset = first; await reader.ReadAsync(ct); offset++)
        {
            if (offset != p50 && offset != p90 && offset != p99) continue;
            var value = reader.IsDBNull(0) ? 0 : Convert.ToDouble(reader.GetValue(0));
            if (offset == p50) result.P50LatencyMs = value;
            if (offset == p90) result.P90LatencyMs = value;
            if (offset == p99) result.P99LatencyMs = value;
        }
    }
}
