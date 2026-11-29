namespace DupRemover.Core;

public static class PathUtil
{
    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>Full path without a trailing separator (except for drive roots like "C:\").</summary>
    public static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length > 3 && (full.EndsWith('\\') || full.EndsWith('/')))
            full = full.TrimEnd('\\', '/');
        return full;
    }

    /// <summary>True when <paramref name="path"/> equals <paramref name="root"/> or lies anywhere below it.</summary>
    public static bool IsSameOrUnder(string path, string root)
    {
        if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
        var withSep = root.EndsWith('\\') ? root : root + "\\";
        return path.StartsWith(withSep, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Win32 extended-length form ("\\?\C:\...") so native calls work past MAX_PATH.</summary>
    public static string ToExtended(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }
}
