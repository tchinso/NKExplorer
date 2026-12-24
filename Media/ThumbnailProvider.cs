using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NKExplorer.Media;

/// <summary>
/// Extracts real Windows shell thumbnails on background MTA threads. The caller
/// owns each returned bitmap; the shell's on-disk thumbnail cache is reused.
/// </summary>
public sealed class ThumbnailProvider
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".dib", ".gif", ".tif", ".tiff",
        ".webp", ".avif", ".heic", ".heif", ".ico", ".svg", ".jxl", ".psd", ".tga",
        ".raw", ".dng", ".nef", ".cr2", ".cr3", ".arw", ".raf", ".orf", ".rw2",
        ".mp4", ".m4v", ".mov", ".avi", ".mkv", ".webm", ".wmv", ".asf", ".mpg",
        ".mpeg", ".mpe", ".m2v", ".m2ts", ".mts", ".ts", ".3gp", ".3g2", ".flv", ".vob", ".ogv"
    };

    // Shell codecs can be CPU- and memory-intensive or block on network files.
    // A shared bound applies across all instances and all open tabs.
    private static readonly SemaphoreSlim ExtractionSlots = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    private const int MaximumSize = 2048;

    public static bool IsSupported(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return SupportedExtensions.Contains(Path.GetExtension(path));
    }

    /// <summary>
    /// Returns an owned bitmap, or null when Windows has no thumbnail handler
    /// or cannot decode the file. Cancellation throws OperationCanceledException.
    /// An already-running shell handler cannot itself be interrupted.
    /// </summary>
    public async Task<Bitmap?> GetAsync(string path, int size, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsSupported(path) || size is <= 0 or > MaximumSize) return null;
        ThumbnailPixels? pixels = await RunBoundedAsync(
            () => ExtractPixels(path, size, NativeMethods.ThumbnailOnly, cancellationToken), cancellationToken).ConfigureAwait(false);
        return pixels is null ? null : ToBitmap(pixels);
    }

    /// <summary>
    /// Extracts top-down BGRA pixels for direct Avalonia bitmap creation. The
    /// caller owns the returned array; no GDI+ bitmap or PNG encoding occurs.
    /// </summary>
    internal async Task<ThumbnailPixels?> GetPixelsAsync(string path, int size, bool thumbnail,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || size is <= 0 or > MaximumSize) return null;
        if (thumbnail && !IsSupported(path)) return null;
        return await RunBoundedAsync(() => ExtractPixels(path, size,
            thumbnail ? NativeMethods.ThumbnailOnly : NativeMethods.IconOnly, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the shell's own icon for a file, folder, executable, shortcut or
    /// associated document, or null when Windows cannot supply one. The caller
    /// owns the bitmap. Cancellation throws OperationCanceledException.
    /// </summary>
    public async Task<Bitmap?> GetIconAsync(string path, int size, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || size is <= 0 or > MaximumSize) return null;
        ThumbnailPixels? pixels = await RunBoundedAsync(
            () => ExtractPixels(path, size, NativeMethods.IconOnly, cancellationToken), cancellationToken).ConfigureAwait(false);
        return pixels is null ? null : ToBitmap(pixels);
    }

    private static async Task<T?> RunBoundedAsync<T>(Func<T?> extract, CancellationToken cancellationToken) where T : class
    {
        await ExtractionSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task<T?> work;
        try
        {
            // Do not pass the token to Task.Run: once a slot is acquired the
            // delegate must run to completion so resource cleanup stays local.
            work = Task.Run(extract);
        }
        catch
        {
            ExtractionSlots.Release();
            throw;
        }

        try
        {
            return await work.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation stops waiting immediately, but a shell extension
            // may still be running. Dispose a late result with no UI owner.
            if (typeof(IDisposable).IsAssignableFrom(typeof(T)))
            {
                _ = work.ContinueWith(static task =>
                {
                    if (task.Status == TaskStatus.RanToCompletion) (task.Result as IDisposable)?.Dispose();
                    else _ = task.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            throw;
        }
        finally
        {
            // The limit must describe real extractions, not waiting callers.
            _ = work.ContinueWith(static _ => ExtractionSlots.Release(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static ThumbnailPixels? ExtractPixels(string path, int size, uint flags, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int initialized = NativeMethods.CoInitializeEx(IntPtr.Zero, 0); // COINIT_MULTITHREADED
        if (initialized < 0 && initialized != NativeMethods.ChangedApartmentMode) return null;
        IntPtr imageFactoryPointer = IntPtr.Zero;
        IntPtr bitmapHandle = IntPtr.Zero;
        NativeMethods.IShellItemImageFactory? imageFactory = null;
        try
        {
            Guid interfaceId = typeof(NativeMethods.IShellItemImageFactory).GUID;
            int result = NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, in interfaceId, out imageFactoryPointer);
            if (result < 0 || imageFactoryPointer == IntPtr.Zero) return null;

            imageFactory = (NativeMethods.IShellItemImageFactory)Marshal.GetObjectForIUnknown(imageFactoryPointer);
            result = imageFactory.GetImage(new NativeMethods.Size(size, size), flags, out bitmapHandle);
            if (result < 0 || bitmapHandle == IntPtr.Zero) return null;

            cancellationToken.ThrowIfCancellationRequested();
            ThumbnailPixels? pixels = CopyBitmapPixels(bitmapHandle);
            if (cancellationToken.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            return pixels;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is ExternalException or IOException or
            UnauthorizedAccessException or ArgumentException or NotSupportedException or OutOfMemoryException)
        {
            return null;
        }
        finally
        {
            if (bitmapHandle != IntPtr.Zero) NativeMethods.DeleteObject(bitmapHandle);
            if (imageFactory is not null) Marshal.ReleaseComObject(imageFactory);
            if (imageFactoryPointer != IntPtr.Zero) Marshal.Release(imageFactoryPointer);
            if (initialized >= 0) NativeMethods.CoUninitialize();
        }
    }

    // Image.FromHbitmap drops the alpha channel. Copy a top-down BGRA DIB
    // instead so transparent image thumbnails keep their transparency.
    internal static ThumbnailPixels? CopyBitmapPixels(IntPtr bitmapHandle)
    {
        if (NativeMethods.GetObject(bitmapHandle, Marshal.SizeOf<NativeMethods.NativeBitmap>(), out var source) == 0 ||
            source.Width <= 0 || source.Height <= 0 || source.Width > MaximumSize * 2 || source.Height > MaximumSize * 2)
            return null;

        int rowBytes = checked(source.Width * 4);
        byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(rowBytes * source.Height));
        var bitmapInfo = new NativeMethods.BitmapInfo
        {
            Header = new NativeMethods.BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
                Width = source.Width,
                Height = -source.Height, // request a top-down image
                Planes = 1,
                BitsPerPixel = 32
            }
        };
        IntPtr deviceContext = NativeMethods.GetDC(IntPtr.Zero);
        if (deviceContext == IntPtr.Zero) return null;
        try
        {
            if (NativeMethods.GetDIBits(deviceContext, bitmapHandle, 0, (uint)source.Height,
                pixels, ref bitmapInfo, 0) != source.Height) return null;
        }
        finally { NativeMethods.ReleaseDC(IntPtr.Zero, deviceContext); }

        AnalyzeAndFixAlpha(pixels, source.BitsPerPixel, out bool premultiplied);
        return new ThumbnailPixels(pixels, source.Width, source.Height, premultiplied);
    }

    /// <summary>Classifies alpha once per pixel and repairs legacy RGB-only alpha bytes.</summary>
    internal static void AnalyzeAndFixAlpha(byte[] pixels, int bitsPerPixel, out bool premultiplied)
    {
        bool hasAlpha = false;
        bool hasColor = false;
        bool straightAlpha = false;
        for (int index = 0; index < pixels.Length; index += 4)
        {
            byte alpha = pixels[index + 3];
            hasAlpha |= alpha != 0;
            hasColor |= (pixels[index] | pixels[index + 1] | pixels[index + 2]) != 0;
            if (alpha is > 0 and < 255 &&
                (pixels[index] > alpha || pixels[index + 1] > alpha || pixels[index + 2] > alpha))
                straightAlpha = true;
        }
        // Legacy RGB-only HBITMAPs often leave the unused alpha bytes at zero.
        // A completely zero image is kept transparent rather than fabricated.
        if (!hasAlpha && (hasColor || bitsPerPixel < 32))
        {
            for (int index = 3; index < pixels.Length; index += 4) pixels[index] = 255;
        }
        premultiplied = !straightAlpha;
    }

    private static Bitmap? ToBitmap(ThumbnailPixels pixels)
    {
        PixelFormat format = pixels.Premultiplied ? PixelFormat.Format32bppPArgb : PixelFormat.Format32bppArgb;
        int rowBytes = checked(pixels.Width * 4);
        var result = new Bitmap(pixels.Width, pixels.Height, format);
        try
        {
            BitmapData locked = result.LockBits(new Rectangle(0, 0, pixels.Width, pixels.Height), ImageLockMode.WriteOnly, format);
            try
            {
                if (locked.Stride == rowBytes)
                    Marshal.Copy(pixels.Pixels, 0, locked.Scan0, pixels.Pixels.Length);
                else
                    for (int y = 0; y < pixels.Height; y++)
                        Marshal.Copy(pixels.Pixels, y * rowBytes, IntPtr.Add(locked.Scan0, y * locked.Stride), rowBytes);
            }
            finally { result.UnlockBits(locked); }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static class NativeMethods
    {
        internal const uint ThumbnailOnly = 0x8;
        internal const uint IconOnly = 0x4;
        internal const int ChangedApartmentMode = unchecked((int)0x80010106);

        [DllImport("ole32.dll", ExactSpelling = true)]
        internal static extern int CoInitializeEx(IntPtr reserved, uint flags);

        [DllImport("ole32.dll", ExactSpelling = true)]
        internal static extern void CoUninitialize();

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int SHCreateItemFromParsingName(string path, IntPtr bindingContext,
            in Guid interfaceId, out IntPtr result);

        [DllImport("gdi32.dll", EntryPoint = "GetObjectW", ExactSpelling = true)]
        internal static extern int GetObject(IntPtr handle, int size, out NativeBitmap bitmap);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeleteObject(IntPtr handle);

        [DllImport("gdi32.dll", ExactSpelling = true)]
        internal static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines,
            [Out] byte[] pixels, ref BitmapInfo info, uint usage);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern IntPtr GetDC(IntPtr window);

        [DllImport("user32.dll", ExactSpelling = true)]
        internal static extern int ReleaseDC(IntPtr window, IntPtr dc);

        [StructLayout(LayoutKind.Sequential)]
        internal struct Size(int width, int height)
        {
            internal int Width = width;
            internal int Height = height;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeBitmap
        {
            internal int Type;
            internal int Width;
            internal int Height;
            internal int WidthBytes;
            internal ushort Planes;
            internal ushort BitsPerPixel;
            internal IntPtr Pixels;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfoHeader
        {
            internal uint Size;
            internal int Width;
            internal int Height;
            internal ushort Planes;
            internal ushort BitsPerPixel;
            internal uint Compression;
            internal uint ImageSize;
            internal int XPixelsPerMeter;
            internal int YPixelsPerMeter;
            internal uint ColorsUsed;
            internal uint ColorsImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BitmapInfo
        {
            internal BitmapInfoHeader Header;
            internal uint Colors;
        }

        [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(Size size, uint flags, out IntPtr bitmap);
        }
    }
}
