using AgentSpeed.Core.Engine;
using AgentSpeed.Core.MCode;

namespace AgentSpeed.Core.Monitoring;

/// <summary>MiniMax Code (<c>mcode</c>, METRICS 4.22): one SQLite database per root of the list.</summary>
internal sealed partial class MonitorCore
{
    private readonly List<SourceRoot> _mcodeWatchRoots = [];
    private readonly Dictionary<string, MCodeAgent> _mcodePushed = new(StringComparer.Ordinal);
    private MCodeSource? _mcode;
    private IReadOnlyList<MCodeRoot> _mcodeRoots = [];
    private bool _mcodeSeeded;

    internal MCodeSource? MCode => _mcode;

    private void InitializeMCode(SourceLocations locations)
    {
        _mcodeRoots = locations.MCodeRoots;
        if (_enabled.Contains(SourceKind.MCode) && _mcodeRoots.Count > 0)
        {
            _mcode = new MCodeSource(_mcodeRoots, _deduper);
        }
    }

    private void RefreshMCodeWatchRoots()
    {
        if (_mcode is null)
        {
            return;
        }

        var wanted = _mcode.WatchDirectories();
        _mcodeWatchRoots.RemoveAll(root => !wanted.Contains(root.Path, PathComparer));
        foreach (var path in wanted)
        {
            if (!_mcodeWatchRoots.Exists(root => PathComparer.Equals(root.Path, path)))
            {
                _mcodeWatchRoots.Add(new SourceRoot(RootFamily.MCode, path, enabled: true));
            }
        }

        foreach (var root in _mcodeWatchRoots)
        {
            root.Available = SafeDirectoryExists(root.Path);
        }
    }

    private void SeedMCode(long todayStartMs, ref int discovered, ref int filesRead, ref long bytesRead)
    {
        if (_mcode is not { } mcode || _mcodeSeeded)
        {
            return;
        }

        var (updates, found, read, bytes) = mcode.Seed(todayStartMs);
        foreach (var update in updates)
        {
            ApplyMCode(update, seeded: true);
        }

        discovered += found;
        filesRead += read;
        bytesRead += bytes;
        _mcodeSeeded = true;
        RefreshMCodeWatchRoots();
    }

    private bool RefreshMCode()
    {
        if (_mcode is not { } mcode || !_mcodeSeeded)
        {
            return false;
        }

        var changed = false;
        foreach (var update in mcode.Refresh())
        {
            changed |= ApplyMCode(update, update.Seeded);
        }

        return changed;
    }

    private bool RediscoverMCode(long todayStartMs)
    {
        if (_mcode is not { } mcode || !_mcodeSeeded)
        {
            return false;
        }

        var changed = false;
        foreach (var update in mcode.Rediscover(todayStartMs))
        {
            changed |= ApplyMCode(update, update.Seeded);
        }

        RefreshMCodeWatchRoots();
        return changed;
    }

    private bool ApplyMCode(MCodeUpdate update, bool seeded)
    {
        foreach (var id in update.Removed)
        {
            _mcodePushed.Remove(id);
            _engine.RemoveAgent(id);
            _linksChanged |= _links.Remove(id);
        }

        var pushed = false;
        foreach (var agent in update.Agents.Values)
        {
            if (agent.LastLineMs is null || (_mcodePushed.TryGetValue(agent.Id, out var known) && known == agent))
            {
                continue;
            }

            var link = new AgentLink(agent.Id, LinkKind.MCodeSession, agent.Id, agent.ParentAgentId, null);
            if (!_links.TryGetValue(agent.Id, out var previous) || previous != link)
            {
                _links[agent.Id] = link;
                _linksChanged = true;
            }

            _mcodePushed[agent.Id] = agent;
            _engine.UpdateAgent(new AgentInfo(agent.Id, SourceKind.MCode, agent.Project, agent.Model, agent.Subagent, agent.Phase,
                agent.InFlightStartMs, agent.LastLineMs, _parents.GetValueOrDefault(agent.Id)));
            pushed = true;
        }

        long? liveNow = seeded ? null : Clock();
        foreach (var (response, completion) in update.Responses)
        {
            _responsesSeen++;
            _engine.Upsert(response, completion, seeded, liveNow);
            _observer?.OnResponse(response, completion, seeded);
        }

        return pushed || update.Responses.Count > 0 || update.Removed.Count > 0;
    }

    private (string Path, bool Available) MCodeLocation()
    {
        if (_mcode is { } mcode)
        {
            return (mcode.DisplayRoot, mcode.Available);
        }

        var source = new MCodeSource(_mcodeRoots, _deduper);
        return (source.DisplayRoot, source.Available);
    }
}
