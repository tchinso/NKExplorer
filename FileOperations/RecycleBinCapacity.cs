using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace NKExplorer.FileOperations;

/// <summary>Checks configured recycle-bin limits before Windows evicts older items to make room.</summary>
internal static class RecycleBinCapacity
{
    internal static bool WouldExceedLimit(string path)
    {
        try
        {
            var root = new StringBuilder(32768);
            var volume = new StringBuilder(128);
            if (!GetVolumePathName(path, root, root.Capacity) ||
                !GetVolumeNameForVolumeMountPoint(root.ToString(), volume, volume.Capacity)) return false;
            string name = volume.ToString();
            int begin = name.IndexOf('{'), end = name.IndexOf('}');
            if (begin < 0 || end <= begin) return false;
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + name[begin..(end + 1)]);
            if (key is null) return false;
            if (Convert.ToInt32(key.GetValue("NukeOnDelete", 0)) != 0) return true;
            if (key.GetValue("MaxCapacity") is not int megabytes || megabytes <= 0) return false;
            long capacity = (long)megabytes * 1024 * 1024;
            var info = new RecycleBinInfo { Size = (uint)Marshal.SizeOf<RecycleBinInfo>() };
            if (SHQueryRecycleBin(root.ToString(), ref info) < 0) return false;
            if (info.Used >= capacity) return true;
            long remaining = capacity - info.Used;
            return IsLargerThan(path, remaining);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
                                          NotSupportedException or System.Security.SecurityException or OverflowException)
        {
            // Keep the Shell's own recycling check and permanent-delete warning
            // when a filesystem cannot supply an estimate.
            return false;
        }
    }

    private static bool IsLargerThan(string path, long remaining)
    {
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count > 0)
        {
            string item = pending.Pop();
            FileAttributes attributes = File.GetAttributes(item);
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (string child in Directory.EnumerateFileSystemEntries(item)) pending.Push(child);
            }
            else
            {
                long length = new FileInfo(item).Length;
                if (length > remaining) return true;
                remaining -= length;
            }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        public uint Size;
        public long Used;
        public long ItemCount;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, StringBuilder volumePath, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volume, int length);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string root, ref RecycleBinInfo info);
}
