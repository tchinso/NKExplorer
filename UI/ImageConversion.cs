using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using DrawingBitmap = System.Drawing.Bitmap;
using ThumbnailPixels = NKExplorer.Media.ThumbnailPixels;

namespace NKExplorer.UI;

/// <summary>Converts shell bitmaps into Avalonia images without losing transparency.</summary>
internal static class ImageConversion
{
    /// <summary>
    /// Copies top-down BGRA pixels into an Avalonia bitmap directly. The pinned
    /// buffer is only needed while the copy constructor runs; no GDI+ bitmap or
    /// PNG encode/decode is involved.
    /// </summary>
    internal static WriteableBitmap ToAvalonia(ThumbnailPixels pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        int stride = checked(pixels.Width * 4);
        if (pixels.Width <= 0 || pixels.Height <= 0 || pixels.Pixels.Length < checked(stride * pixels.Height))
            throw new ArgumentException("픽셀 버퍼 크기가 이미지 크기와 맞지 않습니다.", nameof(pixels));
        GCHandle handle = GCHandle.Alloc(pixels.Pixels, GCHandleType.Pinned);
        try
        {
            return new WriteableBitmap(Avalonia.Platform.PixelFormat.Bgra8888,
                pixels.Premultiplied ? AlphaFormat.Premul : AlphaFormat.Unpremul,
                handle.AddrOfPinnedObject(), new PixelSize(pixels.Width, pixels.Height),
                new Vector(96, 96), stride);
        }
        finally { handle.Free(); }
    }

    /// <summary>Encodes as PNG so the alpha channel of a shell thumbnail survives.</summary>
    public static AvaloniaBitmap ToAvalonia(DrawingBitmap source)
    {
        using var stream = new MemoryStream();
        try
        {
            source.Save(stream, ImageFormat.Png);
        }
        catch (ExternalException)
        {
            // A shell bitmap that cannot be encoded still has a usable pixel buffer.
            stream.SetLength(0);
            SaveRaw(source, stream);
        }
        stream.Position = 0;
        return new AvaloniaBitmap(stream);
    }

    private static void SaveRaw(DrawingBitmap source, MemoryStream stream)
    {
        using var copy = new DrawingBitmap(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var graphics = System.Drawing.Graphics.FromImage(copy))
            graphics.DrawImage(source, 0, 0, source.Width, source.Height);
        copy.Save(stream, ImageFormat.Png);
    }
}
