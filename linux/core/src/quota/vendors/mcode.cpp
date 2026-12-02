#include <openssl/evp.h>

#include <algorithm>
#include <array>
#include <cctype>
#include <cstdio>
#include <ctime>
#include <string>

#include "agentspeed/quota/vendors/parsers.hpp"
#include "agentspeed/quota/vendors/values.hpp"
#include "agentspeed/text.hpp"

// QUOTAS 9.11: MiniMax Code (`mcode`) Coding Plan quota.
namespace agentspeed::quota::vendors {

namespace {

constexpr std::string_view kSigSalt = "I*7Cf%WZ#S&%1RlZJ&C2";

std::string md5Hex(std::string_view input) {
    unsigned char digest[EVP_MAX_MD_SIZE];
    unsigned int len = 0;
    EVP_Digest(input.data(), input.size(), digest, &len, EVP_md5(), nullptr);
    static constexpr char kHex[] = "0123456789abcdef";
    std::string out;
    out.reserve(len * 2);
    for (unsigned int i = 0; i < len; ++i) {
        out.push_back(kHex[digest[i] >> 4]);
        out.push_back(kHex[digest[i] & 0x0f]);
    }
    return out;
}

std::string encodeUriComponent(std::string_view input) {
    std::string out;
    out.reserve(input.size());
    for (const char ch : input) {
        const auto b = static_cast<unsigned char>(ch);
        const bool safe = b < 0x80 && (std::isalnum(b) || ch == '-' || ch == '_' || ch == '.' || ch == '!' || ch == '~' ||
                                       ch == '*' || ch == '\'' || ch == '(' || ch == ')');
        if (safe) {
            out.push_back(ch);
        } else {
            char buf[4];
            std::snprintf(buf, sizeof buf, "%%%02X", b);
            out.append(buf, 3);
        }
    }
    return out;
}

bool statusOk(const json::Value& body) {
    if (!body.isObject()) return false;
    if (const auto s = body["statusInfo"]; s.isObject()) {
        if (const auto code = strictNumber(s["code"]); code && *code != 0) return false;
    }
    if (const auto b = body["base_resp"]; b.isObject()) {
        if (const auto code = strictNumber(b["status_code"]); code && *code != 0) return false;
    }
    return true;
}

std::optional<std::string> trimmed(const json::Value& value) {
    const auto raw = value.string();
    if (!raw) return std::nullopt;
    auto stripped = text::strip(*raw);
    if (stripped.empty()) return std::nullopt;
    return stripped;
}

int localTzOffsetSeconds(std::int64_t unixMs) {
    const std::time_t secs = static_cast<std::time_t>(unixMs / 1000);
    std::tm localTm{};
    localtime_r(&secs, &localTm);
    return static_cast<int>(localTm.tm_gmtoff);
}

}  // namespace

MCodeSignature mcodeSign(std::string_view pathAndQuery, std::string_view body, std::int64_t unixMs) {
    const std::string ts = std::to_string(unixMs / 1000);
    const std::string_view yyBody = body.empty() ? std::string_view("{}") : body;
    const std::string encoded = encodeUriComponent(pathAndQuery);
    const std::string yy = md5Hex(encoded + "_" + std::string(yyBody) + md5Hex(std::to_string(unixMs)) + "ooui");
    const std::string sig = md5Hex(ts + std::string(kSigSalt) + std::string(body));
    return {ts, sig, yy};
}

std::string mcodeMatrixPathAndQuery(std::string_view path, bool cn, std::int64_t unixMs,
                                    const std::optional<std::string>& userId, std::optional<int> tzOffsetSeconds) {
    const std::string uid = userId && !text::strip(*userId).empty() ? text::strip(*userId) : std::string("0");
    const int tz = tzOffsetSeconds.value_or(localTzOffsetSeconds(unixMs));
    const std::string lang = cn ? "zh" : "en";
    const std::array<std::pair<std::string_view, std::string>, 13> pairs = {{
        {"device_platform", "mcode"},
        {"biz_id", "3"},
        {"app_id", "3001"},
        {"version_code", "22201"},
        {"unix", std::to_string(unixMs)},
        {"timezone_offset", std::to_string(tz)},
        {"sys_language", lang},
        {"lang", lang},
        {"device_id", "0"},
        {"os_name", "linux"},
        {"browser_name", "mcode"},
        {"user_id", uid},
        {"client", "mcode"},
    }};
    std::string out(path);
    out.push_back('?');
    for (std::size_t i = 0; i < pairs.size(); ++i) {
        if (i > 0) out.push_back('&');
        out.append(pairs[i].first);
        out.push_back('=');
        out.append(encodeUriComponent(pairs[i].second));
    }
    return out;
}

std::optional<std::string> mcodeUserId(const json::Value& body) {
    if (!statusOk(body)) return std::nullopt;
    const auto data = body["data"];
    const std::array<json::Value, 4> containers = {
        data.isObject() ? data["userInfo"] : json::Value{},
        data.isObject() ? data["user_info"] : json::Value{},
        body["userInfo"],
        body["user_info"],
    };
    for (const auto& c : containers) {
        if (!c.isObject()) continue;
        if (auto uid = trimmed(c["realUserID"])) return uid;
        if (auto uid = trimmed(c["real_user_id"])) return uid;
    }
    return std::nullopt;
}

std::optional<MCodeBillingContext> mcodeBilling(const json::Value& body) {
    if (!statusOk(body)) return std::nullopt;
    json::Value wsList = body["workspaces"];
    if (!wsList.isArray() && body["data"].isObject()) wsList = body["data"]["workspaces"];
    if (!wsList.isArray()) return std::nullopt;
    for (const auto& ws : wsList.elements()) {
        if (!ws.isObject()) continue;
        const auto type = number(ws["workspace_type"]);
        if (!type || *type != 0) continue;
        MCodeBillingContext ctx;
        if (const auto plan = ws["has_token_plan"]; plan.isBool()) ctx.hasTokenPlan = plan.isTrue();
        const auto gid = ws["op_group_id"];
        if (auto textId = trimmed(gid)) {
            ctx.opGroupId = std::move(*textId);
        } else if (const auto numId = strictNumber(gid)) {
            ctx.opGroupId = std::to_string(truncated(*numId));
        }
        return ctx;
    }
    return std::nullopt;
}

std::optional<std::vector<Window>> mcodeWindows(const json::Value& body) {
    if (!body.isObject()) return std::nullopt;
    if (const auto base = body["base_resp"]; base.isObject()) {
        if (const auto code = strictNumber(base["status_code"]); code && *code != 0) return std::nullopt;
    }
    const auto list = body["model_remains"];
    if (!list.isArray()) return std::vector<Window>{};
    json::Value remains;
    for (const auto& item : list.elements()) {
        if (item.isObject()) {
            remains = item;
            break;
        }
    }
    if (!remains.isObject()) return std::vector<Window>{};

    struct Spec {
        std::string_view prefix;
        std::string_view resetKey;
        Kind kind;
    };
    constexpr std::array<Spec, 2> kSpecs = {{
        {"current_interval", "end_time", Kind::FiveHour},
        {"current_weekly", "weekly_end_time", Kind::SevenDay},
    }};
    std::vector<Window> windows;
    for (const auto& spec : kSpecs) {
        const std::string p(spec.prefix);
        if (const auto st = number(remains[p + "_status"]); st && *st == 3) continue;
        auto remaining = number(remains[p + "_remaining_percent"]);
        if (!remaining) {
            const auto total = number(remains[p + "_total_count"]);
            const auto avail = number(remains[p + "_usage_count"]);
            if (total && *total > 0 && avail) remaining = (*avail / *total) * 100.0;
        }
        if (!remaining) continue;
        const double used = 100.0 - std::min(100.0, std::max(0.0, *remaining));
        std::optional<std::int64_t> resets;
        if (const auto raw = number(remains[spec.resetKey]); raw && *raw > 0) resets = epochMs(*raw);
        windows.push_back(Window::make(spec.kind, used, resets));
    }
    return windows;
}

}  // namespace agentspeed::quota::vendors
