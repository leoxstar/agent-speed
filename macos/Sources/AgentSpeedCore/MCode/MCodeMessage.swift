import Foundation

/// The parts of one `local_runtime_message_rows.data_json` that METRICS 4.22 reads: never conversation content.
struct MCodeMessage: Equatable, Sendable {
    enum Role: Equatable, Sendable {
        case user
        case assistant
        case other
    }

    struct Usage: Equatable, Sendable {
        var input = 0
        var output = 0
        var cacheRead = 0
        var cacheWrite = 0
        var requestDurationMs: Int64?
        var decodeDurationMs: Int64?
    }

    var role: Role = .other
    var finishReason: String?
    var hasToolCalls = false
    var canonicalMessageId: String?
    var messageId: String?
    var model: String?
    var telemetryModel: String?
    var usage: Usage?

    func effectiveRole(columnRole: String?) -> Role {
        if let columnRole = MCodeMessage.trimmed(columnRole) {
            if columnRole == "user" { return .user }
            if columnRole == "assistant" { return .assistant }
            return .other
        }
        return role
    }

    func phase(columnRole: String?) -> AgentPhase? {
        switch effectiveRole(columnRole: columnRole) {
        case .user: return .generating
        case .assistant:
            if finishReason == "toolUse" { return .tools }
            if finishReason == nil && hasToolCalls { return .tools }
            return .idle
        case .other: return nil
        }
    }

    /// Nil when the text is not a JSON object (a malformed row).
    static func parse(_ bytes: UnsafeRawBufferPointer) -> MCodeMessage? {
        var scanner = JSONScanner(bytes)
        var message = MCodeMessage()
        do {
            try scanner.beginObject()
            while let key = try scanner.nextMember() {
                if scanner.key(key, is: "role") {
                    message.role = switch try scanner.readStringMatch(["user", "assistant"]) {
                    case 0: .user
                    case 1: .assistant
                    default: .other
                    }
                } else if scanner.key(key, is: "finish_reason") {
                    message.finishReason = trimmed(try scanner.readString())
                } else if scanner.key(key, is: "tool_calls") {
                    message.hasToolCalls = try nonEmptyArray(&scanner)
                } else if scanner.key(key, is: "canonical_message_id") {
                    message.canonicalMessageId = trimmed(try scanner.readString())
                } else if scanner.key(key, is: "msg_id") {
                    message.messageId = trimmed(try scanner.readString())
                } else if scanner.key(key, is: "model") {
                    message.model = trimmed(try scanner.readString())
                } else if scanner.key(key, is: "context_usage_telemetry") {
                    message.telemetryModel = try readTelemetryModel(&scanner)
                } else if scanner.key(key, is: "usage") {
                    message.usage = try readUsage(&scanner)
                } else {
                    try scanner.skipValue()
                }
            }
            try scanner.finish()
        } catch {
            return nil
        }
        return message
    }

    private static func nonEmptyArray(_ scanner: inout JSONScanner) throws(JSONScanError) -> Bool {
        guard try scanner.beginArrayIfPresent() else {
            try scanner.skipValue()
            return false
        }
        var count = 0
        while try scanner.nextElement() {
            count += 1
            try scanner.skipValue()
        }
        return count > 0
    }

    private static func readTelemetryModel(_ scanner: inout JSONScanner) throws(JSONScanError) -> String? {
        guard scanner.nextIsObject else {
            try scanner.skipValue()
            return nil
        }
        var model: String?
        try scanner.beginObject()
        while let key = try scanner.nextMember() {
            if scanner.key(key, is: "model") {
                model = trimmed(try scanner.readString())
            } else {
                try scanner.skipValue()
            }
        }
        return model
    }

    private static func readUsage(_ scanner: inout JSONScanner) throws(JSONScanError) -> Usage? {
        guard scanner.nextIsObject else {
            try scanner.skipValue()
            return nil
        }
        var usage = Usage()
        try scanner.beginObject()
        while let key = try scanner.nextMember() {
            if scanner.key(key, is: "input_tokens") {
                usage.input = TokenCount.clamp(try scanner.readNumber()?.truncated)
            } else if scanner.key(key, is: "output_tokens") {
                usage.output = TokenCount.clamp(try scanner.readNumber()?.truncated)
            } else if scanner.key(key, is: "cache_read") {
                usage.cacheRead = TokenCount.clamp(try scanner.readNumber()?.truncated)
            } else if scanner.key(key, is: "cache_write") {
                usage.cacheWrite = TokenCount.clamp(try scanner.readNumber()?.truncated)
            } else if scanner.key(key, is: "request_duration_ms") {
                usage.requestDurationMs = finite(try scanner.readNumber())
            } else if scanner.key(key, is: "decode_duration_ms") {
                usage.decodeDurationMs = finite(try scanner.readNumber())
            } else {
                try scanner.skipValue()
            }
        }
        return usage
    }

    private static func finite(_ number: JSONNumber?) -> Int64? {
        guard let number, number.isFinite else { return nil }
        return number.truncated
    }

    static func trimmed(_ value: String?) -> String? {
        guard let value = value?.trimmingCharacters(in: .whitespacesAndNewlines), !value.isEmpty else { return nil }
        return value
    }
}

/// One MiniMax Code response as METRICS 4.22 defines it.
enum MCodeCalls {
    static func key(session: String, rowId: Int64, columnMsgId: String?, message: MCodeMessage) -> String {
        if let canonical = message.canonicalMessageId { return "mcode:canonical:" + canonical }
        if let mid = MCodeMessage.trimmed(columnMsgId) ?? message.messageId { return "mcode:msg:" + mid }
        return "mcode:" + session + ":row:" + String(rowId)
    }

    /// The response of an assistant row with usage; nil when it has none or no tokens.
    static func record(of message: MCodeMessage, session: String, rowId: Int64, columnMsgId: String?,
                       columnRole: String?, endMs: Int64, agentId: String) -> ResponseRecord? {
        guard message.effectiveRole(columnRole: columnRole) == .assistant, let usage = message.usage else { return nil }
        let input = TokenCount.sum(usage.input, usage.cacheRead, usage.cacheWrite)
        let output = usage.output
        guard input > 0 || output > 0 else { return nil }
        let startMs: Int64?
        if let req = usage.requestDurationMs, req > 0 {
            let (diff, overflow) = endMs.subtractingReportingOverflow(req)
            startMs = overflow ? .min : diff
        } else {
            startMs = nil
        }
        let firstMs: Int64?
        if startMs != nil, let req = usage.requestDurationMs, let dec = usage.decodeDurationMs, dec >= 0, dec < req {
            let (diff, overflow) = endMs.subtractingReportingOverflow(dec)
            firstMs = overflow ? .min : diff
        } else {
            firstMs = nil
        }
        let model = message.telemetryModel ?? message.model
        let key = key(session: session, rowId: rowId, columnMsgId: columnMsgId, message: message)
        let tokenUsage = TokenUsage(input: input, cachedInput: usage.cacheRead, cacheWriteInput: usage.cacheWrite,
                                    output: output)
        return ResponseRecord(
            key: key, source: .mcode, agentId: agentId, model: model,
            startMs: startMs, endMs: endMs, usage: tokenUsage, firstMs: firstMs
        )
    }
}
