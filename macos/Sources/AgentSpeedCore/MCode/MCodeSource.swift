import Foundation

/// Follows MiniMax Code (`mcode`) for the live monitor (METRICS 4.22): the databases of its location list, one reader
/// each in list order, a session read once.
///
/// Not thread-safe: owned by `TranscriptSession` on its serial queue.
final class MCodeSource {
    typealias Upsert = DevinSource.Upsert
    typealias Update = DevinSource.Update

    /// Databases own their response keys with ids counting up from here (distinct from Devin/Qoder/OpenBitFun ranges).
    static let firstFileID: FileID = (.min / 4) &+ (1 << 22)

    let roots: [MCodeRoot]
    private let claims = SessionClaims()
    private var readers: [MCodeReader] = []
    private var nextFileID = MCodeSource.firstFileID
    private var databaseIDs: [String: FileID] = [:]
    private var todayStartMs: Int64 = 0
    private var removedMalformedLines = 0
    private(set) var displayRoot = ""
    private(set) var filesDiscovered = 0
    private(set) var filesRead = 0
    private(set) var bytesRead: Int64 = 0

    init(roots: [MCodeRoot]) {
        self.roots = roots
        updateDisplayRoot()
    }

    // MARK: - Availability

    var detected: Bool { readers.contains(where: \.exists) || !MCodePaths.databases(roots).isEmpty }

    var watchedDirectories: [String] {
        var paths: [String] = []
        for directory in readers.compactMap(\.watchedDirectory) {
            let canonical = LocationPaths.resolved(directory)
            if !paths.contains(canonical) { paths.append(canonical) }
        }
        return paths
    }

    var hasUnsupported: Bool { readers.contains { $0.status == .unsupported } }
    var unreadableCount: Int { readers.filter { $0.status == .unreadable }.count }
    var malformedLines: Int { readers.reduce(removedMalformedLines) { $0 + $1.malformedRows } }

    func activeSessionCount(todayStartMs: Int64) -> Int {
        readers.reduce(0) { $0 + $1.activeSessionCount(todayStartMs: todayStartMs) }
    }

    var agentStates: [String: AgentState] {
        var states: [String: AgentState] = [:]
        for reader in readers {
            for (session, state) in reader.states { states[reader.agentId(session)] = state.agent }
        }
        return states
    }

    /// Sub-agent id → parent agent id (METRICS 6.7, 4.22).
    var parentLinks: [String: String] {
        var parents: [String: String] = [:]
        for reader in readers {
            for (session, state) in reader.states {
                if let parent = state.parentAgentId {
                    parents[reader.agentId(session)] = parent
                }
            }
        }
        return parents
    }

    // MARK: - Reading

    func seed(todayStartMs: Int64, deduper: inout Deduper) -> Update {
        self.todayStartMs = todayStartMs
        var update = Update()
        for reader in readers {
            update.removedAgents += reader.agentIds
            reader.release()
        }
        readers = []
        filesDiscovered = 0
        filesRead = 0
        bytesRead = 0
        updateDisplayRoot()
        syncReaders(MCodePaths.databases(roots))
        for reader in readers {
            if let next = reader.refresh(todayStartMs: todayStartMs, deduper: &deduper) { update.merge(next) }
            guard reader.exists else { continue }
            filesDiscovered += 1
            filesRead += reader.status == .ready ? 1 : 0
            bytesRead += reader.databaseBytes
        }
        update.removedAgents = update.removedAgents.filter { update.agents[$0] == nil }
        return update
    }

    func handleChanges(atCanonicalPaths paths: Set<String>, deduper: inout Deduper) -> Update {
        var update = Update()
        for reader in readers where paths.contains(where: reader.matches(canonicalPath:)) {
            if let next = reader.refresh(todayStartMs: todayStartMs, deduper: &deduper) { update.merge(next) }
        }
        return update
    }

    func poll(deduper: inout Deduper) -> Update {
        var update = Update()
        for reader in readers {
            if let next = reader.refresh(todayStartMs: todayStartMs, deduper: &deduper) { update.merge(next) }
        }
        return update
    }

    func rediscover(todayStartMs: Int64, deduper: inout Deduper) -> Update {
        self.todayStartMs = todayStartMs
        updateDisplayRoot()
        var update = Update()
        update.removedAgents += syncReaders(MCodePaths.databases(roots))
        for reader in readers {
            if let next = reader.refresh(todayStartMs: todayStartMs, deduper: &deduper) { update.merge(next) }
        }
        update.removedAgents = update.removedAgents.filter { update.agents[$0] == nil }
        return update
    }

    // MARK: - Helpers

    private func updateDisplayRoot() {
        displayRoot = (roots.first { $0.database != nil } ?? roots.first)?.displayFolder ?? ""
    }

    @discardableResult
    private func syncReaders(_ databases: [String]) -> [String] {
        guard databases != readers.map(\.path) else { return [] }
        var removed: [String] = []
        for reader in readers {
            removed += reader.agentIds
            removedMalformedLines += reader.malformedRows
            reader.release()
        }
        readers = databases.enumerated().map { position, path in
            let fileID = databaseIDs[path] ?? {
                defer { nextFileID &+= 1 }
                return nextFileID
            }()
            databaseIDs[path] = fileID
            return MCodeReader(path: path, fileID: fileID, claims: claims, owner: position)
        }
        return removed
    }
}
