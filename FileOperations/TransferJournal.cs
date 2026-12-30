using System.Diagnostics;
using System.Security;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NKExplorer.FileOperations;

internal enum TransferOutcome
{
    Succeeded,
    Cancelled,
    Failed,
    Unknown,
    Rejected
}

internal sealed record TransferResult(TransferOutcome Outcome, string? Message = null, bool MayHaveChangedFiles = false)
{
    public bool IsSuccess => Outcome == TransferOutcome.Succeeded;

    public static TransferResult Success() => new(TransferOutcome.Succeeded, null, MayHaveChangedFiles: true);

    public static TransferResult Failed(string? message, bool mayHaveChangedFiles = false) =>
        new(TransferOutcome.Failed, message, mayHaveChangedFiles);

    public static TransferResult Cancelled(string? message = null) =>
        new(TransferOutcome.Cancelled, message, MayHaveChangedFiles: true);

    public static TransferResult Unknown(string? message, bool mayHaveChangedFiles = true) =>
        new(TransferOutcome.Unknown, message, mayHaveChangedFiles);
}

/// <summary>One copy or move request. The internal worker receives it as UTF-8 JSON on stdin.</summary>
internal sealed record TransferRequest(Guid Id, IReadOnlyList<string> Paths, string Destination, bool Move,
    string? JournalDirectory = null)
{
    [JsonIgnore]
    public string EffectiveJournalDirectory =>
        string.IsNullOrWhiteSpace(JournalDirectory) ? TransferJournal.DefaultDirectory : JournalDirectory;
}

internal sealed class TransferJobRecord
{
    public Guid Id { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public bool Move { get; set; }
    public List<string> Sources { get; set; } = [];
    public string Destination { get; set; } = string.Empty;
    public int ProcessId { get; set; }
    public DateTimeOffset ProcessStartTimeUtc { get; set; }
}

internal sealed class TransferRecoveryIssue
{
    public TransferJobRecord? Record { get; init; }
    public required string JournalPath { get; init; }
    public required string LockPath { get; init; }
    public bool IsCorrupt { get; init; }
    public IReadOnlyList<string> PartialItems { get; init; } = [];
}

internal static class TransferJson
{
    internal static readonly JsonSerializerOptions Storage = new()
    {
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    internal static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

/// <summary>
/// Durable transfer intent records. A worker keeps the per-job lock open for the
/// whole operation; a record whose lock can be taken belongs to a process that is
/// no longer running, so its outcome may be incomplete.
/// </summary>
internal sealed class TransferJournal : IDisposable
{
    internal const string JournalExtension = ".journal";
    internal const string LockExtension = ".lock";
    internal const string PartialPrefix = ".nkexplorer-";
    internal const string PartialSuffix = ".partial";
    private FileStream? lockStream;
    private bool deleteLockOnDispose;

    private TransferJournal(string directoryPath, string journalPath, string lockPath, FileStream lockStream,
        TransferJobRecord record)
    {
        DirectoryPath = directoryPath;
        JournalPath = journalPath;
        LockPath = lockPath;
        this.lockStream = lockStream;
        Record = record;
    }

    public string DirectoryPath { get; }
    public string JournalPath { get; }
    public string LockPath { get; }
    public TransferJobRecord Record { get; }

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NyanKatSoft", "NKExplorer", "Transfers");

    public static string JournalPathFor(string directory, Guid id) =>
        Path.Combine(directory, id.ToString("N") + JournalExtension);

    public static string LockPathFor(string directory, Guid id) =>
        Path.Combine(directory, id.ToString("N") + LockExtension);

    /// <summary>
    /// Creates and locks the record before any source or destination file is touched.
    /// The journal is flushed to disk, written under a temporary name, then renamed.
    /// </summary>
    public static TransferJournal Begin(TransferRequest request, DateTimeOffset startedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(request);
        string directory = Path.GetFullPath(request.EffectiveJournalDirectory);
        Directory.CreateDirectory(directory);
        string journalPath = JournalPathFor(directory, request.Id);
        string lockPath = LockPathFor(directory, request.Id);
        FileStream? stream = null;
        bool createdLock = false;
        bool createdJournal = false;
        try
        {
            // A duplicate id belongs to an existing job. Never remove or replace
            // its lock or journal; refuse this request before touching any file.
            if (File.Exists(lockPath) || File.Exists(journalPath))
                throw new IOException("같은 식별자의 파일 작업 기록이 이미 있습니다.");
            stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                4096, FileOptions.WriteThrough);
            createdLock = true;
            var record = new TransferJobRecord
            {
                Id = request.Id,
                StartedAtUtc = startedAtUtc,
                Move = request.Move,
                Sources = [.. request.Paths],
                Destination = request.Destination,
                ProcessId = Environment.ProcessId,
                ProcessStartTimeUtc = CurrentProcessStartTimeUtc()
            };
            WriteRecordAtomic(directory, journalPath, record);
            createdJournal = true;
            return new TransferJournal(directory, journalPath, lockPath, stream, record);
        }
        catch
        {
            stream?.Dispose();
            // Clean up only files this call created itself.
            if (createdJournal) TryDeleteFile(journalPath);
            if (createdLock) TryDeleteFile(lockPath);
            throw;
        }
    }

    /// <summary>Removes the journal while the lock is still held, then releases the lock for cleanup.</summary>
    public void MarkCompleted()
    {
        TryDeleteFile(JournalPath);
        deleteLockOnDispose = true;
    }

    public void Dispose()
    {
        FileStream? stream = Interlocked.Exchange(ref lockStream, null);
        if (stream is null) return;
        stream.Dispose();
        if (deleteLockOnDispose) TryDeleteFile(LockPath);
    }

    /// <summary>Lists records whose worker no longer holds a lock. Active jobs are skipped.</summary>
    public static IReadOnlyList<TransferRecoveryIssue> FindIncomplete(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return [];
        string[] journals;
        try
        {
            if (!Directory.Exists(directory)) return [];
            journals = Directory.GetFiles(directory, "*" + JournalExtension, SearchOption.TopDirectoryOnly);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }

        var issues = new List<TransferRecoveryIssue>();
        Array.Sort(journals, StringComparer.OrdinalIgnoreCase);
        foreach (string journalPath in journals)
        {
            string lockPath = Path.ChangeExtension(journalPath, LockExtension);
            if (IsLockHeld(lockPath)) continue;
            TransferJobRecord? record = null;
            bool corrupt = false;
            try
            {
                using var stream = new FileStream(journalPath, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                record = JsonSerializer.Deserialize<TransferJobRecord>(stream, TransferJson.Storage);
                if (record is null || record.Id == Guid.Empty ||
                    string.IsNullOrWhiteSpace(record.Destination) || record.Sources is null ||
                    record.Sources.Count == 0 || record.Sources.Any(string.IsNullOrWhiteSpace) ||
                    !Path.IsPathFullyQualified(record.Destination))
                    corrupt = true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or SecurityException or JsonException or ArgumentException)
            {
                corrupt = true;
            }
            if (corrupt) record = null;
            issues.Add(new TransferRecoveryIssue
            {
                Record = record,
                JournalPath = journalPath,
                LockPath = lockPath,
                IsCorrupt = corrupt,
                PartialItems = record is null ? [] : FindTemporaryItems(record.Destination)
            });
        }
        return issues;
    }

    /// <summary>Acknowledges one recovery notice only while no worker holds its lock.</summary>
    public static bool TryAcknowledge(TransferRecoveryIssue issue)
    {
        if (IsLockHeld(issue.LockPath)) return false;
        bool journalGone = TryDeleteFile(issue.JournalPath);
        if (IsLockHeld(issue.LockPath)) return journalGone;
        TryDeleteFile(issue.LockPath);
        return journalGone;
    }

    /// <summary>Best-effort removal after the caller already knows the worker exited.</summary>
    public static void TryAcknowledge(Guid id, string? directory)
    {
        if (id == Guid.Empty) return;
        string effective = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
        string journalPath = JournalPathFor(effective, id);
        string lockPath = LockPathFor(effective, id);
        if (IsLockHeld(lockPath)) return;
        TryDeleteFile(journalPath);
        if (!IsLockHeld(lockPath)) TryDeleteFile(lockPath);
    }

    public static bool IsTemporaryName(string name) =>
        name.StartsWith(PartialPrefix, StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase);

    internal static bool IsLockHeld(string lockPath)
    {
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return true;
        }
    }

    private static IReadOnlyList<string> FindTemporaryItems(string destination)
    {
        try
        {
            if (!Directory.Exists(destination)) return [];
            return Directory.GetFileSystemEntries(destination)
                .Where(path => IsTemporaryName(Path.GetFileName(path)))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }

    private static void WriteRecordAtomic(string directory, string journalPath, TransferJobRecord record)
    {
        string temporaryPath = Path.Combine(directory,
            ".transfer-" + record.Id.ToString("N") + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, TransferJson.Storage);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, journalPath, overwrite: false);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private static DateTimeOffset CurrentProcessStartTimeUtc()
    {
        try
        {
            using Process process = Process.GetCurrentProcess();
            return new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return DateTimeOffset.UtcNow;
        }
    }
}
