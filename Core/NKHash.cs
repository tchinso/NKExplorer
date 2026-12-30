using System.Buffers;
using System.IO.Hashing;
using Microsoft.Win32.SafeHandles;

namespace NKExplorer.Core;

/// <summary>A contiguous range of file bytes included in an NKHash sample.</summary>
internal readonly record struct NKHashSample(long Offset, int Length);

/// <summary>
/// NKHash is a sampled XXH3-128 fingerprint. It hashes the first 16 KiB, the
/// 16 KiB starting at every 0.5 GiB checkpoint, and the last 16 KiB. Overlapping
/// or adjacent sample ranges are merged so a byte is never hashed twice and a
/// small file is hashed in full. It is an equality fingerprint, not a
/// cryptographic integrity tool.
/// </summary>
internal static class NKHash
{
    internal const int SampleLength = 16 * 1024;
    internal const long CheckpointInterval = 512L * 1024 * 1024;

    /// <summary>Returns the sorted, non-overlapping byte ranges included in NKHash.</summary>
    internal static IReadOnlyList<NKHashSample> GetSamples(long fileLength)
    {
        if (fileLength < 0) throw new ArgumentOutOfRangeException(nameof(fileLength));
        var ranges = new List<(long Start, long End)>();
        void Add(long start, int length)
        {
            if (length <= 0 || start < 0 || start >= fileLength) return;
            long remaining = fileLength - start;
            long size = Math.Min(remaining, length);
            if (size > 0) ranges.Add((start, start + size));
        }

        Add(0, SampleLength);
        for (long offset = CheckpointInterval; offset < fileLength; )
        {
            Add(offset, SampleLength);
            if (offset > fileLength - CheckpointInterval) break;
            offset += CheckpointInterval;
        }
        Add(Math.Max(0, fileLength - SampleLength), SampleLength);

        var samples = new List<NKHashSample>();
        if (ranges.Count == 0) return samples;
        ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
        long currentStart = ranges[0].Start;
        long currentEnd = ranges[0].End;
        for (int index = 1; index < ranges.Count; index++)
        {
            (long start, long end) = ranges[index];
            if (start > currentEnd)
            {
                samples.Add(new NKHashSample(currentStart, checked((int)(currentEnd - currentStart))));
                currentStart = start;
                currentEnd = end;
            }
            else if (end > currentEnd)
            {
                currentEnd = end;
            }
        }
        samples.Add(new NKHashSample(currentStart, checked((int)(currentEnd - currentStart))));
        return samples;
    }

    /// <summary>Computes the XXH3-128 digest of the sampled bytes in file order.</summary>
    internal static byte[] Compute(string path, CancellationToken token = default)
    {
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
        long fileLength = RandomAccess.GetLength(handle);
        IReadOnlyList<NKHashSample> samples = GetSamples(fileLength);
        var hash = new XxHash128();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(SampleLength);
        try
        {
            foreach (NKHashSample sample in samples)
            {
                long offset = sample.Offset;
                int remaining = sample.Length;
                while (remaining > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int chunk = Math.Min(remaining, buffer.Length);
                    int read = RandomAccess.Read(handle, buffer.AsSpan(0, chunk), offset);
                    if (read <= 0)
                        throw new EndOfStreamException("파일을 읽는 동안 파일 크기가 변경되었습니다.");
                    hash.Append(buffer.AsSpan(0, read));
                    offset += read;
                    remaining -= read;
                }
            }
            return hash.GetCurrentHash();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
