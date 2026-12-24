using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using DrawingBitmap = System.Drawing.Bitmap;

namespace NKExplorer.UI;

/// <summary>Converts shell bitmaps into Avalonia images without losing transparency.</summary>
internal static class ImageConversion
{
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
        using var copy = new DrawingBitmap(source.Width, source.Height, PixelFormat.Format32bppPArgb);
        using (var graphics = System.Drawing.Graphics.FromImage(copy))
            graphics.DrawImage(source, 0, 0, source.Width, source.Height);
        copy.Save(stream, ImageFormat.Png);
    }
}
