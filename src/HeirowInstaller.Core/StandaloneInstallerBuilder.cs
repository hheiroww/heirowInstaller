using System.Diagnostics;
using System.Text.Json;

namespace HeirowInstaller.Core;

public sealed class StandaloneBuildOptions
{
    public string? SourceDirectory { get; set; }
    /// <summary>Optional .NET application project to publish with its runtime before packaging.</summary>
    public string? ApplicationProjectPath { get; set; }
    public string? LauncherPath { get; set; }
    public string? SigningKeyPath { get; set; }
    public string? UpdateCompanionExecutablePath { get; set; }
    public bool? UpdaterDefaultSelected { get; set; }
    public string DotNetExecutable { get; set; } = "dotnet";
    public string Configuration { get; set; } = "Release";
    public string Runtime { get; set; } = InstallerPlatform.RuntimeIdentifier;
    public string? Framework { get; set; }
    public PackageLegalDocuments? LegalDocuments { get; set; }
    public WindowsCodeSigningOptions? WindowsCodeSigning { get; set; }
    public string? MacOSSigningIdentity { get; set; }
}

public sealed class StandaloneBuildResult
{
    public string OutputPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string LauncherSha256 { get; set; } = "";
    public bool ApplicationRuntimePublished { get; set; }
    public PackageManifest Manifest { get; set; } = new();
    public WindowsCodeSigningResult? WindowsSignature { get; set; }
}

/// <summary>Builds a managed setup from a self-contained launcher and complete application payload.</summary>
public static class StandaloneInstallerBuilder
{
    public static string SetupExtension(string runtime) => PackagePlatform.PlatformForRuntime(runtime) switch
    {
        "windows" => ".exe",
        "linux" => ".run",
        "macos" => ".app.tar",
        _ => throw new ArgumentException("Select a supported target runtime.", nameof(runtime))
    };

    public static async Task BundlePortableAsync(string launcher, string package, string output,
        string? macOSSigningIdentity = null, CancellationToken cancellationToken = default)
    {
        launcher = Path.GetFullPath(launcher);
        package = Path.GetFullPath(package);
        output = Path.GetFullPath(output);
        if (output.Equals(launcher, InstallerPlatform.PathComparison) || output.Equals(package, InstallerPlatform.PathComparison))
            throw new ArgumentException("Setup output must differ from the launcher and input package.");
        using var reader = PackageReader.Open(package);
        var manifest = reader.Manifest;
        if (manifest.TargetRuntime is not { } runtime || manifest.TargetPlatform is not ("linux" or "macos"))
            throw new InvalidDataException("A portable setup requires a Linux or macOS package with an exact targetRuntime.");
        RequirePortableOutput(output, runtime, macOSSigningIdentity);
        RequireLauncher(launcher, runtime);
        LegalDocumentRules.RequireForCreation(manifest);
        await reader.VerifyAsync(cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        BuildCarrier(launcher, package, output, manifest, macOSSigningIdentity);
    }

    public static async Task<StandaloneBuildResult> BuildAsync(string manifestPath, string outputPath, StandaloneBuildOptions options,
        IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        manifestPath = Path.GetFullPath(manifestPath); outputPath = Path.GetFullPath(outputPath);
        if (!PackagePlatform.SupportedRuntimes.Contains(options.Runtime)) throw new ArgumentException("Select a supported --runtime.");
        var platform = PackagePlatform.PlatformForRuntime(options.Runtime);
        if (platform == "windows" && !outputPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Windows standalone installer output must end in .exe.");
        if (platform != "windows" && options.WindowsCodeSigning is { Provider: not "none" }) throw new ArgumentException("Windows signing applies only to Windows installers.");
        if (platform != "windows" || options.MacOSSigningIdentity is not null)
            RequirePortableOutput(outputPath, options.Runtime, options.MacOSSigningIdentity);
        var windowsSigningAvailability = options.WindowsCodeSigning is { Provider: not "none" } signingOptions
            ? WindowsCodeSigner.CheckAvailability(signingOptions) : null;
        if ((options.SourceDirectory is null) == (options.ApplicationProjectPath is null)) throw new ArgumentException("Select either a complete source directory or an application project to publish.");
        var launcher = Path.GetFullPath(options.LauncherPath ?? FindLauncher(options.Runtime)
            ?? throw new FileNotFoundException($"A published self-contained heirowInstaller launcher for {options.Runtime} is required. Select a launcher or pass --launcher."));
        if (outputPath.Equals(launcher, StringComparison.OrdinalIgnoreCase) || outputPath.Equals(manifestPath, StringComparison.OrdinalIgnoreCase) ||
            (options.SigningKeyPath is { } key && outputPath.Equals(Path.GetFullPath(key), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Installer output must differ from the launcher, manifest, and signing key.");
        var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(manifestPath), InstallerJson.Options) ?? throw new InvalidDataException("Application manifest is empty.");
        if (PackagePlatform.Normalize(manifest.TargetPlatform) != platform) throw new InvalidDataException("The selected runtime must match the manifest targetPlatform.");
        if (manifest.TargetRuntime is { } declaredRuntime && declaredRuntime != options.Runtime) throw new InvalidDataException("The selected runtime differs from targetRuntime.");
        if (platform != "windows" || manifest.TargetRuntime is not null)
        {
            manifest.TargetRuntime = options.Runtime;
            manifest.FormatVersion = Math.Max(manifest.FormatVersion, 4);
        }
        RequireLauncher(launcher, options.Runtime);
        manifest.LegalDocuments = LegalDocumentRules.PrepareForCreation(manifest.Id, options.LegalDocuments is { } suppliedLegal
            ? new() { PrivacyPolicy = suppliedLegal.PrivacyPolicy ?? manifest.LegalDocuments?.PrivacyPolicy,
                TermsAndConditions = suppliedLegal.TermsAndConditions ?? manifest.LegalDocuments?.TermsAndConditions }
            : manifest.LegalDocuments);
        PackageSafety.EnsureNoReparsePoints(outputPath);
        var work = Path.Combine(Path.GetTempPath(), "heirowInstaller-build-" + Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(work, "payload"); Directory.CreateDirectory(payload);
        string? stagedOutput = null;
        try
        {
            if (options.ApplicationProjectPath is { } project)
            {
                if (!PackagePlatform.SupportedRuntimes.Contains(options.Runtime)) throw new ArgumentException("Unsupported application runtime.");
                await PublishApplicationAsync(Path.GetFullPath(project), payload, options, progress, cancellationToken);
                if (options.SigningKeyPath is { } publishedKey)
                {
                    var keyInfo = new FileInfo(Path.GetFullPath(publishedKey)); var keyHash = PackageSafety.HashFile(keyInfo.FullName);
                    if (EnumerateFiles(payload).Any(file => new FileInfo(file).Length == keyInfo.Length && PackageSafety.HashEquals(PackageSafety.HashFile(file), keyHash)))
                        throw new InvalidDataException("Application publication copied the known signing key into its payload. Remove that publish item before building the installer.");
                }
            }
            else
            {
                var source = Path.GetFullPath(options.SourceDirectory!); PackageSafety.EnsureNoReparsePoints(source);
                var injectedPath = manifest.UpdateCompanion?.ExecutablePath ?? "heirowUpdater" + (platform == "windows" ? ".exe" : "");
                var injectedDeclaration = manifest.Payload.FirstOrDefault(x => x.Path.Equals(injectedPath, StringComparison.OrdinalIgnoreCase));
                var injectedSource = injectedDeclaration is null ? injectedPath : injectedDeclaration.Source.Length > 0 ? injectedDeclaration.Source : injectedDeclaration.Path;
                var files = manifest.Payload.Count == 0 ? EnumerateFiles(source).Select(path => Path.GetRelativePath(source, path)).ToList()
                    : manifest.Payload.Select(x => x.Source.Length > 0 ? x.Source : x.Path).ToList();
                foreach (var relative in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (options.UpdateCompanionExecutablePath is not null && PackageSafety.NormalizeRelativePath(relative).Equals(PackageSafety.NormalizeRelativePath(injectedSource), StringComparison.OrdinalIgnoreCase)) continue;
                    var input = PackageSafety.UnderRoot(source, relative);
                    if (input.Equals(manifestPath, StringComparison.OrdinalIgnoreCase) || input.Equals(outputPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (options.SigningKeyPath is { } signingKey && input.Equals(Path.GetFullPath(signingKey), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The signing key cannot be included as application payload.");
                    var destination = PackageSafety.UnderRoot(payload, relative); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    File.Copy(input, destination, overwrite: true);
                }
            }
            if (options.UpdateCompanionExecutablePath is { } updater)
            {
                updater = Path.GetFullPath(updater); StandaloneRuntimeInspector.RequireEmbeddedRuntime(updater);
                manifest.UpdateCompanion ??= new() { ExecutablePath = "heirowUpdater" + (platform == "windows" ? ".exe" : "") };
                StandaloneRuntimeInspector.RequireTarget(updater, options.Runtime);
                var feature = manifest.Features.FirstOrDefault(x => x.Id.Equals(manifest.UpdateCompanion.Feature, StringComparison.OrdinalIgnoreCase));
                if (feature is null)
                {
                    feature = new() { Id = manifest.UpdateCompanion.Feature, Name = "Application updates", Description = "Check for updates after this application exits.", Default = options.UpdaterDefaultSelected ?? false };
                    manifest.Features.Add(feature);
                }
                else if (options.UpdaterDefaultSelected is { } defaultSelected) feature.Default = defaultSelected;
                if (manifest.Payload.Count == 0)
                    manifest.Payload = EnumerateFiles(payload).Select(path => { var relative = Path.GetRelativePath(payload, path).Replace('\\', '/'); return new PayloadFile { Source = relative, Path = relative }; }).ToList();
                var destination = PackageSafety.UnderRoot(payload, manifest.UpdateCompanion.ExecutablePath); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(updater, destination, overwrite: true);
                var declared = manifest.Payload.FirstOrDefault(x => x.Path.Equals(manifest.UpdateCompanion.ExecutablePath, StringComparison.OrdinalIgnoreCase));
                if (declared is null) manifest.Payload.Add(new() { Source = manifest.UpdateCompanion.ExecutablePath, Path = manifest.UpdateCompanion.ExecutablePath, Feature = manifest.UpdateCompanion.Feature });
                else { declared.Source = manifest.UpdateCompanion.ExecutablePath; declared.Feature = manifest.UpdateCompanion.Feature; }
            }
            if (manifest.UpdateCompanion is not null && options.SigningKeyPath is null)
                throw new InvalidDataException("Building an app-local update companion requires --sign-key so generated configurations pin the publisher identity.");
            var stagedManifest = Path.Combine(work, "manifest.json"); File.WriteAllText(stagedManifest, JsonSerializer.Serialize(manifest, InstallerJson.Options));
            cancellationToken.ThrowIfCancellationRequested();
            var package = Path.Combine(work, "application.hinst");
            var built = PackageBuilder.Build(stagedManifest, payload, package, new() { SigningKeyPath = options.SigningKeyPath });
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            stagedOutput = Path.Combine(Path.GetDirectoryName(outputPath)!, "." + Path.GetFileNameWithoutExtension(outputPath) + "." + Guid.NewGuid().ToString("N") + ".building" + SetupExtension(options.Runtime));
            BuildCarrier(launcher, package, stagedOutput, built, options.MacOSSigningIdentity);
            WindowsCodeSigningResult? windowsSignature = null;
            if (options.WindowsCodeSigning is { } signing && windowsSigningAvailability is not null)
                windowsSignature = await WindowsCodeSigner.SignAsync(stagedOutput, signing, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            PackageSafety.EnsureNoReparsePoints(outputPath);
            File.Move(stagedOutput, outputPath, overwrite: true);
            progress?.Report(new("complete", "Standalone application installer built", 1, 1));
            return new() { OutputPath = outputPath, Sha256 = PackageSafety.HashFile(outputPath), Size = new FileInfo(outputPath).Length,
                LauncherSha256 = PackageSafety.HashFile(launcher), ApplicationRuntimePublished = options.ApplicationProjectPath is not null, Manifest = built, WindowsSignature = windowsSignature };
        }
        finally { if (stagedOutput is not null && File.Exists(stagedOutput)) File.Delete(stagedOutput); if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
    }

    private static void RequirePortableOutput(string output, string runtime, string? signingIdentity)
    {
        if (!output.EndsWith(SetupExtension(runtime), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Setup output for {runtime} must end in {SetupExtension(runtime)}.");
        if (signingIdentity is null) return;
        if (PackagePlatform.PlatformForRuntime(runtime) != "macos" || !OperatingSystem.IsMacOS())
            throw new ArgumentException("Signing a macOS app with an Apple identity requires a macOS build host and target.");
        if (string.IsNullOrWhiteSpace(signingIdentity))
            throw new ArgumentException("The macOS signing identity cannot be empty.");
    }

    private static void RequireLauncher(string launcher, string runtime)
    {
        StandaloneRuntimeInspector.RequireEmbeddedRuntime(launcher);
        StandaloneRuntimeInspector.RequireTarget(launcher, runtime);
        if (PackageReader.HasEmbeddedPackage(launcher))
            throw new InvalidDataException("Select a clean published launcher without an embedded application.");
    }

    private static void BuildCarrier(string launcher, string package, string output, PackageManifest manifest, string? macOSSigningIdentity)
    {
        if (manifest.TargetPlatform == "macos")
            MacSetupArchive.Build(launcher, package, output, manifest.Name, manifest.Id, manifest.Version, macOSSigningIdentity);
        else
            BundleBuilder.Build(launcher, package, output);
    }

    private static string? FindLauncher(string runtime)
    {
        var process = System.Environment.ProcessPath;
        var name = "heirowInstaller" + (PackagePlatform.PlatformForRuntime(runtime) == "windows" ? ".exe" : "");
        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "launchers", runtime, name) };
        if (process is not null && !Path.GetFileNameWithoutExtension(process).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var directory = Path.GetDirectoryName(process)!;
            candidates.Add(Path.Combine(directory, "launchers", runtime, name));
            if (runtime == InstallerPlatform.RuntimeIdentifier) candidates.Add(Path.Combine(directory, name));
        }
        if (runtime == InstallerPlatform.RuntimeIdentifier) candidates.Add(Path.Combine(AppContext.BaseDirectory, name));
        return candidates.FirstOrDefault(File.Exists);
    }
    private static IEnumerable<string> EnumerateFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Application source cannot contain reparse points.");
            if (Directory.Exists(path)) { foreach (var child in EnumerateFiles(path)) yield return child; }
            else yield return path;
        }
    }
    private static async Task PublishApplicationAsync(string project, string output, StandaloneBuildOptions options, IProgress<InstallProgress>? progress, CancellationToken token)
    {
        if (!File.Exists(project) || Path.GetExtension(project).ToLowerInvariant() is not (".csproj" or ".vbproj" or ".fsproj"))
            throw new ArgumentException("Application publication requires a .NET application project.");
        var start = new ProcessStartInfo(options.DotNetExecutable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(project)! };
        foreach (var argument in new[] { "publish", project, "--configuration", options.Configuration, "--runtime", options.Runtime, "--self-contained", "true", "--output", output,
            "-m:1", "-nr:false", "-p:UseSharedCompilation=false", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:IncludeAllContentForSelfExtract=true", "-p:EnableCompressionInSingleFile=true", "-p:CopyOutputSymbolsToPublishDirectory=false" }) start.ArgumentList.Add(argument);
        if (options.Framework is not null) { start.ArgumentList.Add("--framework"); start.ArgumentList.Add(options.Framework); }
        async Task Drain(StreamReader reader) { while (await reader.ReadLineAsync(token) is { } line) progress?.Report(new("publish-application", line, 0, 0)); }
        using var process = Process.Start(start) ?? throw new IOException("The application publisher did not start.");
        var stdout = Drain(process.StandardOutput); var stderr = Drain(process.StandardError);
        try { await process.WaitForExitAsync(token); await Task.WhenAll(stdout, stderr); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            try { await Task.WhenAll(stdout, stderr); } catch (OperationCanceledException) { }
            throw;
        }
        if (process.ExitCode != 0) throw new IOException("Application self-contained publication failed with exit code " + process.ExitCode + ".");
    }
}
