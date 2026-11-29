using DupRemover.Core.Native;

namespace DupRemover.Core;

public sealed record PermanentItem(string Path, long Size, string Reason);

public enum DeletionMethod { RecycleBin, Permanent }

public sealed record DeletedItem(string Path, DeletionMethod Method);

/// <summary>Written by a merge on its worker thread, polled by the UI on a timer.</summary>
public sealed class DeletionProgress
{
    private int _done;
    private volatile string _current = "";
    public int Total { get; internal set; }
    public int Done => Volatile.Read(ref _done);
    public string CurrentPath { get => _current; internal set => _current = value; }
    internal void Step() => Interlocked.Increment(ref _done);
}

public interface IFileRemover
{
    void Recycle(string path);
    void DeletePermanently(string path);
}

/// <summary>Recycle Bin via SHFileOperation (call from an STA thread); permanent delete via File.Delete.</summary>
public sealed class ShellFileRemover(IntPtr ownerWindow) : IFileRemover
{
    public void Recycle(string path)
    {
        var op = new NativeMethods.SHFILEOPSTRUCTW
        {
            hwnd = ownerWindow,
            wFunc = NativeMethods.FO_DELETE,
            pFrom = path + "\0",
            fFlags = (ushort)(NativeMethods.FOF_ALLOWUNDO | NativeMethods.FOF_NOCONFIRMATION | NativeMethods.FOF_SILENT
                              | NativeMethods.FOF_NOERRORUI | NativeMethods.FOF_WANTNUKEWARNING),
        };
        int rc = NativeMethods.SHFileOperationW(ref op);
        if (rc != 0) throw new IOException($"The Recycle Bin operation failed (code 0x{rc:X})");
        if (op.fAnyOperationsAborted) throw new IOException("Sending to the Recycle Bin was cancelled");
        if (File.Exists(path)) throw new IOException("The file is still there after sending it to the Recycle Bin");
    }

    public void DeletePermanently(string path) => File.Delete(path);
}

public static class AppFolder
{
    public static string Path => AppContext.BaseDirectory;

    /// <summary>Null if the app's folder is writable, else why not.</summary>
    public static string? CheckWritable(string? folder = null)
    {
        folder ??= Path;
        var probe = System.IO.Path.Combine(folder, $".write-test-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(probe, "test");
            File.Delete(probe);
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    public static string NewLogPath(string? folder = null) =>
        System.IO.Path.Combine(folder ?? Path, $"DupRemover_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
}
