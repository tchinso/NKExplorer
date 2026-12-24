using System.Diagnostics;
using System.Globalization;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using NKExplorer.Core;

namespace NKExplorer.Benchmarks;

internal static class SyntheticBenchmarks
{
    internal static readonly string[] FilterTokens = ["rareone", "commonten"];

    internal static void Run(int count, int iterations)
    {
        Console.WriteLine($"== Synthetic listing benchmark: {count:N0} items, {iterations} iterations ==");
        Console.WriteLine($"CPU logical={Environment.ProcessorCount}, Vector128={Vector128.IsHardwareAccelerated}, " +
            $"Vector256={Vector256.IsHardwareAccelerated}, AVX2={Avx2.IsSupported}, AVX512F={Avx512F.IsSupported}");
        FileEntry[] entries = SyntheticData.Create(count);
        var service = new DirectoryListingService();
        var folderSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var mediaKeys = new Dictionary<string, MediaSortKey>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < entries.Length; index++)
        {
            if (entries[index].IsDirectory) folderSizes[entries[index].FullPath] = index % 97;
            mediaKeys[entries[index].FullPath] = new MediaSortKey(
                index % 5 == 0 ? null : 640 + (index % 4) * 320,
                index % 5 == 0 ? null : 360 + (index % 3) * 240,
                index % 7 == 0 ? null : (index % 11) * TimeSpan.TicksPerSecond);
        }

        var filterQueries = new (string Label, string Filter, int Expected)[]
        {
            ("filter empty", "", count),
            ("filter ~1%", FilterTokens[0], count / 100),
            ("filter ~10%", FilterTokens[1], count / 10),
            ("filter all", "파일_", count - Math.Max(1, count / 25))
        };
        foreach ((string label, string filter, int expected) in filterQueries)
        {
            var query = new DirectoryQuery { Filter = filter, ShowHidden = true, SortBy = DirectorySortColumn.Name };
            Measure(label + " name asc", () => service.FilterAndSortAsync(entries, query).GetAwaiter().GetResult(),
                result => result.Count == expected && Checksum(result) == Checksum(service.FilterAndSortAsync(entries, query).GetAwaiter().GetResult()),
                iterations, result => $"{result.Count:N0} items, checksum {Checksum(result):X16}");
        }

        foreach (DirectorySortColumn column in Enum.GetValues<DirectorySortColumn>())
        {
            foreach (bool descending in new[] { false, true })
            {
                var query = new DirectoryQuery
                {
                    ShowHidden = true, SortBy = column, Descending = descending,
                    SortContext = new DirectorySortContext { FolderSize = path => folderSizes.GetValueOrDefault(path), MediaKeys = mediaKeys }
                };
                Measure($"sort {column} {(descending ? "desc" : "asc")}",
                    () => service.FilterAndSortAsync(entries, query).GetAwaiter().GetResult(),
                    result => result.Count == count,
                    Math.Max(3, iterations / 2), result => $"{result.Count:N0} items, checksum {Checksum(result):X16}");
            }
        }

        // Typing a search then deleting it: the filter progressively narrows and clears.
        string[] typingStages = ["", "파", "파일", "파일_", "파일_0", "파일_00"];
        long typingChecksum = 0;
        Measure("consecutive search type and clear", () =>
        {
            long checksum = 0;
            foreach (string stage in typingStages)
            {
                var query = new DirectoryQuery { Filter = stage, ShowHidden = true, SortBy = DirectorySortColumn.Name };
                List<FileEntry> result = service.FilterAndSortAsync(entries, query).GetAwaiter().GetResult();
                checksum ^= Checksum(result);
            }
            typingChecksum = checksum;
            return entries;
        }, _ => true, iterations, _ => $"typing checksum {typingChecksum:X16}");

        IndexBenchmarks.Run(count, iterations);
    }

    internal static long Checksum(IReadOnlyList<FileEntry> entries)
    {
        long hash = 1469598103934665603L;
        foreach (FileEntry entry in entries)
        {
            foreach (char character in entry.Name)
            {
                hash ^= character;
                hash *= 1099511628211L;
            }
            hash ^= entry.Length;
            hash *= 1099511628211L;
        }
        return hash;
    }

    internal static void Measure<T>(string name, Func<T> operation, Func<T, bool> validate, int iterations,
        Func<T, string>? describe = null)
    {
        // Warm up JIT and gather the expected checksum outside the measured window.
        T warm = operation();
        if (!validate(warm)) throw new InvalidOperationException($"Validation failed for {name}.");
        string description = describe?.Invoke(warm) ?? string.Empty;
        long baseline = GC.GetTotalAllocatedBytes(precise: false);
        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        var times = new double[iterations];
        long allocated = 0;
        for (int index = 0; index < iterations; index++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long before = GC.GetTotalAllocatedBytes(precise: false);
            long start = Stopwatch.GetTimestamp();
            T result = operation();
            times[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            allocated += GC.GetTotalAllocatedBytes(precise: false) - before;
            if (!validate(result)) throw new InvalidOperationException($"Validation failed for {name}.");
        }
        Array.Sort(times);
        double median = times[times.Length / 2];
        double p95 = times[Math.Min(times.Length - 1, (int)Math.Ceiling(times.Length * 0.95) - 1)];
        int g0 = GC.CollectionCount(0) - gc0, g1 = GC.CollectionCount(1) - gc1, g2 = GC.CollectionCount(2) - gc2;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{name,-44} | median {median,9:F2} ms | p95 {p95,9:F2} ms | alloc {allocated / iterations,13:N0} B/op | GC {g0}/{g1}/{g2} | {description}"));
        _ = baseline;
    }
}

internal static class SyntheticData
{
    internal static FileEntry[] Create(int count)
    {
        var random = new Random(12345);
        var entries = new FileEntry[count];
        int directoryCount = Math.Max(1, count / 25);
        for (int index = 0; index < count; index++)
        {
            bool directory = index < directoryCount;
            string baseName = $"파일_{index % 5000:D5}_ファイル_{index % 17}_cat{(index % 37 == 0 ? "😺" : "")}";
            string extension = directory ? string.Empty : (index % 5) switch
            {
                0 => ".txt", 1 => ".jpg", 2 => ".mp4", 3 => ".zip", _ => ".bin"
            };
            string rarity = index % 100 == 0 ? "_rareone" : string.Empty;
            string common = index % 10 == 0 ? "_commonten" : string.Empty;
            string name = directory ? $"폴더_{index:D5}_日本語{rarity}{common}" : backslashSafe(baseName) + $"_{index % 13}" + rarity + common + extension;
            string path = $@"C:\bench\{index % 32}\{name}";
            FileAttributes attributes = (FileAttributes)(index % 19 == 0 ? (int)(FileAttributes.Hidden | FileAttributes.Directory) : directory ? (int)FileAttributes.Directory : (int)FileAttributes.Normal);
            long length = directory ? 0 : (long)(random.Next(0, 1 << 20)) * (index % 9 + 1);
            entries[index] = new FileEntry(name, path, directory, length,
                new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(index % 500000), attributes);
        }
        new Random(42).Shuffle(entries.AsSpan());
        return entries;
    }

    private static string backslashSafe(string value) => value.Replace('\\', '_').Replace('/', '_');
}

internal static class IndexBenchmarks
{
    internal static void Run(int requestedCount, int iterations)
    {
        int itemCount = Math.Min(requestedCount, 200_000);
        Console.WriteLine($"-- Synthetic index benchmark: {itemCount:N0} items --");
        int folders = Math.Max(4, (int)Math.Sqrt(itemCount / 4));
        int filesPerFolder = Math.Max(1, itemCount / folders - 1);
        var tree = new Dictionary<string, List<FileEntry>>(StringComparer.OrdinalIgnoreCase);
        string root = @"C:\idxroot";
        tree[root] = [];
        for (int folder = 0; folder < folders; folder++)
        {
            string folderPath = $@"C:\idxroot\dir{folder:D4}_한글";
            tree[root].Add(new FileEntry(Path.GetFileName(folderPath), folderPath, true, 0,
                DateTimeOffset.UnixEpoch, FileAttributes.Directory));
            var children = new List<FileEntry>(filesPerFolder);
            for (int file = 0; file < filesPerFolder; file++)
            {
                string fileName = $"항목_{file:D5}_{(file % 10 == 0 ? "찾기" : "일반")}.dat";
                children.Add(new FileEntry(fileName, $@"{folderPath}\{fileName}", false, (file + 1) * 7,
                    DateTimeOffset.UnixEpoch, FileAttributes.Normal));
            }
            tree[folderPath] = children;
        }
        tree[@"C:\idxroot\dir0000_한글\hidden"] = [new FileEntry("비밀찾기.txt", @"C:\idxroot\dir0000_한글\hidden\비밀찾기.txt", false, 3, DateTimeOffset.UnixEpoch, FileAttributes.Normal)];
        tree[@"C:\idxroot\dir0000_한글"].Add(new FileEntry("hidden", @"C:\idxroot\dir0000_한글\hidden", true, 0, DateTimeOffset.UnixEpoch, FileAttributes.Hidden | FileAttributes.Directory));

        // Warm the injected reader path with a small build so only the measured build is timed.
        var reader = (string path, CancellationToken token) =>
        {
            token.ThrowIfCancellationRequested();
            return tree.TryGetValue(path, out List<FileEntry>? value) ? (IReadOnlyList<FileEntry>)value : [];
        };
        var service = new DirectoryIndexService(reader);
        DirectoryIndexSnapshot snapshot = service.BuildAsync(root).GetAwaiter().GetResult();
        int expected = tree.Values.Sum(list => (int)list.Count);
        if (snapshot.Entries.Count != expected)
            throw new InvalidOperationException("Synthetic index validation failed.");
        SyntheticBenchmarks.Measure("index build (wide injected tree)", () => service.BuildAsync(root).GetAwaiter().GetResult(),
            result => result.Entries.Count == expected, Math.Max(3, iterations / 2), result => $"{result.Entries.Count:N0} entries");
        SyntheticBenchmarks.Measure("index search 전체 범위", () => snapshot.Search(root, "찾기", showHidden: false),
            result => result.Count == folders * (filesPerFolder / 10 + 1), iterations, result => $"{result.Count:N0} matches");
        string smallScope = $@"C:\idxroot\dir{folders / 2:D4}_한글";
        SyntheticBenchmarks.Measure("index search 작은 범위", () => snapshot.Search(smallScope, "찾기", showHidden: false),
            result => result.Count == filesPerFolder / 10 + 1, iterations, result => $"{result.Count:N0} matches");
        SyntheticBenchmarks.Measure("index total size", () => snapshot.GetTotalSize(root), result => result is > 0, iterations,
            result => $"{result} B");
    }
}
