using System.Buffers.Binary;
using NKExplorer.Core;

namespace NKExplorer.SmokeTests;

/// <summary>Deterministic verification of the NTFS acceleration strategy, parsers and fallback.</summary>
internal static class NtfsIndexTests
{
    private const uint DirectoryAttribute = (uint)FileAttributes.Directory;
    private const ulong Seq = 0x0001000000000000UL;

    private static ulong Ref(ulong record, ulong sequence = 1) => (sequence << 48) | record;

    public static void TestIndexStrategy()
    {
        // Exact gate boundaries with an estimate above 100,000.
        var eligible = new IndexMeasurement(256, 4096, 4096 + 256, 6000, 50);
        Check(eligible.EstimatedTotalEntries >= 100_000, "The eligible fixture is below the documented estimate.");
        Check(IndexStrategy.ShouldProbe(eligible), "The documented minimum gate was rejected.");
        Check(!IndexStrategy.ShouldProbe(eligible with { DirectoriesScanned = 255 }), "One directory below the gate was accepted.");
        Check(!IndexStrategy.ShouldProbe(eligible with { EntriesDiscovered = 4095 }), "One entry below the gate was accepted.");
        Check(!IndexStrategy.ShouldProbe(eligible with { PendingDirectories = 255 }), "One pending directory below the gate was accepted.");
        Check(!IndexStrategy.ShouldProbe(new IndexMeasurement(256, 4096, 4096 + 256, 5000, 50)),
            "An estimate below 100,000 entries was accepted.");
        Check(!IndexStrategy.ShouldProbe(eligible with { PendingDirectories = 0 }), "A finished tree was still probed.");
        Check(!IndexStrategy.ShouldProbe(new IndexMeasurement(-1, 0, 0, 0, 1)), "A negative counter was accepted.");
        Check(!IndexStrategy.ShouldProbe(new IndexMeasurement(0, 0, 0, 0, double.NaN)), "A non-finite clock was accepted.");
        Check(double.IsFinite(new IndexMeasurement(int.MaxValue, long.MaxValue, long.MaxValue,
                int.MaxValue, double.MaxValue).EstimatedTotalEntries),
            "The estimate was meant to stay finite with saturation-safe double math.");
        Check(!IndexStrategy.ShouldProbe(new IndexMeasurement(1, 10_000, 10_000, 0, 11)),
            "A flat 10,000-item folder was eligible for a volume probe.");

        // Supplied tree samples: both stay on the ordinary path at those samples.
        var treeA = new IndexMeasurement(443, 4120, 4120 + 443, 1088, 174);
        Check(!IndexStrategy.ShouldProbe(treeA), "Tree A's first sample became eligible.");
        var treeB = new IndexMeasurement(403, 4104, 4104 + 403, 5658, 74);
        Check(!IndexStrategy.ShouldProbe(treeB), "Tree B's cold sample became eligible.");
        Check(!IndexStrategy.ShouldProbe(treeB with { ElapsedMilliseconds = 91 }), "Tree B's warm sample became eligible.");

        // Both sides of the 30% threshold, including probe overhead.
        double ordinaryRemaining = eligible.OrdinaryRemainingMilliseconds;
        var fast = new IndexStrategy.VolumeCost(
            ProbeMilliseconds: 1, RecordSlots: 1000, Pass1RecordsPerMs: 1000, Pass2RecordsPerMs: 1000,
            TargetDirectoryCount: 0, TargetDirectoriesPerMs: 1000, SnapshotEntriesPerMs: 1000,
            EstimatedTargetEntries: 1000);
        Check(IndexStrategy.ShouldUseVolume(eligible, fast, out double projected, out _),
            "A clearly cheaper volume pass was refused.");
        Check(projected <= 0.70 * ordinaryRemaining, "The accepted projection did not respect the threshold.");
        Check(IndexStrategy.ShouldUseVolume(eligible, CostFor(eligible, 0.6999), out _, out _), "Just below 70% was rejected.");
        Check(!IndexStrategy.ShouldUseVolume(eligible, CostFor(eligible, 0.71), out _, out _), "71% was accepted.");
        Check(!IndexStrategy.ShouldUseVolume(eligible, fast with { ProbeMilliseconds = ordinaryRemaining }, out _, out _),
            "Probe overhead was ignored in the comparison.");
        Check(!IndexStrategy.ShouldUseVolume(eligible, fast with { Pass1RecordsPerMs = 0 }, out _, out _),
            "Zero pass-1 throughput was accepted.");
        Check(!IndexStrategy.ShouldUseVolume(eligible, fast with { Pass2RecordsPerMs = double.NaN }, out _, out _),
            "Non-finite pass-2 throughput was accepted.");
        Check(!IndexStrategy.ShouldUseVolume(eligible with { DirectoriesScanned = 0 }, fast, out _, out _),
            "A zero-directory measurement produced a decision.");
        Check(!IndexStrategy.ShouldUseVolume(eligible, fast with { EstimatedTargetEntries = -1 }, out _, out _),
            "A negative target count was accepted.");
        // Memory admission: minimum of 256 MiB and 25% of positive headroom.
        Check(IndexStrategy.VolumeMemoryLimit(0) == 0 && IndexStrategy.VolumeMemoryLimit(-1) == 0,
            "Empty headroom produced a budget.");
        Check(IndexStrategy.VolumeMemoryLimit(1L << 32) == 256L * 1024 * 1024, "A large headroom was not capped at 256 MiB.");
        Check(IndexStrategy.VolumeMemoryLimit(1L << 30) == 256L * 1024 * 1024, "1 GiB headroom was not capped correctly.");
        Check(IndexStrategy.VolumeMemoryLimit(100) == 25, "Small headroom was not a quarter of the available bytes.");
        Check(IndexStrategy.AvailableManagedHeadroomBytes(1000, 1200) == 0, "Used memory beyond the total produced headroom.");
        Check(!IndexStrategy.IsWithinMemoryBudget(100, 10, 0, 0), "Zero headroom admitted a volume candidate.");
        Check(!IndexStrategy.IsWithinMemoryBudget(long.MaxValue, 1, 0, long.MaxValue),
            "An overflowing memory estimate was admitted.");
        Check(!IndexStrategy.IsWithinMemoryBudget(100, 10, 1L << 60, 1L << 30),
            "Retained ordinary traversal memory was not counted.");
        Check(IndexStrategy.IsWithinMemoryBudget(1000, 100, 1000, 1L << 30), "A small candidate was rejected.");

        static IndexStrategy.VolumeCost CostFor(in IndexMeasurement ordinary, double fractionOfOrdinary)
        {
            double target = fractionOfOrdinary * ordinary.OrdinaryRemainingMilliseconds;
            double probe = 1;
            // Two equal native passes share the record slots; construction adds 1000
            // entries at 1000 entries/ms.
            double rate = 2 * 1.25 * 1000 / Math.Max(0.0001, target - probe - 1.25);
            return new IndexStrategy.VolumeCost(probe, 1000, rate, rate, 0, 1000, 1000, 1000);
        }
    }

    public static void TestNtfsVolumeParsing()
    {
        var records = new List<UsnRecordV2>();
        byte[] batch = NtfsRecordWriter.UsnBatch(99,
            (11, 7, DirectoryAttribute, "폴더-日本語", 123),
            (12, 11, 0x20, "file.txt", 456));
        Check(NtfsRecordParser.TryParseUsnBatch(batch, batch.Length, records, out ulong next), "A valid USN batch was rejected.");
        Check(next == 99 && records.Count == 2 && records[0].Name == "폴더-日本語" && records[1].ParentFileReferenceNumber == 11,
            "A valid USN batch was misparsed.");
        Check(!NtfsRecordParser.TryParseUsnBatch(batch, batch.Length - 1, records, out _), "A truncated USN batch was accepted.");
        Check(!NtfsRecordParser.TryParseUsnBatch(batch, 7, new List<UsnRecordV2>(), out _),
            "A USN batch shorter than its continuation was accepted.");
        byte[] badVersion = (byte[])batch.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badVersion.AsSpan(8 + 4), 3);
        Check(!NtfsRecordParser.TryParseUsnBatch(badVersion, badVersion.Length, new List<UsnRecordV2>(), out _),
            "An unsupported USN record version was accepted.");
        byte[] badOffset = (byte[])batch.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(badOffset.AsSpan(8 + 58), 30);
        Check(!NtfsRecordParser.TryParseUsnBatch(badOffset, badOffset.Length, new List<UsnRecordV2>(), out _),
            "A USN name offset inside the header was accepted.");
        byte[] nonAligned = (byte[])batch.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(nonAligned.AsSpan(8), 63);
        Check(!NtfsRecordParser.TryParseUsnBatch(nonAligned, nonAligned.Length, new List<UsnRecordV2>(), out _),
            "A non-aligned USN record length was accepted.");
        byte[] empty = NtfsRecordWriter.UsnBatch(5);
        records.Clear();
        Check(NtfsRecordParser.TryParseUsnBatch(empty, empty.Length, records, out ulong emptyNext) &&
            records.Count == 0 && emptyNext == 5, "An empty USN batch did not return its continuation.");

        long writeTime = NtfsRecordWriter.FileTime(2024, 5, 1);
        var layout = NtfsRecordWriter.Layout(
            new NtfsRecordWriter.LayoutSpec(7, DirectoryAttribute, writeTime,
                [new(5, "루트-日本語", 1), new(5, "ROOT~1", NtfsRecordWriter.Primary | NtfsRecordWriter.Dos)], [], true),
            new NtfsRecordWriter.LayoutSpec(11, DirectoryAttribute, writeTime + 10,
                [new(7, "child", NtfsRecordWriter.Primary)], [], true),
            new NtfsRecordWriter.LayoutSpec(42, 0x20, writeTime + 20,
                [new(11, "empty.txt", 1), new(5, "linked-name.txt", 1)], [], true),
            new NtfsRecordWriter.LayoutSpec(43, 0x20, writeTime + 30,
                [new(11, "자료-🚀.bin", 1)], [new NtfsRecordWriter.StreamSpec(5L * 1024 * 1024 * 1024, Allocation: 4096)], true),
            new NtfsRecordWriter.LayoutSpec(44, 0x20, writeTime + 40,
                [new(11, "with-alt.bin", 1)],
                [new NtfsRecordWriter.StreamSpec(100, Identifier: "Zone.Identifier"), new NtfsRecordWriter.StreamSpec(9)], true),
            new NtfsRecordWriter.LayoutSpec(45, 0x20, writeTime + 50,
                [new(11, "no-extra.txt", 1)], [new NtfsRecordWriter.StreamSpec(1)], false));

        var entries = new List<LayoutFileEntry>();
        Check(NtfsRecordParser.TryParseLayoutBatch(layout.Bytes, layout.Bytes.Length, entries), "A valid layout batch was rejected.");
        Check(entries.Count == 6 && entries[0].Names.Count == 2 && entries[0].Names[1].Dos,
            "Layout entries or DOS flags were misparsed.");
        Check(entries[2].Names.Count == 2 && !entries[2].HasDataStream && entries[2].DataEndOfFile == 0,
            "A hard link or empty file was misparsed.");
        Check(entries[3].DataEndOfFile == 5L * 1024 * 1024 * 1024 && entries[3].DataEndOfFile > uint.MaxValue,
            "A logical length over 4 GiB was truncated.");
        Check(entries[4].DataEndOfFile == 9, "An alternate stream was taken instead of the unnamed data stream.");
        Check(!entries[5].HasExtraInfo, "Missing extra info was not reported.");
        Check(NtfsRecordParser.TryFileTimeToUtc(entries[0].LastWriteTimeFileTime, out DateTimeOffset parsedWrite) &&
            parsedWrite == DateTimeOffset.FromFileTime(writeTime), "A last-write time was misparsed.");
        Check(!NtfsRecordParser.TryFileTimeToUtc(0, out _) && !NtfsRecordParser.TryFileTimeToUtc(-5, out _),
            "Missing timestamps were accepted.");

        byte[] truncated = layout.Bytes.AsSpan(0, layout.Bytes.Length - 1).ToArray();
        Check(!NtfsRecordParser.TryParseLayoutBatch(truncated, truncated.Length, new List<LayoutFileEntry>()),
            "A truncated layout batch was accepted.");
        byte[] badVersionLayout = (byte[])layout.Bytes.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badVersionLayout.AsSpan(layout.Offsets[0]), 2);
        Check(!NtfsRecordParser.TryParseLayoutBatch(badVersionLayout, badVersionLayout.Length, new List<LayoutFileEntry>()),
            "An unknown layout entry version was accepted.");
        byte[] badNameLength = (byte[])layout.Bytes.Clone();
        int nameOffset = layout.Offsets[0] + 40;
        BinaryPrimitives.WriteUInt32LittleEndian(badNameLength.AsSpan(nameOffset + 16), 0xFFFFFFFE);
        Check(!NtfsRecordParser.TryParseLayoutBatch(badNameLength, badNameLength.Length, new List<LayoutFileEntry>()),
            "A huge name length was accepted.");
        byte[] badStream = (byte[])layout.Bytes.Clone();
        int streamOffset = layout.Offsets[3] +
            (int)BinaryPrimitives.ReadUInt32LittleEndian(layout.Bytes.AsSpan(layout.Offsets[3] + 28));
        BinaryPrimitives.WriteUInt32LittleEndian(badStream.AsSpan(streamOffset + 44), 3);
        Check(!NtfsRecordParser.TryParseLayoutBatch(badStream, badStream.Length, new List<LayoutFileEntry>()),
            "An odd stream identifier length was accepted.");
        Check(!NtfsRecordParser.TryParseLayoutBatch(layout.Bytes, 16, new List<LayoutFileEntry>()),
            "A layout batch with no entries was accepted.");
    }

    public static async Task TestVolumeFallback(string sandbox)
    {
        // Observed Windows capability failures ERROR_INVALID_FUNCTION and ERROR_ACCESS_DENIED.
        foreach (int error in new[] { 1, 5 })
        {
            var failing = new FakeVolumeSession();
            if (error == 1)
            {
                // No scripted batch: the fake reports ERROR_INVALID_FUNCTION.
            }
            else
            {
                failing.UsnBatches.Add(NtfsRecordWriter.UsnBatch(0, (11, 7, DirectoryAttribute, "a", 0)));
                failing.UsnErrorsAfterBatch = 0;
            }
            var reader = new NtfsVolumeIndexReader(failing, new FakeClock());
            Check(reader.TryBuild(@"C:\fallback-root", EligibleMeasurement(), [], long.MaxValue / 4, 0, null, default) is null,
                $"Volume error {error} produced a candidate.");
        }

        // Unsupported/ambiguous inputs never open a volume.
        Check(NtfsVolumeNative.ResolveLocalFixedNtfsVolume(@"\\server\share\folder") is null,
            "A UNC path resolved to a local fixed volume.");
        Check(NtfsVolumeSession.TryOpen(Path.Combine(sandbox, "missing")) is null,
            "A missing path opened as a volume session.");
        Check(NtfsVolumeNative.Classify(1) == NtfsIoFailure.InvalidFunction &&
            NtfsVolumeNative.Classify(5) == NtfsIoFailure.AccessDenied &&
            NtfsVolumeNative.Classify(38) == NtfsIoFailure.EndOfFile, "Native error classification changed.");

        // Malformed or non-progressing native buffers fail without a candidate.
        long when = NtfsRecordWriter.FileTime(2024, 1, 1);
        var goodLayout = NtfsRecordWriter.Layout(new NtfsRecordWriter.LayoutSpec(11, 0x20, when,
            [new(7, "a.txt")], [new NtfsRecordWriter.StreamSpec(3)], true));
        foreach (bool malformedUsn in new[] { true, false })
        foreach (bool malformedLayout in new[] { true, false })
        {
            if (!malformedUsn && !malformedLayout) continue;
            var session = new FakeVolumeSession
            {
                Access = new VolumeAccessInfo(@"\\.\C:", 123456, 7, false),
                UsnBatches = { NtfsRecordWriter.UsnBatch(0, (Ref(11), Ref(7), DirectoryAttribute, "a", 0),
                    (Ref(12), Ref(11), 0x20, "b.txt", 0)) },
                MalformedUsn = malformedUsn,
                MalformedLayout = malformedLayout
            };
            session.LayoutPages.AddRange(Repeat(goodLayout.Bytes, 8));
            var reader = new NtfsVolumeIndexReader(session, new FakeClock());
            Check(reader.TryBuild(@"C:\fallback-root", EligibleMeasurement(), [], long.MaxValue / 4, 0, null, default) is null,
                $"Malformed native input (usn={malformedUsn}, layout={malformedLayout}) produced a candidate.");
        }
        var stalled = new FakeVolumeSession
        {
            Access = new VolumeAccessInfo(@"\\.\C:", 123456, 7, false),
            UsnBatches = { NtfsRecordWriter.UsnBatch(99, (Ref(11), Ref(7), DirectoryAttribute, "a", 0)) },
            StopAdvancingUsn = true
        };
        stalled.LayoutPages.AddRange(Repeat(goodLayout.Bytes, 8));
        Check(new NtfsVolumeIndexReader(stalled, new FakeClock())
            .TryBuild(@"C:\fallback-root", EligibleMeasurement(), [], long.MaxValue / 4, 0, null, default) is null,
            "A non-progressing USN continuation produced a candidate.");

        // Cancellation propagates instead of falling back.
        using var cancellation = new CancellationTokenSource();
        var cancelSession = new FakeVolumeSession
        {
            Access = new VolumeAccessInfo(@"\\.\C:", 123456, 7, false),
            UsnBatches = { NtfsRecordWriter.UsnBatch(0, (Ref(11), Ref(7), DirectoryAttribute, "a", 0)) },
            CancelOnAccessNumber = cancellation,
            CancelAfterAccessCount = 1
        };
        cancelSession.LayoutPages.AddRange(Repeat(goodLayout.Bytes, 8));
        var cancelReader = new NtfsVolumeIndexReader(cancelSession, new FakeClock());
        bool cancelled = false;
        try
        {
            cancelReader.TryBuild(@"C:\cancel-root", EligibleMeasurement(), [@"C:\cancel-root"],
                long.MaxValue / 4, 0, null, cancellation.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "Cancellation did not propagate from the volume pass.");

        await RunSyntheticSuccessAsync(sandbox);
        await RunFallbackReuseAsync(sandbox);
    }

    private static IEnumerable<byte[]> Repeat(byte[] bytes, int count)
    {
        for (int i = 0; i < count; i++) yield return bytes;
    }

    private static IndexMeasurement EligibleMeasurement() => new(256, 4096, 4096 + 256, 6000, 50);

    /// <summary>
    /// Builds the same three-level Unicode tree in two ways: the ordinary reader and
    /// the native volume passes, then compares every entry, total and search result.
    /// </summary>
    private static async Task RunSyntheticSuccessAsync(string sandbox)
    {
        string root = Path.Combine(sandbox, "volume-root");
        string child = Path.Combine(root, "자식-日本語");
        string denied = Path.Combine(root, "denied");
        string reparse = Path.Combine(root, "link");
        string grand = Path.Combine(child, "grand");
        string hiddenParent = Path.Combine(child, ".hidden-dir");
        string outside = Path.Combine(sandbox, "volume-other");

        DateTimeOffset t1 = new(2024, 3, 1, 10, 0, 0, TimeSpan.Zero);
        long F(DateTimeOffset time) => time.UtcDateTime.ToFileTimeUtc();
        long journalStamp = 123456789L; // deliberately different from real write times

        // Entry descriptions used for both routes.
        var layoutSpecs = new List<NtfsRecordWriter.LayoutSpec>
        {
            new(Ref(7), DirectoryAttribute, F(t1), [new(Ref(5), "root")], [], true),
            new(Ref(99), 0x20, F(t1), [new(Ref(5), "outside.txt")], [new(2)], true),
            new(Ref(11), DirectoryAttribute, F(t1.AddMinutes(1)), [new(Ref(7), "자식-日本語")], [], true),
            new(Ref(12), DirectoryAttribute, F(t1.AddMinutes(2)), [new(Ref(7), "denied")], [], true),
            new(Ref(13), DirectoryAttribute | 0x400, F(t1.AddMinutes(3)), [new(Ref(7), "link")], [], true),
            new(Ref(14), DirectoryAttribute, F(t1.AddMinutes(4)), [new(Ref(12), "subdenied")], [], true),
            new(Ref(20), 0x20, F(t1.AddMinutes(5)),
                [new(Ref(7), "root-file.txt", 1), new(Ref(7), "ROOT-F~1.TXT", NtfsRecordWriter.Dos)],
                [new(10)], true),
            new(Ref(21), 0x20, F(t1.AddMinutes(6)), [new(Ref(7), "hard.txt")], [new(7)], true),
            new(Ref(21), 0x20, F(t1.AddMinutes(6)), [new(Ref(11), "hard-link.txt")], [new(7)], true),
            new(Ref(22), 0x20, F(t1.AddMinutes(7)), [new(Ref(7), "empty.bin")],
                [new NtfsRecordWriter.StreamSpec(0, Flags: 4)], true),
            new(Ref(23), 0x20, F(t1.AddMinutes(8)), [new(Ref(7), "with-alt.bin")],
                [new(100, Identifier: "Zone.Identifier"), new(9)], true),
            new(Ref(24), 0x20 | 0x2, F(t1.AddMinutes(9)), [new(Ref(7), "hidden-attr.txt")], [new(3)], true),
            new(Ref(25), 0x20, F(t1.AddMinutes(10)), [new(Ref(7), ".dot.txt")], [new(1)], true),
            new(Ref(30), 0x20, F(t1.AddMinutes(11)), [new(Ref(11), "same.txt")], [new(3)], true),
            new(Ref(31), DirectoryAttribute, F(t1.AddMinutes(12)), [new(Ref(11), "grand")], [], true),
            new(Ref(32), DirectoryAttribute, F(t1.AddMinutes(13)), [new(Ref(11), ".hidden-dir")], [], true),
            new(Ref(40), 0x20, F(t1.AddMinutes(14)), [new(Ref(31), "same.txt")], [new(5)], true),
            new(Ref(41), 0x20, F(t1.AddMinutes(15)), [new(Ref(31), "日本語-🚀.txt")], [new(20)], true),
            new(Ref(43), 0x20, F(t1.AddMinutes(16)), [new(Ref(31), "huge.bin")], [new(5L * 1024 * 1024 * 1024)], true),
            new(Ref(33), 0x20, F(t1.AddMinutes(17)), [new(Ref(32), "inside.txt")], [new(4)], true),
            new(Ref(50), 0x20, F(t1.AddMinutes(18)), [new(Ref(12), "blocked-file.txt")], [new(11)], true),
            new(Ref(51), 0x20, F(t1.AddMinutes(19)), [new(Ref(14), "blocked-deep.txt")], [new(13)], true),
            new(Ref(60), 0x20, F(t1.AddMinutes(20)), [new(Ref(13), "below-link.txt")], [new(6)], true)
        };

        // USN records out of order, with unmatched journal timestamps.
        var usnRecords = new List<(ulong, ulong, uint, string, long)>
        {
            (Ref(41), Ref(31), 0x20, "日本語-🚀.txt", journalStamp),
            (Ref(31), Ref(11), DirectoryAttribute, "grand", journalStamp),
            (Ref(7), Ref(7), DirectoryAttribute, "root", journalStamp), // root's self reference
            (Ref(11), Ref(7), DirectoryAttribute, "자식-日本語", journalStamp),
            (Ref(21), Ref(11), 0x20, "hard-link.txt", journalStamp),
            (Ref(12), Ref(7), DirectoryAttribute, "denied", journalStamp),
            (Ref(14), Ref(12), DirectoryAttribute, "subdenied", journalStamp),
            (Ref(40), Ref(31), 0x20, "same.txt", journalStamp),
            (Ref(20), Ref(7), 0x20, "root-file.txt", journalStamp),
            (Ref(32), Ref(11), DirectoryAttribute, ".hidden-dir", journalStamp),
            (Ref(22), Ref(7), 0x20, "empty.bin", journalStamp),
            (Ref(33), Ref(32), 0x20, "inside.txt", journalStamp),
            (Ref(23), Ref(7), 0x20, "with-alt.bin", journalStamp),
            (Ref(24), Ref(7), 0x20, "hidden-attr.txt", journalStamp),
            (Ref(30), Ref(11), 0x20, "same.txt", journalStamp),
            (Ref(21), Ref(7), 0x20, "hard.txt", journalStamp),
            (Ref(25), Ref(7), 0x20, ".dot.txt", journalStamp),
            (Ref(13), Ref(7), DirectoryAttribute | 0x400, "link", journalStamp),
            (Ref(43), Ref(31), 0x20, "huge.bin", journalStamp),
            (Ref(50), Ref(12), 0x20, "blocked-file.txt", journalStamp),
            (Ref(51), Ref(14), 0x20, "blocked-deep.txt", journalStamp),
            (Ref(60), Ref(13), 0x20, "below-link.txt", journalStamp),
            (Ref(99), Ref(5), 0x20, "outside.txt", journalStamp),
            (Ref(70), Ref(5), DirectoryAttribute, "other", journalStamp),
            (Ref(71), Ref(70), 0x20, "other-file.txt", journalStamp)
        };

        // Split the streams across batches with distinct continuations.
        var session = new FakeVolumeSession
        {
            Access = new VolumeAccessInfo(@"\\.\C:", 123456, Ref(7), false),
            Clock = new FakeClock { PerRead = 0.000001 }
        };
        session.Inaccessible.Add(denied);
        int half = usnRecords.Count / 2;
        session.UsnBatches.Add(NtfsRecordWriter.UsnBatch(1000, usnRecords.Take(half).ToArray()));
        session.UsnBatches.Add(NtfsRecordWriter.UsnBatch(0, usnRecords.Skip(half).ToArray()));
        // Split layout entries across pages; the last page ends with ERROR_HANDLE_EOF.
        var firstPage = NtfsRecordWriter.Layout(layoutSpecs.Take(10).ToArray());
        var secondPage = NtfsRecordWriter.Layout(layoutSpecs.Skip(10).ToArray());
        session.LayoutPages.Add(firstPage.Bytes);
        session.LayoutPages.Add(secondPage.Bytes);

        var explicitClock = new FakeClock { PerRead = 0.000001 };
        session.Clock = explicitClock;
        var reader = new NtfsVolumeIndexReader(session, explicitClock);
        IndexedScan? candidate = reader.TryBuild(root, EligibleMeasurement(),
            [.. Enumerable.Range(0, 16).Select(i => Path.Combine(root, "sample-" + i))],
            long.MaxValue / 4, 0, null, default);
        Check(candidate is not null, "The synthetic eligible volume did not produce a candidate.");
        DirectoryIndexSnapshot volumeSnapshot = IndexScanBuilder.Build(root, candidate!, default);
        Check(session.Checked.Contains(root) && !session.Checked.Contains(reparse) &&
            !session.Checked.Contains(Path.Combine(reparse, "below-link.txt")),
            "The candidate checked an out-of-scope or reparse location.");
        Check(session.UsnBatches.Count == 2 && session.Events.Count(e => e.StartsWith("usn:", StringComparison.Ordinal)) >= 2,
            "The USN continuation was not followed across batches.");

        // Ordinary build over the same tree (denied -> UnauthorizedAccessException,
        // reparse folder not read, hidden-dir read, link contents absent from listing).
        var ordinaryEntries = new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in layoutSpecs)
        {
            foreach (var name in spec.Names)
            {
                if ((name.Flags & NtfsRecordWriter.Primary) == 0) continue; // DOS-only alias
                string parentPath = ParentPathOf(name.Parent, root, child, denied, reparse, grand, hiddenParent, outside);
                if (parentPath.Length == 0) continue;
                if (!spec.IncludeExtra) continue;
                string path = Path.Combine(parentPath, name.Name);
                bool isDirectory = (spec.Attributes & DirectoryAttribute) != 0;
                long length = isDirectory ? 0
                    : spec.Streams.Where(s => s.AttributeType == 0x80 && s.Identifier is null).Sum(s => s.EndOfFile);
                if (!isDirectory && !spec.Streams.Any(stream => stream.AttributeType == 0x80 && stream.Identifier is null))
                    continue; // no unnamed data stream = not listed
                var entry = new FileEntry(name.Name, path, isDirectory, length,
                    DateTimeOffset.FromFileTime(spec.LastWriteFileTime), (FileAttributes)spec.Attributes);
                if (!ordinaryEntries.TryGetValue(parentPath, out List<FileEntry>? list))
                    ordinaryEntries[parentPath] = list = [];
                if (!list.Any(existing => string.Equals(existing.FullPath, path, StringComparison.OrdinalIgnoreCase)))
                    list.Add(entry);
            }
        }
        // Ordinary enumeration never follows the reparse directory, so its below-link
        // child and the NTFS $ metadata / unrelated siblings do not exist in listings.
        ordinaryEntries.Remove(reparse);
        var ordinary = new DirectoryIndexService((path, token) =>
        {
            if (string.Equals(path, denied, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, Path.Combine(denied, "subdenied"), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("denied");
            return ordinaryEntries.TryGetValue(path, out List<FileEntry>? list) ? list.ToArray() : [];
        });
        DirectoryIndexSnapshot ordinarySnapshot = await ordinary.BuildAsync(root);
        Check(ordinarySnapshot.Entries.Count == volumeSnapshot.Entries.Count,
            "The volume snapshot and ordinary snapshot have different entry counts.");
        Check(volumeSnapshot.Entries.Count >= 15, "The synthetic tree was too small to be meaningful.");
        foreach (IndexedEntry entry in ordinarySnapshot.Entries)
        {
            IndexedEntry? match = volumeSnapshot.Entries.FirstOrDefault(candidateEntry =>
                string.Equals(candidateEntry.FullPath, entry.FullPath, StringComparison.OrdinalIgnoreCase));
            Check(match is not null, "The volume snapshot missed " + entry.FullPath);
            Check(match!.Name == entry.Name && match.IsDirectory == entry.IsDirectory,
                "Name or directory kind differs for " + entry.FullPath);
            Check(match.Length == entry.Length, "Length differs for " + entry.FullPath);
            Check(match.LastWriteTime == entry.LastWriteTime,
                "The last-write time differs from the metadata pass for " + entry.FullPath);
            Check(match.Attributes == entry.Attributes, "Attributes differ for " + entry.FullPath);
        }
        Check(volumeSnapshot.GetTotalSize(child) == ordinarySnapshot.GetTotalSize(child) &&
            volumeSnapshot.GetTotalSize(grand) == ordinarySnapshot.GetTotalSize(grand) &&
            volumeSnapshot.GetTotalSize(hiddenParent) == ordinarySnapshot.GetTotalSize(hiddenParent),
            "Known folder totals differ between the two routes.");
        Check(volumeSnapshot.GetTotalSize(root) is null && ordinarySnapshot.GetTotalSize(root) is null,
            "A tree containing an inaccessible folder reported an exact root total.");
        Check(volumeSnapshot.GetTotalSize(denied) is null && volumeSnapshot.IsIndexedFolder(denied) == false,
            "A denied folder reported a total or searchable coverage.");
        Check(volumeSnapshot.GetTotalSize(reparse) is null && volumeSnapshot.IsIndexedFolder(reparse) == false,
            "A reparse-point folder reported a total or searchable coverage.");
        Check(volumeSnapshot.InaccessibleDirectoryCount == ordinarySnapshot.InaccessibleDirectoryCount,
            "Inaccessible folder counts differ between the two routes.");
        foreach (string term in new[] { "same", "日本語", "inside", "blocked", "outside", "link", "hard" })
        foreach (bool showHidden in new[] { false, true })
        {
            var volumeMatches = volumeSnapshot.Search(root, term, showHidden).Select(e => e.FullPath)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            var ordinaryMatches = ordinarySnapshot.Search(root, term, showHidden).Select(e => e.FullPath)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
            Check(volumeMatches.SequenceEqual(ordinaryMatches),
                $"Search for '{term}' (hidden={showHidden}) differs: {string.Join(",", volumeMatches)} vs {string.Join(",", ordinaryMatches)}");
        }
        // Scope: root below volume root excludes the sibling "outside"; the out-of-scope names
        // must not appear anywhere in the published candidate.
        Check(volumeSnapshot.Entries.All(e => e.FullPath.StartsWith(root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)), "Out-of-scope entries leaked into the snapshot.");
        Check(volumeSnapshot.Search(root, "outside", true).Count == 0 && volumeSnapshot.Search(root, "other-file", true).Count == 0,
            "Sibling volume data leaked into search results.");
    }

    private static string ParentPathOf(ulong parent, string root, string child, string denied, string reparse,
        string grand, string hiddenParent, string outside) => parent switch
    {
        var p when p == Ref(5) => Path.GetDirectoryName(root)!,
        var p when p == Ref(7) => root,
        var p when p == Ref(11) => child,
        var p when p == Ref(12) => denied,
        var p when p == Ref(13) => reparse,
        var p when p == Ref(14) => Path.Combine(denied, "subdenied"),
        var p when p == Ref(31) => grand,
        var p when p == Ref(32) => hiddenParent,
        var p when p == Ref(70) => outside,
        _ => string.Empty
    };

    /// <summary>
    /// The ordinary injected reader must never probe a volume, and a rejected
    /// candidate must resume the existing queue without rereading any folder.
    /// </summary>
    private static async Task RunFallbackReuseAsync(string sandbox)
    {
        // Build a tree big enough to pass the gate, all via an injected reader.
        const string fakeRoot = @"C:\fallback-root";
        int reads = 0;
        var visited = new List<string>();
        var rootChildren = new List<FileEntry>();
        var perDirectory = new Dictionary<string, FileEntry[]>(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset stamp = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        for (int r = 0; r < 6000; r++)
            rootChildren.Add(new FileEntry($"root-file-{r:D5}.bin", Path.Combine(fakeRoot, $"root-file-{r:D5}.bin"),
                false, 1, stamp, FileAttributes.Normal));
        for (int d = 0; d < 4000; d++)
        {
            string dirPath = Path.Combine(fakeRoot, $"dir-{d:D4}");
            rootChildren.Add(new FileEntry($"dir-{d:D4}", dirPath, true, 0, stamp, FileAttributes.Directory));
            var files = new FileEntry[14];
            for (int f = 0; f < files.Length; f++)
                files[f] = new FileEntry($"f{f}.bin", Path.Combine(dirPath, $"f{f}.bin"), false, 1, stamp,
                    FileAttributes.Normal);
            perDirectory[dirPath] = files;
        }
        var reader = (string path, CancellationToken token) =>
        {
            Interlocked.Increment(ref reads);
            lock (visited) visited.Add(path);
            if (string.Equals(path, fakeRoot, StringComparison.OrdinalIgnoreCase))
                return (IReadOnlyList<FileEntry>)rootChildren;
            return perDirectory.TryGetValue(path, out FileEntry[]? files)
                ? files : Array.Empty<FileEntry>();
        };

        // Injected reader constructor: no native provider, so no volume access at all.
        var injected = new DirectoryIndexService(reader);
        DirectoryIndexSnapshot plain = await injected.BuildAsync(fakeRoot);
        Check(plain.FileCount == 6000 + 4000 * 14, "The fallback fixture file count is wrong.");

        reads = 0;
        visited.Clear();
        int probes = 0;
        var provReader = new DirectoryIndexService(reader, root =>
        {
            probes++;
            return new RejectingProvider();
        }, new FakeClock());
        DirectoryIndexSnapshot fallback = await provReader.BuildAsync(fakeRoot);
        Check(probes == 1, $"The volume eligibility was probed {probes} times instead of once.");
        Check(fallback.FileCount == plain.FileCount && fallback.Entries.Count == plain.Entries.Count,
            "The fallback index differs from the plain ordinary index.");
        Check(visited.Count == visited.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            "Fallback reread a directory instead of reusing the completed ordinary sample.");
        Check(visited.Count == 1 + 4000, $"Fallback read {visited.Count} directories instead of {1 + 4000}.");

        // A successful candidate replaces the ordinary partial build, and injected
        // ordinary readers still never trigger the production factory.
        int factoryCalls = 0;
        var candidateBuilder = new DirectoryIndexService(reader, root =>
        {
            factoryCalls++;
            return null;
        }, new FakeClock());
        await candidateBuilder.BuildAsync(fakeRoot);
        Check(factoryCalls == 1, "The provider factory was not consulted exactly once for an eligible tree.");
    }

    private sealed class RejectingProvider : INtfsVolumeProvider
    {
        public IndexedScan? TryBuild(string root, in IndexMeasurement ordinary,
            IReadOnlyList<string> knownAccessibleDirectories, long availableHeadroomBytes,
            long retainedOrdinaryBytes, IProgress<IndexProgress>? progress, CancellationToken cancellationToken)
        {
            Check(ordinary.DirectoriesScanned >= 256 && ordinary.PendingDirectories > 0,
                "The provider was consulted before the traversal was eligible.");
            Check(knownAccessibleDirectories.Count > 0, "No known accessible directories were passed to the provider.");
            return null;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
