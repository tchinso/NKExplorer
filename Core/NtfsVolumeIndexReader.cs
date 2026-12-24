using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NKExplorer.Core;

/// <summary>Resolved volume identity and target root reference for one explicit build.</summary>
internal sealed record VolumeAccessInfo(
    string VolumeName, long VolumeSerial, ulong RootFileReference, bool IsVolumeRoot);

internal interface INtfsVolumeSession : IDisposable
{
    internal NtfsVolumeInfo Info { get; }
    internal VolumeAccessInfo Access { get; }
    internal bool TryEnumerateUsn(ref ulong startFileReference, byte[] buffer, out int returned, out int error);
    internal bool TryEnumerateLayout(bool restart, byte[] buffer, out int returned, out int error);
    internal bool TryCheckDirectoryAccess(string path, out int error);
}

/// <summary>Abstraction over the native volume reader so strategy and fallback are testable.</summary>
internal interface INtfsVolumeProvider
{
    /// <summary>Builds a candidate scan or returns null so the ordinary queue continues.</summary>
    IndexedScan? TryBuild(string root, in IndexMeasurement ordinary, IReadOnlyList<string> knownAccessibleDirectories,
        long availableHeadroomBytes, long retainedOrdinaryBytes, IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// Native NTFS volume session. It never writes, never creates a USN journal and
/// never requests elevation; expected capability failures are ordinary results.
/// </summary>
internal sealed class NtfsVolumeSession : INtfsVolumeSession
{
    private readonly SafeFileHandle volume;
    private readonly byte[] layoutInput = new byte[NtfsVolumeNative.LayoutInputBytes];
    private readonly GCHandle layoutInputHandle;
    private bool disposed;

    private NtfsVolumeSession(SafeFileHandle volume, NtfsVolumeInfo info, VolumeAccessInfo access)
    {
        this.volume = volume;
        Info = info;
        Access = access;
        layoutInputHandle = GCHandle.Alloc(layoutInput, GCHandleType.Pinned);
    }

    public NtfsVolumeInfo Info { get; }
    public VolumeAccessInfo Access { get; }

    /// <summary>Opens a volume only when identity, local fixed NTFS status and root file reference all resolve.</summary>
    internal static INtfsVolumeSession? TryOpen(string root)
    {
        string normalized;
        try { normalized = DirectoryIndexSnapshot.NormalizePath(root); }
        catch (ArgumentException) { return null; }

        try
        {
            if (!Directory.Exists(normalized)) return null;
            var attributes = File.GetAttributes(normalized);
            // A reparse-point root makes the selected tree's volume ambiguous.
            if ((attributes & FileAttributes.Directory) == 0 ||
                (attributes & FileAttributes.ReparsePoint) != 0) return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or System.Security.SecurityException)
        {
            return null;
        }

        string? volumeName = NtfsVolumeNative.ResolveLocalFixedNtfsVolume(normalized);
        if (volumeName is null) return null;

        SafeFileHandle? volume = null;
        SafeFileHandle? rootHandle = null;
        try
        {
            volume = NtfsVolumeNative.OpenVolume(volumeName);
            if (volume.IsInvalid) return null;
            if (!NtfsVolumeNative.TryGetVolumeInfo(volume, out NtfsVolumeInfo info)) return null;

            rootHandle = NtfsVolumeNative.OpenForIdentity(normalized);
            if (rootHandle.IsInvalid) return null;
            if (!NtfsVolumeNative.TryGetFileIdentity(rootHandle, out long serial, out ulong fileReference))
                return null;
            if (serial != info.VolumeSerialNumber || fileReference == 0) return null;

            string finalPath = NtfsVolumeNative.FinalDosPath(rootHandle);
            if (finalPath.Length == 0 || finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return null;
            string comparable = finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                ? finalPath[4..] : finalPath;
            // Subst, junction and aliased spellings resolve to a different final
            // path, so the selected path does not directly name the volume tree.
            if (!string.Equals(Path.TrimEndingDirectorySeparator(comparable), normalized,
                    StringComparison.OrdinalIgnoreCase))
                return null;

            string? mountRoot = Path.GetPathRoot(normalized);
            bool isVolumeRoot = mountRoot is not null &&
                string.Equals(normalized, Path.TrimEndingDirectorySeparator(mountRoot),
                    StringComparison.OrdinalIgnoreCase);
            var access = new VolumeAccessInfo(volumeName, serial, fileReference, isVolumeRoot);
            var session = new NtfsVolumeSession(volume, info, access);
            volume = null;
            return session;
        }
        finally
        {
            rootHandle?.Dispose();
            volume?.Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (layoutInputHandle.IsAllocated) layoutInputHandle.Free();
        volume.Dispose();
    }

    public bool TryEnumerateUsn(ref ulong startFileReference, byte[] buffer, out int returned, out int error)
    {
        var input = new MftEnumDataV0
        {
            StartFileReferenceNumber = startFileReference,
            LowUsn = 0,
            HighUsn = long.MaxValue
        };
        returned = 0;
        error = 0;
        // DeviceIoControl writes directly into the caller's buffer; no temporary copy.
        bool ok = NtfsVolumeNative.TryReadUsnBatch(volume, ref input, buffer, out returned, out error);
        if (!ok) return false;
        if (returned < 8 || returned > buffer.Length)
        {
            error = NtfsVolumeNative.ErrorInvalidParameter;
            return false;
        }
        return true;
    }

    public bool TryEnumerateLayout(bool restart, byte[] buffer, out int returned, out int error)
    {
        returned = 0;
        error = 0;
        GCHandle output = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            bool ok = NtfsVolumeNative.TryReadLayoutBatch(volume, restart, layoutInputHandle.AddrOfPinnedObject(),
                output.AddrOfPinnedObject(), buffer.Length, out returned, out error);
            if (!ok) return false;
            if (returned < 0 || returned > buffer.Length)
            {
                error = NtfsVolumeNative.ErrorInvalidParameter;
                return false;
            }
            return true;
        }
        finally { output.Free(); }
    }

    public bool TryCheckDirectoryAccess(string path, out int error)
    {
        SafeFileHandle handle = NtfsVolumeNative.OpenDirectoryForListing(path);
        error = handle.IsInvalid ? System.Runtime.InteropServices.Marshal.GetLastWin32Error() : 0;
        bool usable = !handle.IsInvalid;
        handle.Dispose();
        return usable;
    }
}

/// <summary>
/// Optional volume-entry accelerator. Two native passes feed an ordinary-shaped
/// candidate snapshot. It switches only when the pure strategy projects a real
/// cost advantage; otherwise it leaves the ordinary enumerator running.
/// </summary>
internal sealed class NtfsVolumeIndexReader : INtfsVolumeProvider, IDisposable
{
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private const int BufferBytes = 1024 * 1024;
    private const int MaximumBatchesPerPass = 4;
    private const double ProbeTimeBudgetMilliseconds = 100;
    private const int MaximumAccessSampleDirectories = 16;
    private const int MaximumConstructionSampleEntries = 512;
    private const long ConstructionSampleMilliseconds = 10;
    private readonly INtfsVolumeSession session;
    private readonly IIndexClock clock;

    private static readonly HashSet<string> VolumeRootMetadataNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$MFT", "$MFTMirr", "$LogFile", "$Volume", "$AttrDef", "$Bitmap", "$Boot", "$BadClus",
        "$Secure", "$UpCase", "$Extend", "$ObjId", "$Quota", "$Reparse", "$UsnJrnl"
    };

    internal NtfsVolumeIndexReader(INtfsVolumeSession session, IIndexClock clock)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(clock);
        this.session = session;
        this.clock = clock;
    }

    public void Dispose() => session.Dispose();

    public IndexedScan? TryBuild(string root, in IndexMeasurement ordinary, IReadOnlyList<string> knownAccessibleDirectories,
        long availableHeadroomBytes, long retainedOrdinaryBytes, IProgress<IndexProgress>? progress,
        CancellationToken cancellationToken)
    {
        string normalizedRoot = DirectoryIndexSnapshot.NormalizePath(root);
        VolumeAccessInfo access = session.Access;
        NtfsVolumeInfo info = session.Info;
        if (!info.IsValid || access.RootFileReference == 0) return null;
        long recordSlots = info.RecordSlots;
        double estimatedTotal = ordinary.EstimatedTotalEntries;
        if (!double.IsFinite(estimatedTotal) || estimatedTotal < 0) return null;
        long estimatedEntries = Math.Max(0, (long)Math.Ceiling(estimatedTotal));
        if (!IndexStrategy.IsWithinMemoryBudget(recordSlots, estimatedEntries, retainedOrdinaryBytes,
                availableHeadroomBytes))
            return null;

        double probeStart = clock.ElapsedMilliseconds;
        var budget = new ProbeBudget(clock, ProbeTimeBudgetMilliseconds);
        var usn = new UsnEnumerator(session, cancellationToken, clock);
        if (!usn.TryRunSample(budget)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var layout = new LayoutEnumerator(session, cancellationToken, clock);
        if (!layout.TryRunSample(budget)) return null;
        cancellationToken.ThrowIfCancellationRequested();

        // Access-check sample over already-known, accessible target directories.
        double accessMilliseconds = 0;
        int accessChecks = 0;
        if (knownAccessibleDirectories.Count > 0)
        {
            double accessStart = clock.ElapsedMilliseconds;
            int limit = Math.Min(knownAccessibleDirectories.Count, MaximumAccessSampleDirectories);
            for (int index = 0; index < limit; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _ = session.TryCheckDirectoryAccess(knownAccessibleDirectories[index], out _);
                accessChecks++;
            }
            accessMilliseconds = clock.ElapsedMilliseconds - accessStart;
        }
        double targetDirectoriesPerMs = accessChecks > 0 && accessMilliseconds > 0
            ? accessChecks / accessMilliseconds : 0;

        // Construction sample converts observed layout entries into snapshot entries.
        int constructed = 0;
        double constructionStart = clock.ElapsedMilliseconds;
        foreach (LayoutFileEntry entry in layout.SampleEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (constructed >= MaximumConstructionSampleEntries) break;
            if (entry.Names.Count == 0) continue;
            _ = new IndexedEntry(entry.Names[0].Name, Path.Combine(normalizedRoot, entry.Names[0].Name),
                (entry.FileAttributes & (uint)FileAttributes.Directory) != 0, entry.DataEndOfFile,
                DateTimeOffset.MinValue, (FileAttributes)entry.FileAttributes, 1, normalizedRoot, false);
            constructed++;
            if (clock.ElapsedMilliseconds - constructionStart > ConstructionSampleMilliseconds) break;
        }
        double snapshotMilliseconds = clock.ElapsedMilliseconds - constructionStart;
        if (constructed <= 0 || snapshotMilliseconds <= 0) return null;
        double snapshotEntriesPerMs = constructed / snapshotMilliseconds;

        double probeElapsed = Math.Max(0, clock.ElapsedMilliseconds - probeStart);
        long targetDirectories = Math.Max(1, ordinary.DirectoriesScanned + (long)ordinary.PendingDirectories);
        var cost = new IndexStrategy.VolumeCost(probeElapsed, recordSlots,
            usn.RecordsPerMillisecond, layout.RecordsPerMillisecond,
            targetDirectories, targetDirectoriesPerMs, snapshotEntriesPerMs, estimatedEntries);
        if (!IndexStrategy.ShouldUseVolume(ordinary, cost, out _, out _)) return null;

        cancellationToken.ThrowIfCancellationRequested();
        if (!layout.TryComplete()) return null;
        cancellationToken.ThrowIfCancellationRequested();
        if (!usn.TryComplete()) return null;
        cancellationToken.ThrowIfCancellationRequested();
        return BuildCandidate(normalizedRoot, access, info, usn, layout, estimatedEntries,
            retainedOrdinaryBytes, availableHeadroomBytes, progress, cancellationToken);
    }

    private IndexedScan? BuildCandidate(string root, VolumeAccessInfo access, NtfsVolumeInfo info,
        UsnEnumerator usn, LayoutEnumerator layout, long estimatedEntries, long retainedOrdinaryBytes,
        long availableHeadroomBytes, IProgress<IndexProgress>? progress, CancellationToken cancellationToken)
    {
        ulong rootReference = access.RootFileReference;

        // Pass 1: directory relationships (full 64-bit references including sequence).
        var directoryParent = new Dictionary<ulong, ulong>();
        var directoryReparse = new HashSet<ulong>();
        var directoriesByParent = new Dictionary<ulong, List<ulong>>();
        foreach (UsnRecordV2 record in usn.Records)
        {
            if ((record.FileAttributes & (uint)FileAttributes.Directory) == 0) continue;
            ulong reference = record.FileReferenceNumber;
            ulong parent = record.ParentFileReferenceNumber;
            if (reference == 0 || parent == 0) return null;
            if (reference == rootReference) continue; // the selected root itself
            if (parent == 0 || parent == reference) return null; // self-cycle is malformed
            if (parent == rootReference && access.IsVolumeRoot &&
                (reference & 0x0000FFFFFFFFFFFFUL) < 16) continue; // NTFS metadata is not listed
            if (!directoryParent.TryAdd(reference, parent)) return null; // duplicate directory record
            if ((record.FileAttributes & NtfsVolumeNative.FileAttributeReparsePoint) != 0)
                directoryReparse.Add(reference);
            if (!directoriesByParent.TryGetValue(parent, out List<ulong>? list))
                directoriesByParent[parent] = list = [];
            list.Add(reference);
        }

        // Reachable directories from the selected root; reparse points are leaves.
        var reachable = new HashSet<ulong> { rootReference };
        var enumerable = new List<ulong> { rootReference };
        var frontier = new Queue<ulong>();
        frontier.Enqueue(rootReference);
        var parentOfReachable = new Dictionary<ulong, ulong> { [rootReference] = 0 };
        var scannedReferences = new HashSet<ulong> { rootReference };
        var inaccessible = new HashSet<ulong>();
        var blocked = new HashSet<ulong>();
        while (frontier.Count > 0)
        {
            ulong current = frontier.Dequeue();
            if (!directoriesByParent.TryGetValue(current, out List<ulong>? children)) continue;
            foreach (ulong child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (directoryParent.TryGetValue(child, out ulong actualParent) && actualParent != current)
                    return null;
                if (reachable.Contains(child)) return null; // cycle or hardlinked directory
                reachable.Add(child);
                parentOfReachable[child] = current;
                if (!directoryReparse.Contains(child))
                {
                    enumerable.Add(child);
                    frontier.Enqueue(child);
                }
            }
            // Any USN directory under current must be reachable through the graph above.
            if (directoriesByParent.TryGetValue(current, out List<ulong>? expected))
            {
                foreach (ulong child in expected)
                {
                    if (!reachable.Contains(child)) return null;
                }
            }
        }

        // Pass 2: names grouped by their full parent reference, primary and non-DOS only.
        var namesByParent = new Dictionary<ulong, List<(LayoutFileEntry File, string Name)>>();
        var nameKeysByParent = new Dictionary<ulong, HashSet<(ulong File, string Name)>>();
        foreach (LayoutFileEntry file in layout.Files.Values)
        {
            foreach (LayoutName name in file.Names)
            {
                // DOS-only aliases are not real directory entries; hard links keep
                // their own names even when they carry no PRIMARY flag.
                if (name.Dos && !name.Primary) continue;
                if (name.Name.Length == 0 || name.Name is "." or "..") return null;
                if (name.Name.IndexOfAny(InvalidFileNameChars) >= 0) return null;
                if (!namesByParent.TryGetValue(name.ParentFileReferenceNumber, out var list))
                    namesByParent[name.ParentFileReferenceNumber] = list = [];
                if (!nameKeysByParent.TryGetValue(name.ParentFileReferenceNumber, out var keys))
                    nameKeysByParent[name.ParentFileReferenceNumber] = keys = new HashSet<(ulong File, string Name)>(new NameKeyComparer());
                // Coalesce duplicate representations of the same path; hash lookup
                // replaces the previous linear scan for hard-link heavy trees.
                if (keys.Add((file.FileReferenceNumber, name.Name)))
                    list.Add((file, name.Name));
            }
        }

        var scan = new IndexedScan { Root = root };
        var paths = new Dictionary<ulong, string> { [rootReference] = root };
        var pending = new Queue<(ulong Reference, string Path, int Depth)>();
        pending.Enqueue((rootReference, root, 0));
        long files = 0;
        long directories = 0;
        long bytes = 0;
        long addedEntries = 0;
        int sinceMemoryCheck = 0;

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (ulong reference, string parentPath, int depth) = pending.Dequeue();
            bool accessible = session.TryCheckDirectoryAccess(parentPath, out int accessError);
            if (!accessible)
            {
                if (!NtfsVolumeNative.IsExpectedCapabilityFailure(accessError)) return null;
                // Keep the folder's own entry (added by its parent) but admit no
                // descendants; the shared aggregation sees no scanned state for it.
                if (reference == rootReference) return null;
                inaccessible.Add(reference);
                MarkSubtreeBlocked(reference, directoriesByParent, blocked);
                continue;
            }
            // The scan lists folders only once they are successfully enumerated.
            scan.ScannedDirectories.Add(scan.EntriesByPath.GetValueOrDefault(parentPath));
            scannedReferences.Add(reference);
            directories++;

            if (namesByParent.TryGetValue(reference, out var children))
            {
                foreach ((LayoutFileEntry file, string name) in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ulong childReference = file.FileReferenceNumber;
                    bool isDirectory = (file.FileAttributes & (uint)FileAttributes.Directory) != 0;
                    bool reparse = (file.FileAttributes & NtfsVolumeNative.FileAttributeReparsePoint) != 0;
                    if (isDirectory)
                    {
                        if (!reachable.Contains(childReference)) return null;
                        if (parentOfReachable[childReference] != reference) return null;
                        if (paths.ContainsKey(childReference)) return null; // duplicate directory path
                        if (blocked.Contains(childReference))
                        {
                            // Below an inaccessible folder: keep its own entry, no contents.
                            if (file.HasExtraInfo &&
                                NtfsRecordParser.TryFileTimeToUtc(file.LastWriteTimeFileTime, out DateTimeOffset hiddenModified))
                            {
                                string blockedPath = Path.Combine(parentPath, name);
                                scan.TryAdd(new IndexedEntry(name, blockedPath, true, 0, hiddenModified,
                                    (FileAttributes)file.FileAttributes, depth + 1, parentPath,
                                    (file.FileAttributes & ((uint)FileAttributes.Hidden | (uint)FileAttributes.System)) != 0 ||
                                    (name.Length > 0 && name[0] == '.')));
                            }
                            continue;
                        }
                    }
                    if (reference == rootReference && access.IsVolumeRoot)
                    {
                        // File-system metadata never appears in an ordinary listing.
                        if ((childReference & 0x0000FFFFFFFFFFFFUL) < 16) continue;
                        if (VolumeRootMetadataNames.Contains(name)) continue;
                    }
                    if (!file.HasExtraInfo) return null;
                    if (!NtfsRecordParser.TryFileTimeToUtc(file.LastWriteTimeFileTime, out DateTimeOffset modified))
                        return null;
                    if (!isDirectory && !file.HasDataStream) return null;

                    string childPath = Path.Combine(parentPath, name);
                    var entry = new IndexedEntry(name, childPath, isDirectory,
                        isDirectory ? 0 : file.DataEndOfFile, modified, (FileAttributes)file.FileAttributes,
                        depth + 1, parentPath,
                        (file.FileAttributes & ((uint)FileAttributes.Hidden | (uint)FileAttributes.System)) != 0 ||
                        (name.Length > 0 && name[0] == '.'));
                    if (!scan.TryAdd(entry)) continue;
                    addedEntries++;
                    if (isDirectory)
                    {
                        paths[childReference] = childPath;
                        if (!reparse) pending.Enqueue((childReference, childPath, depth + 1));
                    }
                    else
                    {
                        files++;
                        bytes += file.DataEndOfFile;
                        if ((addedEntries & 1023) == 0)
                            progress?.Report(new IndexProgress(files, directories, bytes));
                    }

                    if (++sinceMemoryCheck >= 4096)
                    {
                        sinceMemoryCheck = 0;
                        if (!IndexStrategy.IsWithinMemoryBudget(info.RecordSlots,
                                Math.Max(addedEntries, estimatedEntries), retainedOrdinaryBytes,
                                availableHeadroomBytes))
                            return null;
                    }
                }
            }

            // Every enumerable USN directory below this folder must have been named
            // by exactly one primary layout name here.
            if (directoriesByParent.TryGetValue(reference, out List<ulong>? expectedChildren))
            {
                foreach (ulong child in expectedChildren)
                {
                    if (directoryReparse.Contains(child)) continue;
                    if (!paths.ContainsKey(child)) return null;
                }
            }
        }

        // Folders below an inaccessible directory were intentionally excluded. Every
        // remaining reachable folder must have exactly one path and a scan record.
        foreach (ulong directory in enumerable)
        {
            if (directory == rootReference || blocked.Contains(directory)) continue;
            if (!reachable.Contains(directory)) return null;
            if (!paths.TryGetValue(directory, out string? path)) return null;
            if (!scan.EntriesByPath.ContainsKey(path)) return null;
            if (!scannedReferences.Contains(directory)) return null;
        }
        progress?.Report(new IndexProgress(files, directories, bytes));
        return scan;
    }

    private sealed class NameKeyComparer : IEqualityComparer<(ulong File, string Name)>
    {
        public bool Equals((ulong File, string Name) left, (ulong File, string Name) right) =>
            left.File == right.File && string.Equals(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((ulong File, string Name) value) =>
            HashCode.Combine(value.File, StringComparer.OrdinalIgnoreCase.GetHashCode(value.Name));
    }

    private static void MarkSubtreeBlocked(ulong blockedRoot, Dictionary<ulong, List<ulong>> children,
        HashSet<ulong> blocked)
    {
        var queue = new Queue<ulong>();
        queue.Enqueue(blockedRoot);
        while (queue.Count > 0)
        {
            ulong current = queue.Dequeue();
            if (!blocked.Add(current)) continue;
            if (!children.TryGetValue(current, out List<ulong>? list)) continue;
            foreach (ulong child in list) queue.Enqueue(child);
        }
    }

    private sealed class ProbeBudget(IIndexClock clock, double milliseconds)
    {
        private readonly double start = clock.ElapsedMilliseconds;
        private int batches;

        internal bool Exhausted => batches >= MaximumBatchesPerPass * 2 ||
            clock.ElapsedMilliseconds - start > milliseconds * 2;

        internal bool PassExhausted(int passBatches) =>
            passBatches >= MaximumBatchesPerPass || clock.ElapsedMilliseconds - start > milliseconds;

        internal void Consume() => batches++;
    }

    private sealed class UsnEnumerator
    {
        private readonly INtfsVolumeSession session;
        private readonly CancellationToken cancellationToken;
        private readonly IIndexClock clock;
        private readonly List<UsnRecordV2> records = [];
        private readonly byte[] buffer = new byte[BufferBytes];
        private ulong nextStart;
        private bool finished;
        private double recordsPerMillisecond;

        internal UsnEnumerator(INtfsVolumeSession session, CancellationToken cancellationToken, IIndexClock clock)
        {
            this.session = session;
            this.cancellationToken = cancellationToken;
            this.clock = clock;
        }

        internal double RecordsPerMillisecond => recordsPerMillisecond;
        internal IReadOnlyList<UsnRecordV2> Records => records;

        internal bool TryRunSample(ProbeBudget budget)
        {
            double start = clock.ElapsedMilliseconds;
            long observed = 0;
            for (int batches = 0; batches < MaximumBatchesPerPass && !budget.PassExhausted(batches); batches++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryRead(buffer, ref nextStart, out List<UsnRecordV2> parsed, out ulong continuation, out bool end))
                    return false;
                budget.Consume();
                records.AddRange(parsed);
                observed += parsed.Count;
                nextStart = continuation;
                if (end) { finished = true; break; }
            }
            double elapsed = clock.ElapsedMilliseconds - start;
            recordsPerMillisecond = observed > 0 && elapsed > 0 ? observed / elapsed : 0;
            return observed > 0 && recordsPerMillisecond > 0;
        }

        internal bool TryComplete()
        {
            while (!finished)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryRead(buffer, ref nextStart, out List<UsnRecordV2> parsed, out ulong continuation, out bool end))
                    return false;
                records.AddRange(parsed);
                nextStart = continuation;
                if (end) break;
            }
            return records.Count > 0;
        }

        private bool TryRead(byte[] buffer, ref ulong start, out List<UsnRecordV2> parsed,
            out ulong continuation, out bool end)
        {
            parsed = [];
            continuation = start;
            end = false;
            ulong previous = start;
            if (!session.TryEnumerateUsn(ref start, buffer, out int returned, out int error))
            {
                if (NtfsVolumeNative.IsExpectedCapabilityFailure(error)) return false;
                return false;
            }
            if (returned < 8) return false;
            if (!NtfsRecordParser.TryParseUsnBatch(buffer.AsSpan(0, returned), returned, parsed, out continuation))
                return false;
            if (parsed.Count == 0 || (continuation == previous && continuation != 0)) return false;
            end = continuation == 0;
            return true;
        }
    }

    private sealed class LayoutEnumerator
    {
        private readonly INtfsVolumeSession session;
        private readonly CancellationToken cancellationToken;
        private readonly IIndexClock clock;
        private readonly byte[] buffer = new byte[BufferBytes];
        private bool restart = true;
        private bool finished;
        private double recordsPerMillisecond;

        internal LayoutEnumerator(INtfsVolumeSession session, CancellationToken cancellationToken, IIndexClock clock)
        {
            this.session = session;
            this.cancellationToken = cancellationToken;
            this.clock = clock;
        }

        internal double RecordsPerMillisecond => recordsPerMillisecond;
        internal Dictionary<ulong, LayoutFileEntry> Files { get; } = [];
        internal List<LayoutFileEntry> SampleEntries { get; } = [];

        internal bool TryRunSample(ProbeBudget budget)
        {
            double start = clock.ElapsedMilliseconds;
            long observed = 0;
            for (int batches = 0; batches < MaximumBatchesPerPass && !budget.PassExhausted(batches); batches++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryRead(buffer, out List<LayoutFileEntry> entries, out bool end)) return false;
                budget.Consume();
                foreach (LayoutFileEntry entry in entries)
                {
                    // Multiple layout entries can describe one file with different
                    // hard-link names; keep every real name on one entry.
                    if (Files.TryGetValue(entry.FileReferenceNumber, out LayoutFileEntry? existing))
                    {
                        foreach (LayoutName name in entry.Names)
                        {
                            if (!existing.Names.Any(known => known.Dos == name.Dos &&
                                    known.Primary == name.Primary &&
                                    known.ParentFileReferenceNumber == name.ParentFileReferenceNumber &&
                                    string.Equals(known.Name, name.Name, StringComparison.Ordinal)))
                                existing.Names.Add(name);
                        }
                        if (!existing.HasExtraInfo && entry.HasExtraInfo)
                        {
                            existing.HasExtraInfo = true;
                            existing.LastWriteTimeFileTime = entry.LastWriteTimeFileTime;
                            existing.ExtraInfoAttributes = entry.ExtraInfoAttributes;
                            existing.FileAttributes = entry.FileAttributes;
                            existing.HasDataStream = entry.HasDataStream;
                            existing.DataEndOfFile = entry.DataEndOfFile;
                        }
                    }
                    else
                    {
                        Files[entry.FileReferenceNumber] = entry;
                        if (SampleEntries.Count < 4096) SampleEntries.Add(entry);
                    }
                }
                observed += entries.Count;
                if (end) { finished = true; break; }
            }
            double elapsed = clock.ElapsedMilliseconds - start;
            recordsPerMillisecond = observed > 0 && elapsed > 0 ? observed / elapsed : 0;
            return observed > 0 && recordsPerMillisecond > 0;
        }

        internal bool TryComplete()
        {
            while (!finished)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryRead(buffer, out List<LayoutFileEntry> entries, out bool end)) return false;
                foreach (LayoutFileEntry entry in entries)
                {
                    if (Files.TryGetValue(entry.FileReferenceNumber, out LayoutFileEntry? existing))
                    {
                        foreach (LayoutName name in entry.Names)
                        {
                            if (!existing.Names.Any(known => known.Dos == name.Dos &&
                                    known.Primary == name.Primary &&
                                    known.ParentFileReferenceNumber == name.ParentFileReferenceNumber &&
                                    string.Equals(known.Name, name.Name, StringComparison.Ordinal)))
                                existing.Names.Add(name);
                        }
                        if (!existing.HasExtraInfo && entry.HasExtraInfo)
                        {
                            existing.HasExtraInfo = true;
                            existing.LastWriteTimeFileTime = entry.LastWriteTimeFileTime;
                            existing.ExtraInfoAttributes = entry.ExtraInfoAttributes;
                            existing.FileAttributes = entry.FileAttributes;
                            existing.HasDataStream = entry.HasDataStream;
                            existing.DataEndOfFile = entry.DataEndOfFile;
                        }
                    }
                    else Files[entry.FileReferenceNumber] = entry;
                }
                if (end) break;
            }
            return Files.Count > 0;
        }

        private bool TryRead(byte[] buffer, out List<LayoutFileEntry> entries, out bool end)
        {
            entries = [];
            end = false;
            bool wasRestart = restart;
            if (!session.TryEnumerateLayout(restart, buffer, out int returned, out int error))
            {
                if (error == NtfsVolumeNative.ErrorHandleEof) { finished = true; end = true; return true; }
                return false;
            }
            restart = false;
            if (returned <= 0)
            {
                // A zero-byte success without the documented end-of-file status is
                // not treated as valid completion evidence.
                if (wasRestart) return false;
                finished = true;
                end = true;
                return true;
            }
            if (!NtfsRecordParser.TryParseLayoutBatch(buffer.AsSpan(0, returned), returned, entries))
                return false;
            if (entries.Count == 0) return false;
            return true;
        }
    }
}
