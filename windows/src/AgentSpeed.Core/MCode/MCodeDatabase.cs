using AgentSpeed.Core.IO.Sqlite;

namespace AgentSpeed.Core.MCode;

internal sealed record MCodeSession(string Id, string? WorkingDirectory, string? ParentSessionId);

internal readonly record struct MCodeRow(
    long RowId, string? SessionId, string? MsgId, string? Role, long? TimeMs, MCodeMessage? Message);

/// <summary>MiniMax Code's <c>runtime-state.sqlite</c>, opened read-only (METRICS 4.22): never written.</summary>
internal sealed class MCodeDatabase : IDisposable
{
    private const double TwoTo63 = 9_223_372_036_854_775_808d;

    private static readonly string[] RequiredSessionColumns = ["session_id"];
    private static readonly string[] RequiredRowColumns = ["id", "session_id", "role", "created_at_ms", "data_json"];

    private readonly SqliteConnection _connection;
    private readonly bool _hasWorkspaceDir;
    private readonly bool _hasProjectWorkspaceDir;
    private readonly bool _hasParentSessionId;
    private readonly bool _hasMsgId;

    private MCodeDatabase(SqliteConnection connection, bool hasWs, bool hasPws, bool hasParent, bool hasMsgId)
    {
        _connection = connection;
        _hasWorkspaceDir = hasWs;
        _hasProjectWorkspaceDir = hasPws;
        _hasParentSessionId = hasParent;
        _hasMsgId = hasMsgId;
    }

    public string Path => _connection.Path;

    public static MCodeDatabase Open(string path)
    {
        if (!MCodePaths.IsRegularFile(path))
        {
            throw new FileNotFoundException("No MiniMax Code database.", path);
        }

        var connection = SqliteReadOnly.Open(path, out _);
        try
        {
            var sCols = ColumnsOf(connection, "PRAGMA table_info(local_runtime_sessions)");
            var mCols = ColumnsOf(connection, "PRAGMA table_info(local_runtime_message_rows)");
            if (!RequiredSessionColumns.All(sCols.Contains) || !RequiredRowColumns.All(mCols.Contains))
            {
                throw new InvalidDataException("Unsupported MiniMax Code database schema.");
            }

            return new MCodeDatabase(connection,
                sCols.Contains("workspace_dir"),
                sCols.Contains("project_workspace_dir"),
                sCols.Contains("parent_session_id"),
                mCols.Contains("msg_id"));
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public T Snapshot<T>(Func<T> body)
    {
        _connection.Execute("BEGIN");
        try
        {
            return body();
        }
        finally
        {
            try
            {
                _connection.Execute("COMMIT");
            }
            catch (SqliteException)
            {
            }
        }
    }

    public List<MCodeSession> Sessions()
    {
        var pws = _hasProjectWorkspaceDir ? "project_workspace_dir" : "NULL";
        var ws = _hasWorkspaceDir ? "workspace_dir" : "NULL";
        var parent = _hasParentSessionId ? "parent_session_id" : "NULL";
        var sessions = new List<MCodeSession>();
        using var query = _connection.Prepare($"SELECT session_id, {pws}, {ws}, {parent} FROM local_runtime_sessions ORDER BY rowid");
        while (query.Step())
        {
            if (query.ColumnType(0) != SqliteNative.ColumnText || MCodeMessage.Trimmed(query.GetString(0)) is not { } id)
            {
                continue;
            }

            var projectWs = query.ColumnType(1) == SqliteNative.ColumnText ? MCodeMessage.Trimmed(query.GetString(1)) : null;
            var workspace = query.ColumnType(2) == SqliteNative.ColumnText ? MCodeMessage.Trimmed(query.GetString(2)) : null;
            var parentId = query.ColumnType(3) == SqliteNative.ColumnText ? MCodeMessage.Trimmed(query.GetString(3)) : null;
            sessions.Add(new MCodeSession(id, projectWs ?? workspace, parentId));
        }

        return sessions;
    }

    public long MaxRowId() => _connection.ScalarInt64("SELECT max(id) FROM local_runtime_message_rows") ?? 0;

    private string RowSelect()
    {
        var msgCol = _hasMsgId ? "msg_id" : "NULL";
        return $"SELECT id, session_id, {msgCol}, role, created_at_ms, " +
            "CASE WHEN typeof(data_json) = 'text' AND length(CAST(data_json AS BLOB)) <= 33554432 THEN data_json END " +
            "FROM local_runtime_message_rows";
    }

    public List<MCodeRow> RowsAfter(long rowId)
    {
        using var query = _connection.Prepare(RowSelect() + " WHERE id > ? ORDER BY id");
        query.Bind(1, rowId);
        var rows = new List<MCodeRow>();
        while (query.Step())
        {
            rows.Add(Row(query));
        }

        return rows;
    }

    public List<MCodeRow> RecentRows(long thresholdMs)
    {
        var rows = new List<MCodeRow>();
        using (var query = _connection.Prepare(RowSelect() + " ORDER BY id DESC"))
        {
            while (query.Step())
            {
                var row = Row(query);
                if (row.TimeMs is { } time && time < thresholdMs)
                {
                    break;
                }

                rows.Add(row);
            }
        }

        rows.Reverse();
        return rows;
    }

    public List<MCodeRow> RowsOfSessions(IReadOnlySet<string> sessions)
    {
        var rows = new List<MCodeRow>();
        if (sessions.Count > 8)
        {
            using var scan = _connection.Prepare(RowSelect() + " ORDER BY id");
            while (scan.Step())
            {
                if (scan.ColumnType(1) == SqliteNative.ColumnText && scan.GetString(1) is { } id && sessions.Contains(id))
                {
                    rows.Add(Row(scan));
                }
            }

            return rows;
        }

        using var query = _connection.Prepare(RowSelect() + " WHERE session_id = ? ORDER BY id");
        foreach (var session in sessions)
        {
            query.Bind(1, session);
            while (query.Step())
            {
                rows.Add(Row(query));
            }

            query.Reset();
        }

        rows.Sort((a, b) => a.RowId.CompareTo(b.RowId));
        return rows;
    }

    public Dictionary<string, (long Count, long MaxRowId)> RowStats()
    {
        var stats = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        using var query = _connection.Prepare("SELECT session_id, count(*), max(id) FROM local_runtime_message_rows GROUP BY session_id");
        while (query.Step())
        {
            if (query.ColumnType(0) == SqliteNative.ColumnText && query.GetString(0) is { } id)
            {
                stats[id] = (query.GetInt64(1), query.GetInt64(2));
            }
        }

        return stats;
    }

    public string AgentId(string session) => Path + "#" + session;

    public void Dispose() => _connection.Dispose();

    private static MCodeRow Row(SqliteStatement query)
    {
        var session = query.ColumnType(1) == SqliteNative.ColumnText ? query.GetString(1) : null;
        var msgId = query.ColumnType(2) == SqliteNative.ColumnText ? query.GetString(2) : null;
        var role = query.ColumnType(3) == SqliteNative.ColumnText ? query.GetString(3) : null;
        var time = TimeMs(query, 4);
        var message = query.ColumnType(5) == SqliteNative.ColumnText ? MCodeMessage.Parse(query.GetUtf8(5)) : null;
        return new MCodeRow(query.GetInt64(0), session, msgId, role, time, message);
    }

    private static long? TimeMs(SqliteStatement query, int column)
    {
        switch (query.ColumnType(column))
        {
            case SqliteNative.ColumnInteger:
                return query.GetInt64(column);
            case SqliteNative.ColumnFloat:
            {
                var ms = query.GetDouble(column);
                return !double.IsFinite(ms) ? null : ms >= TwoTo63 ? long.MaxValue : ms <= -TwoTo63 ? long.MinValue : (long)Math.Truncate(ms);
            }

            default:
                return null;
        }
    }

    private static HashSet<string> ColumnsOf(SqliteConnection connection, string pragma)
    {
        using var query = connection.Prepare(pragma);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (query.Step())
        {
            if (query.GetString(1) is { } name)
            {
                columns.Add(name);
            }
        }

        return columns;
    }
}
