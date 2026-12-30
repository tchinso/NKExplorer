namespace NKExplorer.Core;

internal enum ArchiveFormat
{
    Zip,
    SevenZip,
    Rar
}

internal enum ArchiveInspectionStatus
{
    NoStructuralError,
    SuspectedDamage,
    Inconclusive
}

internal enum ArchiveVolumeLayout
{
    /// <summary>Infer from the file names when a caller did not provide a layout.</summary>
    Auto,
    Single,
    /// <summary>Byte-split pieces read as one logical seekable stream.</summary>
    Concatenated,
    /// <summary>Independent format volumes passed to the library as a volume list.</summary>
    NativeVolumes
}

internal sealed record ArchiveInspectionResult(ArchiveInspectionStatus Status, string Reason)
{
    internal bool IsClean => Status == ArchiveInspectionStatus.NoStructuralError;
    internal bool IsDamage => Status == ArchiveInspectionStatus.SuspectedDamage;
    internal bool IsInconclusive => Status == ArchiveInspectionStatus.Inconclusive;
}

/// <summary>One logical archive: its format, representative path and all member volumes in order.</summary>
internal sealed record ArchiveSet(ArchiveFormat Format, string RepresentativePath, IReadOnlyList<string> Volumes,
    ArchiveVolumeLayout Layout = ArchiveVolumeLayout.Auto)
{
    internal bool IsMultiVolume => Volumes.Count > 1;
}
