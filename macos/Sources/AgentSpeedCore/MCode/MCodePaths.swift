import Foundation

/// One root of MiniMax Code's location list (METRICS 2.1, 4.22).
enum MCodeRoot: Hashable, Sendable {
    /// The automatic entry's `runtime-state.sqlite` database.
    case database(String)
    /// A user location: a folder or database file looked up again at every rediscovery.
    case location(String)

    var path: String {
        switch self {
        case .database(let path), .location(let path): path
        }
    }

    /// The database this root names now, if it exists.
    var database: String? {
        switch self {
        case .database(let path): MCodePaths.isRegularFile(path) ? path : nil
        case .location(let path): MCodePaths.database(ofLocation: path)
        }
    }

    /// The database the root names for the editing rules (METRICS 2.1), resolved.
    var locationKey: String {
        switch self {
        case .database(let path): LocationPaths.resolved(path)
        case .location(let path):
            LocationPaths.resolved(database ?? MCodePaths.canonicalDatabasePath(forLocation: path))
        }
    }

    /// The folder Settings and the source row name for it.
    var displayFolder: String {
        if case .database(let path) = self { return (path as NSString).deletingLastPathComponent }
        if (path as NSString).lastPathComponent == MCodePaths.databaseName {
            return (path as NSString).deletingLastPathComponent
        }
        return path
    }
}

/// Where MiniMax Code (`mcode`) keeps its data (METRICS 4.22).
enum MCodePaths {
    static let databaseName = "runtime-state.sqlite"

    /// `$MINIMAX_DATA_DIR`, else `$MAVIS_DATA_DIR`, else `~/.minimax`.
    static func automaticDataDir(environment: [String: String], home: String) -> String {
        for key in ["MINIMAX_DATA_DIR", "MAVIS_DATA_DIR"] {
            if let value = environment[key]?.trimmingCharacters(in: .whitespacesAndNewlines), !value.isEmpty {
                return (value as NSString).expandingTildeInPath
            }
        }
        return (home as NSString).appendingPathComponent(".minimax")
    }

    /// `<dataDir>/v2/sqlite/runtime-state.sqlite`.
    static func automaticDatabase(environment: [String: String], home: String) -> String {
        ((automaticDataDir(environment: environment, home: home) as NSString)
            .appendingPathComponent("v2/sqlite") as NSString)
            .appendingPathComponent(databaseName)
    }

    static func automaticRoots(environment: [String: String], home: String) -> [MCodeRoot] {
        [.database(automaticDatabase(environment: environment, home: home))]
    }

    /// A user location's database: `runtime-state.sqlite` itself, or in `<dir>`, `<dir>/sqlite`, `<dir>/v2/sqlite`.
    static func database(ofLocation path: String) -> String? {
        if isRegularFile(path), (path as NSString).lastPathComponent == databaseName { return path }
        return [databaseName, "sqlite/" + databaseName, "v2/sqlite/" + databaseName].lazy
            .map { (path as NSString).appendingPathComponent($0) }
            .first(where: isRegularFile)
    }

    static func canonicalDatabasePath(forLocation path: String) -> String {
        let base = (path as NSString).lastPathComponent
        if base == databaseName { return path }
        if base == "sqlite" { return (path as NSString).appendingPathComponent(databaseName) }
        if base == "v2" { return (path as NSString).appendingPathComponent("sqlite/" + databaseName) }
        return (path as NSString).appendingPathComponent("v2/sqlite/" + databaseName)
    }

    /// The databases a list of roots names now: each once (resolved), in list order.
    static func databases(_ roots: [MCodeRoot]) -> [String] {
        var seen: Set<String> = []
        return roots.compactMap(\.database).filter { seen.insert(LocationPaths.resolved($0)).inserted }
    }

    /// The last component of a working directory, split on `/` and `\`.
    static func project(ofWorkingDirectory directory: String) -> String? {
        let name = directory.split(whereSeparator: { $0 == "/" || $0 == "\\" }).last.map(String.init)
        return name?.isEmpty == false ? name : nil
    }

    /// A regular file, never a symbolic link.
    static func isRegularFile(_ path: String) -> Bool { FileStat.lstat(path)?.isRegularFile == true }
}
