using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Mobius;

internal sealed class PortableUpdate : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int id);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int id);

    private static string Self => Environment.ProcessPath!;
    private static string DirectoryPath => Path.GetDirectoryName(Self)!;
    private static string PathFor(string job, string extension) =>
        Path.Combine(DirectoryPath, ".mobius-" + job + extension);
    private readonly string job = Guid.NewGuid().ToString("N");
    private string Stage => PathFor(job, ".download");
    private string Helper => PathFor(job, ".exe");
    private bool staged, copied, handedOff;

    internal static bool Eligible(string path, bool portable, bool elevated) =>
        portable && !elevated && (Path.GetFileName(path).Equals("Mobius.exe", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(path).Equals(WindowsRelease.Asset, StringComparison.OrdinalIgnoreCase));

    private static bool IsPortable
    {
        get
        {
#if PORTABLE_WINDOWS
#pragma warning disable IL3000 // Empty Location is the runtime check for an embedded assembly.
            return RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
                typeof(PortableUpdate).Assembly.Location.Length == 0;
#pragma warning restore IL3000
#else
            return false;
#endif
        }
    }

    private static bool Elevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static bool CanInstall => IsPortable && Eligible(Self, true, Elevated);

    private static void CheckPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.AsSpan(2).Contains(':') ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new IOException("Install from a local fixed drive.");
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Updates are unavailable through linked files or directories.");
    }

    internal async Task Download(WindowsRelease release, IProgress<int> progress, CancellationToken token)
    {
        if (!CanInstall) throw new InvalidOperationException("Portable installation required.");
        CheckPath(Self);
        using var file = new FileStream(Stage, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        staged = true;
        await release.DownloadTo(file, progress, token);
    }

    private static FileStream Locked(string path)
    {
        CheckPath(path);
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static void SameExecutable(Stream a, Stream b)
    {
        if (a.Length != b.Length || !SHA256.HashData(a).SequenceEqual(SHA256.HashData(b)))
            throw new InvalidDataException("Update helper identity check failed.");
    }

    private static Process Start(string path, params string[] args)
    {
        var info = new ProcessStartInfo(path) { WorkingDirectory = DirectoryPath, UseShellExecute = false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException("Could not start Mobius.");
    }

    internal async Task Prepare(WindowsRelease release, CancellationToken token)
    {
        if (!CanInstall || !staged || copied) throw new InvalidOperationException("Invalid update session.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var pipe = new NamedPipeServerStream("Mobius-" + job, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var original = Locked(Self);
        using (var output = File.Open(Helper, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            copied = true;
            await original.CopyToAsync(output, timeout.Token);
        }
        using var helper = Locked(Helper);
        original.Position = 0;
        SameExecutable(original, helper);
        using var parent = Process.GetCurrentProcess();
        using var child = Start(Helper, "--apply-update", job, parent.Id.ToString(), parent.StartTime.ToFileTimeUtc().ToString());
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id) || id != child.Id || child.HasExited)
                throw new IOException("Could not authenticate the update helper.");
            byte[] metadata = [.. BitConverter.GetBytes(release.Size), .. Convert.FromHexString(release.Sha256)];
            await pipe.WriteAsync(metadata, timeout.Token);
            var ready = new byte[1];
            await pipe.ReadExactlyAsync(ready, timeout.Token);
            if (ready[0] != 1) throw new IOException("Update helper rejected the download.");
            timeout.Token.ThrowIfCancellationRequested();
            pipe.WriteByte(1);
            handedOff = true;
        }
        finally
        {
            if (!handedOff)
            {
                // Release a helper waiting for confirmation before Dispose tries to delete its files.
                pipe.Dispose();
                helper.Dispose();
                // Cancellation may precede Connect, in which case EOF cannot wake the helper.
                if (!child.WaitForExit(2000)) StopLaunchedProcess(child);
            }
        }
    }

    private static string ReadyPipe(string job) => "Mobius-ready-" + job;

    internal static void SignalOnFirstIdle(string job)
    {
        if (!CanInstall || !Guid.TryParseExact(job, "N", out _)) return;
        Application.Idle += OnIdle;
        void OnIdle(object? sender, EventArgs e)
        {
            Application.Idle -= OnIdle;
            try
            {
                using var pipe = new NamedPipeClientStream(".", ReadyPipe(job), PipeDirection.Out,
                    PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
                pipe.Connect(2000);
                pipe.WriteByte(1);
                CleanHelper(job);
            }
            catch (IOException) { Application.ExitThread(); }
            catch (TimeoutException) { Application.ExitThread(); }
            catch (UnauthorizedAccessException) { Application.ExitThread(); }
        }
    }

    private static void LaunchAndWait(string target, string job)
    {
        using var pipe = new NamedPipeServerStream(ReadyPipe(job), PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var launched = Start(target, "--updated", job, "--ready");
        try
        {
            launched.Exited += (_, _) =>
            {
                try { timeout.Cancel(); }
                catch (ObjectDisposedException) { } // Exit raced successful readiness.
            };
            launched.EnableRaisingEvents = true;
            pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id) || id != launched.Id)
                throw new IOException("Could not authenticate updated Mobius.");
            byte[] ready = new byte[1];
            pipe.ReadExactlyAsync(ready, timeout.Token).AsTask().GetAwaiter().GetResult();
            if (ready[0] != 1 || launched.HasExited) throw new IOException("Updated Mobius failed to start.");
        }
        catch (Exception error)
        {
            StopLaunchedProcess(launched);
            throw new IOException("Updated Mobius did not confirm startup. " + error.Message, error);
        }
    }

    private static void StopLaunchedProcess(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(); }
        catch (InvalidOperationException) when (process.HasExited) { return; }
        if (!process.WaitForExit(5000)) throw new IOException("Update process did not stop.");
    }

    internal static void RunHelper(string[] args)
    {
        if (args.Length != 4 || !Guid.TryParseExact(args[1], "N", out _) ||
            !int.TryParse(args[2], out var pid) || !long.TryParse(args[3], out var start) || !IsPortable || Elevated) return;
        var job = args[1];
        if (Self != PathFor(job, ".exe")) return;
        string stage = PathFor(job, ".download"), backup = PathFor(job, ".backup");
        bool accepted = false;
        try
        {
            using var parent = Process.GetProcessById(pid);
            if (parent.StartTime.ToFileTimeUtc() != start || parent.MainModule?.FileName is not string target ||
                Path.GetDirectoryName(target) != DirectoryPath || !Eligible(target, IsPortable, Elevated)) return;
            using var pipe = new NamedPipeClientStream(".", "Mobius-" + job, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            pipe.Connect(10000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != pid || parent.HasExited) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            byte[] metadata = new byte[40];
            pipe.ReadExactlyAsync(metadata, timeout.Token).AsTask().GetAwaiter().GetResult();
            var release = new WindowsRelease(WindowsRelease.Current, BitConverter.ToInt64(metadata), Convert.ToHexString(metadata.AsSpan(8)));
            using (var source = Locked(Self))
            using (var app = Locked(target))
            using (var download = Locked(stage))
            {
                SameExecutable(source, app);
                release.Verify(download);
                pipe.WriteByte(1);
                byte[] confirmation = new byte[1];
                pipe.ReadExactlyAsync(confirmation, timeout.Token).AsTask().GetAwaiter().GetResult();
                if (confirmation[0] != 1) return;
                accepted = true;
                if (!parent.WaitForExit(30000)) throw new IOException("Mobius did not exit in time.");
            }
            CheckPath(target);
            CheckPath(stage);
            File.Replace(stage, target, backup);
            try
            {
                using var installed = Locked(target);
                release.Verify(installed);
                LaunchAndWait(target, job);
            }
            catch (Exception launch)
            {
                using (var old = Locked(backup))
                using (var source = Locked(Self)) SameExecutable(source, old);
                File.Replace(backup, target, null);
                using var restored = Locked(target);
                using var current = Locked(Self);
                SameExecutable(current, restored);
                // Let the user dismiss the error before the restored app starts its cleanup timer.
                MessageBox.Show($"Update failed. Previous version restored. {launch.Message}\n\nClick OK to restart Mobius.",
                    "Mobius update", MessageBoxButtons.OK, MessageBoxIcon.Error);
                using var restarted = Start(target, "--updated", job);
            }
        }
        catch (Exception error)
        {
            if (accepted)
                MessageBox.Show($"Update failed. {error.Message}\n\n{(File.Exists(backup) ? "Previous executable (rename to Mobius.exe for recovery): " + backup : "Reopen Mobius if needed.")}",
                    "Mobius update", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { if (accepted) Delete(stage); }
    }

    internal static void CleanHelper(string job)
    {
        if (!CanInstall || !Guid.TryParseExact(job, "N", out _)) return;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(1000);
                if (Delete(PathFor(job, ".exe"))) return;
            }
        });
    }

    private static bool Delete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception) { return false; }
    }

    public void Dispose()
    {
        if (handedOff) return;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (staged && Delete(Stage)) staged = false;
            if (copied && Delete(Helper)) copied = false;
            if (!staged && !copied) break;
            Thread.Sleep(100);
        }
    }
}
