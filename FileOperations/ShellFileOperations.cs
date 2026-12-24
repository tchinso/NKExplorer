using System.Runtime.InteropServices;

namespace NKExplorer.FileOperations;

/// <summary>Runs Explorer's file operations on a separate STA so its progress dialogs do not block the browser.</summary>
internal static class ShellFileOperations
{
    private const uint AllowUndo = 0x0040;
    private const uint NoConfirmMakeDirectory = 0x0200;
    private const uint RecycleOnDelete = 0x00080000;
    private const uint AddUndoRecord = 0x20000000;
    private static readonly Guid ShellItemId = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");

    public static Task<bool> CopyAsync(IReadOnlyList<string> paths, string destination, bool move, IntPtr owner) =>
        RunAsync(operation => QueueTransfer(operation, paths, destination, move), owner);

    public static Task<bool> DeleteAsync(IReadOnlyList<string> paths, IntPtr owner) =>
        RunAsync(operation =>
        {
            foreach (string path in paths)
            {
                using var item = ShellItem.Create(path);
                Check(operation.DeleteItem(item.Value, IntPtr.Zero));
            }
        }, owner);

    public static Task<bool> RenameAsync(string path, string newName, IntPtr owner) =>
        RunAsync(operation =>
        {
            using var item = ShellItem.Create(path);
            Check(operation.RenameItem(item.Value, newName, IntPtr.Zero));
        }, owner);

    private static void QueueTransfer(IFileOperation operation, IReadOnlyList<string> paths, string destination, bool move)
    {
        using var target = ShellItem.Create(destination);
        foreach (string path in paths)
        {
            using var source = ShellItem.Create(path);
            int result = move
                ? operation.MoveItem(source.Value, target.Value, null, IntPtr.Zero)
                : operation.CopyItem(source.Value, target.Value, null, IntPtr.Zero);
            Check(result);
        }
    }

    private static Task<bool> RunAsync(Action<IFileOperation> queue, IntPtr owner)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            IFileOperation? operation = null;
            try
            {
                operation = (IFileOperation)new FileOperationComObject();
                Check(operation.SetOperationFlags(AllowUndo | NoConfirmMakeDirectory | RecycleOnDelete | AddUndoRecord));
                if (owner != IntPtr.Zero) Check(operation.SetOwnerWindow(owner));
                queue(operation);
                Check(operation.PerformOperations());
                Check(operation.GetAnyOperationsAborted(out bool aborted));
                completion.SetResult(!aborted);
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                if (operation is not null) Marshal.FinalReleaseComObject(operation);
            }
        }) { IsBackground = true, Name = "NKExplorer file operation" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    private sealed class ShellItem : IDisposable
    {
        private ShellItem(IShellItem value) => Value = value;
        public IShellItem Value { get; }

        public static ShellItem Create(string path)
        {
            Guid id = ShellItemId;
            Check(SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out IShellItem item));
            return new ShellItem(item);
        }

        public void Dispose() => Marshal.ReleaseComObject(Value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindingContext, ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
    private class FileOperationComObject { }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    // Method order follows IFileOperation's COM vtable; placeholders are retained for unused methods.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        [PreserveSig] int SetProgressDialog(IntPtr dialog);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int SetOwnerWindow(IntPtr owner);
        [PreserveSig] int ApplyPropertiesToItem(IntPtr item);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, IntPtr sink);
        [PreserveSig] int MoveItems(IntPtr items, IShellItem destination);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, IntPtr sink);
        [PreserveSig] int CopyItems(IntPtr items, IShellItem destination);
        [PreserveSig] int DeleteItem(IShellItem item, IntPtr sink);
        [PreserveSig] int DeleteItems(IntPtr items);
        [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string? template, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
