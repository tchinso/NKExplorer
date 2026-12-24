using System.Diagnostics;
using System.Globalization;
using NKExplorer.Benchmarks;
using NKExplorer.Core;

const string directoryPrefix = "NKExplorer-benchmark-";
const string ownerFileName = ".nkexplorer-benchmark-owner";
const int defaultFileCount = 10_000;
const int defaultIterations = 7;

if (args.Length >= 1 && args[0] == "--synthetic")
{
    if (args.Length > 3 || !TryReadPositiveInt(args, 1, 100_000, 1_000_000, out int syntheticCount) ||
        !TryReadPositiveInt(args, 2, defaultIterations, 100, out int syntheticIterations))
    {
        Console.Error.WriteLine("사용법: NKExplorer.Benchmarks --synthetic [항목 수: 1~1000000] [반복 수: 1~100]");
        return 1;
    }
    SyntheticBenchmarks.Run(syntheticCount, syntheticIterations);
    return 0;
}
if (args.Length >= 1 && args[0] == "--ui")
{
    if (args.Length > 3 || !TryReadPositiveInt(args, 1, 100_000, 1_000_000, out int uiCount) ||
        !TryReadPositiveInt(args, 2, defaultIterations, 100, out int uiIterations))
    {
        Console.Error.WriteLine("사용법: NKExplorer.Benchmarks --ui [항목 수: 1~1000000] [반복 수: 1~100]");
        return 1;
    }
    return NKExplorer.Benchmarks.UiBenchmarks.Run(uiCount, uiIterations);
}
if (args.Length > 2 || !TryReadPositiveInt(args, 0, defaultFileCount, 1_000_000, out int fileCount) ||
    !TryReadPositiveInt(args, 1, defaultIterations, 100, out int iterations))
{
    Console.Error.WriteLine("사용법: NKExplorer.Benchmarks [파일 수: 1~1000000] [반복 수: 1~100]");
    return 1;
}

string tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
string workspace = Directory.CreateTempSubdirectory(directoryPrefix).FullName;
string token = Guid.NewGuid().ToString("N");
bool ownerRecorded = false;

try
{
    // The marker allows cleanup only for the directory this run created.
    string ownerFile = Path.Combine(workspace, ownerFileName);
    using (var file = new FileStream(ownerFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    using (var writer = new StreamWriter(file))
        writer.Write(token);
    ownerRecorded = true;

    string testDirectory = Path.Combine(workspace, "files");
    Directory.CreateDirectory(testDirectory);
    for (int i = 0; i < fileCount; i++)
    {
        string category = i % 10 == 0 ? "찾기" : "일반";
        string name = $"파일_{i:D7}_日本語_{category}.txt";
        using var file = new FileStream(Path.Combine(testDirectory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    var service = new DirectoryListingService();
    var enumerationQuery = new DirectoryQuery { ShowHidden = true, SkipSort = true };
    var searchQuery = new DirectoryQuery { ShowHidden = true, Filter = "찾기" };
    var sortQuery = new DirectoryQuery { ShowHidden = true, SortBy = DirectorySortColumn.Name };

    // Warm up the JIT and take one immutable snapshot for the cache measurements.
    var snapshot = (await service.ListAsync(testDirectory, enumerationQuery)).ToArray();
    EnsureCount(snapshot.Length, fileCount);
    new Random(42).Shuffle(snapshot.AsSpan());
    int matchingCount = (fileCount + 9) / 10;
    EnsureCount((await service.FilterAndSortAsync(snapshot, searchQuery)).Count, matchingCount);
    EnsureCount((await service.FilterAndSortAsync(snapshot, sortQuery)).Count, fileCount);

    double enumerationMs = await MedianMillisecondsAsync(
        () => service.ListAsync(testDirectory, enumerationQuery), fileCount, iterations);
    double searchMs = await MedianMillisecondsAsync(
        () => service.FilterAndSortAsync(snapshot, searchQuery), matchingCount, iterations);
    double sortMs = await MedianMillisecondsAsync(
        () => service.FilterAndSortAsync(snapshot, sortQuery), fileCount, iterations);

    Console.WriteLine($"파일 {fileCount:N0}개, 반복 {iterations:N0}회 (중앙값)");
    Console.WriteLine($"폴더 열거 (정렬 제외):          {enumerationMs:N2} ms");
    Console.WriteLine($"캐시 검색 및 일치 결과 정렬:    {searchMs:N2} ms ({matchingCount:N0}개 일치)");
    Console.WriteLine($"캐시 전체 정렬:                 {sortMs:N2} ms");
    Console.WriteLine("준비·정리 및 워밍업 시간은 제외됩니다. 디스크 캐시가 따뜻한 상태일 수 있습니다.");
    Console.WriteLine("이 값은 현재 환경의 절대 측정치이며 원본 프로그램과 비교한 결과가 아닙니다.");
    return 0;
}
finally
{
    if (ownerRecorded)
        DeleteOwnedWorkspace(workspace, tempRoot, token);
}

static bool TryReadPositiveInt(string[] values, int index, int defaultValue, int maximum, out int result)
{
    result = defaultValue;
    return index >= values.Length ||
        (int.TryParse(values[index], NumberStyles.None, CultureInfo.InvariantCulture, out result) &&
         result >= 1 && result <= maximum);
}

static async Task<double> MedianMillisecondsAsync(
    Func<Task<List<FileEntry>>> operation, int expectedCount, int iterations)
{
    var measurements = new double[iterations];
    for (int i = 0; i < measurements.Length; i++)
    {
        long start = Stopwatch.GetTimestamp();
        var result = await operation();
        measurements[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        EnsureCount(result.Count, expectedCount);
    }

    Array.Sort(measurements);
    int middle = measurements.Length / 2;
    return measurements.Length % 2 == 0
        ? (measurements[middle - 1] + measurements[middle]) / 2
        : measurements[middle];
}

static void EnsureCount(int actual, int expected)
{
    if (actual != expected)
        throw new InvalidOperationException($"예상 항목 {expected:N0}개, 실제 항목 {actual:N0}개");
}

static void DeleteOwnedWorkspace(string workspace, string tempRoot, string token)
{
    string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
    string? parent = Path.GetDirectoryName(fullPath);
    string name = Path.GetFileName(fullPath);
    string marker = Path.Combine(fullPath, ownerFileName);

    if (!string.Equals(parent, tempRoot, StringComparison.OrdinalIgnoreCase) ||
        !name.StartsWith(directoryPrefix, StringComparison.Ordinal) || name.Length <= directoryPrefix.Length ||
        !Directory.Exists(fullPath) ||
        (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0 ||
        !File.Exists(marker) || (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 ||
        !string.Equals(File.ReadAllText(marker), token, StringComparison.Ordinal))
    {
        throw new InvalidOperationException("임시 폴더를 확인할 수 없어 삭제하지 않았습니다: " + fullPath);
    }

    string testDirectory = Path.Combine(fullPath, "files");
    if (Directory.Exists(testDirectory) && (File.GetAttributes(testDirectory) & FileAttributes.ReparsePoint) != 0)
        throw new InvalidOperationException("임시 데이터 폴더가 재분석 지점이므로 삭제하지 않았습니다: " + fullPath);

    Directory.Delete(fullPath, recursive: true);
}
