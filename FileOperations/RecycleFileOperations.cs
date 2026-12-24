using System.Runtime.InteropServices;
using System.Text;

namespace NKExplorer.FileOperations;

/// <summary>Recycles individual items and remembers the exact Shell item created in the bin.</summary>
internal static class RecycleFileOperations
{
    private const uint AllowUndo = 0x0040;
    private const uint NoConfirmation = 0x0010;
    private const uint NoConfirmMakeDirectory = 0x0200;
    private const uint WantNukeWarning = 0x4000;
    private const uint RecycleOnDelete = 0x00080000;
    private const uint AddUndoRecord = 0x20000000;
    private const uint RecycleIfPossible = 0x80;
    private const int Abort = unchecked((int)0x80004004);
    private static readonly Guid ShellItemId = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    internal sealed record Token(byte[] ItemIdList, string? RecycledPath = null)
    {
        // Some shell items have no filesystem path; keep the existing best-effort
        // behavior for those instead of incorrectly hiding a valid restore.
        internal bool IsAvailable => RecycledPath is null || File.Exists(RecycledPath) || Directory.Exists(RecycledPath);
    }
    internal sealed record DeleteResult(bool Deleted, bool NeedsConfirmation, Token? RecycledItem);

    /// <summary>
    /// Refuses permanent deletion in the Shell callback, even when Explorer would otherwise
    /// silently delete an item that is too large or is on a volume without a recycle bin.
    /// </summary>
    internal static Task<DeleteResult> RecycleAsync(string path, IntPtr owner) => OnSta(() =>
    {
        if (RecycleBinCapacity.WouldExceedLimit(path)) return new DeleteResult(false, true, null);
        using var source = ShellItem.FromPath(path);
        var sink = new ProgressSink(recycleOnly: true);
        IFileOperation? operation = null;
        try
        {
            // The Shell's warning is an extra safeguard if a volume reports it can
            // recycle but a particular item cannot actually be placed in the bin.
            operation = CreateOperation(AllowUndo | NoConfirmation | NoConfirmMakeDirectory | WantNukeWarning | RecycleOnDelete | AddUndoRecord, owner);
            Check(operation.Advise(sink, out uint cookie));
            try
            {
                Check(operation.DeleteItem(source.Value, IntPtr.Zero));
                int result = operation.PerformOperations();
                if (sink.Refused) return new DeleteResult(false, true, null);
                if (result == Abort || result == unchecked((int)0x80270000)) return new DeleteResult(false, false, null);
                Check(result);
                Check(sink.Result);
                Check(operation.GetAnyOperationsAborted(out bool aborted));
                return new DeleteResult(!aborted && sink.Completed, false, sink.CreatedItem);
            }
            finally { operation.Unadvise(cookie); }
        }
        finally { if (operation is not null) Marshal.FinalReleaseComObject(operation); }
    });

    /// <summary>Used only after the user has explicitly confirmed the irreversible operation.</summary>
    internal static Task<bool> DeletePermanentlyAsync(string path, IntPtr owner) => OnSta(() =>
    {
        using var source = ShellItem.FromPath(path);
        var sink = new ProgressSink(recycleOnly: false);
        IFileOperation? operation = null;
        try
        {
            operation = CreateOperation(NoConfirmation | NoConfirmMakeDirectory, owner);
            Check(operation.Advise(sink, out uint cookie));
            try
            {
                Check(operation.DeleteItem(source.Value, IntPtr.Zero));
                Check(operation.PerformOperations());
                Check(sink.Result);
                Check(operation.GetAnyOperationsAborted(out bool aborted));
                return !aborted && sink.Completed;
            }
            finally { operation.Unadvise(cookie); }
        }
        finally { if (operation is not null) Marshal.FinalReleaseComObject(operation); }
    });

    /// <summary>Moves the exact recycled Shell item back to its original parent, never replacing a live item.</summary>
    internal static Task<bool> RestoreAsync(Token token, string originalPath, IntPtr owner) => OnSta(() =>
    {
        if (File.Exists(originalPath) || Directory.Exists(originalPath))
            throw new IOException("같은 이름의 항목이 이미 있습니다.");
        string parent = Path.GetDirectoryName(originalPath) ?? throw new IOException("원래 폴더를 찾을 수 없습니다.");
        using var source = ShellItem.FromIdList(token.ItemIdList);
        using var destination = ShellItem.FromPath(parent);
        var sink = new ProgressSink(recycleOnly: false);
        IFileOperation? operation = null;
        try
        {
            operation = CreateOperation(NoConfirmMakeDirectory, owner);
            Check(operation.Advise(sink, out uint cookie));
            try
            {
                Check(operation.MoveItem(source.Value, destination.Value, Path.GetFileName(originalPath), IntPtr.Zero));
                Check(operation.PerformOperations());
                Check(sink.Result);
                Check(operation.GetAnyOperationsAborted(out bool aborted));
                return !aborted && sink.Completed && (File.Exists(originalPath) || Directory.Exists(originalPath));
            }
            finally { operation.Unadvise(cookie); }
        }
        finally { if (operation is not null) Marshal.FinalReleaseComObject(operation); }
    });

    private static IFileOperation CreateOperation(uint flags, IntPtr owner)
    {
        var operation = (IFileOperation)new FileOperationComObject();
        try
        {
            Check(operation.SetOperationFlags(flags));
            if (owner != IntPtr.Zero) Check(operation.SetOwnerWindow(owner));
            return operation;
        }
        catch { Marshal.FinalReleaseComObject(operation); throw; }
    }

    private static Task<T> OnSta<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception exception) { completion.SetException(exception); }
        }) { IsBackground = true, Name = "NKExplorer recycle operation" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    /// <summary>Captures a shell item's identity and its physical path when available.</summary>
    internal static Token? TokenFromPidl(IntPtr pidl)
    {
        if (pidl == IntPtr.Zero) return null;
        int size = checked((int)ILGetSize(pidl));
        if (size <= 0) return null;
        var bytes = new byte[size];
        Marshal.Copy(pidl, bytes, 0, size);
        var path = new StringBuilder(32768);
        string? recycledPath = SHGetPathFromIDListEx(pidl, path, (uint)path.Capacity, 0)
            ? path.ToString() : null;
        return new Token(bytes, string.IsNullOrWhiteSpace(recycledPath) ? null : recycledPath);
    }

    private sealed class ShellItem : IDisposable
    {
        private ShellItem(IShellItem value) => Value = value;
        public IShellItem Value { get; }

        public static ShellItem FromPath(string path)
        {
            Guid id = ShellItemId;
            Check(SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out IShellItem item));
            return new ShellItem(item);
        }

        public static ShellItem FromIdList(byte[] bytes)
        {
            IntPtr pidl = Marshal.AllocCoTaskMem(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, pidl, bytes.Length);
                Guid id = ShellItemId;
                Check(SHCreateItemFromIDList(pidl, ref id, out IShellItem item));
                return new ShellItem(item);
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
        }

        public void Dispose() => Marshal.ReleaseComObject(Value);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ProgressSink(bool recycleOnly) : IFileOperationProgressSink
    {
        internal bool Refused { get; private set; }
        internal bool Completed { get; private set; }
        internal int Result { get; private set; }
        internal Token? CreatedItem { get; private set; }

        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => 0;
        public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) => 0;
        // Never accept a Shell conflict decision that would replace an existing item.
        public int PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => (flags & 0x02) == 0 ? 0 : Abort;
        public int PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created)
        { Result = result; Completed = result >= 0; return 0; }
        public int PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) => 0;
        public int PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IntPtr created) => 0;
        public int PreDeleteItem(uint flags, IntPtr item)
        {
            if (!recycleOnly || (flags & RecycleIfPossible) != 0) return 0;
            Refused = true;
            return Abort;
        }
        public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created)
        {
            Result = result;
            Completed = result >= 0;
            if (!Completed || created == IntPtr.Zero) return 0;
            if (SHGetIDListFromObject(created, out IntPtr pidl) < 0 || pidl == IntPtr.Zero) return 0;
            try
            {
                CreatedItem = TokenFromPidl(pidl);
            }
            finally { Marshal.FreeCoTaskMem(pidl); }
            return 0;
        }
        public int PreNewItem(uint flags, IntPtr folder, IntPtr name) => 0;
        public int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr templateName, uint attributes, int result, IntPtr created) => 0;
        public int UpdateProgress(uint total, uint completed) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id, out IShellItem item);
    [DllImport("shell32.dll")]
    private static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid id, out IShellItem item);
    [DllImport("shell32.dll")]
    private static extern int SHGetIDListFromObject(IntPtr item, out IntPtr pidl);
    [DllImport("shell32.dll")]
    private static extern uint ILGetSize(IntPtr pidl);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(IntPtr pidl, StringBuilder path, uint count, uint flags);

    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
    private class FileOperationComObject { }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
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
        [PreserveSig] int PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr templateName, uint attributes, int result, IntPtr created);
        [PreserveSig] int UpdateProgress(uint total, uint completed);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise([MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage(IntPtr message);
        [PreserveSig] int SetProgressDialog(IntPtr dialog);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int SetOwnerWindow(IntPtr owner);
        [PreserveSig] int ApplyPropertiesToItem(IntPtr item);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
        [PreserveSig] int RenameItem(IntPtr item, IntPtr name, IntPtr sink);
        [PreserveSig] int RenameItems(IntPtr items, IntPtr name);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, IntPtr sink);
        [PreserveSig] int MoveItems(IntPtr items, IntPtr destination);
        [PreserveSig] int CopyItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
        [PreserveSig] int CopyItems(IntPtr items, IntPtr destination);
        [PreserveSig] int DeleteItem(IShellItem item, IntPtr sink);
        [PreserveSig] int DeleteItems(IntPtr items);
        [PreserveSig] int NewItem(IntPtr destination, uint attributes, IntPtr name, IntPtr templateName, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
