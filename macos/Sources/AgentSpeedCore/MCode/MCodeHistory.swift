import Foundation

/// Plans MiniMax Code's part of the daily history.
///
/// Not thread-safe: owned by `HistoryAnalyzer`.
final class MCodeHistoryPlanner {
    private struct DatabaseCache {
        var identity: [Int64]
        var stats: [String: (count: Int64, maxRowId: Int64)]
    }

    private var databases: [String: DatabaseCache] = [:]
    private(set) var discovered = 0

    func plan(roots: [MCodeRoot], isUnchanged: (String, Int64, Int64) -> Bool) -> [DevinHistoryEntry] {
        discovered = 0
        var planned: [DevinHistoryEntry] = []
        var claimed: Set<String> = []
        var globalKeyOwners: [String: String] = [:]
        for (position, path) in MCodePaths.databases(roots).enumerated() {
            guard let database = try? MCodeDatabase(path: path) else { continue }
            discovered += 1
            let fileID = MCodeSource.firstFileID &+ FileID(position)
            guard let entries = try? database.snapshot({ () throws -> [DevinHistoryEntry] in
                let sessions = try database.sessions().filter { claimed.insert($0.id).inserted }
                let stats = try stats(of: database)
                var changed: [String: MCodeDatabase.Session] = [:]
                var identities: [String: (Int64, Int64)] = [:]
                for session in sessions {
                    guard let stat = stats[session.id] else { continue }
                    let identity = (stat.count, stat.maxRowId)
                    if isUnchanged(database.agentId(session.id), identity.0, identity.1) { continue }
                    changed[session.id] = session
                    identities[session.id] = identity
                }
                guard !changed.isEmpty else { return [] }
                var records: [String: [ResponseRecord]] = [:]
                for row in try database.rows(ofSessions: Set(changed.keys)) {
                    guard let time = row.timeMs, let message = row.message,
                          let record = MCodeCalls.record(of: message, session: row.sessionId, rowId: row.rowId,
                                                         columnMsgId: row.msgId, columnRole: row.role,
                                                         endMs: time, agentId: database.agentId(row.sessionId))
                    else { continue }
                    let agentId = database.agentId(row.sessionId)
                    if let existing = globalKeyOwners[record.key], existing != agentId { continue }
                    globalKeyOwners[record.key] = agentId
                    records[row.sessionId, default: []].append(record)
                }
                return changed.keys.sorted().map { id in
                    DevinHistoryEntry(key: database.agentId(id), records: Self.latest(records[id] ?? []),
                                      size: identities[id]!.0, modified: identities[id]!.1, fileID: fileID)
                }
            }) else { continue }
            planned += entries
        }
        return planned
    }

    private func stats(of database: MCodeDatabase) throws -> [String: (count: Int64, maxRowId: Int64)] {
        let main = FileStat.lstat(database.path), wal = FileStat.lstat(database.path + "-wal")
        let device = main.map { Int64(bitPattern: $0.identity.device) }
        let inode = main.map { Int64(bitPattern: $0.identity.inode) }
        let identity = [device, inode, main?.size, main?.modifiedNs, wal?.size, wal?.modifiedNs].map { $0 ?? -1 }
        if let cached = databases[database.path], cached.identity == identity { return cached.stats }
        let stats = try database.rowStats()
        databases[database.path] = DatabaseCache(identity: identity, stats: stats)
        return stats
    }

    static func latest(_ records: [ResponseRecord]) -> [ResponseRecord] {
        var order: [String] = []
        var byKey: [String: ResponseRecord] = [:]
        for record in records {
            if byKey.updateValue(record, forKey: record.key) == nil { order.append(record.key) }
        }
        return order.compactMap { byKey[$0] }
    }
}
