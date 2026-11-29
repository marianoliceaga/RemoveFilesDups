using System.ComponentModel;
using System.Runtime.InteropServices;
using DupRemover.Core.Native;

namespace DupRemover.Core;

public readonly record struct FileIdentity(uint VolumeSerial, ulong FileIndex, uint LinkCount);

public enum ReparseKind { None, SymbolicLink, JunctionOrMountPoint, Other }

/// <summary>Low-level file facts that System.IO does not expose.</summary>
public static class FileProbe
{
    public const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>Volume serial, file index and hard-link count. Throws <see cref="IOException"/> on failure.</summary>
    public static FileIdentity GetIdentity(string path)
    {
        using var h = NativeMethods.CreateFileW(PathUtil.ToExtended(path), 0, NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero, NativeMethods.OPEN_EXISTING, NativeMethods.FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (h.IsInvalid) throw Win32Error(Marshal.GetLastWin32Error());
        if (!NativeMethods.GetFileInformationByHandle(h, out var info)) throw Win32Error(Marshal.GetLastWin32Error());
        return new FileIdentity(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, info.NumberOfLinks);
    }

    /// <summary>Classifies a reparse point. Only symbolic links and junctions/mount points are "links" we refuse to follow.</summary>
    public static ReparseKind GetReparseKind(string path)
    {
        using var h = NativeMethods.CreateFileW(PathUtil.ToExtended(path), NativeMethods.FILE_READ_ATTRIBUTES, NativeMethods.FILE_SHARE_ALL,
            IntPtr.Zero, NativeMethods.OPEN_EXISTING,
            NativeMethods.FILE_FLAG_BACKUP_SEMANTICS | NativeMethods.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (h.IsInvalid) return ReparseKind.Other;
        if (!NativeMethods.GetFileInformationByHandleEx(h, 9 /* FileAttributeTagInfo */, out var tag,
                (uint)Marshal.SizeOf<NativeMethods.FILE_ATTRIBUTE_TAG_INFO>()))
            return ReparseKind.Other;
        if ((tag.FileAttributes & (uint)FileAttributes.ReparsePoint) == 0) return ReparseKind.None;
        return tag.ReparseTag switch
        {
            NativeMethods.IO_REPARSE_TAG_SYMLINK => ReparseKind.SymbolicLink,
            NativeMethods.IO_REPARSE_TAG_MOUNT_POINT => ReparseKind.JunctionOrMountPoint,
            _ => ReparseKind.Other,
        };
    }

    public static bool IsCloudOnly(FileAttributes a) =>
        (a & (RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline)) != 0;

    public static IOException Win32Error(int code) =>
        new(new Win32Exception(code).Message, unchecked((int)0x80070000 | code));

    /// <summary>A short human reason for a failed read/open.</summary>
    public static string DescribeReadError(Exception e)
    {
        const int SharingViolation = unchecked((int)0x80070020);
        const int LockViolation = unchecked((int)0x80070021);
        return e switch
        {
            UnauthorizedAccessException => "Can't be read: access denied",
            FileNotFoundException or DirectoryNotFoundException => "Can't be read: the file no longer exists",
            IOException io when io.HResult == SharingViolation || io.HResult == LockViolation =>
                "Can't be read: locked by another process",
            _ => "Can't be read: " + e.Message,
        };
    }
}
