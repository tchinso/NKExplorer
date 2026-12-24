namespace NKExplorer.Core;

/// <summary>
/// Immutable snapshot of the ordinary traversal used to decide whether a volume
/// pass could be cheaper. Entries are files plus directories discovered; D is
/// successfully scanned directories and Q the pending traversable directories.
/// </summary>
internal readonly record struct IndexMeasurement(
    int DirectoriesScanned, long FilesScanned, long EntriesDiscovered, int PendingDirectories,
    double ElapsedMilliseconds)
{
    internal bool IsValid =>
        DirectoriesScanned >= 0 && FilesScanned >= 0 && EntriesDiscovered >= FilesScanned &&
        PendingDirectories >= 0 && double.IsFinite(ElapsedMilliseconds) && ElapsedMilliseconds >= 0;

    internal double EstimatedRemainingEntries =>
        IsValid ? PendingDirectories * (1.0 + (double)FilesScanned / Math.Max(1, DirectoriesScanned)) : double.NaN;

    internal double EstimatedTotalEntries =>
        IsValid ? EntriesDiscovered + EstimatedRemainingEntries : double.NaN;

    /// <summary>Conservative remaining ordinary time: elapsed * Q / D.</summary>
    internal double OrdinaryRemainingMilliseconds =>
        IsValid && DirectoriesScanned > 0 ? ElapsedMilliseconds * PendingDirectories / DirectoriesScanned : double.NaN;
}

/// <summary>Pure cost and admission policy for the optional NTFS acceleration.</summary>
internal static class IndexStrategy
{
    internal const int MinimumDirectories = 256;
    internal const long MinimumEntries = 4096;
    internal const int MinimumPendingDirectories = 256;
    internal const double MinimumEstimatedTotalEntries = 100_000;
    internal const double SpeedAdvantageFactor = 0.70;
    internal const double SafetyMultiplier = 1.25;
    internal const long MaximumVolumeMemoryBytes = 256L * 1024 * 1024;
    internal const long BytesPerRecordSlot = 96;
    internal const long BytesPerTargetEntry = 512;
    internal const long NativeBufferBytes = 2L * 1024 * 1024;

    /// <summary>
    /// The inexpensive eligibility gate. Eligibility never switches by itself;
    /// it only permits one capability probe for this explicit build.
    /// </summary>
    internal static bool ShouldProbe(in IndexMeasurement measurement) =>
        measurement.IsValid &&
        measurement.DirectoriesScanned >= MinimumDirectories &&
        measurement.EntriesDiscovered >= MinimumEntries &&
        measurement.PendingDirectories >= MinimumPendingDirectories &&
        double.IsFinite(measurement.EstimatedTotalEntries) &&
        measurement.EstimatedTotalEntries >= MinimumEstimatedTotalEntries;

    internal readonly record struct VolumeCost(
        double ProbeMilliseconds,
        double RecordSlots,
        double Pass1RecordsPerMs,
        double Pass2RecordsPerMs,
        double TargetDirectoryCount,
        double TargetDirectoriesPerMs,
        double SnapshotEntriesPerMs,
        long EstimatedTargetEntries);

    /// <summary>
    /// Projects the remaining native work with the 1.25 safety multiplier and
    /// compares it, plus the probe time already spent, with the ordinary route.
    /// Missing or non-positive evidence refuses the switch.
    /// </summary>
    internal static bool ShouldUseVolume(in IndexMeasurement ordinary, in VolumeCost cost,
        out double projectedMilliseconds, out double ordinaryRemainingMilliseconds)
    {
        projectedMilliseconds = double.PositiveInfinity;
        ordinaryRemainingMilliseconds = ordinary.OrdinaryRemainingMilliseconds;
        if (!ordinary.IsValid || !double.IsFinite(ordinaryRemainingMilliseconds) || ordinaryRemainingMilliseconds <= 0)
            return false;
        if (!double.IsFinite(cost.ProbeMilliseconds) || cost.ProbeMilliseconds < 0) return false;
        if (!double.IsFinite(cost.RecordSlots) || cost.RecordSlots <= 0) return false;
        if (!double.IsFinite(cost.Pass1RecordsPerMs) || cost.Pass1RecordsPerMs <= 0) return false;
        if (!double.IsFinite(cost.Pass2RecordsPerMs) || cost.Pass2RecordsPerMs <= 0) return false;
        if (!double.IsFinite(cost.SnapshotEntriesPerMs) || cost.SnapshotEntriesPerMs <= 0) return false;
        if (cost.EstimatedTargetEntries < 0 || cost.TargetDirectoryCount < 0) return false;
        if (!double.IsFinite(cost.TargetDirectoryCount)) return false;

        double pass1 = cost.RecordSlots / cost.Pass1RecordsPerMs;
        double pass2 = cost.RecordSlots / cost.Pass2RecordsPerMs;
        double accessRate = cost.TargetDirectoriesPerMs;
        if (!double.IsFinite(accessRate) || accessRate <= 0)
        {
            // Until a sample exists, the ordinary per-directory time is the
            // conservative upper estimate for validating a target directory.
            double perDirectory = ordinary.DirectoriesScanned == 0
                ? double.PositiveInfinity : ordinary.ElapsedMilliseconds / ordinary.DirectoriesScanned;
            if (!double.IsFinite(perDirectory) || perDirectory <= 0) return false;
            accessRate = 1.0 / perDirectory;
        }
        double validation = cost.TargetDirectoryCount / accessRate;
        double construction = cost.EstimatedTargetEntries / cost.SnapshotEntriesPerMs;
        double native = SafetyMultiplier * (pass1 + pass2 + validation + construction);
        double total = cost.ProbeMilliseconds + native;
        if (!double.IsFinite(total) || total < 0) return false;
        projectedMilliseconds = total;
        return total <= SpeedAdvantageFactor * ordinaryRemainingMilliseconds;
    }

    internal static long VolumeMemoryLimit(long availableHeadroomBytes) =>
        availableHeadroomBytes <= 0 ? 0 : Math.Min(MaximumVolumeMemoryBytes, availableHeadroomBytes / 4);

    internal static bool IsWithinMemoryBudget(long recordSlots, long estimatedTargetEntries,
        long retainedOrdinaryBytes, long availableHeadroomBytes)
    {
        if (recordSlots < 0 || estimatedTargetEntries < 0 || retainedOrdinaryBytes < 0 || availableHeadroomBytes <= 0)
            return false;
        long limit = VolumeMemoryLimit(availableHeadroomBytes);
        if (limit <= 0) return false;
        long estimate;
        try
        {
            estimate = checked(BytesPerRecordSlot * recordSlots + BytesPerTargetEntry * estimatedTargetEntries +
                               retainedOrdinaryBytes + NativeBufferBytes);
        }
        catch (OverflowException)
        {
            return false;
        }
        return estimate <= limit;
    }

    /// <summary>Managed memory that may still be used without forcing a collection.</summary>
    internal static long AvailableManagedHeadroomBytes(long totalAvailableBytes, long usedBytes)
    {
        if (totalAvailableBytes <= 0 || usedBytes < 0) return 0;
        long headroom = totalAvailableBytes - usedBytes;
        return headroom > 0 ? headroom : 0;
    }
}

/// <summary>Monotonic clock abstraction so tests can inject elapsed time deterministically.</summary>
internal interface IIndexClock
{
    double ElapsedMilliseconds { get; }
}

internal sealed class StopwatchIndexClock : IIndexClock
{
    private readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
    public double ElapsedMilliseconds => watch.Elapsed.TotalMilliseconds;
}
