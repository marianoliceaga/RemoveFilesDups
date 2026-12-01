namespace DupRemover.Core;

/// <summary>
/// Re-checks, right before a destructive step, that a kept file and the file about to be removed
/// still exist, are different physical files, and still match on every property checked for the scan.
/// </summary>
public sealed class FileVerifier(FileHasher? hasher = null)
{
    private readonly FileHasher _hasher = hasher ?? DuplicateFinder.ComputeSha1;

    /// <returns>(null, _) when they still match; otherwise the reason and whether the kept file is the problem.</returns>
    public (LocText? Failure, bool KeptFailed) Verify(string keepPath, string delPath, MatchProperties props, CancellationToken ct)
    {
        if (!File.Exists(keepPath)) return (Loc.Text("Verify.KeptGone", keepPath), true);
        if (!File.Exists(delPath)) return (Loc.Text("Verify.Gone"), false);

        FileIdentity idK, idD;
        try { idK = FileProbe.GetIdentity(keepPath); }
        catch (Exception e) { return (Loc.Text("Verify.KeptCantCheck", e.Message), true); }
        try { idD = FileProbe.GetIdentity(delPath); }
        catch (Exception e) { return (Loc.Text("Verify.CantCheck", e.Message), false); }

        if (idK.VolumeSerial == idD.VolumeSerial && idK.FileIndex == idD.FileIndex)
            return (Loc.Text("Verify.SameFile"), false);
        if (idD.LinkCount > 1) return (Loc.Text("Verify.HardLinks", idD.LinkCount), false);
        if (idK.LinkCount > 1) return (Loc.Text("Verify.KeptHardLinks", idK.LinkCount), true);
        if ((File.GetAttributes(delPath) & FileAttributes.ReparsePoint) != 0 &&
            FileProbe.GetReparseKind(delPath) is ReparseKind.SymbolicLink or ReparseKind.JunctionOrMountPoint)
            return (Loc.Text("Verify.Symlink"), false);

        var nameK = Path.GetFileName(keepPath);
        var nameD = Path.GetFileName(delPath);
        if (props.HasFlag(MatchProperties.Name) &&
            !Path.GetFileNameWithoutExtension(nameK).Equals(Path.GetFileNameWithoutExtension(nameD), StringComparison.OrdinalIgnoreCase))
            return (Loc.Text("Verify.Names"), false);
        if (props.HasFlag(MatchProperties.Extension) &&
            !Path.GetExtension(nameK).Equals(Path.GetExtension(nameD), StringComparison.OrdinalIgnoreCase))
            return (Loc.Text("Verify.Extensions"), false);

        if (props.HasFlag(MatchProperties.Size) || props.HasFlag(MatchProperties.Content))
        {
            long sK = new FileInfo(keepPath).Length, sD = new FileInfo(delPath).Length;
            if (sK != sD) return (Loc.Text("Verify.Sizes", sK, sD), false);
        }

        if (props.HasFlag(MatchProperties.Content))
        {
            string hK, hD;
            try { hK = _hasher(keepPath, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { return (Loc.Text("Verify.KeptRead", FileProbe.DescribeReadError(e)), true); }
            try { hD = _hasher(delPath, _ => { }, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { return (FileProbe.DescribeReadError(e), false); }
            if (!hK.Equals(hD, StringComparison.OrdinalIgnoreCase)) return (Loc.Text("Verify.Sha1"), false);
        }
        return (null, false);
    }
}
