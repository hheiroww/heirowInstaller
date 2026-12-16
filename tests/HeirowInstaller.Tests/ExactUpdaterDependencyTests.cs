using System.Diagnostics;
using HeirowInstaller.Core;

internal sealed partial class AcceptanceSuite
{
    private async Task ExactUpdaterDependencies()
    {
        if (!OperatingSystem.IsWindows()) return;
        var area = Area("exact-updater-dependencies");
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "ManualCheckApplicationProbe", "bin", configuration, "net11.0", "ManualCheckApplicationProbe.exe"));
        var processes = new List<(Process Process, string Root)>();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var run = Path.Combine(area, "probe-" + i); Directory.CreateDirectory(run);
                File.WriteAllText(Path.Combine(run, ".manual-check-probe"), "heirowInstaller manual feedback acceptance\n");
                var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("--run-directory"); start.ArgumentList.Add(run);
                var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start owned dependency probe.");
                processes.Add((process, run));
                var watch = Stopwatch.StartNew(); while (!File.Exists(Path.Combine(run, "ready.json"))) { if (watch.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Owned dependency probe did not become ready."); await Task.Delay(20); }
            }
            var first = processes[0].Process; var second = processes[1].Process;
            var root = Path.Combine(area, "app"); Directory.CreateDirectory(root);
            var manifest = Manifest("test.exact-updater", "1");
            var identity = new RunningApplication(first.Id, first.StartTime.ToUniversalTime().Ticks, executable, "Owned updater dependency", executable, "manual", true);
            var target = RunningApplicationTarget.FromManifest(manifest, root).WithWaitOnlyProcesses(new[] { identity });
            var found = await RunningApplications.InspectAsync(target);
            Equal(1, found.Count); Equal(first.Id, found[0].ProcessId); True(!found[0].CanRequestClose);
            True(!found.Any(x => x.ProcessId == second.Id));
            await Throws<RunningApplicationsException>(() => RunningApplications.EnsureClosedAsync(target));
            True(!first.HasExited && !second.HasExited);
            var stale = RunningApplicationTarget.FromManifest(manifest, root).WithWaitOnlyProcesses(new[] { identity with { StartTimeUtcTicks = identity.StartTimeUtcTicks + 1 } });
            Equal(0, (await RunningApplications.InspectAsync(stale)).Count);
            File.WriteAllText(Path.Combine(processes[0].Root, "exit.flag"), "exit"); await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Equal(0, (await RunningApplications.InspectAsync(target)).Count); True(!second.HasExited);

            // Closing a machine installation under the original user must not need
            // write access to an idle updater, even with a same-named app elsewhere.
            var profile = new UpdateCompanionConfiguration
            {
                ProductId = manifest.Id, InstallDirectory = root, Scope = "machine",
                Isolated = true, StateRoot = Path.Combine(area, "state")
            };
            var local = Path.Combine(root, "heirowUpdater.exe");
            var alternate = Path.Combine(root, Path.GetFileName(executable));
            File.Copy(executable, local);
            File.Copy(executable, alternate);
            using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateCompanionControl.GetStopEventName(root));
            try
            {
                File.SetAttributes(local, FileAttributes.ReadOnly);
                File.SetAttributes(alternate, FileAttributes.ReadOnly);
                True(await UpdateCompanionControl.StopAsync(profile));
                True(signal.WaitOne(0)); signal.Reset();
                True(await UpdateCompanionControl.StopAsync(root, Path.GetFileName(alternate)));
                True(signal.WaitOne(0) && !second.HasExited);
                True(File.GetAttributes(local).HasFlag(FileAttributes.ReadOnly));
                using var held = File.OpenHandle(local, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var cancel = new CancellationTokenSource();
                var waiting = UpdateCompanionControl.StopAsync(profile, cancel.Token);
                True(!waiting.IsCompleted); cancel.Cancel();
                await Throws<OperationCanceledException>(() => waiting);
            }
            finally
            {
                File.SetAttributes(local, FileAttributes.Normal);
                File.SetAttributes(alternate, FileAttributes.Normal);
            }

            // This process has a live executable image but no artificial file lock.
            var probeRoot = Path.GetDirectoryName(executable)!;
            using var probeSignal = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateCompanionControl.GetStopEventName(probeRoot));
            var stopping = UpdateCompanionControl.StopAsync(probeRoot, Path.GetFileName(executable));
            True(probeSignal.WaitOne(0) && !stopping.IsCompleted && !second.HasExited);
            File.WriteAllText(Path.Combine(processes[1].Root, "exit.flag"), "exit");
            await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            True(await stopping.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            foreach (var (process, directory) in processes)
            {
                File.WriteAllText(Path.Combine(directory, "exit.flag"), "exit");
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); process.Dispose();
            }
        }
    }
}
