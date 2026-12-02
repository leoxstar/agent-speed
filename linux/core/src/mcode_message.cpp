#include <limits>

#include "agentspeed/json.hpp"
#include "agentspeed/mcode.hpp"
#include "agentspeed/text.hpp"

namespace agentspeed::mcode {

namespace {

std::optional<std::string> trimmedText(const json::Value& value) {
    const auto raw = value.string();
    if (!raw) return std::nullopt;
    auto stripped = text::strip(*raw);
    if (stripped.empty()) return std::nullopt;
    return stripped;
}

std::optional<std::string> trimmedString(const std::optional<std::string>& value) {
    if (!value) return std::nullopt;
    auto stripped = text::strip(*value);
    if (stripped.empty()) return std::nullopt;
    return stripped;
}

Role roleOf(std::string_view text) {
    if (text == "assistant") return Role::Assistant;
    if (text == "user") return Role::User;
    return Role::Other;
}

std::int64_t saturatingSum(std::int64_t a, std::int64_t b) { return TokenCounts::saturatingAdd(a, b); }

}  // namespace

Role Message::effectiveRole(const std::optional<std::string>& columnRole) const {
    if (auto r = trimmedString(columnRole)) return roleOf(*r);
    return role;
}

std::optional<Phase> Message::phase(const std::optional<std::string>& columnRole) const {
    switch (effectiveRole(columnRole)) {
        case Role::User: return Phase::Generating;
        case Role::Assistant:
            if (finishReason && *finishReason == "toolUse") return Phase::Tools;
            if (!finishReason && hasToolCalls) return Phase::Tools;
            return Phase::Idle;
        case Role::Other: break;
    }
    return std::nullopt;
}

std::optional<Message> Message::parse(std::string_view json) {
    json::Document document;
    if (!document.parse(json) || !document.root().isObject()) return std::nullopt;
    const auto root = document.root();
    Message message;
    if (auto r = trimmedText(root["role"])) message.role = roleOf(*r);
    message.finishReason = trimmedText(root["finish_reason"]);
    const auto tools = root["tool_calls"];
    message.hasToolCalls = tools.isArray() && tools.size() > 0;
    message.canonicalMessageId = trimmedText(root["canonical_message_id"]);
    message.msgId = trimmedText(root["msg_id"]);
    message.model = trimmedText(root["model"]);
    if (const auto telemetry = root["context_usage_telemetry"]; telemetry.isObject()) {
        message.telemetryModel = trimmedText(telemetry["model"]);
    }
    if (const auto u = root["usage"]; u.isObject()) {
        Usage usage;
        usage.input = u["input_tokens"].count();
        usage.output = u["output_tokens"].count();
        usage.cacheRead = u["cache_read"].count();
        usage.cacheWrite = u["cache_write"].count();
        usage.requestDurationMs = u["request_duration_ms"].truncated();
        usage.decodeDurationMs = u["decode_duration_ms"].truncated();
        message.usage = usage;
    }
    return message;
}

std::string callKey(const std::string& session, std::int64_t rowId, const std::optional<std::string>& columnMsgId,
                    const Message& message) {
    if (message.canonicalMessageId) return "mcode:canonical:" + *message.canonicalMessageId;
    if (auto mid = trimmedString(columnMsgId)) return "mcode:msg:" + *mid;
    if (message.msgId) return "mcode:msg:" + *message.msgId;
    return "mcode:" + session + ":row:" + std::to_string(rowId);
}

std::optional<ParsedResponse> response(const Message& message, const std::string& session, std::int64_t rowId,
                                       const std::optional<std::string>& columnMsgId,
                                       const std::optional<std::string>& columnRole, std::int64_t endMs,
                                       const std::string& agentId) {
    if (message.effectiveRole(columnRole) != Role::Assistant || !message.usage) return std::nullopt;
    const auto& u = *message.usage;
    const auto input = saturatingSum(saturatingSum(u.input, u.cacheRead), u.cacheWrite);
    if (input == 0 && u.output == 0) return std::nullopt;
    ParsedResponse r;
    r.key = callKey(session, rowId, columnMsgId, message);
    r.source = SourceKind::MCode;
    r.agentId = agentId;
    r.model = message.telemetryModel ? message.telemetryModel : message.model;
    r.endMs = endMs;
    if (u.requestDurationMs && *u.requestDurationMs > 0) {
        const auto req = *u.requestDurationMs;
        r.startMs = endMs < std::numeric_limits<std::int64_t>::min() + req ? std::numeric_limits<std::int64_t>::min() : endMs - req;
        if (u.decodeDurationMs && *u.decodeDurationMs >= 0 && *u.decodeDurationMs < req) {
            const auto dec = *u.decodeDurationMs;
            r.firstMs = endMs < std::numeric_limits<std::int64_t>::min() + dec ? std::numeric_limits<std::int64_t>::min() : endMs - dec;
        }
    }
    r.tokens.input = input;
    r.tokens.cachedInput = u.cacheRead;
    r.tokens.cacheWriteInput = u.cacheWrite;
    r.tokens.output = u.output;
    return r;
}

}  // namespace agentspeed::mcode
