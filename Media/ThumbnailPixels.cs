namespace NKExplorer.Media;

/// <summary>Top-down BGRA pixels from the Windows shell, without any GDI+ or PNG roundtrip.</summary>
internal sealed record ThumbnailPixels(byte[] Pixels, int Width, int Height, bool Premultiplied);
