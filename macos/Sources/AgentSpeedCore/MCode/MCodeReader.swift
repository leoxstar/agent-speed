import Foundation

/// The live state of one MiniMax Code database (METRICS 4.22): its sessions as agents, read incrementally by `id`.
///
/// Not thread-safe: owned by `MCodeSource` on the session queue.
final class MCodeReader {
    struct SessionState: Equatable {
        var agent = AgentState(source: .mcode)
        var phaseRowMs: Int64?
        var subagent = false
        var parentAgentId: String?
    }

    let path: String
    let fileID: FileID
    private let claims: SessionClaims
    private let owner: Int
    private(set) var status: OpencodeSource.Status = .missing
    private var stat: FileStat?
    private var walStat: FileStat?
    private var cursor: Int64?
    private var needsSeed = true
    private(set) var sessions: [String: MCodeDatabase.Session] = [:]
    private(set) var states: [String: SessionState] = [:]
    private var emitted: [String: ResponseRecord] = [:]
    /// Per-database key ownership (key -> sessionId), so forked sessions in the same database never double-count.
    private var keyOwners: [String: String] = [:]

    private static let emittedLimit = 4096
    private static let emittedWindowMs: Int64 = 2 * 3_600_000

    init(path: String, fileID: FileID, claims: SessionClaims, owner: Int) {
        self.path = path
        self.fileID = fileID
        self.claims = claims
        self.owner = owner
    }

    var exists: Bool { status != .missing }
    var watchedDirectory: String? { exists ? (path as NSString).deletingLastPathComponent : nil }
    var databaseBytes: Int64 { (FileStat.lstat(path)?.size ?? 0) + (FileStat.lstat(path + "-wal")?.size ?? 0) }
    var malformedRows: Int { states.values.reduce(0) { $0 + $1.agent.malformedLines } }

    func agentId(_ session: String) -> String { path + "#" + session }

    func matches(canonicalPath changed: String) -> Bool {
        let canonical = LocationPaths.resolved(path)
        return changed == canonical || changed == canonical + "-wal" || changed == path || changed == path + "-wal"
    }

    /// Today's main sessions (sub-agents excluded, METRICS 4.22).
    func activeSessionCount(todayStartMs: Int64) -> Int {
        states.values.filter { !$0.subagent && ($0.agent.lastLineMs ?? .min) >= todayStartMs }.count
    }

    var agentIds: [String] { states.keys.map(agentId) }

    func release() {
        claims.releaseAll(by: owner)
    }

    func refresh(todayStartMs: Int64, deduper: inout Deduper, force: Bool = false) -> MCodeSource.Update? {
        let current = FileStat.lstat(path)
        let wal = FileStat.lstat(path + "-wal")
        guard current?.isRegularFile == true else {
            guard exists else { return nil }
            status = .missing
            var update = MCodeSource.Update()
            update.removedAgents = agentIds
            reset()
            return update
        }
        let replaced = stat.map { $0.identity != current?.identity || (current?.size ?? 0) < $0.size } ?? false
        guard force || needsSeed || replaced || status != .ready || current != stat || wal != walStat else { return nil }
        var update = MCodeSource.Update()
        if replaced {
            update.removedAgents = agentIds
            reset()
        }
        do {
            let database = try MCodeDatabase(path: path)
            let seeding = needsSeed
            let (sessionRows, rows, top) = try database.snapshot { () throws -> ([MCodeDatabase.Session], [MCodeDatabase.Row], Int64) in
                let sessionRows = try database.sessions()
                let rows = seeding
                    ? try database.recentRows(since: todayStartMs - TranscriptSession.startupLookbackMs)
                    : try database.rows(after: cursor ?? 0)
                return (sessionRows, rows, try database.maxRowId())
            }
            status = .ready
            needsSeed = false
            readSessions(sessionRows, into: &update)
            for row in rows { consume(row, seeded: seeding, deduper: &deduper, into: &update) }
            cursor = max(cursor ?? 0, top, rows.last?.rowId ?? 0)
            if emitted.count > Self.emittedLimit, let newest = rows.last?.timeMs {
                emitted = emitted.filter { $0.value.endMs >= newest - Self.emittedWindowMs }
            }
            stat = current
            walStat = wal
        } catch let error as SQLiteError {
            status = error.code & 0xFF == 1 ? .unsupported : .unreadable
        } catch {
            status = .unreadable
        }
        return update
    }

    private func reset() {
        release()
        sessions = [:]
        states = [:]
        emitted = [:]
        keyOwners = [:]
        cursor = nil
        stat = nil
        walStat = nil
        needsSeed = true
    }

    private func readSessions(_ rows: [MCodeDatabase.Session], into update: inout MCodeSource.Update) {
        var next: [String: MCodeDatabase.Session] = [:]
        for session in rows where claims.claim(session.id, by: owner) {
            next[session.id] = session
        }
        for id in sessions.keys where next[id] == nil { claims.release(id, by: owner) }
        for (id, session) in next where sessions[id] != session {
            guard var state = states[id] else { continue }
            apply(session, to: &state)
            states[id] = state
            update.agents[agentId(id)] = state.agent
        }
        sessions = next
    }

    private func apply(_ session: MCodeDatabase.Session, to state: inout SessionState) {
        if let directory = session.workingDirectory, !directory.isEmpty {
            state.agent.project = MCodePaths.project(ofWorkingDirectory: directory) ?? session.id
            state.agent.cwdPath = directory
        } else {
            state.agent.project = session.id
            state.agent.cwdPath = nil
        }
        if let parent = session.parentSessionId, !parent.isEmpty {
            state.subagent = true
            state.parentAgentId = agentId(parent)
        } else {
            state.subagent = false
            state.parentAgentId = nil
        }
    }

    private func consume(_ row: MCodeDatabase.Row, seeded: Bool, deduper: inout Deduper,
                         into update: inout MCodeSource.Update) {
        guard let session = sessions[row.sessionId] else { return }
        let id = agentId(row.sessionId)
        var state = states[row.sessionId] ?? {
            var fresh = SessionState()
            apply(session, to: &fresh)
            return fresh
        }()
        defer {
            states[row.sessionId] = state
            update.agents[id] = state.agent
        }
        guard let time = row.timeMs, let message = row.message else {
            state.agent.malformedLines += 1
            if let time = row.timeMs { state.agent.noteLine(at: time) }
            return
        }
        state.agent.noteLine(at: time)
        if let record = MCodeCalls.record(of: message, session: row.sessionId, rowId: row.rowId,
                                          columnMsgId: row.msgId, columnRole: row.role, endMs: time, agentId: id) {
            let ownerSession = keyOwners[record.key]
            if (ownerSession == nil || ownerSession == row.sessionId),
               deduper.claim(record.key, for: fileID) != .otherFile {
                keyOwners[record.key] = row.sessionId
                if let model = record.model { state.agent.model = model }
                if emitted[record.key] != record {
                    let isCompletion = emitted[record.key] == nil
                    emitted[record.key] = record
                    update.upserts.append(.init(upsert: ResponseUpsert(record: record, isCompletion: isCompletion),
                                                project: state.agent.project ?? row.sessionId, seeded: seeded))
                }
            }
        }
        if let phase = message.phase(columnRole: row.role), time >= (state.phaseRowMs ?? .min) {
            state.phaseRowMs = time
            state.agent.setPhase(phase, at: time, inFlightStartMs: phase == .generating ? time : nil)
        }
    }
}
