using DupRemover.Core.Native;
using Microsoft.Win32;

namespace DupRemover.Core;

/// <summary>Decides, before deleting, whether a file can go to the Recycle Bin or would be destroyed permanently.</summary>
public interface IRecycleBinPolicy
{
    /// <summary>Null when the file can be recycled; otherwise the reason it would be deleted permanently.</summary>
    LocText? GetPermanentReason(string path, long size);
}

public sealed class RecycleBinInfo : IRecycleBinPolicy
{
    private const int MaxPath = 260;
    private readonly Dictionary<string, VolumeInfo> _cache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record VolumeInfo(LocText? NoBinReason, long? MaxBytes);

    public LocText? GetPermanentReason(string path, long size)
    {
        if (path.Length >= MaxPath)
            return Loc.Text("Bin.LongPath");

        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return Loc.Text("Bin.UnknownDrive");
        VolumeInfo vi;
        lock (_cache)
        {
            if (!_cache.TryGetValue(root, out vi!))
                _cache[root] = vi = Inspect(root);
        }
        if (vi.NoBinReason != null) return vi.NoBinReason;
        if (vi.MaxBytes is long max && size > max)
            return Loc.Text("Bin.TooLarge");
        return null;
    }

    private static VolumeInfo Inspect(string root)
    {
        var letter = root.TrimEnd('\\');
        try
        {
            var d = new DriveInfo(root);
            if (d.DriveType == DriveType.Removable)
                return new VolumeInfo(Loc.Text("Bin.Removable", letter), null);
            if (d.DriveType != DriveType.Fixed)
                return new VolumeInfo(Loc.Text("Bin.NoBin", letter), null);
            var fs = d.DriveFormat;
            if (fs.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) || fs.Equals("exFAT", StringComparison.OrdinalIgnoreCase))
                return new VolumeInfo(Loc.Text("Bin.Fat", letter, fs), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new VolumeInfo(Loc.Text("Bin.CantInspect", letter, e.Message), null);
        }

        long? maxBytes = null;
        var guidBuf = new char[64];
        if (NativeMethods.GetVolumeNameForVolumeMountPointW(root, guidBuf, guidBuf.Length))
        {
            var volName = new string(guidBuf).TrimEnd('\0');      // \\?\Volume{GUID}\
            int a = volName.IndexOf('{'), b = volName.IndexOf('}');
            if (a >= 0 && b > a)
            {
                var guid = volName[a..(b + 1)];
                using var key = Registry.CurrentUser.OpenSubKey(
                    $@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\{guid}");
                if (key != null)
                {
                    if (key.GetValue("NukeOnDelete") is int nuke && nuke != 0)
                        return new VolumeInfo(Loc.Text("Bin.TurnedOff", letter), null);
                    if (key.GetValue("MaxCapacity") is int mb && mb > 0)
                        maxBytes = (long)mb * 1024 * 1024;
                }
            }
        }
        return new VolumeInfo(null, maxBytes);
    }
}
