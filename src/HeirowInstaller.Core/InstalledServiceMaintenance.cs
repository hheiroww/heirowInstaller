using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HeirowInstaller.Core;

// A service belongs to the previously installed product. Neither the incoming
// manifest nor a Restart Manager display name can authorize stopping it.
internal sealed class InstalledServiceMaintenance : IAsyncDisposable
{
    internal interface IService
    {
        string Name { get; }
        Task StopAsync(Action stoppedByUs, CancellationToken token);
        Task RestoreAsync();
    }

    private readonly List<IService> stopped = [];

    internal static bool Applies(InstalledProduct? product) => OperatingSystem.IsWindows() &&
        product is { Scope: "machine", Isolated: false, IsMsi: true, PublisherKeySha256.Length: > 0, MsiProductCode.Length: > 0 };

    internal async Task StopAsync(InstalledProduct? product, IProgress<InstallProgress>? progress, CancellationToken token)
    {
        if (!Applies(product)) return;
        token.ThrowIfCancellationRequested();
        using var installed = PackageReader.Open(product!.PackagePath);
        installed.VerifySignature(product.PublisherKeySha256, requireSignature: true);
        if (!string.Equals(installed.Manifest.Id, product.Id, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(installed.Manifest.LegacyMsi?.ProductCode, out var signed) ||
            !Guid.TryParse(product.MsiProductCode, out var recorded) || signed != recorded) return;
        var services = WindowsMsiServices.Discover(product.MsiProductCode!, product.InstallDirectory);
        foreach (var item in services)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new("services", $"Stopping {item.Name} for maintenance.", 0, 1));
            await StopOneAsync(new WindowsService(item.Name, item.Executable), token);
        }
    }

    internal Task StopOneAsync(IService service, CancellationToken token) =>
        service.StopAsync(() => stopped.Add(service), token);

    // Once Windows Installer succeeds, its ServiceControl table owns the
    // resulting service state. Never restart an obsolete service after upgrade.
    internal void Complete() => stopped.Clear();

    public async ValueTask DisposeAsync()
    {
        List<Exception>? failures = null;
        foreach (var service in stopped.AsEnumerable().Reverse())
        {
            try { await service.RestoreAsync(); }
            catch (Exception ex) { (failures ??= []).Add(new IOException($"Unable to restore {service.Name}.", ex)); }
        }
        stopped.Clear();
        if (failures is not null) throw new AggregateException("Service recovery needs attention.", failures);
    }

    internal static bool MatchesImage(string command, string expected)
    {
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end < 1 || end + 1 < command.Length && !char.IsWhiteSpace(command[end + 1])) return false;
            command = command[1..end];
        }
        else command = command.Split([' ', '\t'], 2)[0];
        return string.Equals(command, expected, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class WindowsService(string name, string executable) : IService
    {
        public string Name => name;
        private const uint OwnProcess = 0x10, Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
        private const uint QueryConfig = 1, QueryStatus = 4, Start = 16, Stop = 32;
        private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

        private Handle Open(uint access)
        {
            PackageSafety.EnsureNoReparsePoints(executable);
            using var manager = OpenSCManagerW(null, null, 1);
            if (manager.IsInvalid) throw Failure("open Service Control Manager");
            var handle = OpenServiceW(manager, name, QueryConfig | QueryStatus | access);
            if (handle.IsInvalid) throw Failure("open");
            try
            {
                var buffer = Marshal.AllocHGlobal(8192);
                try
                {
                    if (!QueryServiceConfigW(handle, buffer, 8192, out _)) throw Failure("check configuration of");
                    var config = Marshal.PtrToStructure<Config>(buffer);
                    if (config.Type != OwnProcess || !MatchesImage(Marshal.PtrToStringUni(config.Binary) ?? "", executable))
                        throw new IOException($"The registered service {name} no longer matches the installed product.");
                }
                finally { Marshal.FreeHGlobal(buffer); }
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        public async Task StopAsync(Action stoppedByUs, CancellationToken token)
        {
            // Never hold an SCM handle across MSI execution. Doing so prevents
            // deletion and recreation of the service during a major upgrade.
            using var handle = Open(Stop);
            var watch = Stopwatch.StartNew();
            var state = Query(handle);
            while (state.State == StartPending) state = await PollAsync(handle, watch, token);
            if (state.State == Stopped) return;
            if (state.State != StopPending)
            {
                if (state.State != Running || state.Pid is 0 or > int.MaxValue ||
                    !RunningApplications.TryReadProcessImage((int)state.Pid, out var image, out _) ||
                    !image.Equals(executable, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Cannot confirm the active executable for service {name}.");
                token.ThrowIfCancellationRequested();
                if (ControlService(handle, 1, out _)) stoppedByUs();
                else if (Marshal.GetLastWin32Error() != 1062) throw Failure("stop");
            }
            while (Query(handle).State != Stopped) await PollAsync(handle, watch, token);
        }

        public async Task RestoreAsync()
        {
            using var handle = Open(Start);
            var watch = Stopwatch.StartNew();
            var state = Query(handle);
            while (state.State == StopPending) state = await PollAsync(handle, watch, CancellationToken.None);
            if (state.State == Stopped && !StartServiceW(handle, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != 1056)
                throw Failure("restart");
            state = Query(handle);
            while (state.State == StartPending) state = await PollAsync(handle, watch, CancellationToken.None);
            if (state.State != Running) throw new IOException($"Service {name} did not restart.");
        }

        private IOException Failure(string action) =>
            new($"Could not {action} service {name}.", new Win32Exception(Marshal.GetLastWin32Error()));

        private Status Query(Handle handle)
        {
            if (!QueryServiceStatusEx(handle, 0, out var status, Marshal.SizeOf<Status>(), out _)) throw Failure("query");
            if (status.Type != OwnProcess) throw new IOException($"Service {name} is not a dedicated process.");
            return status;
        }

        private async Task<Status> PollAsync(Handle handle, Stopwatch watch, CancellationToken token)
        {
            if (watch.Elapsed >= Deadline) throw new TimeoutException($"Timed out waiting for service {name}.");
            await Task.Delay(150, token);
            return Query(handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Config { internal uint Type, StartType, ErrorControl; internal IntPtr Binary; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Status { internal uint Type, State, Controls, ExitCode, SpecificCode, Checkpoint, Hint, Pid, Flags; }

        private sealed class Handle() : SafeHandleZeroOrMinusOneIsInvalid(true)
        {
            protected override bool ReleaseHandle() => CloseServiceHandle(handle);
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern Handle OpenSCManagerW(string? machine, string? database, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern Handle OpenServiceW(Handle manager, string name, uint access);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool QueryServiceConfigW(Handle service, IntPtr buffer, int size, out int needed);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(Handle service, int level, out Status status, int size, out int needed);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ControlService(Handle service, int control, out Status status);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool StartServiceW(Handle service, int argc, IntPtr argv);
        [DllImport("advapi32.dll")]
        private static extern bool CloseServiceHandle(IntPtr service);
    }
}
