using System.Globalization;
using System.Security;
using System.Text.RegularExpressions;

namespace NKExplorer.Core;

internal sealed record ArchiveCandidate(ArchiveSet Set, ArchiveInspectionResult? PreliminaryResult);

/// <summary>
/// Groups one directory's regular files into logical ZIP, 7z and RAR archives,
/// including explicitly named split sets and generic .NNN sets identified by
/// their first volume's signature. Missing, duplicate or non-numeric volume
/// problems become preliminary damage results before any inspection work.
/// </summary>
internal static class ArchiveSetResolver
{
    internal const long MaxVolumeNumber = 1_000_000_000_000L;
    private const int MaxDisplayWidth = 32;

    private static readonly Regex PartRarPattern = new(@"^(?<base>.*)\.part(?<n>[0-9]+)\.rar$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ExplicitNumberPattern = new(@"^(?<base>.*\.(?:7z|zip|rar))\.(?<n>[0-9]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ZipVolumePattern = new(@"^(?<base>.*)\.z(?<n>[0-9]{2,})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LegacyRarPattern = new(@"^(?<base>.*)\.(?<letter>[r-z])(?<n>[0-9]{2})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex GenericNumberPattern = new(@"^(?<base>.*)\.(?<n>[0-9]{3,})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal readonly record struct VolumeNumber(long Value, bool Oversized);

    private sealed record VolumeFile(string Path, string Name, string Base, string Digits, VolumeNumber Parsed)
    {
        internal long Number => Parsed.Value;
        internal bool Oversized => Parsed.Oversized;
        internal int Width => Digits.Length;
    }

    internal static IReadOnlyList<ArchiveCandidate> ResolveDirectory(IReadOnlyList<string> files,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(files);
        token.ThrowIfCancellationRequested();
        var byDirectory = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in files)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) continue;
            string? directory;
            try { directory = Path.GetDirectoryName(path); }
            catch (ArgumentException) { continue; }
            if (string.IsNullOrEmpty(directory)) continue;
            if (!byDirectory.TryGetValue(directory, out List<string>? list))
                byDirectory[directory] = list = [];
            list.Add(path);
        }

        var results = new List<ArchiveCandidate>();
        foreach (List<string> directoryFiles in byDirectory.Values)
        {
            token.ThrowIfCancellationRequested();
            results.AddRange(ResolveOneDirectory(directoryFiles, token));
        }
        return results
            .OrderBy(candidate => candidate.Set.RepresentativePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Set.RepresentativePath, StringComparer.Ordinal)
            .ToArray();
    }

    internal static VolumeNumber ParseVolumeNumber(string digits)
    {
        foreach (char character in digits)
        {
            if (character is < '0' or > '9') return new VolumeNumber(MaxVolumeNumber + 1, true);
        }
        string trimmed = digits.TrimStart('0');
        if (trimmed.Length == 0) return new VolumeNumber(0, false);
        if (!long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out long value) ||
            value < 0 || value > MaxVolumeNumber)
            return new VolumeNumber(MaxVolumeNumber + 1, true);
        return new VolumeNumber(value, false);
    }

    private static IEnumerable<ArchiveCandidate> ResolveOneDirectory(IReadOnlyList<string> files,
        CancellationToken token)
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files.OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                     .ThenBy(path => path, StringComparer.Ordinal))
        {
            string name = Path.GetFileName(file);
            if (name.Length > 0) byName.TryAdd(name, file);
        }

        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var output = new List<ArchiveCandidate>();

        // 1. .z01, .z02, ..., .zip: the .zip file is the last volume, not a standalone archive.
        var zipBuckets = new Dictionary<string, List<VolumeFile>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string path) in byName)
        {
            Match match = ZipVolumePattern.Match(name);
            if (!match.Success || match.Groups["n"].Value.Length < 2) continue;
            VolumeFile volume = MakeVolume(path, name, match.Groups["base"].Value, match.Groups["n"].Value);
            AddToBucket(zipBuckets, volume.Base, volume);
        }
        foreach (List<VolumeFile> bucket in zipBuckets.Values)
        {
            token.ThrowIfCancellationRequested();
            List<VolumeFile> sorted = SortVolumes(bucket);
            string expectedZip = sorted[0].Base + ".zip";
            string? zipPath = byName.TryGetValue(expectedZip, out string? foundZip) ? foundZip : null;
            foreach (VolumeFile volume in sorted) consumed.Add(volume.Name);
            if (zipPath is not null) consumed.Add(Path.GetFileName(zipPath));
            var problems = new List<string>();
            int width = DisplayWidth(sorted, 2);
            ValidateSequence(sorted, 1, "ZIP 볼륨", number =>
                sorted[0].Base + ".z" + number.ToString(FormatWidth(width), CultureInfo.InvariantCulture),
                problems);
            if (zipPath is null)
                problems.Add($"마지막 ZIP 볼륨 누락: {expectedZip}");
            var volumes = sorted.Select(item => item.Path).ToList();
            if (zipPath is not null) volumes.Add(zipPath);
            if (zipPath is not null) CollectZeroByteProblems(volumes, problems, token);
            string representative = zipPath ?? sorted[0].Path;
            output.Add(CreateCandidate(ArchiveFormat.Zip, representative, volumes,
                ArchiveVolumeLayout.NativeVolumes, problems));
        }

        // 2. name.part01.rar, name.part1.rar ... (checked before ordinary .rar).
        var partBuckets = new Dictionary<string, List<VolumeFile>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string path) in byName)
        {
            Match match = PartRarPattern.Match(name);
            if (!match.Success) continue;
            VolumeFile volume = MakeVolume(path, name, match.Groups["base"].Value, match.Groups["n"].Value);
            AddToBucket(partBuckets, volume.Base, volume);
        }
        foreach (List<VolumeFile> bucket in partBuckets.Values)
        {
            token.ThrowIfCancellationRequested();
            List<VolumeFile> sorted = SortVolumes(bucket);
            foreach (VolumeFile volume in sorted) consumed.Add(volume.Name);
            var problems = new List<string>();
            int width = DisplayWidth(sorted, 1);
            ValidateSequence(sorted, 1, "RAR 파트", number =>
                sorted[0].Base + ".part" + number.ToString(FormatWidth(width), CultureInfo.InvariantCulture) + ".rar",
                problems);
            var volumes = sorted.Select(item => item.Path).ToList();
            CollectZeroByteProblems(volumes, problems, token);
            output.Add(CreateCandidate(ArchiveFormat.Rar, sorted[0].Path, volumes,
                ArchiveVolumeLayout.NativeVolumes, problems));
        }

        // 3. name.7z.001, name.zip.001, name.rar.001 ... (explicit format and numbered).
        var explicitBuckets = new Dictionary<string, (ArchiveFormat Format, List<VolumeFile> Files)>(
            StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string path) in byName)
        {
            Match match = ExplicitNumberPattern.Match(name);
            if (!match.Success || match.Groups["n"].Value.Length < 3) continue;
            string baseName = match.Groups["base"].Value;
            ArchiveFormat format = Path.GetExtension(baseName).ToLowerInvariant() switch
            {
                ".7z" => ArchiveFormat.SevenZip,
                ".zip" => ArchiveFormat.Zip,
                ".rar" => ArchiveFormat.Rar,
                _ => ArchiveFormat.Zip
            };
            VolumeFile volume = MakeVolume(path, name, baseName, match.Groups["n"].Value);
            if (!explicitBuckets.TryGetValue(baseName, out var bucket))
                explicitBuckets[baseName] = bucket = (format, []);
            bucket.Files.Add(volume);
        }
        foreach ((string baseName, (ArchiveFormat format, List<VolumeFile> bucket)) in explicitBuckets)
        {
            token.ThrowIfCancellationRequested();
            List<VolumeFile> sorted = SortVolumes(bucket);
            foreach (VolumeFile volume in sorted) consumed.Add(volume.Name);
            var problems = new List<string>();
            int width = DisplayWidth(sorted, 3);
            string label = format switch
            {
                ArchiveFormat.SevenZip => "7z 볼륨",
                ArchiveFormat.Zip => "ZIP 볼륨",
                _ => "RAR 볼륨"
            };
            ValidateSequence(sorted, 1, label, number =>
                baseName + "." + number.ToString(FormatWidth(width), CultureInfo.InvariantCulture), problems);
            var volumes = sorted.Select(item => item.Path).ToList();
            CollectZeroByteProblems(volumes, problems, token);
            ArchiveVolumeLayout layout = format switch
            {
                ArchiveFormat.Rar => RarExplicitLayout(sorted, token),
                ArchiveFormat.SevenZip or ArchiveFormat.Zip => ArchiveVolumeLayout.Concatenated,
                _ => ArchiveVolumeLayout.Concatenated
            };
            output.Add(CreateCandidate(format, sorted[0].Path, volumes, layout, problems));
        }

        // 4. Legacy RAR: name.rar, name.r00 ... name.r99, name.s00 ... name.s99 ...
        var legacyBuckets = new Dictionary<string, List<VolumeFile>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string path) in byName)
        {
            Match match = LegacyRarPattern.Match(name);
            if (!match.Success || match.Groups["n"].Value.Length != 2) continue;
            VolumeFile volume = MakeVolume(path, name, match.Groups["base"].Value, match.Groups["n"].Value);
            int letter = char.ToLowerInvariant(match.Groups["letter"].Value[0]) - 'r';
            int number = (int)volume.Number;
            VolumeFile mapped = volume with { Parsed = new VolumeNumber(1L + letter * 100L + number, false) };
            // Keep the raw letter/number in Digits, but Number now means legacy sequence index.
            AddToBucket(legacyBuckets, volume.Base, mapped);
        }
        foreach (List<VolumeFile> bucket in legacyBuckets.Values)
        {
            token.ThrowIfCancellationRequested();
            string baseName = bucket[0].Base;
            byName.TryGetValue(baseName + ".rar", out string? rarPath);
            List<VolumeFile> sortedLetters = SortVolumes(bucket);
            if (rarPath is null)
            {
                // Orphan .rNN files are diagnosed; orphan .sNN files may be unrelated data
                // and are never guessed to be archives on their own.
                if (!sortedLetters.Any(volume => volume.Number < 101)) continue;
                foreach (VolumeFile volume in sortedLetters) consumed.Add(volume.Name);
                output.Add(CreateCandidate(ArchiveFormat.Rar, sortedLetters[0].Path,
                    sortedLetters.Select(volume => volume.Path).ToList(), ArchiveVolumeLayout.NativeVolumes,
                    [$"기본 RAR 볼륨 누락: {baseName}.rar"]));
                continue;
            }

            string rarName = Path.GetFileName(rarPath);
            consumed.Add(rarName);
            foreach (VolumeFile volume in sortedLetters) consumed.Add(volume.Name);
            var combined = new List<VolumeFile>
            {
                new(rarPath, rarName, baseName, "0", new VolumeNumber(0, false))
            };
            combined.AddRange(sortedLetters);
            combined = SortVolumes(combined);
            var problems = new List<string>();
            ValidateSequence(combined, 0, "RAR 볼륨", number => LegacyRarName(number, baseName), problems);
            var volumes = new List<string> { rarPath };
            volumes.AddRange(sortedLetters.Select(volume => volume.Path));
            CollectZeroByteProblems(volumes, problems, token);
            output.Add(CreateCandidate(ArchiveFormat.Rar, rarPath, volumes,
                ArchiveVolumeLayout.NativeVolumes, problems));
        }

        // 5. Generic .001, .002 ... sets: only when .001 exists and its signature is known.
        var genericBuckets = new Dictionary<string, List<VolumeFile>>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, string path) in byName)
        {
            Match match = GenericNumberPattern.Match(name);
            if (!match.Success || match.Groups["n"].Value.Length < 3) continue;
            string baseName = match.Groups["base"].Value;
            if (ExplicitNumberPattern.IsMatch(name)) continue;
            string baseExtension = Path.GetExtension(baseName).ToLowerInvariant();
            if (baseExtension is ".7z" or ".zip" or ".rar") continue;
            VolumeFile volume = MakeVolume(path, name, baseName, match.Groups["n"].Value);
            AddToBucket(genericBuckets, baseName, volume);
        }
        foreach (List<VolumeFile> bucket in genericBuckets.Values)
        {
            token.ThrowIfCancellationRequested();
            VolumeFile? first = bucket.FirstOrDefault(volume => !volume.Oversized && volume.Number == 1);
            if (first is null) continue; // A lone .002 may be unrelated data; do not guess.
            ArchiveFormat? format = DetectFormatFromFirstVolume(first.Path, token);
            if (format is null) continue;
            List<VolumeFile> sorted = SortVolumes(bucket);
            foreach (VolumeFile volume in sorted) consumed.Add(volume.Name);
            var problems = new List<string>();
            int width = DisplayWidth(sorted, 3);
            string label = format == ArchiveFormat.SevenZip ? "7z 볼륨" :
                format == ArchiveFormat.Zip ? "ZIP 볼륨" : "RAR 볼륨";
            ValidateSequence(sorted, 1, label, number =>
                sorted[0].Base + "." + number.ToString(FormatWidth(width), CultureInfo.InvariantCulture), problems);
            var volumes = sorted.Select(volume => volume.Path).ToList();
            CollectZeroByteProblems(volumes, problems, token);
            output.Add(CreateCandidate(format.Value, first.Path, volumes,
                ArchiveVolumeLayout.Concatenated, problems));
        }

        // 6. Standalone .7z, .zip and .rar files that were not part of a split set.
        foreach ((string name, string path) in byName.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (consumed.Contains(name)) continue;
            ArchiveFormat? format = Path.GetExtension(name).ToLowerInvariant() switch
            {
                ".7z" => ArchiveFormat.SevenZip,
                ".zip" => ArchiveFormat.Zip,
                ".rar" => ArchiveFormat.Rar,
                _ => null
            };
            if (format is null) continue;
            token.ThrowIfCancellationRequested();
            output.Add(new ArchiveCandidate(new ArchiveSet(format.Value, path, [path], ArchiveVolumeLayout.Single),
                null));
        }

        return output;
    }

    private static string LegacyRarName(long index, string baseName)
    {
        if (index == 0) return baseName + ".rar";
        long zeroBased = index - 1;
        char letter = (char)('r' + (int)(zeroBased / 100));
        int number = (int)(zeroBased % 100);
        return baseName + "." + letter + number.ToString("00", CultureInfo.InvariantCulture);
    }

    private static void ValidateSequence(IReadOnlyList<VolumeFile> sorted, long start, string label,
        Func<long, string> expectedName, List<string> problems)
    {
        long expected = start;
        foreach (VolumeFile volume in sorted)
        {
            if (volume.Oversized)
            {
                problems.Add($"{label} 번호가 처리할 수 있을 만큼 작지 않습니다: {volume.Name}");
                continue;
            }
            if (volume.Number < expected)
            {
                if (volume.Number == 0 && expected == 1)
                    problems.Add($"{label} 번호는 1 이상이어야 합니다: {volume.Name}");
                else
                    problems.Add($"{label} 번호 {volume.Number}이 중복되었거나 순서가 잘못되었습니다: {volume.Name}");
                continue;
            }
            if (volume.Number > expected)
            {
                long missing = volume.Number - expected;
                string expectedFile = expectedName(expected);
                problems.Add(missing == 1
                    ? $"{label} {expected} 누락 (예상 파일: {expectedFile})"
                    : $"{label} {expected}부터 {volume.Number - 1}까지 {missing:N0}개 누락 (첫 누락 예상 파일: {expectedFile})");
            }
            if (volume.Number >= MaxVolumeNumber)
            {
                problems.Add($"{label} 번호가 처리할 수 있을 만큼 작지 않습니다: {volume.Name}");
                continue;
            }
            expected = volume.Number + 1;
        }
    }

    private static string FormatWidth(int width) => new('0', Math.Clamp(width, 1, MaxDisplayWidth));

    private static int DisplayWidth(IReadOnlyList<VolumeFile> sorted, int minimum)
    {
        VolumeFile? first = sorted.FirstOrDefault(volume => !volume.Oversized);
        int width = first?.Width ?? minimum;
        if (width < minimum) width = minimum;
        return Math.Clamp(width, minimum, MaxDisplayWidth);
    }

    private static VolumeFile MakeVolume(string path, string name, string baseName, string digits) =>
        new(path, name, baseName, digits, ParseVolumeNumber(digits));

    private static void AddToBucket(Dictionary<string, List<VolumeFile>> buckets, string key, VolumeFile value)
    {
        if (!buckets.TryGetValue(key, out List<VolumeFile>? list))
            buckets[key] = list = [];
        list.Add(value);
    }

    private static List<VolumeFile> SortVolumes(IEnumerable<VolumeFile> volumes) =>
        volumes.OrderBy(volume => volume.Oversized ? 1 : 0)
            .ThenBy(volume => volume.Oversized ? 0 : volume.Number)
            .ThenBy(volume => volume.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(volume => volume.Name, StringComparer.Ordinal)
            .ToList();

    private static ArchiveCandidate CreateCandidate(ArchiveFormat format, string representative,
        IReadOnlyList<string> volumes, ArchiveVolumeLayout layout, List<string> problems)
    {
        var set = new ArchiveSet(format, representative, volumes, layout);
        ArchiveInspectionResult? preliminary = problems.Count == 0
            ? null
            : new ArchiveInspectionResult(ArchiveInspectionStatus.SuspectedDamage, string.Join("  ", problems));
        return new ArchiveCandidate(set, preliminary);
    }

    private static void CollectZeroByteProblems(IReadOnlyList<string> volumes, List<string> problems,
        CancellationToken token)
    {
        foreach (string path in volumes)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (new FileInfo(path).Length == 0)
                    problems.Add($"볼륨 파일 크기가 0바이트입니다: {Path.GetFileName(path)}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or SecurityException or ArgumentException or NotSupportedException)
            {
                // Access failures are classified by the inspector as inconclusive.
            }
        }
    }

    private static ArchiveVolumeLayout RarExplicitLayout(IReadOnlyList<VolumeFile> sorted, CancellationToken token)
    {
        if (sorted.Count <= 1) return ArchiveVolumeLayout.Concatenated;
        try
        {
            token.ThrowIfCancellationRequested();
            byte[] signature = ReadFirstBytes(sorted[1].Path);
            if (ArchiveStructureInspector.DetectFormatBySignature(signature) == ArchiveFormat.Rar)
                return ArchiveVolumeLayout.NativeVolumes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException)
        {
        }
        // Without an independent RAR header on the next piece, treat it as a byte-split
        // archive. The inspector will report an inconclusive result if access is denied.
        return ArchiveVolumeLayout.Concatenated;
    }

    private static ArchiveFormat? DetectFormatFromFirstVolume(string path, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            return ArchiveStructureInspector.DetectFormatBySignature(ReadFirstBytes(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static byte[] ReadFirstBytes(string path)
    {
        byte[] buffer = new byte[8];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 8, FileOptions.SequentialScan);
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0) break;
            total += read;
        }
        return total == buffer.Length ? buffer : buffer[..total];
    }
}
