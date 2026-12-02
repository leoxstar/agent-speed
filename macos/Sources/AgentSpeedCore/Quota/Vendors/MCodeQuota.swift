import CryptoKit
import Foundation

/// MiniMax Code (`mcode`) Coding Plan quota (QUOTAS 9.11): OAuth sign-in from `~/.minimax/auth/prod/<region>/mcode-public/auth.json`,
/// Matrix workspace lookup for `op_group_id`, and `coding_plan/remains` for 5h + 7d windows.
public enum MCodeQuota {
    public enum Region: String, CaseIterable, Sendable {
        case cn
        case en

        public var agentHost: String { self == .cn ? QuotaHosts.mcodeAgentCn : QuotaHosts.mcodeAgentEn }
        public var openPlatformHost: String { self == .cn ? QuotaHosts.mcodeOpenCn : QuotaHosts.mcodeOpenEn }
        var language: String { self == .cn ? "zh" : "en" }
    }

    struct BillingContext: Equatable, Sendable {
        var hasTokenPlan: Bool?
        var opGroupId: String?
    }

    struct Signature: Equatable, Sendable {
        var timestamp: String
        var signature: String
        var yy: String
    }

    private static let sigSalt = "I*7Cf%WZ#S&%1RlZJ&C2"

    /// Lowercase hex MD5 digest (only used for MiniMax's Matrix request signing headers).
    static func md5Hex(_ text: String) -> String {
        Insecure.MD5.hash(data: Data(text.utf8)).map { String(format: "%02x", $0) }.joined()
    }

    /// Percent-encoding matching JavaScript `encodeURIComponent` (`- _ . ! ~ * ' ( )` unescaped).
    static func encodeURIComponent(_ text: String) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "-_.!~*'()")
        var result = ""
        for byte in text.utf8 {
            if let scalar = UnicodeScalar(Int(byte)), byte < 0x80, allowed.contains(scalar) {
                result.append(Character(scalar))
            } else {
                result.append(String(format: "%%%02X", byte))
            }
        }
        return result
    }

    static func sign(pathAndQuery: String, body: String, unixMs: Int64) -> Signature {
        let ts = unixMs / 1000
        let yyBody = body.isEmpty ? "{}" : body
        let encoded = encodeURIComponent(pathAndQuery)
        let yy = md5Hex("\(encoded)_\(yyBody)\(md5Hex(String(unixMs)))ooui")
        let sig = md5Hex("\(ts)\(sigSalt)\(body)")
        return Signature(timestamp: String(ts), signature: sig, yy: yy)
    }

    static func matrixPathAndQuery(path: String, region: Region, unixMs: Int64, userId: String? = nil,
                                   timezoneOffsetSeconds: Int = TimeZone.current.secondsFromGMT()) -> String {
        let uid = (userId?.trimmingCharacters(in: .whitespacesAndNewlines)).flatMap { $0.isEmpty ? nil : $0 } ?? "0"
        let params: [(String, String)] = [
            ("device_platform", "mcode"),
            ("biz_id", "3"),
            ("app_id", "3001"),
            ("version_code", "22201"),
            ("unix", String(unixMs)),
            ("timezone_offset", String(timezoneOffsetSeconds)),
            ("sys_language", region.language),
            ("lang", region.language),
            ("device_id", "0"),
            ("os_name", "darwin"),
            ("browser_name", "mcode"),
            ("user_id", uid),
            ("client", "mcode"),
        ]
        let query = params.map { "\($0.0)=\(encodeURIComponent($0.1))" }.joined(separator: "&")
        return "\(path)?\(query)"
    }

    private static func statusOK(_ body: JSONValue) -> Bool {
        guard body.object != nil else { return false }
        if let code = VendorValue.strictNumber(body["statusInfo"]?["code"]), code != 0 { return false }
        if let code = VendorValue.strictNumber(body["base_resp"]?["status_code"]), code != 0 { return false }
        return true
    }

    private static func trimmed(_ value: JSONValue?) -> String? {
        guard let raw = value?.string?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty else { return nil }
        return raw
    }

    static func userId(_ body: JSONValue) -> String? {
        guard statusOK(body) else { return nil }
        let data = body["data"]
        let containers = [data?["userInfo"], data?["user_info"], body["userInfo"], body["user_info"]]
        for container in containers {
            guard container?.object != nil else { continue }
            if let uid = trimmed(container?["realUserID"]) ?? trimmed(container?["real_user_id"]) { return uid }
        }
        return nil
    }

    static func billingContext(_ body: JSONValue) -> BillingContext? {
        guard statusOK(body) else { return nil }
        let workspaces = body["workspaces"]?.array ?? body["data"]?["workspaces"]?.array
        guard let workspaces else { return nil }
        for item in workspaces {
            guard item.object != nil, VendorValue.number(item["workspace_type"]) == 0 else { continue }
            let hasPlan = item["has_token_plan"]?.bool
            let opGroup: String?
            if let s = trimmed(item["op_group_id"]) {
                opGroup = s
            } else if let n = VendorValue.strictNumber(item["op_group_id"]) {
                opGroup = String(Int64(n))
            } else {
                opGroup = nil
            }
            return BillingContext(hasTokenPlan: hasPlan, opGroupId: opGroup)
        }
        return nil
    }

    /// Parses `coding_plan/remains` into 5h + 7d windows; nil when `base_resp.status_code != 0` or not an object.
    static func windows(_ body: JSONValue) -> [QuotaWindow]? {
        guard body.object != nil else { return nil }
        if let code = VendorValue.strictNumber(body["base_resp"]?["status_code"]), code != 0 { return nil }
        guard let remains = body["model_remains"]?.array,
              let first = remains.first(where: { $0.object != nil })
        else { return [] }
        var out: [QuotaWindow] = []
        let specs: [(prefix: String, resetKey: String, kind: QuotaWindowKind)] = [
            ("current_interval", "end_time", .fiveHour),
            ("current_weekly", "weekly_end_time", .sevenDay),
        ]
        for spec in specs {
            if VendorValue.number(first["\(spec.prefix)_status"]) == 3 { continue }
            var remaining = VendorValue.number(first["\(spec.prefix)_remaining_percent"])
            if remaining == nil,
               let total = VendorValue.number(first["\(spec.prefix)_total_count"]), total > 0,
               let avail = VendorValue.number(first["\(spec.prefix)_usage_count"]) {
                remaining = avail / total * 100
            }
            guard let rem = remaining else { continue }
            let used = 100 - min(100, max(0, rem))
            let resets: Int64?
            if let raw = VendorValue.number(first[spec.resetKey]), raw > 0 {
                resets = VendorValue.epochMs(raw)
            } else {
                resets = nil
            }
            out.append(VendorValue.window(spec.kind, used, resets))
        }
        return out
    }
}
