#pragma once

#include <cstdint>
#include <functional>
#include <map>
#include <string>
#include <vector>

#include "agentspeed/mcode.hpp"

// METRICS 4.22 History, 8: MiniMax Code's part of the daily history, one entry per session.
namespace agentspeed::history {

struct MCodeSession {
    std::string key, database;
    std::vector<ParsedResponse> responses;
    std::int64_t size = 0, modified = 0;
};

class MCodePlanner {
public:
    std::vector<MCodeSession> plan(const std::vector<mcode::Root>& roots,
                                   const std::function<bool(const std::string&, std::int64_t, std::int64_t)>& unchanged);
    int discovered() const { return discovered_; }
    int unreadable() const { return unreadable_; }

private:
    struct Cache {
        std::string identity;
        std::map<std::string, mcode::RowStats> stats;
    };
    const std::map<std::string, mcode::RowStats>& statsOf(const mcode::Database& database);

    std::map<std::string, Cache> cache_;
    int discovered_ = 0, unreadable_ = 0;
};

}  // namespace agentspeed::history
