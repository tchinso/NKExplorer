using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NKExplorer.Core;

/// <summary>NTFS volume metadata derived from FSCTL_GET_NTFS_VOLUME_DATA.</summary>
internal readonly record struct NtfsVolumeInfo(long VolumeSerialNumber, long MftValidDataLength, uint BytesPerFileRecordSegment)
{
    internal bool IsValid =>
        BytesPerFileRecordSegment >= 512 && MftValidDataLength > 0 &&
        VolumeSerialNumber != 0 && MftValidDataLength / BytesPerFileRecordSegment > 0;

    /// <summary>Conservative record-slot estimate; never the number of files.</summary>
    internal long RecordSlots => IsValid ? MftValidDataLength / BytesPerFileRecordSegment : 0;
}

internal enum NtfsIoFailure
{
    None,
    EndOfFile,
    AccessDenied,
    InvalidFunction,
    NotSupported,
    JournalMissing,
    NoProgress,
    InvalidData,
    Other
}

internal readonly record struct NtfsIoResult(bool Success, NtfsIoFailure Failure)
{
    internal static NtfsIoResult Ok => new(true, NtfsIoFailure.None);
    internal static NtfsIoResult End => new(false, NtfsIoFailure.EndOfFile);
    internal static NtfsIoResult Failed(NtfsIoFailure failure) => new(false, failure);
}

[StructLayout(LayoutKind.Sequential)]
internal struct MftEnumDataV0
{
    internal ulong StartFileReferenceNumber;
    internal long LowUsn;
    internal long HighUsn;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NtfsVolumeDataBuffer
{
    internal long VolumeSerialNumber;
    internal long NumberSectors;
    internal long TotalClusters;
    internal long FreeClusters;
    internal long TotalReserved;
    internal uint BytesPerSector;
    internal uint BytesPerCluster;
    internal uint BytesPerFileRecordSegment;
    internal uint ClustersPerFileRecordSegment;
    internal long MftValidDataLength;
    internal long MftStartLcn;
    internal long Mft2StartLcn;
    internal long MftZoneStart;
    internal long MftZoneEnd;
}

/// <summary>Isolates every NTFS volume interop declaration and byte layout.</summary>
internal static class NtfsVolumeNative
{
    internal const uint FsctlGetNtfsVolumeData = 0x00090064; // CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 25, METHOD_BUFFERED, FILE_ANY_ACCESS)
    internal const uint FsctlEnumUsnData = 0x000900B3;       // CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 44, METHOD_NEITHER, FILE_ANY_ACCESS)
    internal const uint FsctlQueryFileLayout = 0x00090277;   // CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 157, METHOD_NEITHER, FILE_ANY_ACCESS)

    internal const uint QueryFileLayoutRestart = 0x00000001;
    internal const uint QueryFileLayoutIncludeNames = 0x00000002;
    internal const uint QueryFileLayoutIncludeStreams = 0x00000004;
    internal const uint QueryFileLayoutIncludeExtraInfo = 0x00000010;
    internal const uint QueryFileLayoutIncludeStreamsWithNoClusters = 0x00000020;
    internal const int LayoutInputBytes = 32;

    internal const uint FileLayoutNamePrimary = 0x00000001;
    internal const uint FileLayoutNameDos = 0x00000002;
    internal const uint FileAttributeReparsePoint = 0x00000400;
    internal const uint DataAttributeTypeCode = 0x80;
    internal const int StreamLayoutEntryResident = 0x04;
    internal const int StreamLayoutEntryNoClusters = 0x08;

    internal const int ErrorHandleEof = 38;
    internal const int ErrorNotSupported = 50;
    internal const int ErrorInvalidParameter = 87;
    internal const int ErrorJournalNotActive = 1179;

    internal const uint GenericRead = 0x80000000;
    internal const uint FileListDirectory = 0x00000001;
    internal const uint FileReadAttributes = 0x00000080;
    internal const uint FileShareAll = 0x00000007;
    internal const uint OpenExisting = 3;
    internal const uint FileFlagBackupSemantics = 0x02000000;

    internal const uint DriveFixed = 3;
    internal const uint FileIdInfoClass = 18;

    internal static bool IsExpectedCapabilityFailure(int error) =>
        error is 1 or 5 or 6 or 50 or 87 or ErrorJournalNotActive;

    internal static NtfsIoFailure Classify(int error) => error switch
    {
        ErrorHandleEof => NtfsIoFailure.EndOfFile,
        1 => NtfsIoFailure.InvalidFunction,
        5 => NtfsIoFailure.AccessDenied,
        ErrorNotSupported => NtfsIoFailure.NotSupported,
        ErrorJournalNotActive => NtfsIoFailure.JournalMissing,
        6 or ErrorInvalidParameter => NtfsIoFailure.InvalidData,
        _ => NtfsIoFailure.Other
    };

    internal static string? ResolveLocalFixedNtfsVolume(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        // UNC and device paths do not identify a local fixed volume.
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return null;

        var mount = new StringBuilder(1024);
        if (!GetVolumePathNameW(path, mount, mount.Capacity)) return null;
        string mountPoint = mount.ToString();
        if (mountPoint.Length < 2 || mountPoint[1] != ':' || mountPoint.Length > 3) return null;
        if (GetDriveTypeW(mountPoint) != DriveFixed) return null;

        var fileSystem = new StringBuilder(16);
        if (!GetVolumeInformationW(mountPoint, null, 0, out _, out _, out _, fileSystem, fileSystem.Capacity))
            return null;
        if (!string.Equals(fileSystem.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase)) return null;

        var volumeName = new StringBuilder(1024);
        if (!GetVolumeNameForVolumeMountPointW(mountPoint, volumeName, volumeName.Capacity)) return null;
        string volume = volumeName.ToString();
        if (volume.Length == 0) return null;
        return volume;
    }

    internal static SafeFileHandle OpenVolume(string volumeName)
    {
        string device = volumeName.TrimEnd('\\');
        return CreateFileW(device, 0, FileShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
    }

    internal static SafeFileHandle OpenDirectoryForListing(string path) =>
        CreateFileW(path, FileListDirectory, FileShareAll, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics, IntPtr.Zero);

    internal static SafeFileHandle OpenForIdentity(string path) =>
        CreateFileW(path, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics, IntPtr.Zero);

    internal static bool TryGetVolumeInfo(SafeFileHandle volume, out NtfsVolumeInfo info)
    {
        info = default;
        int size = Marshal.SizeOf<NtfsVolumeDataBuffer>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(volume, FsctlGetNtfsVolumeData, IntPtr.Zero, 0, buffer, size, out int returned, IntPtr.Zero))
                return false;
            if (returned < size) return false;
            var raw = Marshal.PtrToStructure<NtfsVolumeDataBuffer>(buffer);
            info = new NtfsVolumeInfo(raw.VolumeSerialNumber, raw.MftValidDataLength, raw.BytesPerFileRecordSegment);
            return info.IsValid;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Resolves the volume serial and 64-bit file reference of an opened path.</summary>
    internal static bool TryGetFileIdentity(SafeFileHandle file, out long volumeSerial, out ulong fileReference)
    {
        volumeSerial = 0;
        fileReference = 0;
        IntPtr buffer = Marshal.AllocHGlobal(24);
        try
        {
            if (!GetFileInformationByHandleEx(file, FileIdInfoClass, buffer, 24)) return false;
            volumeSerial = Marshal.ReadInt64(buffer, 0);
            fileReference = unchecked((ulong)Marshal.ReadInt64(buffer, 8));
            return fileReference != 0;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static string FinalDosPath(SafeFileHandle file)
    {
        var builder = new StringBuilder(1024);
        uint length = GetFinalPathNameByHandleW(file, builder, builder.Capacity, 0);
        if (length == 0 || length >= builder.Capacity) return string.Empty;
        return builder.ToString();
    }

    internal static bool TryReadUsnBatch(SafeFileHandle volume, ref MftEnumDataV0 input, byte[] buffer,
        out int returned, out int error)
    {
        returned = 0;
        bool ok = DeviceIoControl(volume, FsctlEnumUsnData, ref input, Marshal.SizeOf<MftEnumDataV0>(),
            buffer, buffer.Length, out returned, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    internal static bool TryReadLayoutBatch(SafeFileHandle volume, bool restart, IntPtr input, IntPtr output,
        int outputBytes, out int returned, out int error)
    {
        Marshal.WriteInt32(input, 0, 0); // NumberOfPairs
        Marshal.WriteInt32(input, 4, (int)LayoutFlags(restart));
        Marshal.WriteInt32(input, 8, 0); // FilterType none
        Marshal.WriteInt32(input, 12, 0); // Reserved
        for (int offset = 16; offset < LayoutInputBytes; offset += 4) Marshal.WriteInt32(input, offset, 0);
        bool ok = DeviceIoControl(volume, FsctlQueryFileLayout, input, (int)LayoutInputBytes, output, outputBytes, out returned, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    internal static uint LayoutFlags(bool restart) =>
        QueryFileLayoutIncludeNames | QueryFileLayoutIncludeStreams |
        QueryFileLayoutIncludeStreamsWithNoClusters | QueryFileLayoutIncludeExtraInfo |
        (restart ? QueryFileLayoutRestart : 0);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref MftEnumDataV0 input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumePathNameW(string path, StringBuilder volumePathName, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern uint GetDriveTypeW(string rootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumeInformationW(string rootPathName, StringBuilder? volumeName, int volumeNameSize,
        out uint serialNumber, out uint maximumComponentLength, out uint fileSystemFlags, StringBuilder fileSystemName,
        int fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandleEx(SafeFileHandle file, uint infoClass, IntPtr buffer, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, int length, uint flags);
}
