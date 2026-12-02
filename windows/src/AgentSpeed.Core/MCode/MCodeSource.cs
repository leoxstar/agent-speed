using AgentSpeed.Core.Devin;
using AgentSpeed.Core.Locations;
using AgentSpeed.Core.Parsing;

namespace AgentSpeed.Core.MCode;

/// <summary>Follows MiniMax Code (<c>mcode</c>) for the live monitor (METRICS 4.22).</summary>
internal sealed class MCodeSource(IReadOnlyList<MCodeRoot> roots, IDeduper deduper)
{
    private readonly SessionClaims _claims = new();
    private List<MCodeReader> _readers = [];
    private long _todayStartMs;
    private long _removedMalformedRows;

    public IReadOnlyList<MCodeRoot> Roots { get; } = roots;
    public IReadOnlyList<MCodeReader> Readers => _readers;

    public string DisplayRoot
    {
        get
        {
            foreach (var root in Roots)
            {
                if (root.DatabaseNow is not null)
                {
                    return root.DisplayFolder;
                }
            }

            return Roots.Count > 0 ? Roots[0].DisplayFolder : string.Empty;
        }
    }

    public bool Available => _readers.Any(r => r.Exists) || MCodePaths.Databases(Roots).Count > 0;
    public bool Unsupported => _readers.Any(r => r.Status == DevinStatus.Unsupported);
    public int UnreadableCount => _readers.Count(r => r.Status == DevinStatus.Unreadable);
    public long MalformedRows => _removedMalformedRows + _readers.Sum(r => r.MalformedRows);
    public IEnumerable<MCodeAgent> Agents => _readers.SelectMany(r => r.Agents);

    public Dictionary<string, string> ParentLinks()
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reader in _readers)
        {
            foreach (var (child, parent) in reader.ParentLinks())
            {
                links[child] = parent;
            }
        }

        return links;
    }

    public IReadOnlyList<string> WatchDirectories() =>
        LocationPaths.Unique(_readers.Select(r => r.WatchDirectory).Where(d => d.Length > 0));

    public bool IsWatchedPath(string path) => _readers.Any(r => r.IsWatchedPath(path));

    public int ActiveSessionCount(long todayStartMs) => _readers.Sum(r => r.ActiveSessionCount(todayStartMs));

    public (List<MCodeUpdate> Updates, int Discovered, int Read, long Bytes) Seed(long todayStartMs)
    {
        _todayStartMs = todayStartMs;
        var updates = new List<MCodeUpdate>();
        if (Sync(MCodePaths.Databases(Roots), force: true) is { } removed)
        {
            updates.Add(removed);
        }

        var (read, bytes) = (0, 0L);
        foreach (var reader in _readers)
        {
            if (reader.Refresh(todayStartMs, deduper) is { } update)
            {
                updates.Add(update);
            }

            read += reader.Status == DevinStatus.Ready ? 1 : 0;
            bytes += reader.Status == DevinStatus.Ready ? reader.DatabaseBytes : 0;
        }

        return (updates, _readers.Count(r => r.Exists), read, bytes);
    }

    public List<MCodeUpdate> Refresh() => [.. _readers.Select(r => r.Refresh(_todayStartMs, deduper)).OfType<MCodeUpdate>()];

    public List<MCodeUpdate> Rediscover(long todayStartMs)
    {
        _todayStartMs = todayStartMs;
        var updates = new List<MCodeUpdate>();
        if (Sync(MCodePaths.Databases(Roots), force: false) is { } removed)
        {
            updates.Add(removed);
        }

        updates.AddRange(Refresh());
        return updates;
    }

    private MCodeUpdate? Sync(List<string> databases, bool force)
    {
        if (!force && databases.SequenceEqual(_readers.Select(r => r.Path), StringComparer.Ordinal))
        {
            return null;
        }

        var removed = new MCodeUpdate();
        foreach (var reader in _readers)
        {
            removed.Removed.AddRange(reader.AgentIds);
            _removedMalformedRows += reader.MalformedRows;
            reader.Release();
        }

        _readers = [.. databases.Select((path, position) => new MCodeReader(path, _claims, position))];
        return removed.Changed ? removed : null;
    }
}
