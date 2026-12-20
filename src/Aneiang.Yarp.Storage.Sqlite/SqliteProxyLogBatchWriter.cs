using Aneiang.Yarp.Storage;
using Aneiang.Yarp.Storage.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Aneiang.Yarp.Storage.Sqlite;

/// <summary>
/// Handles batch writes to proxy_logs_meta and proxy_logs_body tables.
/// Schema-adaptive: discovers actual table columns at init and builds SQL dynamically.
/// </summary>
internal sealed class SqliteProxyLogBatchWriter
{
    private readonly SqliteConnectionFactory _connections;
    private readonly ILogger _logger;
    private bool _initialized;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private HashSet<string> _metaColumns = new(StringComparer.OrdinalIgnoreCase);
    private (string Param, string SqlName, Func<ProxyLogMetaEntity, object?> Read)[] _insertColumns = [];
    private string[] _insertParameterNames = [];
    private string _insertMetaSql = null!;
    private string _insertMetaReturningSql = null!;

    private static readonly (string Param, string SqlName, Func<ProxyLogMetaEntity, object?> Read)[] AllMetaColumns =
    [
        ("@ts",  "Timestamp",          static m => m.Timestamp ?? ""),
        ("@et",  "EventType",          static m => m.EventType ?? ""),
        ("@lv",  "Level",              static m => m.Level ?? ""),
        ("@ri",  "RouteId",            static m => m.RouteId),
        ("@ci",  "ClusterId",          static m => m.ClusterId),
        ("@mt",  "Method",             static m => m.Method),
        ("@up",  "UpstreamPath",       static m => m.UpstreamPath),
        ("@sc",  "StatusCode",         static m => m.StatusCode),
        ("@em",  "ElapsedMs",          static m => m.ElapsedMs),
        ("@ti",  "TraceId",            static m => m.TraceId),
        ("@hrb", "HasRequestBody",     static m => m.HasRequestBody),
        ("@hsb", "HasResponseBody",    static m => m.HasResponseBody),
        ("@du",  "DownstreamUrl",      static m => m.DownstreamUrl),
    ];

    private static readonly string[] BodyParameterNames =
        ["@mid", "@msg", "@rb", "@rsb", "@rh", "@rsh", "@db", "@exc"];
    private const string InsertBodySql = """
        INSERT INTO proxy_logs_body (MetaId, Message, RequestBody, ResponseBody, RequestHeaders, ResponseHeaders, DownstreamBody, Exception)
        VALUES (@mid, @msg, @rb, @rsb, @rh, @rsh, @db, @exc)
        """;

    public SqliteProxyLogBatchWriter(SqliteConnectionFactory connections, ILogger logger)
    {
        _connections = connections;
        _logger = logger;
    }

    public async ValueTask EnsureInitializedAsync(CancellationToken ct)
    {
        if (_initialized) return;
        await _initLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            await SqliteRepositoryInitializer.EnsureTableExistsAsync(_connections, "proxy_logs_meta", ct);
            await DiscoverMetaColumnsAsync(ct);
            _initialized = true;
        }
        finally { _initLock.Release(); }
    }

    public HashSet<string> MetaColumns => _metaColumns;

    public async Task WriteBatchAsync(
        IEnumerable<ProxyLogMetaEntity> metaEntries,
        IEnumerable<ProxyLogBodyEntity> bodyEntries,
        CancellationToken ct)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = conn.BeginTransaction();
        try
        {
            var bodies = bodyEntries as IReadOnlyList<ProxyLogBodyEntity> ?? bodyEntries.ToArray();
            var indexed = bodies.Count != 0 && bodies[0].BatchIndex.HasValue;
            int previousIndex = -1;
            foreach (var body in bodies)
            {
                if (body.BatchIndex.HasValue != indexed ||
                    (body.BatchIndex is int index && index <= previousIndex))
                    throw new ArgumentException("Batch body positions must be all absent or strictly increasing and non-negative.", nameof(bodyEntries));
                previousIndex = body.BatchIndex ?? previousIndex;
            }

            var assignedIds = new long[bodies.Count];
            int metaIndex = 0, bodyIndex = 0;
            SqliteCommand? plainInsert = null, returningInsert = null, bodyInsert = null;
            try
            {
                foreach (var meta in metaEntries)
                {
                    var hasBody = bodyIndex < bodies.Count && (bodies[bodyIndex].BatchIndex ?? bodyIndex) == metaIndex;
                    var cmd = hasBody
                        ? returningInsert ??= PrepareCommand(conn, tx, _insertMetaReturningSql, _insertParameterNames, ct)
                        : plainInsert ??= PrepareCommand(conn, tx, _insertMetaSql, _insertParameterNames, ct);

                    for (var i = 0; i < _insertColumns.Length; i++)
                        cmd.Parameters[i].Value = _insertColumns[i].Read(meta) ?? DBNull.Value;

                    if (hasBody)
                    {
                        var id = await cmd.ExecuteScalarAsync(ct) is long insertedId
                            ? insertedId : throw new InvalidOperationException("Expected one inserted metadata id.");
                        bodyInsert ??= PrepareCommand(conn, tx, InsertBodySql, BodyParameterNames, ct);
                        BindBodyParams(bodyInsert, bodies[bodyIndex], id);
                        await bodyInsert.ExecuteNonQueryAsync(ct);
                        assignedIds[bodyIndex++] = id;
                    }
                    else
                    {
                        await cmd.ExecuteNonQueryAsync(ct);
                    }
                    metaIndex++;
                }
            }
            finally
            {
                // Statements belong only to this transaction. Release them
                // before committing or unwinding to the rollback handler.
                bodyInsert?.Dispose();
                returningInsert?.Dispose();
                plainInsert?.Dispose();
            }

            if (bodyIndex != bodies.Count || (!indexed && bodies.Count != 0 && bodies.Count != metaIndex))
                throw new ArgumentException("Sparse bodies require explicit positions within the metadata batch.", nameof(bodyEntries));

            await tx.CommitAsync(ct);
            for (var i = 0; i < bodies.Count; ++i)
                bodies[i].MetaId = assignedIds[i];
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task DiscoverMetaColumnsAsync(CancellationToken ct)
    {
        await using var conn = _connections.CreateConnection();
        await conn.OpenAsync(ct);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = "SELECT name FROM pragma_table_info('proxy_logs_meta')";
        await using var reader = await pragmaCmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns.Add(reader.GetString(0));

        _metaColumns = columns;

        _insertColumns = AllMetaColumns.Where(c => columns.Contains(c.SqlName)).ToArray();
        var columnList = string.Join(", ", _insertColumns.Select(static c => c.SqlName));
        _insertParameterNames = _insertColumns.Select(static c => c.Param).ToArray();
        var parameterList = string.Join(", ", _insertParameterNames);
        _insertMetaSql = $"INSERT INTO proxy_logs_meta ({columnList}) VALUES ({parameterList})";
        _insertMetaReturningSql = _insertMetaSql + " RETURNING Id";

        var missing = AllMetaColumns.Where(c => !columns.Contains(c.SqlName)).Select(c => c.SqlName).ToList();
        if (missing.Count > 0)
            _logger.LogWarning("proxy_logs_meta is missing columns: {Missing}", string.Join(", ", missing));
    }

    private static SqliteCommand PrepareCommand(SqliteConnection conn, SqliteTransaction tx,
        string sql, string[] parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cmd = conn.CreateCommand();
        try
        {
            cmd.Transaction = tx;
            cmd.CommandTimeout = 30;
            cmd.CommandText = sql;
            foreach (var name in parameters)
                cmd.Parameters.AddWithValue(name, DBNull.Value);
            cmd.Prepare();
            return cmd;
        }
        catch
        {
            cmd.Dispose();
            throw;
        }
    }

    private static void BindBodyParams(SqliteCommand cmd, ProxyLogBodyEntity body, long metaId)
    {
        // Reset every value, including null fields, on each use.
        cmd.Parameters[0].Value = metaId;
        cmd.Parameters[1].Value = (object?)body.Message ?? DBNull.Value;
        cmd.Parameters[2].Value = (object?)body.RequestBody ?? DBNull.Value;
        cmd.Parameters[3].Value = (object?)body.ResponseBody ?? DBNull.Value;
        cmd.Parameters[4].Value = (object?)body.RequestHeaders ?? DBNull.Value;
        cmd.Parameters[5].Value = (object?)body.ResponseHeaders ?? DBNull.Value;
        cmd.Parameters[6].Value = (object?)body.DownstreamBody ?? DBNull.Value;
        cmd.Parameters[7].Value = (object?)body.Exception ?? DBNull.Value;
    }
}
