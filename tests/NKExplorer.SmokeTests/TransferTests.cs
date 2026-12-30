using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NKExplorer.Core;
using NKExplorer.FileOperations;
using NKExplorer.UI;
using static NKExplorer.SmokeTests.Program;

namespace NKExplorer.SmokeTests;

/// <summary>Transfer coordinator state machine, durable records and process-level worker checks.</summary>
internal static class TransferTests
{
    internal static async Task TestCoordinator()
    {
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int confirmCalls = 0, closed = 0;
        var jobA = new TaskCompletionSource<TransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobB = new TaskCompletionSource<TransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new TransferCoordinator(
            request => request.Destination == "A" ? jobA.Task : jobB.Task,
            () => { Interlocked.Increment(ref confirmCalls); return confirm.Task; },
            () => Interlocked.Increment(ref closed));
        Check(coordinator.TryBegin() && coordinator.TryBegin() && coordinator.ActiveCount == 2,
            "Two concurrent transfers were not registered.");
        Task<CloseRequestResult> pendingClose = coordinator.RequestCloseAsync();
        Check(coordinator.IsConfirmingClose, "The close confirmation was not marked in progress.");
        Check(await coordinator.RequestCloseAsync() == CloseRequestResult.WaitingForConfirmation && confirmCalls == 1,
            "A duplicate close request opened a second confirmation.");
        confirm.SetResult(true);
        Check(await pendingClose == CloseRequestResult.Scheduled && coordinator.CloseScheduled,
            "Confirming with active work did not schedule the close.");
        Check(!coordinator.TryBegin(), "A new transfer started after the close was scheduled.");
        jobA.SetResult(TransferResult.Success());
        coordinator.End();
        Check(closed == 0 && coordinator.ActiveCount == 1, "The window closed before the last transfer ended.");
        jobB.SetResult(TransferResult.Success());
        coordinator.End();
        Check(closed == 1 && coordinator.ActiveCount == 0 && !coordinator.CloseScheduled,
            "The window did not close exactly once after the last transfer.");

        int declinedClosed = 0;
        var declined = new TransferCoordinator(_ => Task.FromResult(TransferResult.Success()),
            () => Task.FromResult(false), () => declinedClosed++);
        declined.TryBegin();
        Check(await declined.RequestCloseAsync() == CloseRequestResult.KeepOpen && !declined.CloseScheduled,
            "Declining the close confirmation did not keep the window open.");
        declined.End();
        Check(declinedClosed == 0, "Declining the close confirmation still closed the window.");

        var completionGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int racedClosed = 0;
        var raced = new TransferCoordinator(_ => Task.FromResult(TransferResult.Success()),
            () => completionGate.Task, () => racedClosed++);
        raced.TryBegin();
        Task<CloseRequestResult> racedClose = raced.RequestCloseAsync();
        raced.End();
        Check(await raced.RequestCloseAsync() == CloseRequestResult.WaitingForConfirmation,
            "A duplicate close request bypassed the open confirmation after the last transfer finished.");
        completionGate.SetResult(true);
        Check(await racedClose == CloseRequestResult.CloseNow && racedClosed == 0,
            "A transfer finishing during the confirmation was not observed.");

        var failureGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int failureClosed = 0;
        var failing = new TransferCoordinator(_ => Task.FromResult(TransferResult.Failed("boom")),
            () => failureGate.Task, () => failureClosed++);
        failing.TryBegin();
        Task<CloseRequestResult> failingClose = failing.RequestCloseAsync();
        failing.NoteNonSuccess();
        failing.End();
        failureGate.SetResult(true);
        Check(await failingClose == CloseRequestResult.BlockedByNonSuccess && failureClosed == 0,
            "A failure during the close confirmation did not block the automatic close.");

        int lateFailureClosed = 0;
        var lateFailure = new TransferCoordinator(_ => Task.FromResult(TransferResult.Success()),
            () => Task.FromResult(true), () => lateFailureClosed++);
        lateFailure.TryBegin();
        Check(await lateFailure.RequestCloseAsync() == CloseRequestResult.Scheduled,
            "The close was not scheduled before the late-failure check.");
        lateFailure.NoteNonSuccess();
        lateFailure.End();
        Check(lateFailureClosed == 0 && !lateFailure.CloseScheduled,
            "A failure after scheduling still closed the window.");

        int executed = 0;
        var rejected = new TransferCoordinator(_ => { executed++; return Task.FromResult(TransferResult.Cancelled()); },
            () => Task.FromResult(true), () => { });
        rejected.TryBegin();
        rejected.TryBegin();
        Check(await rejected.RequestCloseAsync() == CloseRequestResult.Scheduled,
            "A second active transfer prevented scheduling.");
        TransferResult rejectedResult = await rejected.RunAsync(new TransferRequest(Guid.NewGuid(), ["a"], "b", false));
        Check(rejectedResult.Outcome == TransferOutcome.Rejected && executed == 0,
            "A transfer started while the close was scheduled.");
        rejected.End();
        rejected.End();

        TransferResult cancelledResult = await new TransferCoordinator(
            _ => Task.FromResult(TransferResult.Cancelled()), () => Task.FromResult(true), () => { })
            .RunAsync(new TransferRequest(Guid.NewGuid(), ["a"], "b", false));
        Check(cancelledResult.Outcome == TransferOutcome.Cancelled,
            "A cancelled transfer was not reported as cancelled.");
        await Task.CompletedTask;
    }

    internal static async Task TestJournalAndWorker(string sandbox)
    {
        string root = Path.Combine(sandbox, "transfer-journal");
        string sourceDir = Path.Combine(root, "source");
        string journalDir = Path.Combine(root, "records");
        string destination = Path.Combine(root, "destination");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(journalDir);
        Directory.CreateDirectory(destination);
        string source = Path.Combine(sourceDir, "원본 파일.txt");
        File.WriteAllText(source, "worker copy contents");

        Guid id = Guid.NewGuid();
        var request = new TransferRequest(id, [source], destination, false, journalDir);
        using (TransferJournal journal = TransferJournal.Begin(request, DateTimeOffset.UtcNow))
        {
            Check(journal.Record.Id == id && journal.Record.ProcessId == Environment.ProcessId &&
                journal.Record.Sources.SequenceEqual([source]) && journal.Record.ProcessStartTimeUtc != default,
                "The transfer journal did not contain complete job metadata.");
            Check(File.Exists(journal.JournalPath) && File.Exists(journal.LockPath),
                "The journal or its lock file was not created before the operation.");
            Check(TransferJournal.FindIncomplete(journalDir).Count == 0,
                "An active worker's record was treated as abandoned.");
        }
        IReadOnlyList<TransferRecoveryIssue> issues = TransferJournal.FindIncomplete(journalDir);
        Check(issues.Count == 1 && issues[0].Record?.Id == id && !issues[0].IsCorrupt,
            "A released lock did not make the journal available for recovery.");
        string temporaryFile = Path.Combine(destination, ".nkexplorer-job.partial");
        string temporaryFolder = Path.Combine(destination, ".nkexplorer-folder.partial");
        File.WriteAllText(temporaryFile, "partial");
        Directory.CreateDirectory(temporaryFolder);
        IReadOnlyList<TransferRecoveryIssue> withTemporary = TransferJournal.FindIncomplete(journalDir);
        Check(withTemporary.Count == 1 && withTemporary[0].PartialItems.Count == 2 &&
            withTemporary[0].PartialItems.Any(path => path.EndsWith(".nkexplorer-job.partial", StringComparison.Ordinal)),
            "Leftover partial items were not identified for recovery.");
        Check(TransferJournal.TryAcknowledge(withTemporary[0]) && TransferJournal.FindIncomplete(journalDir).Count == 0,
            "Acknowledging an abandoned record did not remove it.");
        File.Delete(temporaryFile);
        Directory.Delete(temporaryFolder);

        // Reusing an existing id must never remove the first job's journal or lock.
        string duplicateJournalDir = Path.Combine(root, "duplicate-records");
        Directory.CreateDirectory(duplicateJournalDir);
        Guid duplicateId = Guid.NewGuid();
        var duplicateRequest = new TransferRequest(duplicateId, [source], destination, false, duplicateJournalDir);
        using (TransferJournal firstJournal = TransferJournal.Begin(duplicateRequest, DateTimeOffset.UtcNow))
        {
            bool duplicateRejected = false;
            try
            {
                using TransferJournal duplicate = TransferJournal.Begin(duplicateRequest, DateTimeOffset.UtcNow);
            }
            catch (IOException)
            {
                duplicateRejected = true;
            }
            Check(duplicateRejected, "A second transfer with an existing id was allowed to start.");
            Check(File.Exists(firstJournal.JournalPath) && File.Exists(firstJournal.LockPath) &&
                TransferJournal.IsLockHeld(firstJournal.LockPath),
                "Starting a duplicate transfer removed or unlocked the first job's record.");
        }
        IReadOnlyList<TransferRecoveryIssue> duplicateIssues = TransferJournal.FindIncomplete(duplicateJournalDir);
        Check(duplicateIssues.Count == 1 && duplicateIssues[0].Record?.Id == duplicateId,
            "The original record did not survive the rejected duplicate transfer.");
        Check(TransferJournal.TryAcknowledge(duplicateIssues[0]),
            "The preserved duplicate-test record could not be acknowledged.");

        string corruptJournal = Path.Combine(journalDir, "corrupt.journal");
        File.WriteAllText(corruptJournal, "{ not valid json");
        IReadOnlyList<TransferRecoveryIssue> corrupt = TransferJournal.FindIncomplete(journalDir);
        Check(corrupt.Count == 1 && corrupt[0].IsCorrupt && corrupt[0].Record is null,
            "A corrupt journal was silently ignored.");
        Check(TransferJournal.TryAcknowledge(corrupt[0]) && !File.Exists(corruptJournal),
            "A corrupt journal could not be acknowledged.");

        // A real worker subprocess copies and the successful record cleans itself up.
        var copyRequest = new TransferRequest(Guid.NewGuid(), [source], destination, false, journalDir);
        TransferResult copied = await TransferWorker.ExecuteAsync(copyRequest);
        Check(copied.IsSuccess, "The worker copy failed: " + copied.Message);
        Check(File.Exists(source) && File.ReadAllText(Path.Combine(destination, "원본 파일.txt")) == "worker copy contents",
            "The worker did not copy the file contents and keep the source.");
        Check(!Directory.EnumerateFiles(journalDir).Any(file => file.EndsWith(".journal", StringComparison.Ordinal) ||
            file.EndsWith(".lock", StringComparison.Ordinal)), "A successful worker transfer left its journal behind.");

        // Move through the worker, then exercise a blocked journal location before any change.
        string moveSource = Path.Combine(sourceDir, "이동.txt");
        File.WriteAllText(moveSource, "move me");
        TransferResult moved = await TransferWorker.ExecuteAsync(
            new TransferRequest(Guid.NewGuid(), [moveSource], destination, true, journalDir));
        Check(moved.IsSuccess && !File.Exists(moveSource) && File.Exists(Path.Combine(destination, "이동.txt")),
            "The worker move failed: " + moved.Message);

        string blockedJournal = Path.Combine(root, "blocked-journal");
        File.WriteAllText(blockedJournal, "this is a file, not a directory");
        string blockedSource = Path.Combine(sourceDir, "기록 실패.txt");
        File.WriteAllText(blockedSource, "never touched");
        TransferResult blocked = await TransferWorker.ExecuteAsync(
            new TransferRequest(Guid.NewGuid(), [blockedSource], destination, false, blockedJournal));
        Check(blocked.Outcome == TransferOutcome.Failed && blocked.Message?.Contains("기록", StringComparison.Ordinal) == true,
            "A journal creation failure did not return a clear failure: " + blocked.Message);
        Check(File.Exists(blockedSource) && !File.Exists(Path.Combine(destination, "기록 실패.txt")),
            "A file operation started even though its journal could not be created.");

        using var badInput = new MemoryStream(Encoding.UTF8.GetBytes("{bad json"));
        using var badOutput = new MemoryStream();
        int badExit = await TransferWorker.RunAsync(badInput, badOutput);
        Check(badExit == TransferWorker.FailedExitCode && badOutput.Length > 0,
            "A malformed internal worker request was not rejected with a visible response.");
    }

    internal static Task TestLongPathStaging(string sandbox)
    {
        string root = Path.Combine(sandbox, "transfer-long");
        string sourceRoot = Path.Combine(root, "source");
        Directory.CreateDirectory(sourceRoot);
        string destination = Path.Combine(root, "destination");
        for (int level = 0; level < 6; level++)
            destination = Path.Combine(destination, $"단계-{level}-" + new string('z', 34));
        Check(destination.Length > 260, "The staging destination was not a long path.");
        Directory.CreateDirectory(PathPolicy.ToExtendedPath(destination));

        // A failing recursive copy must remove its own temporary item and publish nothing.
        string failingFolder = Path.Combine(sourceRoot, "실패폴더");
        Directory.CreateDirectory(failingFolder);
        File.WriteAllText(Path.Combine(failingFolder, "안쪽.txt"), "keep source");
        string junction = Path.Combine(failingFolder, "연결");
        using (Process? link = Process.Start(new ProcessStartInfo("cmd.exe",
                   $"/c mklink /J \"{junction}\" \"{sourceRoot}\"")
               { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
        {
            if (link is null) throw new InvalidOperationException("The junction helper could not start.");
            _ = link.StandardOutput.ReadToEnd();
            _ = link.StandardError.ReadToEnd();
            link.WaitForExit();
            if (link.ExitCode != 0) throw new InvalidOperationException("The test junction could not be created.");
        }
        bool rejected = false;
        try { LongPathFileOperations.CopyOrMove([failingFolder], destination, move: false); }
        catch (NotSupportedException) { rejected = true; }
        Check(rejected, "A reparse point inside a long-path folder was accepted.");
        Check(!Directory.EnumerateFileSystemEntries(destination).Any(),
            "A failed long-path copy left a temporary or final item in the destination.");
        Check(File.Exists(Path.Combine(failingFolder, "안쪽.txt")),
            "A failed copy removed the source contents.");
        Directory.Delete(junction);

        // Publishing never overwrites an existing destination and leaves no staging name behind.
        string folder = Path.Combine(sourceRoot, "자료");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "새파일.txt"), "new");
        string existing = Path.Combine(destination, "자료");
        Directory.CreateDirectory(PathPolicy.ToExtendedPath(existing));
        File.WriteAllText(PathPolicy.ToExtendedPath(Path.Combine(existing, "기존.txt")), "old");
        Check(LongPathFileOperations.CopyOrMove([folder], destination, move: false), "The staged long-path copy failed.");
        string renamedTarget = Path.Combine(destination, "자료 (1)", "새파일.txt");
        Check(File.Exists(PathPolicy.ToExtendedPath(renamedTarget)) &&
            File.ReadAllText(PathPolicy.ToExtendedPath(Path.Combine(existing, "기존.txt"))) == "old",
            "A staged copy overwrote an existing folder or lost its contents.");
        Check(!Directory.EnumerateFileSystemEntries(destination)
                .Any(path => TransferJournal.IsTemporaryName(Path.GetFileName(path))),
            "A successful staged copy left a temporary item behind.");
        return Task.CompletedTask;
    }

    internal static async Task TestParentExitDoesNotStopTransfer(string sandbox)
    {
        string root = Path.Combine(sandbox, "transfer-parent-exit");
        string source = Path.Combine(root, "source");
        string destination = Path.Combine(root, "destination");
        string journalDir = Path.Combine(root, "records");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(destination);
        Directory.CreateDirectory(journalDir);
        const int fileCount = 1400;
        byte[] contents = new byte[4096];
        new Random(17).NextBytes(contents);
        string[] paths = new string[fileCount];
        for (int index = 0; index < fileCount; index++)
        {
            paths[index] = Path.Combine(source, $"항목-{index:D4}.bin");
            File.WriteAllBytes(paths[index], contents);
        }
        Guid id = Guid.NewGuid();
        var request = new TransferRequest(id, paths, destination, false, journalDir);
        string requestPath = Path.Combine(root, "request.json");
        File.WriteAllText(requestPath, JsonSerializer.Serialize(request, TransferJson.Protocol));

        ProcessStartInfo info = BuildSelfStartInfo();
        info.ArgumentList.Add("--nk-transfer-parent");
        info.ArgumentList.Add(requestPath);
        using Process parent = Process.Start(info) ?? throw new InvalidOperationException("The test parent did not start.");
        string journalPath = TransferJournal.JournalPathFor(journalDir, id);
        try
        {
            Check(await WaitUntilAsync(() => File.Exists(journalPath) || parent.HasExited, 15000),
                "The helper parent neither created a journal nor exited.");
            Check(!parent.HasExited, "The helper parent exited before the worker started.");
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync();
        }
        catch
        {
            try { if (!parent.HasExited) parent.Kill(entireProcessTree: false); } catch (InvalidOperationException) { }
            throw;
        }

        bool complete = await WaitUntilAsync(() =>
            File.Exists(TransferJournal.JournalPathFor(journalDir, id)) == false &&
            Directory.EnumerateFiles(destination).Count() == fileCount, 30000);
        Check(complete, "The worker stopped when its requesting parent process was killed.");
        Check(Directory.EnumerateFiles(destination).All(path => new FileInfo(path).Length == contents.Length) &&
            File.Exists(paths[0]), "The worker's copied destination was incomplete after the parent exited.");
    }

    private static ProcessStartInfo BuildSelfStartInfo()
    {
        string processPath = Environment.ProcessPath ?? throw new InvalidOperationException("No test process path.");
        bool dotnetHost = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet",
            StringComparison.OrdinalIgnoreCase);
        var info = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (dotnetHost)
        {
            string entry = Assembly.GetEntryAssembly()?.Location ??
                throw new InvalidOperationException("No test entry assembly.");
            info.ArgumentList.Add(entry);
        }
        return info;
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }
}
