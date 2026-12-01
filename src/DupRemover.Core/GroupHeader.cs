namespace DupRemover.Core;

public static class GroupHeader
{
    public static string Build(DuplicateGroup g, MatchProperties props)
    {
        var files = g.Files;
        string main;
        if (files.All(f => f.FileName.Equals(files[0].FileName, StringComparison.OrdinalIgnoreCase)))
            main = files[0].FileName;
        else if (files.All(f => f.BaseName.Equals(files[0].BaseName, StringComparison.OrdinalIgnoreCase)))
            main = files[0].BaseName;
        else
        {
            var parts = new List<string>();
            bool sameSize = files.All(f => f.Size == files[0].Size);
            if (sameSize && (props.HasFlag(MatchProperties.Size) || props.HasFlag(MatchProperties.Content)))
                parts.Add(Loc.F("Group.Size", SizeFormat.Format(files[0].Size)));
            if (props.HasFlag(MatchProperties.Content) && files[0].Sha1 != null)
                parts.Add("SHA-1: " + files[0].Sha1);
            if (parts.Count == 0 && props.HasFlag(MatchProperties.Extension))
                parts.Add(Loc.F("Group.Extension", files[0].Extension.Length > 0 ? files[0].Extension : Loc.T("Group.NoExtension")));
            main = parts.Count > 0 ? string.Join(" · ", parts) : Loc.T("Group.Generic");
        }
        bool equalSizes = files.All(f => f.Size == files[0].Size);
        var wasted = Loc.F(equalSizes ? "Group.Wasted" : "Group.ReclaimableAtLeast", SizeFormat.Format(g.WastedSize));
        return Loc.F("Group.Header", main, files.Count, wasted);
    }
}

public static class SizeFormat
{
    /// <summary>"1.5 MB" / "1,5 MB" depending on the language.</summary>
    public static string Format(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        var c = Loc.Culture;
        return u == 0 ? bytes.ToString("N0", c) + " B" : v.ToString("0.##", c) + " " + units[u];
    }
}
