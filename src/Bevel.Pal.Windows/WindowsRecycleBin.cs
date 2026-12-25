using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using Bevel.Pal.Abstractions;

namespace Bevel.Pal.Windows;

/// <summary>
/// The Windows Recycle Bin. Each drive keeps the user's items in <c>$Recycle.Bin\&lt;SID&gt;</c> as pairs:
/// <c>$R…</c> holds the contents, <c>$I…</c> the original path. Items go in through the shell, which
/// applies the user's size limits and picks the names. Reading the pairs directly needs no COM, and
/// that format has been stable since Windows Vista.
/// </summary>
public sealed class WindowsRecycleBin : ITrashStore
{
    // An id is the drive letter and the contents' name: C$RAB12CD.txt
    private readonly Func<IEnumerable<string>> _drives;
    private readonly string _folder;

    public WindowsRecycleBin() : this(
        () => DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady).Select(d => d.Name),
        OperatingSystem.IsWindows() ? Path.Combine("$Recycle.Bin", CurrentSid()) : "") { }

    internal WindowsRecycleBin(Func<IEnumerable<string>> drives, string folder)
    {
        _drives = drives;
        _folder = folder;
    }

    [SupportedOSPlatform("windows")]
    private static string CurrentSid()
    {
        using var user = WindowsIdentity.GetCurrent();
        return user.User!.Value;
    }

    public IReadOnlyList<TrashedItem> List()
    {
        var items = new List<TrashedItem>();
        if (!OperatingSystem.IsWindows()) return items;
        foreach (var drive in _drives())
        {
            string[] records;
            try { records = Directory.GetFiles(Path.Combine(drive, _folder), "$I*", new EnumerationOptions { AttributesToSkip = 0 }); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }   // no bin there yet
            foreach (var record in records)
                if (Read(drive, string.Concat("$R", Path.GetFileName(record).AsSpan(2))) is { } item) items.Add(item);
        }
        return items;
    }

    public TrashedItem? Find(string id) => Locate(id) is { } at ? Read(at.Drive, at.Name) : null;

    private (string Drive, string Name)? Locate(string id)
    {
        if (!OperatingSystem.IsWindows() || id.Length < 4 || !char.IsAsciiLetter(id[0]) || id[1] != '$' || id[2] != 'R' ||
            id.IndexOfAny(['/', '\\', ':']) >= 0) return null;
        return _drives().FirstOrDefault(d => char.ToUpperInvariant(d[0]) == char.ToUpperInvariant(id[0])) is { } drive
            ? (drive, id[1..]) : null;
    }

    private TrashedItem? Read(string drive, string name)
    {
        var native = Path.Combine(drive, _folder, name);
        if (!File.Exists(native) && !Directory.Exists(native)) return null;
        try
        {
            return ParseRecord(File.ReadAllBytes(RecordOf(native))) is var (path, deleted)
                ? new TrashedItem(char.ToUpperInvariant(drive[0]) + name, native, path, deleted) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string RecordOf(string native) =>
        Path.Combine(Path.GetDirectoryName(native)!, string.Concat("$I", Path.GetFileName(native).AsSpan(2)));

    /// <summary>Reads an <c>$I</c> record: version, size and deletion time (8 bytes each), then the path.
    /// Version 1 (up to Windows 8.1) pads it to 260 characters; version 2 puts its length first.</summary>
    internal static (string Path, DateTimeOffset Deleted)? ParseRecord(ReadOnlySpan<byte> data)
    {
        if (data.Length < 28) return null;
        var version = BitConverter.ToInt64(data);
        int start = version == 1 ? 24 : version == 2 ? 28 : -1;
        if (start < 0) return null;
        var path = Encoding.Unicode.GetString(data[start..]);
        if (path.IndexOf('\0') is >= 0 and var end) path = path[..end];
        long time = BitConverter.ToInt64(data[16..]);
        if (path.Length == 0 || time < 0 || time > DateTime.MaxValue.ToFileTimeUtc()) return null;
        return (path, DateTimeOffset.FromFileTime(time));
    }

    public void Delete(TrashedItem item)
    {
        PermanentDelete.Run(item.NativePath);
        Forget(item.Id);
    }

    public void Forget(string id)
    {
        if (Locate(id) is not { } at) return;
        var native = Path.Combine(at.Drive, _folder, at.Name);
        if (File.Exists(native) || Directory.Exists(native)) return;
        File.Delete(RecordOf(native));
        if (OperatingSystem.IsWindows()) _ = SHUpdateRecycleBinIcon();
    }

    public Task<TrashedItem> AddAsync(string path, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ct.ThrowIfCancellationRequested();
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var done = new TaskCompletionSource<TrashedItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A thread of its own instead of the shared shell thread: that one gives up after 30 s, and the
        // shell may need longer to add up the size of a huge folder.
        var worker = new Thread(() =>
        {
            try { done.SetResult(RecycleWithRetry(path)); }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = true, Name = "Bevel.Recycle" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return done.Task;
    }

    /// <summary>A virus scanner or the search index often holds a new file open for a moment.</summary>
    [SupportedOSPlatform("windows")]
    private TrashedItem RecycleWithRetry(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return Recycle(path); }
            catch (IOException e) when (attempt < 4 && e.InnerException is COMException) { Thread.Sleep(150 * attempt); }
        }
    }

    [SupportedOSPlatform("windows")]
    private TrashedItem Recycle(string path)
    {
        var name = Path.GetFileName(path);
        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException($"'{name}' no longer exists.");

        var operation = WindowsFileOperations.CreateFileOperation();
        IShellItem? item = null;
        var sink = new RecycleSink();
        try
        {
            operation.SetOperationFlags(FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOFX_RECYCLEONDELETE | FOFX_EARLYFAILURE);
            item = WindowsFileOperations.ShellItem(path);
            var listener = Marshal.GetComInterfaceForObject<RecycleSink, IFileOperationProgressSink>(sink);
            try
            {
                operation.DeleteItem(item, listener);
                try { operation.PerformOperations(); }
                catch (COMException) { /* the sink and the disk say what happened */ }
            }
            finally { Marshal.Release(listener); }
        }
        finally
        {
            WindowsFileOperations.SafeRelease(item);
            WindowsFileOperations.SafeRelease(operation);
        }

        if (sink.Refused)
            throw new IOException($"'{name}' can't go to the Recycle Bin. It may be too large for it, or this drive has none. " +
                "To delete it permanently, press Shift+Delete.");
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException($"'{name}' couldn't be moved to the Recycle Bin. It may be open in another program, " +
                "or you may not have permission to delete it.", new COMException($"The shell answered 0x{sink.Result:X8}.", sink.Result));

        if (sink.Recycled is { } native && Path.GetPathRoot(native) is { } drive && Read(drive, Path.GetFileName(native)) is { } added)
            return added;
        return List().Where(i => string.Equals(i.OriginalPath, path, StringComparison.OrdinalIgnoreCase))
                .MaxBy(i => i.DeletedAt)
            ?? throw new IOException($"'{name}' was deleted, but it isn't in the Recycle Bin.");
    }

    private const uint FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_NOERRORUI = 0x0400;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000, FOFX_EARLYFAILURE = 0x00100000;

    [DllImport("shell32.dll")] private static extern int SHUpdateRecycleBinIcon();
}

/// <summary>Hears about each item just before the shell deletes it. When the bin won't take an item the
/// shell deletes it for good without asking, so this stops it.</summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class RecycleSink : IFileOperationProgressSink
{
    private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x80;
    private const int S_OK = 0, E_ABORT = unchecked((int)0x80004004);
    private const uint SIGDN_FILESYSPATH = 0x80058000;

    public bool Refused { get; private set; }
    public string? Recycled { get; private set; }

    /// <summary>What the shell said about the last item.</summary>
    public int Result { get; private set; }

    public int PreDeleteItem(uint flags, IntPtr item)
    {
        if ((flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) != 0) return S_OK;
        Refused = true;
        return E_ABORT;
    }

    public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created)
    {
        Result = result;
        if (result < 0 || created == IntPtr.Zero || SHGetIDListFromObject(created, out var pidl) < 0) return S_OK;
        try
        {
            if (SHGetNameFromIDList(pidl, SIGDN_FILESYSPATH, out var name) < 0) return S_OK;
            Recycled = Marshal.PtrToStringUni(name);
            Marshal.FreeCoTaskMem(name);
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
        return S_OK;
    }

    public int StartOperations() => S_OK;
    public int FinishOperations(int result) => S_OK;
    public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => S_OK;
    public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) => S_OK;
    public int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => S_OK;
    public int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => S_OK;
    public int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => S_OK;
    public int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => S_OK;
    public int PreNewItem(uint flags, IntPtr folder, IntPtr name) => S_OK;
    public int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created) => S_OK;
    public int UpdateProgress(uint total, uint soFar) => S_OK;
    public int ResetTimer() => S_OK;
    public int PauseTimer() => S_OK;
    public int ResumeTimer() => S_OK;

    [DllImport("shell32.dll")] private static extern int SHGetIDListFromObject(IntPtr item, out IntPtr pidl);
    [DllImport("shell32.dll")] private static extern int SHGetNameFromIDList(IntPtr pidl, uint form, out IntPtr name);
}

// Every slot in vtable order. Strings and items stay raw pointers, because only two are ever read.
[ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOperationProgressSink
{
    [PreserveSig] int StartOperations();
    [PreserveSig] int FinishOperations(int result);
    [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
    [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
    [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
    [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
    [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
    [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created);
    [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
    [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created);
    [PreserveSig] int PreNewItem(uint flags, IntPtr folder, IntPtr name);
    [PreserveSig] int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created);
    [PreserveSig] int UpdateProgress(uint total, uint soFar);
    [PreserveSig] int ResetTimer();
    [PreserveSig] int PauseTimer();
    [PreserveSig] int ResumeTimer();
}
