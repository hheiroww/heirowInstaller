using System.Diagnostics;
using System.Text.Json;
using HeirowInstaller.Core;

internal static partial class Program
{
    // A fixture apphost holds its real Windows image lock until the last simulated
    // client detaches. No connection to the interactive desktop or diagnostics pipe.
    static async Task ObserverChecks()
    {
        const string image = "ProjectZ.Diagnostics.exe", second = "other/" + image, external = "plugin/" + image;
        var fixture = Build("observers", includeLicense: false);
        var directory = Path.GetDirectoryName(fixture.Package)!;
        var source = Path.Combine(directory, "source");
        var application = Path.ChangeExtension(typeof(Program).Assembly.Location, ".exe");
        var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(Path.Combine(directory, "manifest.json")), InstallerJson.Options)!;
        using var listener = Listen();
        manifest.UpdateUrl = new Uri(Endpoint(listener), "update.json").AbsoluteUri;
        Directory.CreateDirectory(Path.Combine(source, "other"));
        Directory.CreateDirectory(Path.Combine(source, "plugin"));
        var componentRoot = new InstallationRootDefinition { Id = "plugin", KnownFolder = "userCommonFiles", RelativeDirectory = "VST3/Fixture" };
        manifest.InstallationRoots = [componentRoot];
        foreach (var name in new[] { external, "plugin/bridge.vst3" })
        {
            File.Copy(application, Path.Combine(source, name));
            manifest.Payload.Add(new() { Source = name, Path = name, TargetRoot = "plugin", Feature = "docs" });
        }
        foreach (var name in new[] { image, second, "another.dll" })
        {
            File.Copy(application, Path.Combine(source, name));
            manifest.Payload.Add(new() { Source = name, Path = name, Feature = "core" });
        }
        string Release(string version)
        {
            manifest.Version = version;
            File.WriteAllText(Path.Combine(source, "app.txt"), version);
            var package = Path.Combine(directory, version + ".hinst");
            File.WriteAllText(package + ".json", JsonSerializer.Serialize(manifest, InstallerJson.Options));
            PackageBuilder.Build(package + ".json", source, package, new() { SigningKeyPath = signingKey });
            return package;
        }
        var original = Release("1.0.0");
        var sparse = Release("2.0.0");
        var full = Release("3.0.0");
        componentRoot.RelativeDirectory = "VST3/Moved";
        var moved = Release("3.1.0");
        componentRoot.RelativeDirectory = "VST3/Fixture";
        componentRoot.KnownFolder = "commonFiles64";
        var remapped = Release("3.1.1");
        componentRoot.KnownFolder = "userCommonFiles";
        File.AppendAllText(Path.Combine(source, external), "changed component image");
        var componentChanged = Release("3.2.0");
        File.Copy(application, Path.Combine(source, external), overwrite: true);
        File.AppendAllText(Path.Combine(source, second), "changed secondary image");
        var mixed = Release("4.0.0");
        File.AppendAllText(Path.Combine(source, image), "changed primary image");
        var changed = Release("5.0.0");
        var incremental = Path.Combine(directory, "update.hupd");
        IncrementalUpdateBuilder.Build(original, sparse, incremental, new() { SigningKeyPath = signingKey });
        InstallSparseFixture(fixture, original);
        var path = Path.Combine(fixture.Target, image);
        InstalledProduct Installed() => InstallerEngine.ListInstalled(fixture.State).Single();
        var old = Installed();
        var componentPath = PayloadDestinations.ResolveInstalled(old, old.Files.Single(file => file.Path == external));
        var componentDirectory = Path.GetDirectoryName(componentPath)!;
        foreach (var folder in new[] { fixture.Target, Path.Combine(fixture.Target, "other"), componentDirectory })
            foreach (var suffix in new[] { ".dll", ".runtimeconfig.json", ".deps.json" })
            {
                var file = Path.ChangeExtension(application, suffix);
                File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            }
        InstallOptions Options() => new()
        {
            TargetDirectory = fixture.Target, StateRoot = fixture.State, Scope = "user", Isolated = true,
            TrustedPublisherKeySha256 = signingPin, RequireSignature = true, RegisterProduct = false
        };
        using var prior = PackageReader.Open(original);
        var target = RunningApplicationTarget.FromManifest(prior.Manifest, fixture.Target, "update", ["core", "docs"], "user", true);
        using var next = PackageReader.Open(sparse);
        var guard = UpdateProcessGuard.ForPackage(old, next, old.Features);
        async Task Blocked(UpdateProcessGuard policy, RunningApplicationTarget scope, int pid, string reason)
        {
            RunningApplicationsRequest? request = null;
            try
            {
                await policy.EnsureClosedAsync(scope, (list, _) =>
                {
                    request = list;
                    return Task.FromResult(RunningApplicationsChoice.Cancel);
                }, default);
            }
            catch (OperationCanceledException) when (request is not null) { }
            Check(request?.Applications is [var app] && app.ProcessId == pid && !app.CanForceClose && !app.CanRequestClose, reason);
        }
        var stamp = File.GetLastWriteTimeUtc(path);
        using (var observer = new ObserverFixture(path))
        {
            var locks = await RunningApplications.InspectAsync(target);
            Check(locks.Any(app => app.ProcessId == observer.Child.Id && app.ExecutablePath == path && app.Kind == "manual"),
                "Windows identifies the hidden observer's mapped image as a real lock");
            using (var linked = new ObserverFixture(Path.Combine(fixture.Target, second)))
            using (var update = PackageReader.Open(mixed))
                await Blocked(UpdateProcessGuard.ForPackage(old, update, old.Features), target, linked.Child.Id,
                    "a second observer path with changed bytes remains guarded independently");
            using (var linked = new ObserverFixture(path, Path.Combine(fixture.Target, "another.dll")))
            {
                await Blocked(guard, target, linked.Child.Id, "another application resource locked by an unchanged observer still blocks update");
                var selected = UpdateProcessGuard.ForPackage(old, next, old.Features, ["app.txt"]);
                Check((await selected.InspectAsync(target, default)).Count == 0,
                    "an unchanged verified DLL can remain open during a sparse update");
                await Blocked(UpdateProcessGuard.ForPackage(old, next, old.Features, ["another.dll"]), target, linked.Child.Id,
                    "a requested DLL stays guarded even when both manifests agree");
                prior.Manifest.AffectedResources.Add(new() { Path = "{app}/another.dll" });
                var explicitTarget = RunningApplicationTarget.FromManifest(prior.Manifest, fixture.Target, "update", ["core", "docs"], "user", true);
                await Blocked(selected, explicitTarget, linked.Child.Id, "explicitly affected libraries cannot be filtered");
            }
            await Blocked(guard, target.WithWaitOnlyExecutables([path]), observer.Child.Id, "an explicit host wait survives observer filtering");
            using (var other = PackageReader.Open(original))
            {
                other.Manifest.Id = "different.application";
                var unrelated = RunningApplicationTarget.FromManifest(other.Manifest, fixture.Target, "update", ["core"], "user", true);
                await Blocked(guard, unrelated, observer.Child.Id, "a signed exception cannot be reused on behalf of another product");
            }
            await Blocked(UpdateProcessGuard.ForPackage(old, next, old.Features, [image]), target, observer.Child.Id,
                "a sparse replacement is never filtered");
            var unowned = Installed();
            unowned.Files.RemoveAll(file => file.Path == image);
            await Blocked(UpdateProcessGuard.ForPackage(unowned, next, old.Features), target, observer.Child.Id,
                "an executable outside the receipt remains guarded");
            var componentStamp = File.GetLastWriteTimeUtc(componentPath);
            using var component = new ObserverFixture(componentPath);
            async Task ComponentBlocked(UpdateProcessGuard policy, string reason)
            {
                var inspected = await policy.InspectAsync(target, default);
                Check(inspected is [var app] && app.ProcessId == component.Child.Id && app.ExecutablePath == componentPath &&
                    !app.CanRequestClose && !app.CanForceClose, reason);
            }
            Check((await RunningApplications.InspectAsync(target)).Any(app => app.ProcessId == component.Child.Id),
                "Restart Manager sees the real component image lock");
            Check((await guard.InspectAsync(target, default)).Count == 0, "preflight retains both verified images without prompts");
            using (var alternative = PackageReader.Open(moved))
                await ComponentBlocked(UpdateProcessGuard.ForPackage(old, alternative, old.Features), "a moved component root remains guarded");
            using (var alternative = PackageReader.Open(remapped))
                await ComponentBlocked(UpdateProcessGuard.ForPackage(old, alternative, old.Features), "a changed known folder remains guarded even when isolation resolves to the same location");
            using (var alternative = PackageReader.Open(componentChanged))
                await ComponentBlocked(UpdateProcessGuard.ForPackage(old, alternative, old.Features), "changed component bytes remain guarded");
            var mismatched = Installed();
            mismatched.Files.Single(file => file.Path == external).TargetRoot = null;
            await ComponentBlocked(UpdateProcessGuard.ForPackage(mismatched, next, old.Features), "component receipt ownership must match");
            await ComponentBlocked(UpdateProcessGuard.ForPackage(old, next, ["core"]), "a deselected component remains guarded");
            await ComponentBlocked(UpdateProcessGuard.ForPackage(old, next, old.Features, [external]), "a requested component replacement remains guarded");
            using (var host = new ObserverFixture(componentPath, Path.Combine(componentDirectory, "bridge.vst3")))
                await Blocked(guard, target, host.Child.Id, "another plugin resource held by a retained component observer remains guarded");
            using (var delta = IncrementalUpdateReader.Open(incremental))
                await UpdateProcessGuard.ForIncremental(old, delta).EnsureClosedAsync(target, null, default);
            using var service = new SparseWebSetupService(listener, original, sparse);
            using var client = new FileUpdateClient(allowLoopback: true);
            var options = Options();
            using var stage = await client.PrepareAsync(new()
            {
                ProductId = old.Id, Version = "2.0.0", PackageType = "hfiles", ManifestUrl = service.Url("2.0.0/manifest.json"),
                FilesUrl = service.Url("2.0.0/files.zip"), TargetManifestSha256 = service.ManifestSha256
            }, old, Path.Combine(directory, "stage"), options);
            using (var linked = new ObserverFixture(path, Path.Combine(fixture.Target, "another.dll")))
            {
                await new InstallerEngine().ApplyPreparedFileUpdateAsync(stage, options, runningApplications: target);
                Check(!linked.Child.HasExited, "sparse replacement preserves a process holding an unchanged library");
            }
            Check(Installed().Version == "2.0.0" && !observer.Child.HasExited && service.SelectedPaths.SequenceEqual(["app.txt"]) &&
                File.GetLastWriteTimeUtc(path) == stamp, "signed sparse update and its companion guard preserve a shared observer");
            InstallSparseFixture(fixture, full);
            Check(Installed().Version == "3.0.0" && !observer.Child.HasExited && File.GetLastWriteTimeUtc(path) == stamp,
                "signed full update preserves the same active observer and timestamp");
            Check(!component.Child.HasExited && File.GetLastWriteTimeUtc(componentPath) == componentStamp,
                "sparse and full transactions leave the verified component image mapped in place");
            using var replacement = PackageReader.Open(changed);
            var cancelled = Options();
            cancelled.RunningApplicationsPrompt = (request, _) =>
            {
                Check(request.Applications is [var app] && app.ProcessId == observer.Child.Id && !app.CanForceClose && !app.CanRequestClose,
                    "a changed shared observer requires manual closure");
                return Task.FromResult(RunningApplicationsChoice.Cancel);
            };
            Throws<OperationCanceledException>(() => new InstallerEngine().InstallAsync(replacement, cancelled).GetAwaiter().GetResult());
            Check(Installed().Version == "3.0.0" && !observer.Child.HasExited, "cancel preserves the running observer and installed receipt");
            observer.Child.StandardInput.WriteLine("detach");
            await new InstallerEngine().InstallAsync(replacement, Options());
            Check(Installed().Version == "5.0.0" && observer.Child.HasExited && observer.Child.ExitCode == 0,
                "the last client can detach during the grace interval without a close dialog");
        }
        using var reopened = new ObserverFixture(path);
        Check(!reopened.Child.HasExited && PackageSafety.HashFile(path) == PackageSafety.HashFile(Path.Combine(source, image)),
            "a new client can start the verified replacement observer");
        await Blocked(guard, target, reopened.Child.Id, "a prior guard rechecks on-disk bytes and cannot exclude a different image");
    }

    sealed class ObserverFixture : IDisposable
    {
        public Process Child { get; }
        internal ObserverFixture(string executable, string lockPath = "-")
        {
            Child = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { "--observer-waiter", lockPath }
            })!;
            try
            {
                if (Child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult() != "ready")
                    throw new InvalidOperationException("Observer fixture failed to start.");
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            using (Child)
            {
                Child.StandardInput.Close();
                if (!Child.WaitForExit(15000)) throw new TimeoutException("Observer fixture did not exit on detach.");
            }
        }
    }
}
