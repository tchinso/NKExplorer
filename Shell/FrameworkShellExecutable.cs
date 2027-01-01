using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using NKExplorer.Diagnostics;

namespace NKExplorer.Shell;

/// <summary>Materializes the embedded Framework executable for one shell session.</summary>
internal sealed class FrameworkShellExecutable : IAsyncDisposable
{
    private readonly string directory;
    private readonly FileStream lockedFile;
    internal string Path { get; }

    private FrameworkShellExecutable(string directory, string path, FileStream lockedFile)
    {
        this.directory = directory;
        Path = path;
        this.lockedFile = lockedFile;
    }

    internal static FrameworkShellExecutable Create()
    {
        using Stream source = typeof(FrameworkShellExecutable).Assembly.GetManifestResourceStream("NKExplorer.ShellHost.exe")
            ?? throw new FileNotFoundException("Windows 셸 메뉴 호스트가 실행 파일에 포함되어 있지 않습니다.");
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        bool elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        // A high-integrity process must never execute a helper extracted into a
        // directory writable by its unelevated parent or another normal user.
        string root = elevated ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) : System.IO.Path.GetTempPath();
        if (string.IsNullOrWhiteSpace(root)) throw new IOException("Windows 셸 메뉴 호스트를 저장할 위치가 없습니다.");
        string directory = System.IO.Path.Combine(root, "NKExplorer-Shell-" + Guid.NewGuid().ToString("N"));
        if (!CreateDirectory(directory, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        string path = System.IO.Path.Combine(directory, "NKExplorer.ShellHost.exe");
        FileStream? file = null;
        try
        {
            // Keep writes and deletion blocked until the child has exited.
            file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            source.CopyTo(file);
            file.Flush(flushToDisk: true);
            file.Dispose();
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            source.Position = 0;
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(source), SHA256.HashData(file)))
                throw new IOException("Windows 셸 메뉴 호스트를 확인할 수 없습니다.");
            return new FrameworkShellExecutable(directory, path, file);
        }
        catch
        {
            file?.Dispose();
            try { File.Delete(path); Directory.Delete(directory); } catch (Exception) { }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        lockedFile.Dispose();
        for (int attempt = 0; ; attempt++)
        {
            try { File.Delete(Path); Directory.Delete(directory); return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                if (attempt >= 9)
                {
                    DebugLog.Exception("context-menu-cleanup", $"Could not remove shell host {directory}.", error);
                    return;
                }
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, IntPtr securityAttributes);
}
