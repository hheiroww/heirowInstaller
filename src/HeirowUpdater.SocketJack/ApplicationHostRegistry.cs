using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HeirowInstaller.Core;

namespace HeirowUpdater.SocketJack;

/// <summary>Additional app or plugin hosts can delay updates; they never grant execution authority.</summary>
public static class ApplicationHostRegistry
{
    public static async Task RegisterAsync(UpdateCompanionConfiguration configuration, string executable, int processId, long creationTicks, CancellationToken token = default)
    {
        executable = Path.GetFullPath(executable);
        ApplicationProcesses.ValidateIdentity(executable, processId, creationTicks);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? executable.ToUpperInvariant() : executable))).ToLowerInvariant();
        await ApplicationUpdater.WriteJsonAsync(Path.Combine(ApplicationUpdater.StateDirectory(configuration), "hosts", key + ".json"),
            new Host { Executable = executable, ProcessId = processId, CreationTicks = creationTicks }, token);
    }

    public static IReadOnlyList<string> Paths(UpdateCompanionConfiguration configuration) =>
        LiveHosts(configuration).Select(host => host.ExecutablePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // A later instance of the same host might have no association with this
    // application. The file guard separately checks every actual resource lock.
    internal static IEnumerable<RunningApplication> LiveHosts(UpdateCompanionConfiguration configuration) =>
        Registrations(configuration).Where(IsLive);

    internal static bool IsLive(RunningApplication host)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(host.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == host.StartTimeUtcTicks &&
                process.MainModule?.FileName is { } path &&
                Path.GetFullPath(path).Equals(host.ExecutablePath, InstallerPlatform.PathComparison);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
        // An unverified historical PID is insufficient. Restart Manager still
        // guards every real lock, including inaccessible applications.
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static IReadOnlyList<RunningApplication> Registrations(UpdateCompanionConfiguration configuration)
    {
        var directory = Path.Combine(ApplicationUpdater.StateDirectory(configuration), "hosts");
        if (!Directory.Exists(directory)) return [];
        PackageSafety.EnsureNoReparsePoints(directory);
        var registrations = new List<RunningApplication>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").Take(64))
        {
            PackageSafety.EnsureNoReparsePoints(file);
            if (new FileInfo(file).Length > 8192) throw new InvalidDataException("Application host registration is too large.");
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var host = JsonSerializer.Deserialize<Host>(input, InstallerJson.Options) ?? throw new InvalidDataException("Application host registration is empty.");
            if (!Path.IsPathFullyQualified(host.Executable) || host.ProcessId <= 0 || host.CreationTicks <= 0) throw new InvalidDataException("Invalid application host registration.");
            var executable = Path.GetFullPath(host.Executable); PackageSafety.EnsureNoReparsePoints(executable);
            registrations.Add(new(host.ProcessId, host.CreationTicks, executable, Path.GetFileNameWithoutExtension(executable),
                executable, "manual", false));
        }
        return registrations;
    }

    private sealed class Host
    {
        public string Executable { get; set; } = "";
        public int ProcessId { get; set; }
        public long CreationTicks { get; set; }
    }
}
