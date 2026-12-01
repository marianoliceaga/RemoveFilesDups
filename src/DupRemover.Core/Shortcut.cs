using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace DupRemover.Core;

/// <summary>Windows .lnk shortcuts (via the shell's ShellLink object).</summary>
public static class Shortcut
{
    /// <summary>Creates (or replaces) <paramref name="lnkPath"/> pointing to <paramref name="target"/>; the icon is taken from the target exe.</summary>
    public static void Create(string lnkPath, string target, string description)
    {
        var link = (IShellLinkW)new CShellLink();
        try
        {
            link.SetPath(target);
            link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
            link.SetDescription(description);
            link.SetIconLocation(target, 0);
            ((IPersistFile)link).Save(lnkPath, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    /// <summary>The target path stored in a shortcut, or null if it can't be read.</summary>
    public static string? GetTarget(string lnkPath)
    {
        object? obj = null;
        try
        {
            obj = new CShellLink();
            ((IPersistFile)obj).Load(lnkPath, 0 /* STGM_READ */);
            var sb = new StringBuilder(1024);
            ((IShellLinkW)obj).GetPath(sb, sb.Capacity, IntPtr.Zero, 0x4 /* SLGP_RAWPATH */);
            var path = Environment.ExpandEnvironmentVariables(sb.ToString());
            return path.Length == 0 ? null : path;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or InvalidCastException) { return null; }
        finally { if (obj != null) Marshal.FinalReleaseComObject(obj); }
    }

    /// <summary>The user's and the public desktop folders (they follow OneDrive / folder redirection).</summary>
    public static IEnumerable<string> DesktopFolders()
    {
        foreach (var f in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory })
        {
            var p = Environment.GetFolderPath(f);
            if (!string.IsNullOrEmpty(p) && Directory.Exists(p)) yield return p;
        }
    }

    /// <summary>A shortcut in <paramref name="folders"/> that already points to <paramref name="target"/>, if any.</summary>
    public static string? FindShortcutTo(string target, IEnumerable<string> folders)
    {
        var t = PathUtil.Normalize(target);
        foreach (var folder in folders)
        {
            IEnumerable<string> links;
            try { links = Directory.EnumerateFiles(folder, "*.lnk").ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var lnk in links)
            {
                var to = GetTarget(lnk);
                if (to != null && PathUtil.Normalize(to).Equals(t, StringComparison.OrdinalIgnoreCase)) return lnk;
            }
        }
        return null;
    }

    /// <summary>Creates "<paramref name="name"/>.lnk" on the user's desktop ("name (2).lnk" if that name is taken). Returns its path.</summary>
    public static string CreateOnDesktop(string target, string name, string description, string? desktop = null)
    {
        desktop ??= Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var lnk = Path.Combine(desktop, name + ".lnk");
        if (File.Exists(lnk)) lnk = BaseMerger.FreeName(lnk);
        Create(lnk, target, description);
        return lnk;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
