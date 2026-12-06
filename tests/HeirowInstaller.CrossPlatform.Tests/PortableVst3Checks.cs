using System.Security.Cryptography;
using System.Text.Json;
using HeirowInstaller.Core;

internal static class PortableVst3Checks
{
    public static async Task<int> RunAsync(string root, string key)
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
            checks++;
        }
        void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { checks++; return; }
            throw new Exception("Expected " + typeof(T).Name);
        }

        var fixture = Directory.CreateDirectory(Path.Combine(root, "vst3")).FullName;
        var bundle = Directory.CreateDirectory(Path.Combine(fixture, "Fixture.vst3")).FullName;
        var manifestPath = Path.Combine(fixture, "manifest.json");
        var manifest = new PackageManifest { Id = "vst3.fixture", Name = "VST3 fixture", Publisher = "Fixture" };
        manifest.LegalDocuments = LegalFixture.For(manifest.Id);
        var first = Path.Combine(fixture, "first.hinst");
        var second = Path.Combine(fixture, "second.hinst");
        var runtime = InstallerPlatform.RuntimeIdentifier;
        var platform = OperatingSystem.IsWindows() ? "linux" : InstallerPlatform.Current;
        manifest.TargetPlatform = platform;
        manifest.TargetRuntime = OperatingSystem.IsWindows() ? "linux-x64" : runtime;
        var modulePath = manifest.TargetRuntime switch
        {
            "linux-x64" => "Contents/x86_64-linux/Fixture.so",
            "linux-arm64" => "Contents/aarch64-linux/Fixture.so",
            _ => "Contents/MacOS/Fixture"
        };

        string WriteBundleFile(string relative, string content)
        {
            var path = Path.Combine(bundle, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }
        void WriteManifest(string version)
        {
            manifest.Version = version;
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, InstallerJson.Options));
        }

        var buildOptions = new PackageBuildOptions { SigningKeyPath = key };
        var module = WriteBundleFile(modulePath, "fixture native module");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(module, (UnixFileMode)493);
        if (platform == "macos") WriteBundleFile("Contents/Info.plist", "fixture property list");
        WriteBundleFile("Contents/Resources/preset.txt", "original preset");
        WriteManifest("1.0.0");
        Reject<CryptographicException>(() => PackageBuilder.BuildVst3(manifestPath, bundle, first, new()));
        var signedManifest = PackageBuilder.BuildVst3(manifestPath, bundle, first, buildOptions);
        Check(signedManifest.FormatVersion == 4 && signedManifest.EntryPoint == "" &&
            signedManifest.InstallationRoots?.Single() is { KnownFolder: "vst3", RelativeDirectory: "Fixture.vst3" }, "Pack created an invalid VST3 package.");
        using var package = PackageReader.Open(first);
        package.VerifySignature(package.PublisherKeySha256, true);
        Check(package.Manifest.Payload.All(file => file.TargetRoot == "plugin"), "Pack included files outside the bundle root.");
        signedManifest.InstallationRoots![0].RelativeDirectory = "nested/Fixture.vst3";
        Reject<InvalidDataException>(() => PayloadDestinations.ValidateDefinitions(signedManifest));
        signedManifest.InstallationRoots[0].RelativeDirectory = "Fixture.vst3";
        signedManifest.TargetRuntime = null;
        Reject<InvalidDataException>(() => PayloadDestinations.ValidateDefinitions(signedManifest));
        if (OperatingSystem.IsWindows())
        {
            Reject<PlatformNotSupportedException>(() => PackagePlatform.RequireCurrentHost(package.Manifest));
            return checks;
        }

        var home = Directory.CreateDirectory(Path.Combine(fixture, "home")).FullName;
        var oldHome = Environment.GetEnvironmentVariable("HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Check(InstallerPlatform.UserHome == home, "The fixture did not isolate the user home.");
            var pluginDirectory = platform == "macos" ? Path.Combine(home, "Library", "Audio", "Plug-Ins", "VST3") : Path.Combine(home, ".vst3");
            Directory.CreateDirectory(pluginDirectory);
            var sibling = Path.Combine(pluginDirectory, "Other.vst3");
            Directory.CreateDirectory(sibling);
            var installedBundle = Path.Combine(pluginDirectory, "Fixture.vst3");
            var installedModule = Path.Combine(installedBundle, modulePath);
            var options = new InstallOptions
            {
                StateRoot = Path.Combine(fixture, "state"), TargetDirectory = Path.Combine(fixture, "application"),
                InstallerPath = Path.Combine(AppContext.BaseDirectory, "HeirowInstaller.CrossPlatform.Tests"),
                RegisterProduct = false, RequireSignature = true, TrustedPublisherKeySha256 = package.PublisherKeySha256
            };
            var engine = new InstallerEngine();
            await engine.InstallAsync(package, options);
            Check(File.Exists(installedModule) && (int)File.GetUnixFileMode(installedModule) == 493, "Install must place the bundle in the user's VST3 folder with signed modes.");
            File.WriteAllText(installedModule, "damaged");
            await engine.RepairAsync(manifest.Id, options);
            Check(File.ReadAllText(installedModule) == "fixture native module", "Repair must restore the VST3 module.");

            WriteBundleFile("Contents/Resources/preset.txt", "updated preset");
            WriteManifest("2.0.0");
            PackageBuilder.BuildVst3(manifestPath, bundle, second, buildOptions);
            var update = Path.Combine(fixture, "update.hupd");
            await IncrementalUpdateBuilder.BuildAsync(first, second, update, buildOptions);
            using var delta = IncrementalUpdateReader.Open(update);
            var product = InstallerEngine.ListInstalled(options.StateRoot).Single();
            var reconstructed = await delta.ReconstructAsync(product, Path.Combine(fixture, "reconstructed.hinst"));
            using var next = PackageReader.Open(reconstructed);
            await engine.InstallAsync(next, options);
            Check(File.ReadAllText(Path.Combine(installedBundle, "Contents/Resources/preset.txt")) == "updated preset", "The update must write to the original VST3 destination.");
            await engine.UninstallAsync(manifest.Id, options);
            Check(!Directory.Exists(installedBundle) && Directory.Exists(sibling), "Uninstall must remove only its owned bundle.");

            var machinePath = platform == "macos" ? "/Library/Audio/Plug-Ins/VST3" : "/usr/local/lib/vst3";
            Check(PayloadDestinations.Roots(package.Manifest, options.TargetDirectory, "machine", false).Single() ==
                Path.Combine(machinePath, "Fixture.vst3"), "Machine install must resolve the system VST3 folder.");
        }
        finally { Environment.SetEnvironmentVariable("HOME", oldHome); }
        return checks;
    }
}
