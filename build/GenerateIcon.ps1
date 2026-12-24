$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'icon.png'
$assets = Join-Path $root 'Assets'
$ico = Join-Path $assets 'NKExplorer.ico'
$png = Join-Path $assets 'NKExplorer.png'
if (-not (Test-Path -LiteralPath $source)) { throw "icon.png was not found at $source" }
New-Item -ItemType Directory -Force -Path $assets | Out-Null

# Regenerate only when the source is newer than the generated icon or PNG.
if ((Test-Path -LiteralPath $ico) -and (Test-Path -LiteralPath $png) -and
    ((Get-Item -LiteralPath $ico).LastWriteTimeUtc -ge (Get-Item -LiteralPath $source).LastWriteTimeUtc) -and
    ((Get-Item -LiteralPath $png).LastWriteTimeUtc -ge (Get-Item -LiteralPath $source).LastWriteTimeUtc)) {
    'Assets icon is up to date.'
    exit 0
}

try { Add-Type -AssemblyName System.Drawing } catch { Add-Type -AssemblyName System.Drawing.Common }
$sizes = @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
$images = New-Object System.Collections.ArrayList
$sourceImage = [System.Drawing.Image]::FromFile($source)
try {
    foreach ($size in $sizes) {
        $bitmap = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
            try {
                $graphics.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
                $graphics.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
                $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $graphics.Clear([System.Drawing.Color]::Transparent)
                $rectangle = New-Object System.Drawing.Rectangle(0, 0, $size, $size)
                $graphics.DrawImage($sourceImage, $rectangle, 0, 0, $sourceImage.Width, $sourceImage.Height,
                    [System.Drawing.GraphicsUnit]::Pixel)
            }
            finally { $graphics.Dispose() }
            $stream = New-Object System.IO.MemoryStream
            try {
                $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
                $bytes = $stream.ToArray()
            }
            finally { $stream.Dispose() }
            [void]$images.Add(@($size, $bytes))
            if ($size -eq 256) { [System.IO.File]::WriteAllBytes($png, $bytes) }
        }
        finally { $bitmap.Dispose() }
    }
}
finally { $sourceImage.Dispose() }

$file = [System.IO.File]::Open($ico, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
$writer = New-Object System.IO.BinaryWriter($file)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($image in $images) {
        $size = [int]$image[0]
        $bytes = [byte[]]$image[1]
        $dimension = [byte]$(if ($size -ge 256) { 0 } else { $size })
        $writer.Write([byte]$dimension)
        $writer.Write([byte]$dimension)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $bytes.Length
    }
    foreach ($image in $images) { $writer.Write([byte[]]$image[1]) }
}
finally { $writer.Close(); $file.Close() }

# Validate the directory entries, frame boundaries and PNG signatures.
$reader = [System.IO.BinaryReader]::new([System.IO.File]::OpenRead($ico))
try {
    if ($reader.ReadUInt16() -ne 0 -or $reader.ReadUInt16() -ne 1 -or $reader.ReadUInt16() -ne $images.Count) {
        throw 'ICO header validation failed.'
    }
    $length = (Get-Item -LiteralPath $ico).Length
    for ($index = 0; $index -lt $images.Count; $index++) {
        $width = [int]$reader.ReadByte(); $height = [int]$reader.ReadByte()
        [void]$reader.ReadByte(); [void]$reader.ReadByte()
        $planes = $reader.ReadUInt16(); $bits = $reader.ReadUInt16()
        $bytesInRes = $reader.ReadUInt32(); $imageOffset = $reader.ReadUInt32()
        $expected = if ($width -eq 0) { 256 } else { $width }
        if ($expected -ne $images[$index][0] -or $height -ne $width -or $planes -ne 1 -or $bits -ne 32 -or
            $imageOffset + $bytesInRes -gt $length) {
            throw "ICO directory entry $index is invalid."
        }
        $saved = $reader.BaseStream.Position
        $reader.BaseStream.Position = $imageOffset
        $signature = $reader.ReadBytes(8)
        $reader.BaseStream.Position = $saved
        if ($signature[0] -ne 137 -or $signature[1] -ne 80 -or $signature[2] -ne 78 -or $signature[3] -ne 71) {
            throw "ICO frame $index is not a PNG image."
        }
    }
}
finally { $reader.Close() }
"Generated $($images.Count) PNG-compressed icon frames: $ico ($((Get-Item -LiteralPath $ico).Length) bytes), $png ($((Get-Item -LiteralPath $png).Length) bytes)"
