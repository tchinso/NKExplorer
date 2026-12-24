using System.Runtime.InteropServices;

namespace NKExplorer.Media;

/// <summary>Available image/video dimensions and audio/video running time.</summary>
public sealed record MediaMetadata(int? Width, int? Height, TimeSpan? Duration);

/// <summary>
/// Reads Windows Shell properties without decoding media on the UI thread.
/// Availability depends on the property's installed Windows handler or codec.
/// </summary>
public sealed class MediaMetadataReader
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".arw", ".avif", ".bmp", ".cr2", ".cr3", ".dib", ".dng", ".gif", ".heic", ".heif",
        ".ico", ".jfif", ".jpe", ".jpeg", ".jpg", ".jxl", ".nef", ".orf", ".png", ".psd",
        ".raf", ".raw", ".rw2", ".svg", ".tga", ".tif", ".tiff", ".webp"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3g2", ".3gp", ".asf", ".avi", ".flv", ".m2ts", ".m2v", ".m4v", ".mkv", ".mov",
        ".mp4", ".mpe", ".mpeg", ".mpg", ".mts", ".ogv", ".ts", ".vob", ".webm", ".wmv"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".aac", ".aif", ".aiff", ".ape", ".flac", ".m4a", ".mp3", ".ogg", ".opus", ".wav", ".wma"
    };

    // Slow local, remote, and third-party property handlers all share this limit.
    private static readonly SemaphoreSlim BackgroundLimit = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    private static readonly PropertyKey ImageWidth = new("6444048F-4C8B-11D1-8B70-080036B11A03", 3);
    private static readonly PropertyKey ImageHeight = new("6444048F-4C8B-11D1-8B70-080036B11A03", 4);
    private static readonly PropertyKey VideoWidth = new("64440491-4C8B-11D1-8B70-080036B11A03", 3);
    private static readonly PropertyKey VideoHeight = new("64440491-4C8B-11D1-8B70-080036B11A03", 4);
    private static readonly PropertyKey MediaDuration = new("64440490-4C8B-11D1-8B70-080036B11A03", 3);
    private static readonly Guid PropertyStoreId = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

    public static bool IsSupported(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string extension = Path.GetExtension(path);
        return ImageExtensions.Contains(extension) || VideoExtensions.Contains(extension) || AudioExtensions.Contains(extension);
    }

    public async Task<MediaMetadata?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSupported(path))
            return null;

        await BackgroundLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<MediaMetadata?> worker;
        try
        {
            worker = Task.Run(() => ReadOnWorker(path, cancellationToken), CancellationToken.None);
        }
        catch
        {
            BackgroundLimit.Release();
            throw;
        }

        // A Shell extension may be in a non-cancellable native call. Keep the
        // slot occupied until it actually returns even if the caller cancels.
        _ = worker.ContinueWith(static completed =>
        {
            _ = completed.Exception;
            BackgroundLimit.Release();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        MediaMetadata? result = await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static MediaMetadata? ReadOnWorker(string path, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return null;

        // Thread-pool threads run in the MTA, but initialize COM explicitly so
        // each property store is created and released in the same apartment.
        int initializeResult = CoInitializeEx(IntPtr.Zero, 0);
        bool uninitialize = initializeResult >= 0;
        const int changedApartment = unchecked((int)0x80010106);
        if (initializeResult < 0 && initializeResult != changedApartment)
            return null;

        IPropertyStore? store = null;
        try
        {
            Guid interfaceId = PropertyStoreId;
            int result = SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, ref interfaceId, out store);
            if (result < 0 || store is null || cancellationToken.IsCancellationRequested)
                return null;

            string extension = Path.GetExtension(path);
            bool image = ImageExtensions.Contains(extension);
            bool video = VideoExtensions.Contains(extension);
            int? width = null;
            int? height = null;
            TimeSpan? duration = null;

            if (image || video)
            {
                width = ToDimension(ReadUnsigned(store, image ? ImageWidth : VideoWidth));
                if (!cancellationToken.IsCancellationRequested)
                    height = ToDimension(ReadUnsigned(store, image ? ImageHeight : VideoHeight));
            }

            if (!image && !cancellationToken.IsCancellationRequested)
            {
                // System.Media.Duration uses 100 ns units, identical to TimeSpan ticks.
                ulong? ticks = ReadUnsigned(store, MediaDuration);
                if (ticks is { } durationTicks && durationTicks <= long.MaxValue)
                    duration = TimeSpan.FromTicks((long)durationTicks);
            }

            return width is null && height is null && duration is null
                ? null
                : new MediaMetadata(width, height, duration);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          ExternalException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // Shell handlers and codecs can reject an individual file or path.
            return null;
        }
        finally
        {
            try
            {
                if (store is not null)
                    Marshal.ReleaseComObject(store);
            }
            finally
            {
                if (uninitialize)
                    CoUninitialize();
            }
        }
    }

    private static int? ToDimension(ulong? value) => value is > 0 and <= int.MaxValue ? (int)value.Value : null;

    private static ulong? ReadUnsigned(IPropertyStore store, PropertyKey key)
    {
        PropVariant value = default;
        try
        {
            if (store.GetValue(ref key, out value) < 0)
                return null;

            return value.Type switch
            {
                17 => value.Byte,
                18 => value.UInt16,
                19 or 23 => value.UInt32,
                21 => value.UInt64,
                3 or 22 when value.Int32 >= 0 => (ulong)value.Int32,
                20 when value.Int64 >= 0 => (ulong)value.Int64,
                _ => null
            };
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey
    {
        private readonly Guid formatId;
        private readonly uint propertyId;

        public PropertyKey(string formatId, uint propertyId)
        {
            this.formatId = new Guid(formatId);
            this.propertyId = propertyId;
        }
    }

    // PROPVARIANT contains a union starting at byte 8; its largest x64 form is 24 bytes.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public byte Byte;
        [FieldOffset(8)] public ushort UInt16;
        [FieldOffset(8)] public int Int32;
        [FieldOffset(8)] public uint UInt32;
        [FieldOffset(8)] public long Int64;
        [FieldOffset(8)] public ulong UInt64;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string path, IntPtr bindContext, uint flags, ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint concurrencyModel);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int PropVariantClear(ref PropVariant value);
}
