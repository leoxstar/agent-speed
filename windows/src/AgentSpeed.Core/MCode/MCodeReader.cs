using AgentSpeed.Core.Antigravity;
using AgentSpeed.Core.Devin;
using AgentSpeed.Core.IO;
using AgentSpeed.Core.IO.Sqlite;
using AgentSpeed.Core.Locations;
using AgentSpeed.Core.Parsing;

namespace AgentSpeed.Core.MCode;

internal sealed record MCodeAgent(
    string Id, string SessionId, string Project, string? CwdPath, string? Model, AgentPhase Phase,
    long? InFlightStartMs, long? LastLineMs, int MalformedRows, bool Subagent, string? ParentAgentId);

internal sealed class MCodeUpdate
{
    public List<(ParsedResponse Response, bool Completion)> Responses { get; } = [];
    public Dictionary<string, MCodeAgent> Agents { get; } = new(StringComparer.Ordinal);
    public List<string> Removed { get; } = [];
    public bool Seeded { get; set; }
    public bool Changed => Responses.Count > 0 || Agents.Count > 0 || Removed.Count > 0;
}

/// <summary>Live reader for one MiniMax Code database (METRICS 4.22), incremental by <c>id</c>.</summary>
internal sealed class MCodeReader(string path, SessionClaims claims, int position)
{
    private const int EmittedLimit = 4096;
    private const long EmittedWindowMs = 2 * 3_600_000;

    private readonly Dictionary<string, MCodeSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionState> _states = new(StringComparer.Ordinal);
    private Dictionary<string, ParsedResponse> _emitted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _keyOwners = new(StringComparer.Ordinal);
    private AntigravityStamp? _stamp;
    private FileIdentity? _identity;
    private long? _cursor;
    private bool _needsSeed = true;

    public string Path { get; } = path;
    public DevinStatus Status { get; private set; } = DevinStatus.Missing;
    public bool Exists => Status != DevinStatus.Missing;
    public string WatchDirectory => Exists ? System.IO.Path.GetDirectoryName(Path) ?? string.Empty : string.Empty;
    public long DatabaseBytes => _stamp?.Length ?? 0;
    public int MalformedRows => _states.Values.Sum(s => s.Malformed);
    public IEnumerable<string> AgentIds => _states.Keys.Select(AgentId);
    public IEnumerable<MCodeAgent> Agents => _states.Select(pair => pair.Value.Snapshot(AgentId(pair.Key), pair.Key));

    public string AgentId(string session) => Path + "#" + session;

    public bool IsWatchedPath(string changed) =>
        string.Equals(changed, Path, LocationPaths.Comparison) || string.Equals(changed, Path + MCodePaths.WalSuffix, LocationPaths.Comparison);

    /// <summary>Today's main sessions (sub-agents excluded, METRICS 4.22).</summary>
    public int ActiveSessionCount(long todayStartMs) => _states.Values.Count(s => !s.Subagent && s.LastLineMs >= todayStartMs);

    public IEnumerable<(string AgentId, string ParentId)> ParentLinks()
    {
        foreach (var (sid, state) in _states)
        {
            if (state.ParentAgentId is { } parent)
            {
                yield return (AgentId(sid), parent);
            }
        }
    }

    public void Release() => claims.ReleaseAll(position);

    public MCodeUpdate? Refresh(long todayStartMs, IDeduper deduper)
    {
        if (!MCodePaths.IsRegularFile(Path))
        {
            if (!Exists)
            {
                return null;
            }

            var gone = new MCodeUpdate();
            gone.Removed.AddRange(AgentIds);
            Reset();
            Status = DevinStatus.Missing;
            return gone;
        }

        var stamp = AntigravityStamp.Of(Path);
        var identity = ReadIdentity(Path);
        if (!_needsSeed && stamp == _stamp && identity == _identity && Status is DevinStatus.Ready or DevinStatus.Unsupported)
        {
            return null;
        }

        var replaced = _stamp is { } known && stamp is { } current
            && ((_identity is { } before && identity is { } after && before != after) || current.DatabaseLength < known.DatabaseLength);

        var update = new MCodeUpdate();
        if (replaced)
        {
            update.Removed.AddRange(AgentIds);
            Reset();
        }

        try
        {
            using var database = MCodeDatabase.Open(Path);
            var seeding = _needsSeed;
            var (sessions, rows, top) = database.Snapshot(() => (
                database.Sessions(),
                seeding ? database.RecentRows(todayStartMs - Monitoring.MonitorCore.BacklogWindowMs) : database.RowsAfter(_cursor ?? 0),
                database.MaxRowId()));
            Status = DevinStatus.Ready;
            _needsSeed = false;
            update.Seeded = seeding;
            ReadSessions(sessions, update);
            foreach (var row in rows)
            {
                Consume(row, deduper, update);
            }

            _cursor = Math.Max(Math.Max(_cursor ?? 0, top), rows.Count > 0 ? rows[^1].RowId : 0);
            if (_emitted.Count > EmittedLimit && rows.Count > 0 && rows[^1].TimeMs is { } newest)
            {
                _emitted = _emitted.Where(pair => pair.Value.EndMs >= newest - EmittedWindowMs)
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            }

            _stamp = stamp;
            _identity = identity;
        }
        catch (InvalidDataException)
        {
            Status = DevinStatus.Unsupported;
            _stamp = stamp;
            _identity = identity;
        }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
        {
            Status = DevinStatus.Unreadable;
        }

        update.Removed.RemoveAll(update.Agents.ContainsKey);
        return update;
    }

    private void Reset()
    {
        Release();
        _sessions.Clear();
        _states.Clear();
        _emitted = new Dictionary<string, ParsedResponse>(StringComparer.Ordinal);
        _keyOwners.Clear();
        _cursor = null;
        _stamp = null;
        _identity = null;
        _needsSeed = true;
    }

    private void ReadSessions(List<MCodeSession> rows, MCodeUpdate update)
    {
        var next = new Dictionary<string, MCodeSession>(StringComparer.Ordinal);
        foreach (var session in rows)
        {
            if (claims.Claim(session.Id, position))
            {
                next[session.Id] = session;
            }
        }

        foreach (var id in _sessions.Keys.Where(id => !next.ContainsKey(id)))
        {
            claims.Release(id, position);
        }

        foreach (var (id, session) in next)
        {
            if (_states.TryGetValue(id, out var state) && (!_sessions.TryGetValue(id, out var known) || known != session))
            {
                state.Apply(session, AgentId);
                update.Agents[AgentId(id)] = state.Snapshot(AgentId(id), id);
            }
        }

        _sessions.Clear();
        foreach (var (id, session) in next)
        {
            _sessions[id] = session;
        }
    }

    private void Consume(MCodeRow row, IDeduper deduper, MCodeUpdate update)
    {
        if (row.SessionId is not { } id || !_sessions.TryGetValue(id, out var session))
        {
            return;
        }

        if (!_states.TryGetValue(id, out var state))
        {
            state = new SessionState();
            state.Apply(session, AgentId);
            _states[id] = state;
        }

        var agentId = AgentId(id);
        if (row.TimeMs is not { } time || row.Message is not { } message)
        {
            state.Malformed++;
            state.Note(row.TimeMs);
        }
        else
        {
            state.Note(time);
            if (MCodeCalls.Response(message, id, row.RowId, row.MsgId, row.Role, time, agentId) is { } response)
            {
                if (!_keyOwners.TryGetValue(response.Key, out var ownerSession) || string.Equals(ownerSession, id, StringComparison.Ordinal))
                {
                    var claimed = deduper.TryClaim(response.Key, Path, out var owner);
                    if (claimed || string.Equals(owner, Path, StringComparison.Ordinal))
                    {
                        _keyOwners[response.Key] = id;
                        if (response.Model is { } model)
                        {
                            state.Model = model;
                        }

                        if (!_emitted.TryGetValue(response.Key, out var previous) || previous != response)
                        {
                            var isNew = !_emitted.ContainsKey(response.Key);
                            _emitted[response.Key] = response;
                            update.Responses.Add((response, isNew));
                        }
                    }
                }
            }

            if (message.Phase(row.Role) is { } phase && time >= (state.PhaseRowMs ?? long.MinValue))
            {
                state.PhaseRowMs = time;
                state.Phase = phase;
                state.InFlightStartMs = phase == AgentPhase.Generating ? time : null;
            }
        }

        update.Agents[agentId] = state.Snapshot(agentId, id);
    }

    private static FileIdentity? ReadIdentity(string file)
    {
        try
        {
            using var handle = TranscriptTailer.Open(file);
            return FileIdentity.From(handle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private sealed class SessionState
    {
        public string Project { get; private set; } = string.Empty;
        public string? CwdPath { get; private set; }
        public string? Model { get; set; }
        public AgentPhase Phase { get; set; } = AgentPhase.Idle;
        public long? PhaseRowMs { get; set; }
        public long? InFlightStartMs { get; set; }
        public long? LastLineMs { get; private set; }
        public int Malformed { get; set; }
        public bool Subagent { get; private set; }
        public string? ParentAgentId { get; private set; }

        public void Apply(MCodeSession session, Func<string, string> agentIdOf)
        {
            var name = session.WorkingDirectory is { } directory ? PathText.Basename(directory) : string.Empty;
            Project = name.Length > 0 ? name : session.Id;
            CwdPath = session.WorkingDirectory;
            Subagent = session.ParentSessionId is { Length: > 0 };
            ParentAgentId = Subagent ? agentIdOf(session.ParentSessionId!) : null;
        }

        public void Note(long? ms)
        {
            if (ms is { } time && (LastLineMs is not { } last || time > last))
            {
                LastLineMs = time;
            }
        }

        public MCodeAgent Snapshot(string id, string session) =>
            new(id, session, Project, CwdPath, Model, Phase, InFlightStartMs, LastLineMs, Malformed, Subagent, ParentAgentId);
    }
}
