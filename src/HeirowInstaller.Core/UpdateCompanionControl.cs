using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace HeirowInstaller.Core;

/// <summary>Requests that an application's own updater stop before installer maintenance.</summary>
public static class UpdateCompanionControl
{
    public static async Task<bool> StopAsync(UpdateCompanionConfiguration configuration, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) RequestPortableStop(configuration.InstallDirectory);
        EventWaitHandle? signal = null;
        var directory = SharedUpdaterRuntime.ApplicationStateDirectory(configuration);
        var timeout = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (OperatingSystem.IsWindows() && signal is null) EventWaitHandle.TryOpenExisting(GetStopEventName(configuration.InstallDirectory), out signal);
                signal?.Set();
                try
                {
                    var paths = new List<string> { Path.Combine(directory, "lifecycle.lock") };
                    var observers = Path.Combine(directory, "observers");
                    PackageSafety.EnsureNoReparsePoints(observers);
                    if (Directory.Exists(observers)) paths.AddRange(Directory.EnumerateFiles(observers, "*.lock", SearchOption.TopDirectoryOnly));
                    foreach (var path in paths)
                    {
                        PackageSafety.EnsureNoReparsePoints(path);
                        if (File.Exists(path)) using (File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                    }
                    if (configuration.SharedRuntime is null)
                    {
                        var legacy = PackageSafety.UnderRoot(configuration.InstallDirectory, "heirowUpdater.exe");
                        CheckLocalImage(legacy);
                    }
                    return !OperatingSystem.IsWindows() || signal is not null; // Other apps may still execute the same immutable shared runtime.
                }
                catch (IOException) when (timeout.Elapsed < TimeSpan.FromSeconds(10)) { await Task.Delay(100, cancellationToken); }
                catch (IOException error) { throw new IOException("This application's updater did not stop in time. Close its update window and retry.", error); }
            }
        }
        finally { signal?.Dispose(); }
    }

    public static string PortableStopPath(string installDirectory)
    {
        var root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root))).ToLowerInvariant();
        return PackageSafety.UnderRoot(Path.Combine(InstallerPlatform.UserState, "SocketJack", "heirowUpdater", "signals"), key + ".stop");
    }
    private static void RequestPortableStop(string installDirectory)
    {
        var path = PortableStopPath(installDirectory); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "stop");
    }

    public static string GetStopEventName(string installDirectory)
    {
        var root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (root.Length == 0 || Path.GetDirectoryName(root) is null) throw new ArgumentException("An application directory is required.", nameof(installDirectory));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant()))).ToLowerInvariant();
        return @"Local\heirowUpdater.lifecycle.stop." + hash;
    }

    public static async Task<bool> StopAsync(string installDirectory, string relativeExecutablePath = "heirowUpdater.exe",
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executable = PackageSafety.UnderRoot(installDirectory, relativeExecutablePath);
        if (!OperatingSystem.IsWindows()) { RequestPortableStop(installDirectory); return true; }
        if (!EventWaitHandle.TryOpenExisting(GetStopEventName(installDirectory), out var signal)) return false;
        using (signal) signal.Set();
        var timeout = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                CheckLocalImage(executable);
                return true;
            }
            catch (IOException) when (timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(100, cancellationToken);
            }
            catch (IOException error)
            {
                throw new IOException("The application updater did not stop in time for maintenance. Close its update window and retry.", error);
            }
        }
    }

    private static void CheckLocalImage(string executable)
    {
        // The watcher and its signal belong to the original user, who normally has
        // read/execute rights only in Program Files. Replacement runs separately.
        PackageSafety.EnsureNoReparsePoints(executable);
        if (!File.Exists(executable)) return;
        using var probe = File.OpenHandle(executable, FileMode.Open, FileAccess.Read, FileShare.None);
        // An executable image can remain mapped after the loader closes its file
        // handle. A read-only probe alone does not prove the process has exited.
        if (OperatingSystem.IsWindows() && RunningApplications.HasCompanionImage(executable))
            throw new IOException("The application updater image is still running.");
    }
}

public static partial class RunningApplications
{
    internal static bool HasCompanionImage(string executable)
    {
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
        try
        {
            // The updater's own 'stop' command must not wait for itself or for
            // equally named updaters installed by other applications.
            return candidates.Any(process => process.Id != Environment.ProcessId &&
                TryReadProcessImage(process.Id, out var image, out _) &&
                image.Equals(executable, StringComparison.OrdinalIgnoreCase));
        }
        finally { foreach (var process in candidates) process.Dispose(); }
    }
}
