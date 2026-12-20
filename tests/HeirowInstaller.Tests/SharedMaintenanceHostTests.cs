using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using HeirowInstaller.BootstrapContract;
using HeirowInstaller.Core;

internal sealed partial class AcceptanceSuite
{
    private async Task DesktopCompanionMaintenance()
    {
        if (!OperatingSystem.IsWindows()) return;
        var area = Area("desktop-companion");
        var options = Options(area, Path.Combine(area, "installed"));
        using var key = RSA.Create(2048);
        var keyPath = Path.Combine(area, "fixture.pem");
        File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        var feed = new UpdateFeed { ProductId = "test.companion", PackageType = "hinst" };
        byte[] bytes = [];
        await using var server = new LoopbackServer(path => path == "/setup.hinst" ? bytes : JsonSerializer.SerializeToUtf8Bytes(feed, InstallerJson.Options));
        feed.InstallerUrl = server.Origin + "setup.hinst";
        string Offer(string version)
        {
            var manifest = Manifest(feed.ProductId, version);
            manifest.FormatVersion = 2;
            manifest.UpdateUrl = server.Origin + "feed.json";
            var path = Build(area, version, manifest, new() { ["version.txt"] = version }, keyPath);
            bytes = File.ReadAllBytes(path);
            feed.Version = version;
            feed.Sha256 = PackageSafety.HashFile(path);
            feed.Size = bytes.Length;
            return path;
        }
        async Task<string> Carrier(string name, RSA signer, string productId)
        {
            var path = Path.Combine(area, name + ".exe");
            var descriptor = JsonSerializer.SerializeToUtf8Bytes(new
            {
                formatVersion = 1, productId, hostKind = "installer", hostEntryPoint = "heirowInstaller.exe",
                publisherKeySha256 = Convert.ToHexString(SHA256.HashData(signer.ExportSubjectPublicKeyInfo())),
                applicationPackage = new { sha256 = feed.Sha256, size = feed.Size }
            });
            await WebBootstrapBindings.WriteAsync(Path.Combine(AppContext.BaseDirectory, "HeirowInstaller.Tests.exe"), descriptor, path, signer);
            return path;
        }
        var first = Offer("1");
        options.InstallerPath = await Carrier("setup", key, feed.ProductId);
        using (var package = PackageReader.Open(first)) await new InstallerEngine().InstallAsync(package, options);
        var prior = InstallerEngine.ListInstalled(options.StateRoot).Single();
        True(prior.UninstallerPath is not null);

        // The shared desktop ships a CLI beside the companion and passes its own
        // bootstrap environment to the child. The CLI must never become the host.
        var shared = Directory.CreateDirectory(Path.Combine(area, "desktop")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(FindUpdaterCli())!))
            if (Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".json" || Path.GetFileName(file).Equals("heirowUpdater.exe", StringComparison.OrdinalIgnoreCase))
                File.Copy(file, Path.Combine(shared, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(shared, "heirowInstaller.Cli.exe"), "unrelated sibling");
        var start = new ProcessStartInfo(Path.Combine(shared, "heirowUpdater.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "update", "--all", "--state-root", options.StateRoot!, "--allow-loopback", "--isolated", "--json",
                "--download-directory", Path.Combine(area, "downloads"), "--status-file", Path.Combine(area, "last-check.json") }
        };
        start.Environment[BootstrapWorkerPromotion.LauncherVariable] = options.InstallerPath;
        async Task Run(bool expectedSuccess)
        {
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            True(child.ExitCode == (expectedSuccess ? 0 : 1), await error + await output);
            using var result = JsonDocument.Parse(await output);
            Equal(expectedSuccess ? "updated" : "error", result.RootElement[0].GetProperty("status").GetString());
            var installed = InstallerEngine.ListInstalled(options.StateRoot).Single();
            Equal("2", installed.Version);
            Equal("2", File.ReadAllText(Path.Combine(installed.InstallDirectory, "version.txt")));
        }
        Offer("2");
        await Run(true);
        var updated = InstallerEngine.ListInstalled(options.StateRoot).Single();
        Equal(prior.UninstallerPath, updated.UninstallerPath);
        Offer("3");
        using var otherKey = RSA.Create(2048);
        foreach (var carrier in new[] { await Carrier("other-app", key, "test.other"), await Carrier("other-key", otherKey, feed.ProductId) })
        {
            updated.UninstallerPath = SharedInstallerHost.Provision(carrier, "user", options.StateRoot!, isolated: true);
            File.WriteAllText(updated.ReceiptPath, JsonSerializer.Serialize(updated, InstallerJson.Options));
            await Run(false);
        }
        updated.UninstallerPath = prior.UninstallerPath;
        File.WriteAllText(updated.ReceiptPath, JsonSerializer.Serialize(updated, InstallerJson.Options));
        File.AppendAllText(updated.UninstallerPath!, "changed host");
        await Run(false);
    }

    private async Task SharedMaintenanceHosts()
    {
        var area = Area("shared-maintenance-hosts"); var state = Path.Combine(area, "state");
        True(SharedInstallerHost.Provision(FindUpdaterCli(), "user", state, isolated: true) is null);
        True(!Directory.Exists(SharedInstallerHost.Root("user", state, isolated: true)));
        True(SharedInstallerHost.Root("user", state, false) != SharedInstallerHost.Root("machine", state, false));
        var productionPoolExisted = Directory.Exists(SharedInstallerHost.Root("user", state, false));
        await Throws<InvalidDataException>(() => Task.Run(() => SharedInstallerHost.Provision(FindUpdaterCli(), "user", state, isolated: false)));
        Equal(productionPoolExisted, Directory.Exists(SharedInstallerHost.Root("user", state, false)));
        var runtime = Environment.GetEnvironmentVariable("HEIROWINSTALLER_TEST_EMBEDDED_GUI_RUNTIME");
        if (string.IsNullOrEmpty(runtime)) return; // Release acceptance supplies the actual immutable self-contained GUI build.
        runtime = Path.GetFullPath(runtime); StandaloneRuntimeInspector.RequireEmbeddedRuntime(runtime);
        var hash = PackageSafety.HashFile(runtime); var length = new FileInfo(runtime).Length;
        using var key = RSA.Create(2048); var keyPath = Path.Combine(area, "fixture.pem"); File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
        var one = Manifest("test.maintenance-one", "1"); one.Payload = [new() { Path = "one.txt" }];
        var two = Manifest("test.maintenance-two", "1"); two.Payload = [new() { Path = "two.txt" }];
        var packageOne = Build(area, "one", one, new() { ["one.txt"] = "first application payload must stay out of the pool" }, keyPath);
        var packageTwo = Build(area, "two", two, new() { ["two.txt"] = "different application payload must stay out of the pool" }, keyPath);
        var bundleOne = Path.Combine(area, "Setup-one.exe"); var bundleTwo = Path.Combine(area, "Setup-two.exe");
        BundleBuilder.Build(runtime, packageOne, bundleOne); BundleBuilder.Build(runtime, packageTwo, bundleTwo);
        var pooledOne = SharedInstallerHost.Provision(bundleOne, "user", state, true)!;
        var pooledTwo = SharedInstallerHost.Provision(bundleTwo, "user", state, true)!;
        Equal(pooledOne, pooledTwo); Equal(length, new FileInfo(pooledOne).Length); Equal(hash, PackageSafety.HashFile(pooledOne));
        Equal(1, Directory.EnumerateFiles(SharedInstallerHost.Root("user", state, true), "heirowInstaller.exe", SearchOption.AllDirectories).Count());
        True(!BundleBuilder.HasEmbeddedPackage(pooledOne)); Equal(pooledOne, SharedInstallerHost.Validate(pooledOne, "user", state, true));
        File.AppendAllText(pooledOne, "tampering");
        await Throws<CryptographicException>(() => Task.Run(() => SharedInstallerHost.Validate(pooledOne, "user", state, true)));
        File.Copy(runtime, pooledOne, overwrite: true); Equal(hash, PackageSafety.HashFile(pooledOne));
        await Throws<InvalidDataException>(() => Task.Run(() => SharedInstallerHost.Validate(bundleOne, "user", state, true)));
        Equal(hash, PackageSafety.HashFile(runtime)); // The frozen GUI input is read-only throughout.
    }
}
