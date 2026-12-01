using System.Runtime.InteropServices;
using DupRemover.Core.Native;

namespace DupRemover.Core;

public enum NodeKind { Folder, SpecialFolder, FixedDrive, RemovableDrive }

public sealed record RootEntry(string Path, string DisplayName, NodeKind Kind);

/// <summary>The roots shown at the top level of the tree: pinned special folders, fixed drives, removable drives.</summary>
public static class DriveCatalog
{
    private static readonly (string NameKey, Guid Id)[] KnownFolders =
    [
        ("Folder.Desktop", new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641")),
        ("Folder.Documents", new Guid("FDD39AD0-238F-46AF-ADB4-6C85480369C7")),
        ("Folder.Downloads", new Guid("374DE290-123F-4565-9164-39C4925E467B")),
        ("Folder.Pictures", new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB")),
    ];

    /// <summary>Real locations of Desktop, Documents, Downloads, Pictures (follows OneDrive / folder redirection).</summary>
    public static IReadOnlyList<RootEntry> GetSpecialFolders()
    {
        var list = new List<RootEntry>();
        foreach (var (name, id) in KnownFolders)
        {
            if (NativeMethods.SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var p) != 0) continue;
            try
            {
                var path = Marshal.PtrToStringUni(p);
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                    list.Add(new RootEntry(PathUtil.Normalize(path), Loc.T(name), NodeKind.SpecialFolder));
            }
            finally { Marshal.FreeCoTaskMem(p); }
        }
        return list;
    }

    /// <summary>Fixed drives first, then removable drives; network, mapped, optical, RAM, SUBST and media-less drives are left out.</summary>
    public static IReadOnlyList<RootEntry> GetDrives()
    {
        var fixedDrives = new List<RootEntry>();
        var removable = new List<RootEntry>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                if (!d.IsReady) continue;
                var letter = d.Name.TrimEnd('\\');
                if (IsSubstDrive(letter)) continue;
                bool isRemovable = d.DriveType == DriveType.Removable || IsExternalBus(letter);
                string label;
                try { label = d.VolumeLabel; } catch { label = ""; }
                if (string.IsNullOrWhiteSpace(label)) label = Loc.T(isRemovable ? "Drive.Removable" : "Drive.Local");
                var entry = new RootEntry(d.Name, $"{label} ({letter})", isRemovable ? NodeKind.RemovableDrive : NodeKind.FixedDrive);
                (isRemovable ? removable : fixedDrives).Add(entry);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return [.. fixedDrives, .. removable];
    }

    private static bool IsSubstDrive(string letter)
    {
        var buf = new char[1024];
        if (NativeMethods.QueryDosDeviceW(letter, buf, buf.Length) == 0) return false;
        return new string(buf).StartsWith(@"\??\", StringComparison.Ordinal);
    }

    /// <summary>USB / SD / MMC / 1394 bus: external disks that Windows may report as "Fixed".</summary>
    public static bool IsExternalBus(string letter)
    {
        using var h = NativeMethods.CreateFileW(@"\\.\" + letter, 0, NativeMethods.FILE_SHARE_ALL, IntPtr.Zero,
            NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) return false;
        var query = new NativeMethods.STORAGE_PROPERTY_QUERY();
        var outBuf = new byte[1024];
        if (!NativeMethods.DeviceIoControl(h, NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY, ref query,
                Marshal.SizeOf<NativeMethods.STORAGE_PROPERTY_QUERY>(), outBuf, outBuf.Length, out var got, IntPtr.Zero)
            || got < 32)
            return false;
        int busType = BitConverter.ToInt32(outBuf, 28);
        return busType is 4 /*1394*/ or 7 /*USB*/ or 0xC /*SD*/ or 0xD /*MMC*/;
    }
}
