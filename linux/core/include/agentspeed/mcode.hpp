#pragma once

#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <stdexcept>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "agentspeed/model.hpp"
#include "agentspeed/sqlite.hpp"

// METRICS 4.22: MiniMax Code (`mcode` / `@minimax-ai/code-acp`) SQLite database `v2/sqlite/runtime-state.sqlite`.
namespace agentspeed::mcode {

inline constexpr std::string_view kDatabaseName = "runtime-state.sqlite";
inline constexpr std::int64_t kMaxMessageBytes = 32LL << 20;

// `$MINIMAX_DATA_DIR`, else `$MAVIS_DATA_DIR`, else `~/.minimax`.
std::string automaticDataDir(const std::function<std::optional<std::string>(const std::string&)>& environment,
                             const std::string& home);
std::string automaticDatabase(const std::function<std::optional<std::string>(const std::string&)>& environment,
                              const std::string& home);
bool isDatabaseFile(const std::string& path);
std::optional<std::string> databaseOf(const std::string& path);
std::string canonicalDatabasePath(const std::string& path);

struct Root {
    std::string path;
    bool isDatabase = false;

    static Root database(std::string path) { return {std::move(path), true}; }
    static Root location(std::string path) { return {std::move(path), false}; }
    std::optional<std::string> databaseNow() const;
    std::string locationKey() const;
    std::string displayFolder() const;
    bool operator==(const Root&) const = default;
};

std::vector<std::string> databases(const std::vector<Root>& roots);
std::string displayRoot(const std::vector<Root>& roots);

enum class Role : std::uint8_t { Other, User, Assistant };

struct Usage {
    std::int64_t input = 0, output = 0, cacheRead = 0, cacheWrite = 0;
    std::optional<std::int64_t> requestDurationMs, decodeDurationMs;
    bool operator==(const Usage&) const = default;
};

struct Message {
    Role role = Role::Other;
    std::optional<std::string> finishReason;
    bool hasToolCalls = false;
    std::optional<std::string> canonicalMessageId, msgId, model, telemetryModel;
    std::optional<Usage> usage;

    Role effectiveRole(const std::optional<std::string>& columnRole) const;
    std::optional<Phase> phase(const std::optional<std::string>& columnRole) const;
    static std::optional<Message> parse(std::string_view json);
};

std::string callKey(const std::string& session, std::int64_t rowId, const std::optional<std::string>& columnMsgId,
                    const Message& message);
std::optional<ParsedResponse> response(const Message& message, const std::string& session, std::int64_t rowId,
                                       const std::optional<std::string>& columnMsgId,
                                       const std::optional<std::string>& columnRole, std::int64_t endMs,
                                       const std::string& agentId);

struct Session {
    std::string id;
    std::optional<std::string> workspaceDir, projectWorkspaceDir, parentSessionId;
    bool isSubagent() const { return parentSessionId && !parentSessionId->empty(); }
    bool operator==(const Session&) const = default;
};

struct Row {
    std::int64_t rowId = 0;
    std::optional<std::string> sessionId, msgId, role;
    std::optional<std::int64_t> timeMs;
    std::optional<Message> message;
};

struct RowStats {
    std::int64_t count = 0, maxRowId = 0;
};

class UnsupportedSchema : public std::runtime_error {
public:
    UnsupportedSchema() : std::runtime_error("unsupported MiniMax Code database schema") {}
};

class Database {
public:
    static Database open(const std::string& path);

    const std::string& path() const { return path_; }
    std::string agentId(const std::string& session) const { return path_ + "#" + session; }

    template <typename Body>
    auto snapshot(Body body) const -> decltype(body()) {
        connection_->execute("BEGIN");
        struct End {
            const sqlite::Connection& connection;
            ~End() {
                try {
                    connection.execute("COMMIT");
                } catch (const sqlite::Error&) {
                }
            }
        } end{*connection_};
        return body();
    }

    std::vector<Session> sessions() const;
    std::int64_t maxRowId() const;
    std::vector<Row> rowsAfter(std::int64_t rowId) const;
    std::vector<Row> recentRows(std::int64_t thresholdMs) const;
    std::vector<Row> rowsOfSessions(const std::set<std::string>& sessions) const;
    std::map<std::string, RowStats> rowStats() const;

private:
    Database(std::unique_ptr<sqlite::Connection> connection, std::string path)
        : connection_(std::move(connection)), path_(std::move(path)) {}

    std::unique_ptr<sqlite::Connection> connection_;
    std::string path_;
};

}  // namespace agentspeed::mcode
