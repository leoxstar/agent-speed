using AgentSpeed.Core.Antigravity;
using AgentSpeed.Core.IO.Sqlite;
using AgentSpeed.Core.MCode;
using AgentSpeed.Core.Monitoring;
using AgentSpeed.Core.Parsing;

namespace AgentSpeed.Core.History;

internal sealed partial class HistoryAnalyzer
{
    private const string MCodeFamily = "mcode";

    private readonly Dictionary<string, (AntigravityStamp Stamp, Dictionary<string, (long Count, long MaxRowId)> Stats)> _mcodeStats =
        new(StringComparer.Ordinal);

    private sealed record PlannedMCodeSession(string Id, List<ParsedResponse> Responses, long Size, long Modified, StoredFile? Previous);

    private void PlanMCode(Plan plan, SourceLocations locations, IReadOnlySet<SourceKind> enabled, bool zoneChanged, bool repricing)
    {
        if (!enabled.Contains(SourceKind.MCode))
        {
            return;
        }

        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var keyOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in MCodePaths.Databases(locations.MCodeRoots))
        {
            try
            {
                using var database = MCodeDatabase.Open(path);
                plan.MCodeSessions.AddRange(database.Snapshot(() => PlanMCodeDatabase(plan, database, claimed, keyOwners, zoneChanged, repricing)));
            }
            catch (InvalidDataException)
            {
            }
            catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
            {
                plan.MCodeFailures++;
            }
        }
    }

    private List<PlannedMCodeSession> PlanMCodeDatabase(Plan plan, MCodeDatabase database, HashSet<string> claimed,
        Dictionary<string, string> keyOwners, bool zoneChanged, bool repricing)
    {
        var sessions = database.Sessions().Where(session => claimed.Add(session.Id)).ToList();
        var stats = MCodeStats(database);
        var changed = new Dictionary<string, (MCodeSession Session, long Size, long Modified, StoredFile? Previous)>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            if (!stats.TryGetValue(session.Id, out var stat))
            {
                continue;
            }

            plan.Discovered++;
            var id = database.AgentId(session.Id);
            var previous = _entries.GetValueOrDefault(id);
            if (previous is not null && !zoneChanged && previous.Version == _options.Version && previous.Family == MCodeFamily
                && previous.Size == stat.Count && previous.Modified == stat.MaxRowId && !(repricing && previous.HasUnpriced)
                && !EstimateMissing(RootFamily.MCode, id, null, 0))
            {
                continue;
            }

            changed[session.Id] = (session, stat.Count, stat.MaxRowId, previous);
        }

        if (changed.Count == 0)
        {
            return [];
        }

        var responses = new Dictionary<string, Dictionary<string, ParsedResponse>>(StringComparer.Ordinal);
        foreach (var row in database.RowsOfSessions(changed.Keys.ToHashSet(StringComparer.Ordinal)))
        {
            if (row.SessionId is not { } id || !changed.ContainsKey(id) || row.TimeMs is not { } time
                || row.Message is not { } message
                || MCodeCalls.Response(message, id, row.RowId, row.MsgId, row.Role, time, database.AgentId(id)) is not { } response)
            {
                continue;
            }

            var agentId = database.AgentId(id);
            if (keyOwners.TryGetValue(response.Key, out var existing) && !string.Equals(existing, agentId, StringComparison.Ordinal))
            {
                continue;
            }

            keyOwners[response.Key] = agentId;
            (responses.TryGetValue(id, out var latest) ? latest : responses[id] = new Dictionary<string, ParsedResponse>(StringComparer.Ordinal))[response.Key] = response;
        }

        return [.. changed.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new PlannedMCodeSession(
            database.AgentId(pair.Key), responses.TryGetValue(pair.Key, out var latest) ? [.. latest.Values] : [], pair.Value.Size,
            pair.Value.Modified, pair.Value.Previous))];
    }

    private Dictionary<string, (long Count, long MaxRowId)> MCodeStats(MCodeDatabase database)
    {
        var stamp = AntigravityStamp.Of(database.Path);
        if (stamp is { } current && _mcodeStats.TryGetValue(database.Path, out var cached) && cached.Stamp == current)
        {
            return cached.Stats;
        }

        var stats = database.RowStats();
        if (stamp is { } known)
        {
            _mcodeStats[database.Path] = (known, stats);
        }

        return stats;
    }

    private bool AnalyzeMCodeSessions(List<PlannedMCodeSession> sessions, KeyLedger ledger, DayLabeler labeler,
        List<(StoredFile, ulong[])> pending, Action<bool> flush, ref HistoryProgress state, ref int analyzed,
        Action<HistoryProgress>? progress, long nowMs, CancellationToken cancellationToken)
    {
        foreach (var session in sessions)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            var responses = new Dictionary<string, ParsedResponse>(StringComparer.Ordinal);
            var completions = new Perf.PerfCompletionLog();
            foreach (var response in session.Responses)
            {
                if (ledger.TryClaim(response.Key, session.Id, out var owner) || string.Equals(owner, session.Id, StringComparison.Ordinal))
                {
                    responses[response.Key] = response;
                    completions.Upsert(response);
                }
            }

            var entry = new StoredFile
            {
                Id = session.Previous?.Id ?? 0, Path = session.Id, Family = MCodeFamily, Size = session.Size, Modified = session.Modified,
                Version = _options.Version, Days = DayAggregate.Contributions(responses.Values, SourceKind.MCode, labeler, Pricing),
                PerfRecords = PerfRecordsOf(completions, responses, session.Id, SourceKind.MCode, labeler),
            };
            NoteEstimate(entry, RootFamily.MCode, responses.Values, SourceKind.MCode, labeler, nowMs);
            _entries[session.Id] = entry;
            pending.Add((entry, ledger.FinishFile()));
            analyzed++;
            state = state with { FilesDone = state.FilesDone + 1 };
            flush(false);
            progress?.Invoke(state);
        }

        return true;
    }
}
