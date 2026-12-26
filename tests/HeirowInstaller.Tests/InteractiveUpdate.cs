using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using HeirowInstaller.Core;
using HeirowInstaller.Desktop;
using HeirowUpdater;
using HeirowUpdater.SocketJack;

internal sealed partial class AcceptanceSuite
{
    private async Task InteractiveUpdate()
    {
        static bool Requested(string command, params string[] flags) =>
            InteractiveApplicationUpdate.Requested(command, new(flags), 1, false);
        True(Requested("check-for-updates"));
        True(Requested("after-exit"));
        True(Requested("install-from-app"));
        using var currentProcess = Process.GetCurrentProcess();
        var runningHost = new RunningApplication(currentProcess.Id, currentProcess.StartTime.ToUniversalTime().Ticks,
            Environment.ProcessPath!, "Fixture", Environment.ProcessPath!, "manual", false);
        True(ApplicationHostRegistry.IsLive(runningHost));
        True(!ApplicationHostRegistry.IsLive(runningHost with { ExecutablePath = "unrelated.exe" }));
        True(!ApplicationHostRegistry.IsLive(runningHost with { ExecutablePath = Path.Combine(Path.GetTempPath(), Path.GetFileName(Environment.ProcessPath!)) }));
        True(!ApplicationHostRegistry.IsLive(runningHost with { StartTimeUtcTicks = runningHost.StartTimeUtcTicks - 1 }));
        True(!Requested("install-from-app", "--background"));
        True(!Requested("install-from-app", "--no-prompt"));
        True(!InteractiveApplicationUpdate.Requested("install-from-app", new([]), 1, true));
        var selected = new UpdateFeed { Version = "2.0.0", PackageType = "hfiles", TargetManifestSha256 = new string('a', 64) };
        True(ApplicationApproval.Matches(selected, "2.0.0", new string('A', 64)));
        True(!ApplicationApproval.Matches(selected, "2.0.1", new string('A', 64)));
        True(!ApplicationApproval.Matches(selected, "2.0.0", new string('B', 64)));
        selected.PackageType = "hinst";
        True(!ApplicationApproval.Matches(selected, "2.0.0", new string('A', 64)));
        selected.TargetManifestSha256 = null;
        selected.PackageType = "hfiles";
        True(!ApplicationApproval.Matches(selected, "2.0.0", new string('A', 64)));
        True(Requested("update", "--interactive"));
        foreach (var command in new[] { "watch", "check", "enable", "apply-files" })
            True(!Requested(command, "--interactive"));
        True(!Requested("update"));
        foreach (var flag in new[] { "--all", "--background", "--silent", "--no-prompt", "--isolated", "--allow-unsigned", "--elevated-child" })
            True(!Requested("update", "--interactive", flag));
        True(Requested("check-for-updates", "--application-host", "host.exe"));
        True(!InteractiveApplicationUpdate.Requested("update", new(["--interactive"]), 2, false));
        True(!InteractiveApplicationUpdate.Requested("check-for-updates", new([]), 1, true));

        var area = Area("interactive");
        var ready = Path.Combine(area, "ready.json");
        True(!InteractiveApplicationUpdate.Accepted(ready));
        await File.WriteAllTextAsync(ready, """{"status":"ready"}""");
        True(!InteractiveApplicationUpdate.Accepted(ready));
        await File.WriteAllTextAsync(ready, """{"status":"ready","observing":true}""");
        True(InteractiveApplicationUpdate.Accepted(ready));
        var start = new ProcessStartInfo("fixture") { UseShellExecute = false };
        start.Environment.Clear();
        foreach (var key in new[] { "HEIROWUPDATER_COOKIE", "HEIROWUPDATER_SESSION_ID", "SOCKETJACK_BOOTSTRAP_PID",
            "SOCKETJACK_BOOTSTRAP_READY", "SOCKETJACK_PUBLISHER_TOKEN", "CUSTOM_TOKEN", "CUSTOM_COOKIE", "KEEP" })
            start.Environment[key] = "fixture";
        VerifiedUpdateLaunch.CleanEnvironment(start, "CUSTOM_COOKIE", "CUSTOM_TOKEN");
        Equal("KEEP", start.Environment.Keys.Single());

        using var signer = RSA.Create(2048);
        var keyPath = Path.Combine(area, "fixture.pem");
        await File.WriteAllTextAsync(keyPath, signer.ExportPkcs8PrivateKeyPem());
        var manifest = Manifest("test.reopen", "2.0.0");
        manifest.EntryPoint = "bin/fixture.exe";
        var path = Build(area, "update", manifest, new() { [manifest.EntryPoint] = "fixture" }, keyPath);
        using var package = PackageReader.Open(path);
        var directory = Path.Combine(area, "update-source");
        var approved = new InteractiveApplicationUpdate(manifest.Id, "user", area, directory,
            package.PublisherKeySha256!, manifest.Version, package.ReadSignedManifestSha256());
        var result = new InstallResult { ProductId = manifest.Id, InstallDirectory = directory, Version = manifest.Version };
        await InteractiveFeedbackAsync(area, approved, result);
        True(approved.Matches(result));
        True(!approved.Matches(null));
        result.RebootRequired = true;
        True(!approved.Matches(result));
        result.RebootRequired = false;
        result.Success = false;
        True(!approved.Matches(result));
        result.Success = true;
        True(!(approved with { Version = "1.0.0" }).Matches(result));
        True(!(approved with { Directory = area }).Matches(result));
        True(!(approved with { ProductId = "test.other" }).Matches(result));
        var executable = Path.Combine(directory, "bin", "fixture.exe");
        using (var image = approved.OpenVerifiedImage(package)) Equal(executable, image?.Name);
        True((approved with { ManifestSha256 = new string('0', 64) }).OpenVerifiedImage(package) is null);
        await Throws<CryptographicException>(() =>
        {
            using var ignored = (approved with { Publisher = new string('0', 64) }).OpenVerifiedImage(package);
            return Task.CompletedTask;
        });
        await File.WriteAllTextAsync(executable, "changed");
        True(approved.OpenVerifiedImage(package) is null);
    }

    private static async Task InteractiveFeedbackAsync(string area, InteractiveApplicationUpdate approved, InstallResult result)
    {
        int attempts = 0;
        True(await UpdaterSchedule.TryPublishFeedbackAsync(() => ++attempts switch
        {
            1 => throw new UnauthorizedAccessException(),
            2 => throw new IOException(),
            _ => Task.CompletedTask
        }));
        Equal(3, attempts);
        await Throws<OperationCanceledException>(() => UpdaterSchedule.TryPublishFeedbackAsync(() => throw new OperationCanceledException()));

        // Reproduce a permanently blocked progress replacement and an unreadable
        // lifecycle record. Neither may turn a completed install into a failed one.
        var status = Path.Combine(area, "status.json");
        var state = Path.Combine(area, "state.json");
        Directory.CreateDirectory(InteractiveApplicationUpdate.ProgressPath(status));
        await File.WriteAllTextAsync(state, "{");
        await using (var progress = new UpdaterProgram.IncrementalProgress(status, observing: true))
        {
            progress.Report(new("install", "", 1, 1));
            await progress.PublishResultAsync(state, result);
        }
        using var published = JsonDocument.Parse(await File.ReadAllBytesAsync(status));
        Equal("updated", published.RootElement.GetProperty("status").GetString());
        True(approved.Matches(published.RootElement.GetProperty("result").Deserialize<InstallResult>(InstallerJson.Options)));
        Equal("{", await File.ReadAllTextAsync(state));
    }
}
