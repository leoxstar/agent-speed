import Foundation
import Testing
@testable import AgentSpeedCore

/// The shared MiniMax Code fixtures (`spec/fixtures/mcode`, `mcode-expected.json`, METRICS 4.22) through the live source
/// and the daily history.
@Suite("MCode fixtures")
struct MCodeFixtureTests {
    static var expected: [String: Any] { (try? Fixtures.json("mcode-expected.json")) ?? [:] }

    final class Copy {
        let directory: TempDirectory
        var root: String { directory.path }

        init() throws {
            directory = try TempDirectory()
            try FileManager.default.copyItem(at: Fixtures.root.appendingPathComponent("mcode"),
                                             to: directory.file("mcode"))
        }

        func path(_ relative: String) -> String { directory.file(relative).path }
        func relative(_ path: String) -> String { String(path.dropFirst(root.count + 1)) }

        func roots(_ scenario: [String: Any]) -> [MCodeRoot] {
            (scenario["locations"] as? [String] ?? []).map { .location(path($0)) }
        }

        var createdFiles: [String] {
            let names = FileManager.default.enumerator(atPath: root)?.allObjects as? [String] ?? []
            return names.filter { $0.hasSuffix("-wal") || $0.hasSuffix("-shm") || $0.hasSuffix("-journal") }
        }
    }

    static func scenario(_ name: String) throws -> [String: Any] {
        let scenarios = try #require(expected["scenarios"] as? [String: Any])
        return try #require(scenarios[name] as? [String: Any])
    }

    static func compare(_ record: ResponseRecord, _ wanted: [String: Any], agent: String, copy: Copy) {
        let label = record.key
        #expect(copy.relative(record.agentId) == agent, "\(label) agent")
        #expect(record.startMs == wanted.int64("startMs"), "\(label) start")
        #expect(record.endMs == wanted.int64("endMs"), "\(label) end")
        #expect(record.firstMs == wanted.int64("firstMs"), "\(label) first")
        #expect(record.usage.input == wanted.int("input"), "\(label) input")
        #expect(record.usage.cachedInput == wanted.int("cachedInput"), "\(label) cached")
        #expect(record.usage.cacheWriteInput == wanted.int("cacheWriteInput"), "\(label) cache write")
        #expect(record.usage.cacheWrite1hInput == wanted.int("cacheWrite1hInput"), "\(label) 1h")
        #expect(record.usage.output == wanted.int("output"), "\(label) output")
        #expect(record.usage.reasoning == wanted.int("reasoning"), "\(label) reasoning")
        #expect(record.model == wanted.string("model"), "\(label) model")
        #expect(record.provider == wanted.string("provider"), "\(label) provider")
        #expect(record.isFinal == wanted["final"] as? Bool && record.fast == wanted["fast"] as? Bool, "\(label) flags")
        #expect(record.requestCount == 1 && record.source == .mcode, "\(label) source")
    }

    @Test(arguments: ["one", "two"])
    func theLiveSourceReadsEveryScenario(_ name: String) throws {
        let scenario = try Self.scenario(name)
        let copy = try Copy()
        let source = MCodeSource(roots: copy.roots(scenario))
        var deduper = Deduper()
        let update = source.seed(todayStartMs: 0, deduper: &deduper)
        #expect(source.detected)
        let agents = try #require(scenario["agents"] as? [String: [String: Any]])
        var latest: [String: ResponseRecord] = [:]
        var order: [String] = []
        for entry in update.upserts {
            #expect(entry.seeded, "startup responses raise no live event")
            if latest.updateValue(entry.upsert.record, forKey: entry.upsert.record.key) == nil {
                order.append(entry.upsert.record.key)
            }
        }
        let byAgent = Dictionary(grouping: order.compactMap { latest[$0] }, by: { copy.relative($0.agentId) })
        #expect(Set(byAgent.keys) == Set(agents.keys), "\(name) agents with responses")
        let states = source.agentStates
        for (agent, wanted) in agents {
            let records = byAgent[agent] ?? []
            let responses = try #require(wanted["responses"] as? [[String: Any]])
            #expect(records.map(\.key) == responses.compactMap { $0.string("key") }, "\(agent) keys")
            for (record, want) in zip(records, responses) { Self.compare(record, want, agent: agent, copy: copy) }
            let state = try #require(states[copy.path(agent)], "\(agent) state")
            #expect(state.project == wanted.string("project"), "\(agent) project")
            #expect(state.cwdPath == wanted.string("cwdPath"), "\(agent) cwd")
            #expect(state.model == wanted.string("model"), "\(agent) model")
            #expect(state.phase.rawValue == wanted.string("phase"), "\(agent) phase")
            #expect(state.inFlightStartMs == wanted.int64("inFlightStartMs"), "\(agent) in flight")
            #expect(state.lastLineMs == wanted.int64("lastLineMs"), "\(agent) last line")
            #expect(state.malformedLines == wanted.int("malformedLines"), "\(agent) malformed")
            #expect(update.agents[copy.path(agent)] != nil, "\(agent) handed to the engine")
        }
        // Subagents are excluded from main session count (one has 2 main + 1 sub; two has 3 main + 1 sub).
        let expectedMain = name == "one" ? 2 : 3
        #expect(source.activeSessionCount(todayStartMs: 0) == expectedMain)
        #expect(source.parentLinks[copy.path("mcode/home/v2/sqlite/runtime-state.sqlite#mvs_sub01")]
                == copy.path("mcode/home/v2/sqlite/runtime-state.sqlite#mvs_main01"))
        #expect(copy.createdFiles.isEmpty, "reading creates no -wal, -shm or journal")
    }

    @Test func locationsResolveToRuntimeStateSqliteOnly() throws {
        let copy = try Copy()
        let resolve = try #require(Self.expected["resolve"] as? [String: Any])
        for (location, wanted) in resolve {
            #expect(MCodeRoot.location(copy.path(location)).database.map(copy.relative) == wanted as? String, "\(location)")
        }
        for name in ["one", "two"] {
            let scenario = try Self.scenario(name)
            #expect(MCodePaths.databases(copy.roots(scenario)).map(copy.relative) == scenario["databases"] as? [String])
        }
    }

    @Test func historyAnalyzesAndDeduplicatesIncrementally() throws {
        let copy = try Copy()
        let scenario = try Self.scenario("two")
        let analyzer = try HistoryAnalyzer(database: HistoryDatabase.inMemory())
        var configuration = MonitorConfiguration(enabledSources: [.mcode])
        configuration.locations[.mcode] = (scenario["locations"] as? [String] ?? []).map { .path(copy.path($0)) }
        let first = try analyzer.run(configuration: configuration, options: HistoryAnalyzer.Options(timeZone: HistoryTests.utc))
        let days = analyzer.days(sources: [.mcode])
        #expect(days.count == 1)
        let day = try #require(days.first)
        #expect(day.day == "2026-11-24")
        // 5 unique responses across 4 sessions: main(2) + sub(1) + fork(1) + second(1)
        #expect(day.totals.requests == 5)
        #expect(day.totals.input == 1600 + 2400 + 1000 + 1200 + 2000)
        #expect(day.totals.output == 250 + 180 + 90 + 120 + 300)
        #expect(day.totals.cachedInput == 500 + 2000 + 700 + 1000 + 1500)
        #expect(day.totals.cacheWriteInput == 100)
        #expect(first.sessionsAnalyzed > 0)
        let second = try analyzer.run(configuration: configuration, options: HistoryAnalyzer.Options(timeZone: HistoryTests.utc))
        #expect(second.sessionsAnalyzed == 0, "nothing changed: nothing is read again")
        #expect(copy.createdFiles.isEmpty)
    }
}
