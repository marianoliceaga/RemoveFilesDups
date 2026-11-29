namespace DupRemover.Core;

public sealed record RuleOutcome(int? KeepIndex, string? FlagReason)
{
    public bool NeedsManualPick => KeepIndex is null;
}

/// <summary>"Preferred folder/drive": walk the ranked list; the first location holding exactly one copy keeps it.</summary>
public static class PreferredLocationRule
{
    public static RuleOutcome Evaluate(IReadOnlyList<string> filePaths, IReadOnlyList<string> rankedLocations)
    {
        foreach (var loc in rankedLocations)
        {
            var root = PathUtil.Normalize(loc);
            var hits = filePaths.Select((p, i) => (p, i)).Where(x => PathUtil.IsSameOrUnder(x.p, root)).ToList();
            if (hits.Count == 0) continue;
            if (hits.Count == 1) return new RuleOutcome(hits[0].i, null);
            return new RuleOutcome(null, $"{hits.Count} copies are in {root}");
        }
        return new RuleOutcome(null, rankedLocations.Count == 0
            ? "No preferred locations"
            : "No copy is in any preferred location");
    }
}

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
                parts.Add("Size: " + SizeFormat.Format(files[0].Size));
            if (props.HasFlag(MatchProperties.Content) && files[0].Sha1 != null)
                parts.Add("SHA-1: " + files[0].Sha1);
            if (parts.Count == 0 && props.HasFlag(MatchProperties.Extension))
                parts.Add("Extension: " + (files[0].Extension.Length > 0 ? files[0].Extension : "(none)"));
            main = parts.Count > 0 ? string.Join(" · ", parts) : "Duplicate group";
        }
        bool equalSizes = files.All(f => f.Size == files[0].Size);
        var wasted = (equalSizes ? "wasted " : "reclaimable at least ") + SizeFormat.Format(g.WastedSize);
        return $"{main}  ·  {files.Count} copies  ·  {wasted}";
    }
}

public static class SizeFormat
{
    public static string Format(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return u == 0 ? $"{bytes:N0} B" : $"{v:0.##} {units[u]}";
    }
}
