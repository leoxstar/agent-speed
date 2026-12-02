import Foundation
import SQLite3

/// MiniMax Code's `runtime-state.sqlite`, opened read-only (METRICS 4.22): never written, never given a `-wal` or `-shm`.
final class MCodeDatabase {
    struct Session: Equatable, Sendable {
        var id: String
        var workingDirectory: String?
        var parentSessionId: String?
    }

    struct Row: Sendable {
        var rowId: Int64
        var sessionId: String
        var msgId: String?
        var role: String?
        var timeMs: Int64?
        var message: MCodeMessage?
    }

    static let maxMessageBytes = 32 << 20

    let path: String
    private let connection: SQLiteConnection
    private let hasWorkspaceDir: Bool
    private let hasProjectWorkspaceDir: Bool
    private let hasParentSessionId: Bool
    private let hasMsgId: Bool

    init(path: String) throws {
        guard MCodePaths.isRegularFile(path) else { throw OpencodeDatabase.OpenError.missing }
        self.path = path
        let mode: SQLiteConnection.Mode = FileStat.stat(path + "-wal") == nil && OpencodeDatabase.headerSaysWAL(path)
            ? .immutable : .readOnly
        connection = try SQLiteConnection(path: path, mode: mode)
        let sCols = try Self.tableColumns(connection, table: "local_runtime_sessions")
        let mCols = try Self.tableColumns(connection, table: "local_runtime_message_rows")
        guard sCols.contains("session_id"),
              ["id", "session_id", "role", "created_at_ms", "data_json"].allSatisfy(mCols.contains)
        else {
            throw SQLiteError(code: 1, message: "missing mcode tables or columns")
        }
        hasWorkspaceDir = sCols.contains("workspace_dir")
        hasProjectWorkspaceDir = sCols.contains("project_workspace_dir")
        hasParentSessionId = sCols.contains("parent_session_id")
        hasMsgId = mCols.contains("msg_id")
    }

    private static func tableColumns(_ connection: SQLiteConnection, table: String) throws -> Set<String> {
        var cols: Set<String> = []
        try connection.prepare("SELECT name FROM pragma_table_info('\(table)')").forEachRow { row in
            if row.type(0) == SQLITE_TEXT, let name = row.string(0) { cols.insert(name) }
        }
        return cols
    }

    /// Runs `body` in one read transaction, so the sessions and rows come from one snapshot.
    func snapshot<T>(_ body: () throws -> T) throws -> T {
        try connection.execute("BEGIN")
        defer { try? connection.execute("COMMIT") }
        return try body()
    }

    func sessions() throws -> [Session] {
        let pws = hasProjectWorkspaceDir ? "project_workspace_dir" : "NULL"
        let ws = hasWorkspaceDir ? "workspace_dir" : "NULL"
        let parent = hasParentSessionId ? "parent_session_id" : "NULL"
        var sessions: [Session] = []
        try connection.prepare("SELECT session_id, \(pws), \(ws), \(parent) FROM local_runtime_sessions ORDER BY rowid")
            .forEachRow { row in
                guard row.type(0) == SQLITE_TEXT, let id = MCodeMessage.trimmed(row.string(0)) else { return }
                let projectWs = row.type(1) == SQLITE_TEXT ? MCodeMessage.trimmed(row.string(1)) : nil
                let workspace = row.type(2) == SQLITE_TEXT ? MCodeMessage.trimmed(row.string(2)) : nil
                let parentId = row.type(3) == SQLITE_TEXT ? MCodeMessage.trimmed(row.string(3)) : nil
                sessions.append(Session(id: id, workingDirectory: projectWs ?? workspace, parentSessionId: parentId))
            }
        return sessions
    }

    func maxRowId() throws -> Int64 {
        let query = try connection.prepare("SELECT max(id) FROM local_runtime_message_rows")
        defer { query.reset() }
        return try query.step() ? query.optionalInt64(0) ?? 0 : 0
    }

    private var rowSelect: String {
        let msgCol = hasMsgId ? "msg_id" : "NULL"
        return """
            SELECT id, session_id, \(msgCol), role, created_at_ms,
                   CASE WHEN typeof(data_json) = 'text' AND length(CAST(data_json AS BLOB)) <= \(Self.maxMessageBytes)
                        THEN data_json END
            FROM local_runtime_message_rows
            """
    }

    /// Rows above `rowId`, in `id` order.
    func rows(after rowId: Int64) throws -> [Row] {
        let query = try connection.prepare(rowSelect + " WHERE id > ?1 ORDER BY id")
        query.bind(1, rowId)
        var rows: [Row] = []
        try query.forEachRow { rows.append(Self.row($0)) }
        return rows
    }

    /// Startup read: from highest `id` down while rows are not older than `thresholdMs`, returned in `id` order.
    func recentRows(since thresholdMs: Int64) throws -> [Row] {
        let query = try connection.prepare(rowSelect + " ORDER BY id DESC")
        defer { query.reset() }
        var rows: [Row] = []
        while try query.step() {
            let row = Self.row(query)
            if let time = row.timeMs, time < thresholdMs { break }
            rows.append(row)
        }
        return rows.reversed()
    }

    /// Every row of the given sessions, in `id` order (history).
    func rows(ofSessions sessions: Set<String>) throws -> [Row] {
        var rows: [Row] = []
        if sessions.count > 8 {
            try connection.prepare(rowSelect + " ORDER BY id").forEachRow { query in
                guard let id = query.string(1), sessions.contains(id) else { return }
                rows.append(Self.row(query))
            }
            return rows
        }
        let query = try connection.prepare(rowSelect + " WHERE session_id = ?1 ORDER BY id")
        for session in sessions {
            query.bind(1, session)
            try query.forEachRow { rows.append(Self.row($0)) }
        }
        return rows.sorted { $0.rowId < $1.rowId }
    }

    /// Each session's row count and highest `id` (history identities); reads no message body.
    func rowStats() throws -> [String: (count: Int64, maxRowId: Int64)] {
        var stats: [String: (count: Int64, maxRowId: Int64)] = [:]
        try connection.prepare("SELECT session_id, count(*), max(id) FROM local_runtime_message_rows GROUP BY session_id")
            .forEachRow { row in
                guard row.type(0) == SQLITE_TEXT, let id = row.string(0) else { return }
                stats[id] = (row.int64(1), row.int64(2))
            }
        return stats
    }

    private static func row(_ query: SQLiteStatement) -> Row {
        let session = query.type(1) == SQLITE_TEXT ? query.string(1) ?? "" : ""
        let msgId = query.type(2) == SQLITE_TEXT ? query.string(2) : nil
        let role = query.type(3) == SQLITE_TEXT ? query.string(3) : nil
        let message = query.type(5) == SQLITE_TEXT ? query.withText(5) { MCodeMessage.parse($0) } : nil
        return Row(rowId: query.int64(0), sessionId: session, msgId: msgId, role: role,
                   timeMs: timeMs(query, column: 4), message: message)
    }

    /// `created_at_ms` (Unix milliseconds, integer or finite real), truncated and saturated.
    static func timeMs(_ query: SQLiteStatement, column: Int32) -> Int64? {
        switch query.type(column) {
        case SQLITE_INTEGER:
            return query.int64(column)
        case SQLITE_FLOAT:
            let value = query.double(column)
            guard value.isFinite else { return nil }
            if value >= 0x1p63 { return .max }
            if value < -0x1p63 { return .min }
            return Int64(value.rounded(.towardZero))
        default:
            return nil
        }
    }

    func agentId(_ session: String) -> String { path + "#" + session }
}
