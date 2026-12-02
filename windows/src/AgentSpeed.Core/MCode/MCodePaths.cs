using AgentSpeed.Core.Locations;

namespace AgentSpeed.Core.MCode;

/// <summary>
/// One root of MiniMax Code's location list (METRICS 2.1, 4.22): the automatic entry's database, or a user location
/// (a folder or database file) looked up again at every rediscovery.
/// </summary>
internal readonly record struct MCodeRoot(string Path, bool IsDatabase)
{
    public static MCodeRoot Database(string path) => new(path, true);

    public static MCodeRoot Location(string path) => new(path, false);

    public string? DatabaseNow => IsDatabase ? (MCodePaths.IsRegularFile(Path) ? Path : null) : MCodePaths.DatabaseOf(Path);

    public string LocationKey => LocationPaths.Resolved(DatabaseNow ?? (IsDatabase ? Path : MCodePaths.CanonicalDatabasePath(Path)));

    public string DisplayFolder
    {
        get
        {
            if (IsDatabase || string.Equals(System.IO.Path.GetFileName(Path), MCodePaths.DatabaseName, StringComparison.OrdinalIgnoreCase))
            {
                return System.IO.Path.GetDirectoryName(Path) ?? Path;
            }

            return Path;
        }
    }
}

/// <summary>Where MiniMax Code (<c>mcode</c>) keeps its sessions (METRICS 2, 4.22): <c>v2/sqlite/runtime-state.sqlite</c>.</summary>
internal static class MCodePaths
{
    public const string DatabaseName = "runtime-state.sqlite";
    public const string WalSuffix = "-wal";

    public static string AutomaticDataDir() => AutomaticDataDir(
        Environment.GetEnvironmentVariable, OperatingSystem.IsWindows(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary><c>MINIMAX_DATA_DIR</c>, else <c>MAVIS_DATA_DIR</c>, else <c>~/.minimax</c>.</summary>
    public static string AutomaticDataDir(Func<string, string?> environment, bool windows, string home)
    {
        foreach (var key in new[] { "MINIMAX_DATA_DIR", "MAVIS_DATA_DIR" })
        {
            if (environment(key)?.Trim() is { Length: > 0 } overridden)
            {
                return overridden;
            }
        }

        return Join(windows, home, ".minimax");
    }

    public static string AutomaticDatabase() => AutomaticDatabase(
        Environment.GetEnvironmentVariable, OperatingSystem.IsWindows(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static string AutomaticDatabase(Func<string, string?> environment, bool windows, string home)
    {
        var dataDir = AutomaticDataDir(environment, windows, home);
        return Join(windows, Join(windows, Join(windows, dataDir, "v2"), "sqlite"), DatabaseName);
    }

    public static string? DatabaseOf(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        if (IsRegularFile(path) && string.Equals(Path.GetFileName(path), DatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        string[] candidates =
        [
            Path.Combine(path, DatabaseName),
            Path.Combine(path, "sqlite", DatabaseName),
            Path.Combine(path, "v2", "sqlite", DatabaseName),
        ];
        return candidates.FirstOrDefault(IsRegularFile);
    }

    public static string CanonicalDatabasePath(string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.Equals(fileName, DatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        if (string.Equals(fileName, "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(path, DatabaseName);
        }

        if (string.Equals(fileName, "v2", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(path, "sqlite", DatabaseName);
        }

        return Path.Combine(path, "v2", "sqlite", DatabaseName);
    }

    public static List<string> Databases(IEnumerable<MCodeRoot> roots)
    {
        var seen = new HashSet<string>(LocationPaths.Comparer);
        var databases = new List<string>();
        foreach (var root in roots)
        {
            if (root.DatabaseNow is { } database && seen.Add(LocationPaths.Resolved(database)))
            {
                databases.Add(database);
            }
        }

        return databases;
    }

    public static bool IsRegularFile(string path) => LocationPaths.IsRegularFile(path);

    private static string Join(bool windows, string parent, string child)
    {
        if (parent.Length == 0)
        {
            return child;
        }

        var separator = windows ? '\\' : '/';
        return parent[^1] is '/' or '\\' ? parent + child : parent + separator + child;
    }
}
