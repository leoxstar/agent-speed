#include "agentspeed/mcode_source.hpp"
#include "agentspeed/monitor.hpp"

// MiniMax Code (METRICS 4.22): one SQLite database per root of the list.
namespace agentspeed {

void Monitor::initMCode() {
    const auto& roots = config_.locations.mcodeRoots;
    if (config_.enabled.contains(SourceKind::MCode) && !roots.empty()) mcode_ = std::make_unique<mcode::Source>(roots, deduper_);
}

void Monitor::seedMCode(std::int64_t todayStartMs) {
    if (!mcode_ || mcodeSeeded_) return;
    for (const auto& update : mcode_->seed(todayStartMs)) applyMCode(update, true);
    mcodeSeeded_ = true;
}

bool Monitor::refreshMCode(bool discover, std::int64_t todayStartMs) {
    if (!mcode_ || !mcodeSeeded_) return false;
    bool changed = false;
    for (const auto& update : discover ? mcode_->rediscover(todayStartMs) : mcode_->refresh()) changed |= applyMCode(update, update.seeded);
    return changed;
}

bool Monitor::applyMCode(const mcode::Update& update, bool seeded) {
    for (const auto& id : update.removed) {
        mcodePushed_.erase(id);
        removeAgent(id);
    }
    bool pushed = false;
    for (const auto& [id, agent] : update.agents) {
        if (!agent.lastLineMs) continue;
        if (const auto known = mcodePushed_.find(id); known != mcodePushed_.end() && known->second == agent) continue;
        mcodePushed_[id] = agent;
        AgentInfo info;
        info.id = id;
        info.source = SourceKind::MCode;
        info.project = agent.project;
        info.model = agent.model;
        info.isSubagent = agent.isSubagent;
        info.phase = agent.phase;
        info.inFlightStartMs = agent.inFlightStartMs;
        info.lastLineMs = agent.lastLineMs;
        pushInfo(std::move(info), {id, LinkKind::MCodeSession, id, agent.parentAgentId, std::nullopt, 0});
        pushed = true;
    }
    for (const auto& [response, completion] : update.responses) upsert(response, completion, seeded);
    return pushed || !update.responses.empty() || !update.removed.empty();
}

std::pair<std::string, bool> Monitor::mcodeStatus() const {
    if (mcode_) return {mcode_->displayRoot(), mcode_->available()};
    const auto& roots = config_.locations.mcodeRoots;
    return {mcode::displayRoot(roots), !mcode::databases(roots).empty()};
}

}  // namespace agentspeed
