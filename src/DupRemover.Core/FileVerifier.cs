namespace DupRemover.Core;

/// <summary>
/// Re-checks, right before a destructive step, that a kept file and the file about to be removed
/// still exist, are different physical files, and still match on every property checked for the scan.
/// </summary>
public sealed class FileVerifier(FileHasher? hasher = null)
{
    private readonly FileHasher _hasher = hasher ?? DuplicateFinder.ComputeSha1;

    /// <returns>(null, _) when they still match; otherwise the reason and whether the kept file is the problem.</returns>
    public (string? Failure, bool KeptFailed) Verify(string keepPath, string delPath, MatchProperties props, CancellationToken ct)
    {
        if (!File.Exists(keepPath)) return ("Kept file no longer exists: " + keepPath, true);
        if (!File.Exists(delPath)) return ("File no longer exists", false);

        FileIdentity idK, idD;
        try { idK = FileProbe.GetIdentity(keepPath); }
        catch (Exception e) { return ("Kept file can't be checked: " + e.Message, true); }
        try { idD = FileProbe.GetIdentity(delPath); }
        catch (Exception e) { return ("File can't be checked: " + e.Message, false); }

        if (idK.VolumeSerial == idD.VolumeSerial && idK.FileIndex == idD.FileIndex)
            return ("Both paths point to the same physical file", false);
        if (idD.LinkCount > 1) return ($"File has {idD.LinkCount} hard links", false);
        if (idK.LinkCount > 1) return ($"Kept file has {idK.LinkCount} hard links", true);
        if ((File.GetAttributes(delPath) & FileAttributes.ReparsePoint) != 0 &&
            FileProbe.GetReparseKind(delPath) is ReparseKind.SymbolicLink or ReparseKind.JunctionOrMountPoint)
            return ("File is a symbolic link", false);

        var nameK = Path.GetFileName(keepPath);
        var nameD = Path.GetFileName(delPath);
        if (props.HasFlag(MatchProperties.Name) &&
            !Path.GetFileNameWithoutExtension(nameK).Equals(Path.GetFileNameWithoutExtension(nameD), StringComparison.OrdinalIgnoreCase))
            return ("File names don't match", false);
        if (props.HasFlag(MatchProperties.Extension) &&
            !Path.GetExtension(nameK).Equals(Path.GetExtension(nameD), StringComparison.OrdinalIgnoreCase))
            return ("File extensions don't match", false);

        if (props.HasFlag(MatchProperties.Size) || props.HasFlag(MatchProperties.Content))
        {
            long sK = new FileInfo(keepPath).Length, sD = new FileInfo(delPath).Length;
            if (sK != sD) return ($"Sizes don't match ({sK:N0} vs {sD:N0} bytes)", false);
        }

        if (props.HasFlag(MatchProperties.Content))
        {
            string hK, hD;
            try { hK = _hasher(keepPath, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { return ("Kept file: " + FileProbe.DescribeReadError(e), true); }
            try { hD = _hasher(delPath, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { return (FileProbe.DescribeReadError(e), false); }
            if (!hK.Equals(hD, StringComparison.OrdinalIgnoreCase)) return ("SHA-1 doesn't match", false);
        }
        return (null, false);
    }
}
