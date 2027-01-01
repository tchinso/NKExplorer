using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using NKExplorer.Diagnostics;

namespace NKExplorer.FileOperations;

internal sealed record TransferResponse(string? Outcome, string? Message, bool MayHaveChangedFiles = false);

/// <summary>
/// Runs normal copy and move requests in a separate NKExplorer worker process.
/// The worker receives one UTF-8 JSON request on stdin and reports a small JSON
/// result on stdout; paths never appear on its command line.
/// </summary>
internal static class TransferWorker
{
    internal const string Argument = "--nk-transfer-worker";
    internal const int SuccessExitCode = 0;
    internal const int CancelledExitCode = 2;
    internal const int FailedExitCode = 3;

    public static bool IsWorkerInvocation(string[] args) =>
        args.Length == 1 && string.Equals(args[0], Argument, StringComparison.Ordinal);

    public static int Run()
    {
        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        return RunAsync(input, output).GetAwaiter().GetResult();
    }

    internal static async Task<int> RunAsync(Stream input, Stream output)
    {
        TransferRequest? request;
        try
        {
            using var reader = new StreamReader(input, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true,
                4096, leaveOpen: true);
            string json = await reader.ReadToEndAsync().ConfigureAwait(false);
            request = JsonSerializer.Deserialize<TransferRequest>(json, TransferJson.Protocol);
        }
        catch (Exception exception) when (exception is IOException or JsonException or NotSupportedException)
        {
            DebugLog.Exception("transfer-worker", "Could not read the transfer request.", exception);
            return await RespondAsync(output, FailedExitCode,
                TransferResult.Failed("작업 요청을 읽을 수 없습니다: " + exception.Message)).ConfigureAwait(false);
        }

        string? validation = Validate(request);
        if (request is null || validation is not null)
        {
            DebugLog.Event("transfer-worker", $"Invalid request: {validation}");
            return await RespondAsync(output, FailedExitCode,
                TransferResult.Failed(validation ?? "작업 요청이 비어 있습니다.")).ConfigureAwait(false);
        }

        if (DebugLog.IsEnabled)
            DebugLog.Event("transfer-worker", $"Started id={request.Id}, move={request.Move}, destination={request.Destination}, sources={string.Join(" | ", request.Paths)}");

        TransferJournal journal;
        try
        {
            journal = TransferJournal.Begin(request, DateTimeOffset.UtcNow);
        }
        catch (Exception exception)
        {
            // No source or destination file has been touched yet.
            DebugLog.Exception("transfer-worker", $"Could not create journal for id={request.Id}.", exception);
            return await RespondAsync(output, FailedExitCode, TransferResult.Failed(
                "파일 작업 기록을 만들 수 없어 복사나 이동을 시작하지 않았습니다.\n" + exception.Message))
                .ConfigureAwait(false);
        }

        try
        {
            bool completed = await ShellFileOperations.CopyAsync(request.Paths, request.Destination,
                request.Move, IntPtr.Zero).ConfigureAwait(false);
            if (completed)
            {
                journal.MarkCompleted();
                journal.Dispose();
                return await RespondAsync(output, SuccessExitCode, TransferResult.Success()).ConfigureAwait(false);
            }

            // A cancelled shell operation may already have moved or copied part of the set.
            journal.Dispose();
            return await RespondAsync(output, CancelledExitCode,
                TransferResult.Cancelled("파일 작업이 취소되었습니다.")).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            journal.Dispose();
            DebugLog.Exception("transfer-worker", $"File operation failed for id={request.Id}.", exception);
            return await RespondAsync(output, FailedExitCode,
                TransferResult.Failed(exception.Message, mayHaveChangedFiles: true)).ConfigureAwait(false);
        }
    }

    private static string? Validate(TransferRequest? request)
    {
        if (request is null) return "작업 요청을 읽을 수 없습니다.";
        if (request.Id == Guid.Empty) return "작업 식별자가 없습니다.";
        if (request.Paths is null || request.Paths.Count == 0) return "복사하거나 이동할 원본이 없습니다.";
        if (!IsUsableAbsolutePath(request.Destination)) return "대상 폴더 경로가 올바르지 않습니다.";
        foreach (string path in request.Paths)
        {
            if (!IsUsableAbsolutePath(path)) return "원본 경로가 올바르지 않습니다.";
        }
        if (!IsUsableAbsolutePath(request.EffectiveJournalDirectory))
            return "파일 작업 기록 폴더 경로가 올바르지 않습니다.";
        return null;
    }

    private static bool IsUsableAbsolutePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.IndexOf('\0') < 0 &&
        Path.IsPathFullyQualified(path);

    private static async Task<int> RespondAsync(Stream output, int exitCode, TransferResult result)
    {
        DebugLog.Event("transfer-worker", $"Result={result.Outcome}, exitCode={exitCode}, mayHaveChangedFiles={result.MayHaveChangedFiles}, message={result.Message}");
        try
        {
            var response = new TransferResponse(result.Outcome.ToString().ToLowerInvariant(), result.Message,
                result.MayHaveChangedFiles);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(response, TransferJson.Protocol);
            await output.WriteAsync(bytes).ConfigureAwait(false);
            await output.WriteAsync(new byte[] { (byte)'\n' }).ConfigureAwait(false);
            await output.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or NotSupportedException)
        {
            // The requesting window may have exited. That must never undo a
            // completed transfer or turn its recorded success into a failure.
        }
        return exitCode;
    }

    /// <summary>Parent-side entry point: starts the worker and classifies its result.</summary>
    internal static async Task<TransferResult> ExecuteAsync(TransferRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
            return TransferResult.Failed("NKExplorer 실행 파일 경로를 확인할 수 없어 파일 작업을 시작하지 못했습니다.");

        bool dotnetHost = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet",
            StringComparison.OrdinalIgnoreCase);
        string? entryAssembly = dotnetHost ? Assembly.GetEntryAssembly()?.Location : null;
        if (dotnetHost && (string.IsNullOrWhiteSpace(entryAssembly) || !File.Exists(entryAssembly)))
            return TransferResult.Failed("작업 프로세스를 시작할 실행 파일 정보를 찾지 못했습니다.");

        var info = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        if (dotnetHost) info.ArgumentList.Add(entryAssembly!);
        info.ArgumentList.Add(Argument);
        DebugLog.ConfigureWorker(info);
        if (DebugLog.IsEnabled)
            DebugLog.Event("transfer", $"Starting id={request.Id}, move={request.Move}, destination={request.Destination}, sources={string.Join(" | ", request.Paths)}");

        Process? process = new();
        process.StartInfo = info;
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return TransferResult.Failed("파일 작업 프로세스가 시작되지 않았습니다.");
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException
            or UnauthorizedAccessException or NotSupportedException)
        {
            DebugLog.Exception("transfer", $"Could not start worker for id={request.Id}.", exception);
            process.Dispose();
            return TransferResult.Failed("파일 작업 프로세스를 시작할 수 없습니다: " + exception.Message);
        }

        using (process)
        {
            Task<string> outputTask;
            Task<string> errorTask;
            try
            {
                outputTask = process.StandardOutput.ReadToEndAsync();
                errorTask = process.StandardError.ReadToEndAsync();
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                return TransferResult.Unknown("작업 프로세스의 응답을 받을 수 없습니다: " + exception.Message);
            }

            try
            {
                await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request, TransferJson.Protocol));
                process.StandardInput.Close();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The exit code and response below decide whether anything ran.
            }

            try
            {
                await process.WaitForExitAsync();
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                return TransferResult.Unknown("작업 프로세스의 종료를 확인할 수 없습니다: " + exception.Message);
            }

            string output;
            string error;
            try
            {
                output = await outputTask;
                error = await errorTask;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
            {
                return TransferResult.Unknown("작업 프로세스의 응답을 읽을 수 없습니다: " + exception.Message);
            }

            int exitCode = process.ExitCode;
            DebugLog.Event("transfer", $"Worker exited id={request.Id}, pid={process.Id}, exitCode={exitCode}, stderr={error.Trim()}");
            if (exitCode is not (SuccessExitCode or CancelledExitCode or FailedExitCode))
                return TransferResult.Unknown($"작업 프로세스가 예기치 않게 종료되었습니다(코드 {exitCode}).");

            TransferResponse? response = null;
            try
            {
                response = JsonSerializer.Deserialize<TransferResponse>(output.Trim(), TransferJson.Protocol);
            }
            catch (JsonException)
            {
            }
            if (response is null)
            {
                string detail = string.IsNullOrWhiteSpace(error) ? string.Empty : "\n" + error.Trim();
                return TransferResult.Unknown("작업 결과를 확인할 수 없습니다." + detail);
            }

            TransferResult result = response.Outcome?.ToLowerInvariant() switch
            {
                "succeeded" => TransferResult.Success(),
                "cancelled" => TransferResult.Cancelled(response.Message ?? "파일 작업이 취소되었습니다."),
                "failed" => TransferResult.Failed(response.Message ?? "파일 작업을 완료할 수 없습니다.",
                    response.MayHaveChangedFiles),
                _ => TransferResult.Unknown("작업 결과를 확인할 수 없습니다.")
            };
            if (!MatchesExitCode(result.Outcome, exitCode))
                return TransferResult.Unknown("작업 결과와 작업 프로세스의 종료 상태가 일치하지 않습니다.");
            DebugLog.Event("transfer", $"Finished id={request.Id}, outcome={result.Outcome}, mayHaveChangedFiles={result.MayHaveChangedFiles}, message={result.Message}");
            return result;
        }
    }

    private static bool MatchesExitCode(TransferOutcome outcome, int exitCode) => outcome switch
    {
        TransferOutcome.Succeeded => exitCode == SuccessExitCode,
        TransferOutcome.Cancelled => exitCode == CancelledExitCode,
        TransferOutcome.Failed => exitCode == FailedExitCode,
        _ => false
    };
}
