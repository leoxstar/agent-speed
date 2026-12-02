#include "agentspeed/mcode_history.hpp"

#include <set>

#include "agentspeed/fs_util.hpp"

namespace agentspeed::history {

namespace {

std::string fileIdentity(const std::string& path) {
    const auto main = fsx::statOf(path), wal = fsx::statOf(path + "-wal");
    const auto part = [](const std::optional<fsx::Stat>& s) {
        return s ? std::to_string(s->length) + ":" + std::to_string(s->writeNs) : std::string("-");
    };
    return (main ? std::to_string(main->device) + ":" + std::to_string(main->inode) : std::string("-")) + "|" + part(main) + "|" + part(wal);
}

}  // namespace

const std::map<std::string, mcode::RowStats>& MCodePlanner::statsOf(const mcode::Database& database) {
    auto identity = fileIdentity(database.path());
    auto& cached = cache_[database.path()];
    if (cached.identity != identity || cached.identity.empty()) {
        cached.stats = database.rowStats();
        cached.identity = std::move(identity);
    }
    return cached.stats;
}

std::vector<MCodeSession> MCodePlanner::plan(const std::vector<mcode::Root>& roots,
                                             const std::function<bool(const std::string&, std::int64_t, std::int64_t)>& unchanged) {
    discovered_ = 0;
    unreadable_ = 0;
    std::vector<MCodeSession> planned;
    std::set<std::string> claimed;
    std::map<std::string, std::string> keyOwners;
    for (const auto& path : mcode::databases(roots)) {
        ++discovered_;
        try {
            const auto database = mcode::Database::open(path);
            database.snapshot([&] {
                struct Changed {
                    mcode::Session session;
                    MCodeSession entry;
                    std::vector<std::string> order;
                    std::map<std::string, ParsedResponse> latest;
                };
                std::map<std::string, Changed> changed;
                const auto sessions = database.sessions();
                const auto& stats = statsOf(database);
                for (const auto& session : sessions) {
                    if (!claimed.insert(session.id).second) continue;
                    const auto stat = stats.find(session.id);
                    if (stat == stats.end()) continue;
                    MCodeSession entry{database.agentId(session.id), path, {}, stat->second.count, stat->second.maxRowId};
                    if (unchanged(entry.key, entry.size, entry.modified)) continue;
                    changed[session.id] = {session, std::move(entry), {}, {}};
                }
                if (changed.empty()) return;
                std::set<std::string> ids;
                for (const auto& [id, item] : changed) ids.insert(id);
                for (const auto& row : database.rowsOfSessions(ids)) {
                    if (!row.sessionId || !row.timeMs || !row.message) continue;
                    const auto item = changed.find(*row.sessionId);
                    if (item == changed.end()) continue;
                    auto& c = item->second;
                    auto r = mcode::response(*row.message, c.session.id, row.rowId, row.msgId, row.role, *row.timeMs, c.entry.key);
                    if (!r) continue;
                    auto [it, inserted] = keyOwners.emplace(r->key, c.entry.key);
                    if (!inserted && it->second != c.entry.key) continue;
                    if (!c.latest.contains(r->key)) c.order.push_back(r->key);
                    c.latest[r->key] = std::move(*r);
                }
                for (auto& [id, c] : changed) {
                    for (const auto& key : c.order) c.entry.responses.push_back(std::move(c.latest[key]));
                    planned.push_back(std::move(c.entry));
                }
            });
        } catch (const mcode::UnsupportedSchema&) {
        } catch (const sqlite::Error&) {
            ++unreadable_;
        }
    }
    return planned;
}

}  // namespace agentspeed::history
