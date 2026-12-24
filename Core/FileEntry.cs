using System;
using System.IO;

namespace NKExplorer.Core;

/// <summary>A snapshot of the metadata returned by one directory enumeration.</summary>
/// <remarks>
/// The metadata comes directly from the enumeration record; displaying a large
/// folder does not require a separate disk access for each file.
/// </remarks>
public sealed record FileEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long Length,
    DateTimeOffset LastWriteTime,
    FileAttributes Attributes)
{
    public string Extension { get; } = IsDirectory ? string.Empty : Path.GetExtension(Name);
}
