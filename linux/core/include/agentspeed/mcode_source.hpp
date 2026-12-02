#pragma once

#include <cstdint>
#include <map>
#include <memory>
#include <optional>
#include <string>
#include <vector>

#include "agentspeed/dedupe.hpp"
#include "agentspeed/mcode.hpp"
#include "agentspeed/session_claims.hpp"

namespace agentspeed::mcode {

struct Agent {
    std::string id, sessionId, project;
    std::optional<std::string> cwdPath, model;
    Phase phase = Phase::Idle;
    std::optional<std::int64_t> inFlightStartMs, lastLineMs;
    int malformedRows = 0;
    bool isSubagent = false;
    std::optional<std::string> parentAgentId;
    bool operator==(const Agent&) const = default;
};

struct Update {
    std::vector<std::pair<ParsedResponse, bool>> responses;
    std::map<std::string, Agent> agents;
    std::vector<std::string> removed;
    bool seeded = false;
    bool changed() const { return !responses.empty() || !agents.empty() || !removed.empty(); }
};

enum class Status { Missing, Ready, Unsupported, Unreadable };

class Reader {
public:
    static constexpr std::int64_t kStartupWindowMs = 15 * 60'000;

    Reader(std::string path, SessionClaims& claims, int position) : path_(std::move(path)), claims_(claims), position_(position) {}

    const std::string& path() const { return path_; }
    Status status() const { return status_; }
    bool exists() const { return status_ != Status::Missing; }
    std::int64_t databaseBytes() const { return stamp_ ? stamp_->length() : 0; }
    int malformedRows() const;
    std::string agentId(const std::string& session) const { return path_ + "#" + session; }
    std::vector<std::string> agentIds() const;
    std::vector<Agent> agents() const;
    std::optional<std::string> cwdOf(const std::string& agentId) const;
    // Today's main sessions (sub-agents excluded, METRICS 4.22).
    int activeSessionCount(std::int64_t todayStartMs) const;
    void release() { claims_.releaseAll(position_); }

    std::optional<Update> refresh(std::int64_t todayStartMs, Deduper& deduper);

private:
    struct State {
        std::string project;
        std::optional<std::string> cwdPath, model, parentAgentId;
        Phase phase = Phase::Idle;
        std::optional<std::int64_t> phaseRowMs, inFlightStartMs, lastLineMs;
        int malformed = 0;
        bool isSubagent = false;

        void apply(const Session& session, const std::string& databasePath);
        void note(std::optional<std::int64_t> ms);
        Agent agent(const std::string& id, const std::string& session) const;
    };
    struct Identity {
        std::int64_t device = 0, inode = 0;
        bool operator==(const Identity&) const = default;
    };

    void reset();
    void readSessions(const std::vector<Session>& rows, Update& update);
    void consume(const Row& row, Deduper& deduper, Update& update);

    std::string path_;
    SessionClaims& claims_;
    int position_;
    Status status_ = Status::Missing;
    std::map<std::string, Session> sessions_;
    std::map<std::string, State> states_;
    std::map<std::string, ParsedResponse> emitted_;
    std::optional<sqlite::DatabaseStamp> stamp_;
    std::optional<Identity> identity_;
    std::optional<std::int64_t> cursor_;
    bool needsSeed_ = true;
};

class Source {
public:
    Source(std::vector<Root> roots, Deduper& deduper) : roots_(std::move(roots)), deduper_(deduper) {}

    const std::vector<Root>& roots() const { return roots_; }
    const std::vector<std::unique_ptr<Reader>>& readers() const { return readers_; }
    std::string displayRoot() const;
    bool available() const;
    bool unsupported() const;
    int unreadableCount() const;
    std::int64_t malformedRows() const;
    std::vector<Agent> agents() const;
    std::optional<std::string> cwdOf(const std::string& agentId) const;
    int activeSessionCount(std::int64_t todayStartMs) const;

    std::vector<Update> seed(std::int64_t todayStartMs);
    std::vector<Update> refresh();
    std::vector<Update> rediscover(std::int64_t todayStartMs);

private:
    std::optional<Update> sync(const std::vector<std::string>& databases, bool force);

    std::vector<Root> roots_;
    Deduper& deduper_;
    SessionClaims claims_;
    std::vector<std::unique_ptr<Reader>> readers_;
    std::int64_t todayStartMs_ = 0;
    std::int64_t removedMalformedRows_ = 0;
};

}  // namespace agentspeed::mcode
