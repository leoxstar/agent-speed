#include <sqlite3.h>

#include <algorithm>
#include <cmath>
#include <limits>

#include "agentspeed/mcode.hpp"
#include "agentspeed/text.hpp"

namespace agentspeed::mcode {

namespace {

constexpr const char* kRowColumns =
    "SELECT id, session_id, msg_id, role, created_at_ms, "
    "CASE WHEN typeof(data_json) = 'text' AND length(CAST(data_json AS BLOB)) <= 33554432 THEN data_json END "
    "FROM local_runtime_message_rows";

bool hasColumns(const sqlite::Connection& connection, const std::string& table, std::initializer_list<std::string_view> required) {
    auto query = connection.prepare("PRAGMA table_info(" + table + ")");
    std::set<std::string, std::less<>> columns;
    while (query.step()) {
        if (auto name = query.getString(1)) columns.insert(std::move(*name));
    }
    return std::all_of(required.begin(), required.end(), [&](std::string_view c) { return columns.contains(c); });
}

std::optional<std::string> textOf(const sqlite::Statement& query, int column) {
    return query.columnType(column) == SQLITE_TEXT ? query.getString(column) : std::nullopt;
}

std::optional<std::string> trimmedTextOf(const sqlite::Statement& query, int column) {
    auto raw = textOf(query, column);
    if (!raw) return std::nullopt;
    auto stripped = text::strip(*raw);
    if (stripped.empty()) return std::nullopt;
    return stripped;
}

std::optional<std::int64_t> timeMsOf(const sqlite::Statement& query, int column) {
    constexpr auto kMax = std::numeric_limits<std::int64_t>::max(), kMin = std::numeric_limits<std::int64_t>::min();
    switch (query.columnType(column)) {
        case SQLITE_INTEGER: return query.getInt64(column);
        case SQLITE_FLOAT: {
            const double ms = std::trunc(query.getDouble(column));
            if (!std::isfinite(ms)) return std::nullopt;
            if (ms >= 9.223372036854775807e18) return kMax;
            if (ms <= -9.223372036854775808e18) return kMin;
            return static_cast<std::int64_t>(ms);
        }
        default: return std::nullopt;
    }
}

Row rowOf(const sqlite::Statement& query) {
    Row row;
    row.rowId = query.getInt64(0);
    row.sessionId = textOf(query, 1);
    row.msgId = textOf(query, 2);
    row.role = textOf(query, 3);
    row.timeMs = timeMsOf(query, 4);
    if (query.columnType(5) == SQLITE_TEXT) row.message = Message::parse(query.getText(5));
    return row;
}

}  // namespace

Database Database::open(const std::string& path) {
    if (!isDatabaseFile(path)) throw sqlite::Error(SQLITE_CANTOPEN, "no MiniMax Code database");
    bool immutable = false;
    auto connection = std::make_unique<sqlite::Connection>(sqlite::openReadOnly(path, immutable));
    if (!hasColumns(*connection, "local_runtime_sessions", {"session_id", "workspace_dir", "project_workspace_dir", "parent_session_id"}) ||
        !hasColumns(*connection, "local_runtime_message_rows", {"id", "session_id", "msg_id", "role", "created_at_ms", "data_json"})) {
        throw UnsupportedSchema();
    }
    return Database(std::move(connection), path);
}

std::vector<Session> Database::sessions() const {
    std::vector<Session> out;
    auto query = connection_->prepare(
        "SELECT session_id, workspace_dir, project_workspace_dir, parent_session_id FROM local_runtime_sessions");
    while (query.step()) {
        auto id = textOf(query, 0);
        if (!id || id->empty()) continue;
        Session session;
        session.id = std::move(*id);
        session.workspaceDir = trimmedTextOf(query, 1);
        session.projectWorkspaceDir = trimmedTextOf(query, 2);
        session.parentSessionId = trimmedTextOf(query, 3);
        out.push_back(std::move(session));
    }
    return out;
}

std::int64_t Database::maxRowId() const { return connection_->scalarInt64("SELECT max(id) FROM local_runtime_message_rows"); }

std::vector<Row> Database::rowsAfter(std::int64_t rowId) const {
    auto query = connection_->prepare(std::string(kRowColumns) + " WHERE id > ? ORDER BY id");
    query.bind(1, rowId);
    std::vector<Row> rows;
    while (query.step()) rows.push_back(rowOf(query));
    return rows;
}

std::vector<Row> Database::recentRows(std::int64_t thresholdMs) const {
    auto query = connection_->prepare(std::string(kRowColumns) + " ORDER BY id DESC");
    std::vector<Row> rows;
    while (query.step()) {
        if (const auto time = timeMsOf(query, 4); time && *time < thresholdMs) break;
        rows.push_back(rowOf(query));
    }
    std::reverse(rows.begin(), rows.end());
    return rows;
}

std::vector<Row> Database::rowsOfSessions(const std::set<std::string>& sessions) const {
    std::vector<Row> rows;
    if (sessions.size() > 8) {
        auto scan = connection_->prepare(std::string(kRowColumns) + " ORDER BY id");
        while (scan.step()) {
            if (const auto id = textOf(scan, 1); id && sessions.contains(*id)) rows.push_back(rowOf(scan));
        }
        return rows;
    }
    auto query = connection_->prepare(std::string(kRowColumns) + " WHERE session_id = ? ORDER BY id");
    for (const auto& session : sessions) {
        query.bind(1, std::string_view(session));
        while (query.step()) rows.push_back(rowOf(query));
        query.reset();
    }
    std::sort(rows.begin(), rows.end(), [](const Row& a, const Row& b) { return a.rowId < b.rowId; });
    return rows;
}

std::map<std::string, RowStats> Database::rowStats() const {
    std::map<std::string, RowStats> out;
    auto query = connection_->prepare("SELECT session_id, count(*), max(id) FROM local_runtime_message_rows GROUP BY session_id");
    while (query.step()) {
        if (auto id = textOf(query, 0)) out[std::move(*id)] = {query.getInt64(1), query.getInt64(2)};
    }
    return out;
}

}  // namespace agentspeed::mcode
