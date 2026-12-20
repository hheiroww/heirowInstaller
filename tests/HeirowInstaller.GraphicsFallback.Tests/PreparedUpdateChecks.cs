using System.Diagnostics;
using System.Text.Json;
using HeirowInstaller.App;
using HeirowInstaller.Core;

internal static partial class Program
{
    static void PreparedUpdateChecks()
    {
        var fixture = Build("compact", includeLicense: false);
        using (var package = PackageReader.Open(fixture.Package))
            new InstallerEngine().InstallAsync(package, new InstallOptions
            {
                Isolated = true, TargetDirectory = fixture.Target, StateRoot = fixture.State, Scope = "user",
                RegisterProduct = false, RequireSignature = true, TrustedPublisherKeySha256 = signingPin, Features = ["core"]
            }).GetAwaiter().GetResult();
        var before = PackageSafety.HashFile(fixture.Receipt);
        var application = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
        var marker = Path.Combine(fixture.Target, "launched.txt");
        var update = BuildProbe(false);
        var terms = BuildProbe(true);
        var prior = Environment.GetEnvironmentVariable(AppController.PreparedReadyVariable);
        var name = @"Local\HeirowInstaller.Prepared." + Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        using var waiter = Process.Start(new ProcessStartInfo(application, "--prepared-waiter")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true })!;
        try
        {
            var handoff = Options(update);
            Check(handoff.CompactPreparedUpdate && !(handoff with { VerifiedBootstrapProductName = null }).CompactPreparedUpdate &&
                !(handoff with { WaitForStartTicks = null }).CompactPreparedUpdate && !(handoff with { Launch = false }).CompactPreparedUpdate &&
                !Arguments(fixture).CompactPreparedUpdate, "only a signed prepared in-app launch handoff selects the compact window");
            Environment.SetEnvironmentVariable(AppController.PreparedReadyVariable, name);
            foreach (var invalid in new[] { handoff with { ExpectedSha256 = new string('a', 64) },
                handoff with { TargetDirectory = fixture.Target + ".other" }, handoff with { Scope = "machine" } })
            {
                using var form = NewForm(invalid);
                Pump(form, form.InitializeForTestsAsync());
                Check(form.Controller.Failed && form.HasControl("update.error") && !form.HasControl("setup.next") &&
                    !ready.WaitOne(0), "a changed archive, destination or scope cannot signal readiness or enter setup");
            }
            using (var form = NewForm(Options(terms) with { AcceptLicense = true }))
            {
                Pump(form, form.InitializeForTestsAsync());
                Check(form.HasControl("update.accept") && form.HasControl("setup.license") && !form.Controller.LicenseAccepted &&
                    !ready.WaitOne(0), "a new license requires explicit acceptance before handoff");
            }
            Environment.SetEnvironmentVariable(AppController.PreparedReadyVariable, name + "-extra");
            using (var form = NewForm(handoff))
            {
                Pump(form, form.InitializeForTestsAsync());
                Check(form.Controller.Failed && !ready.WaitOne(0), "an invalid readiness event fails before changing application files");
            }
            Environment.SetEnvironmentVariable(AppController.PreparedReadyVariable, null);
            using (var form = NewForm(handoff))
            {
                var pending = form.InitializeForTestsAsync();
                Until(form, () => form.Controller.RunningApplicationsDialog is not null || pending.IsCompleted);
                Check(form.Controller.RunningApplicationsDialog is { ManualOnly: true } && !form.HasControl("running.force") &&
                    !form.HasControl("setup.next") && !waiter.HasExited, "legacy wait arguments alone cannot authorize closing an unrelated app");
                form.RequestCloseForTests();
                Pump(form, pending);
            }
            Environment.SetEnvironmentVariable(AppController.PreparedReadyVariable, name);
            using (var form = NewForm(handoff))
            {
                var pending = form.InitializeForTestsAsync();
                Until(form, () => ready.WaitOne(0) || pending.IsCompleted);
                Check(ready.WaitOne(0) && !pending.IsCompleted && !waiter.HasExited && form.Controller.RunningApplicationsDialog is null &&
                    form.ClientSize.Height < form.Width && form.HasControl("update.cancel") && !form.HasControl("setup.next"),
                    "the compact progress window waits for the exact application process without a setup review or close prompt");
                form.RequestCloseForTests();
                Pump(form, pending);
                Check(!waiter.HasExited && form.UpdateExitCode == 1602 && !File.Exists(marker) && PackageSafety.HashFile(fixture.Receipt) == before,
                    "canceling the verified handoff leaves the running process and receipt intact and never launches an app");
            }
            ready.Reset();
            Environment.SetEnvironmentVariable(AppController.PreparedReadyVariable, name);
            using (var form = NewForm(handoff))
            {
                var pending = form.InitializeForTestsAsync();
                Until(form, () => ready.WaitOne(0) || pending.IsCompleted);
                Check(ready.WaitOne(0) && !File.Exists(marker), "readiness precedes application shutdown and relaunch");
                waiter.StandardInput.Close();
                waiter.WaitForExit();
                Pump(form, pending);
                var installed = InstallerEngine.ListInstalled(fixture.State).Single();
                Check(form.UpdateExitCode == 0 && form.ClosePending && installed.Version == "2.0.0" && !installed.Features.Contains("docs"),
                    "the update completes and exits without a Finish step, retaining the installed features");
                Check(SpinWait.SpinUntil(() => File.Exists(marker) && new FileInfo(marker).Length > 0, TimeSpan.FromSeconds(10)) &&
                    File.ReadAllLines(marker).SequenceEqual(["started"]), "the verified updated application actually started once");
                var result = form.Controller.LastInstallation!;
                using var package = PackageReader.Open(installed.PackagePath);
                bool Reopen(string digest) => InstalledApplicationLaunch.ReopenUpdate(result, fixture.Id, installed.Version, "user",
                    fixture.Target, fixture.State, signingPin, digest, isolated: true, CancellationToken.None);
                Check(!Reopen(new string('0', 64)), "a different signed manifest cannot trigger automatic relaunch");
                result.RebootRequired = true;
                Check(!Reopen(package.ReadSignedManifestSha256()), "reboot-required updates do not launch an application prematurely");
            }
            using (var form = NewForm(handoff))
            {
                Pump(form, form.InitializeForTestsAsync());
                Check(form.Controller.Failed && !form.HasControl("setup.next"), "an identical version cannot be replayed as an update");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppController.PreparedReadyVariable, prior);
            if (!waiter.HasExited) { waiter.StandardInput.Close(); waiter.WaitForExit(); }
        }

        AppArguments Options(string archive) => AppArguments.Parse(["--remote-package", "https://example.invalid/update.hinst",
            "--remote-package-size", new FileInfo(archive).Length.ToString(), "--require-signature", "--trust-key", signingPin,
            "--expected-product-id", fixture.Id, "--expected-version", "2.0.0", "--expected-sha256", PackageSafety.HashFile(archive),
            "--target", fixture.Target, "--scope", "user", "--launch", "--wait-pid", waiter.Id.ToString(),
            "--wait-start", waiter.StartTime.ToUniversalTime().Ticks.ToString(), "--prepared-package", archive,
            "--isolated", "--state-root", fixture.State]) with { VerifiedBootstrapProductName = "Synthetic CPU wizard fixture" };

        string BuildProbe(bool license)
        {
            var directory = Path.GetDirectoryName(fixture.Package)!;
            var source = Path.Combine(directory, "source");
            var description = Path.Combine(directory, "manifest.json");
            var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(description), InstallerJson.Options)!;
            manifest.Version = "2.0.0";
            manifest.EntryPoint = "prepared-probe.exe";
            foreach (var suffix in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" })
            {
                var path = Path.ChangeExtension(application, suffix);
                var file = suffix == ".exe" ? manifest.EntryPoint : Path.GetFileName(path);
                if (!File.Exists(Path.Combine(source, file))) File.Copy(path, Path.Combine(source, file));
                manifest.Payload.Add(new() { Source = file, Path = file, Feature = "core" });
            }
            if (license)
            {
                manifest.LicenseFile = "license.txt";
                File.WriteAllText(Path.Combine(source, "license.txt"), "Synthetic updated license for explicit acceptance.");
                manifest.Payload.Add(new() { Source = "license.txt", Path = "license.txt" });
            }
            var package = Path.Combine(directory, license ? "terms.hinst" : "update.hinst");
            File.WriteAllText(package + ".json", JsonSerializer.Serialize(manifest, InstallerJson.Options));
            PackageBuilder.Build(package + ".json", source, package, new() { SigningKeyPath = signingKey });
            return package;
        }
    }
}
