using System.Diagnostics;
using System.Text.Json;
using HeirowInstaller.Core;
using HeirowInstaller.Publishing;
using HeirowUpdater.SocketJack;

return await InstallerCli.RunAsync(args);

internal static class InstallerCli
{
    private static readonly string Help = """
heirowInstaller — cross-platform installation and publishing

  pack <manifest.json> --source <directory> --output <package.hinst> [--sign-key <private.pem>]
  pack-vst3 <manifest.json> --source <bundle.vst3> --output <package.hinst> --sign-key <private.pem>
  bundle <package.hinst> --launcher <self-contained-launcher> --output <setup.exe|setup.run|setup.app.tar>
  bind-bootstrap <descriptor.json> --launcher <generic-native.exe> --output <setup.exe> --sign-key <pem>
  inspect-bootstrap <setup.exe> [--trust-key <sha256>]
  inspect-execution-level <windows.exe>
  build <manifest.json> --source <directory>|--project <application.csproj> --output <setup.exe|setup.run|setup.app.tar>
    [--runtime <rid>] [--launcher <self-contained-launcher>] [--updater <self-contained-updater>] [--sign-key <pem>]
  sign <setup.exe|application.dll|package.msi> [Windows signing options]
  signing-check [Windows signing options]
  verify-windows-signature <file.exe|file.dll|file.msi>
  compile <source.wxs|project.wixproj> --output <package.msi|module.msm|patch.msp|bundle.exe>
    [--wix <wix.exe>] [--msbuild <MSBuild.exe>] [--extension <id-or-dll>] [--compiler-arg <argument>]
  inspect <package.hinst|setup.exe|setup.run|setup.app.tar>
  build-update <new-signed-package> --base <old-signed-package> --output <update.hupd> --sign-key <pem>
  inspect-update|verify-update <update.hupd> [--trust-key <sha256>]
  verify <package> [--trust-key <public-key-sha256>] [--require-signature]
  extract <package> --output <directory>
  plan|install <package> [--target <directory>] [--features core,tools] [--scope user|machine]
  repair|uninstall <product-id> [--scope user|machine]
  list [--state-root <directory>]
  check-update|update <product-id> [--feed <https-url>]
  import-msi <original.msi> --output <package.hinst> [--id <id>] [--name <name>] [--version <version>] [--publisher <name>]
  import-exe <original.exe> --id <id> --name <name> --version <version> --publisher <publisher> --install-args <json-array> --output <package.hinst>
  publish <package.hinst> [--publisher <https-origin>] [--token-env <name>|--cookie-env <name>|--github-oidc] [--wait-for-activation] [--resume-upload <id>] [--sealed-delivery|--protected-preparation]
  attach-bootstrap <web-setup.exe> --id <product-id> --version <version> [--publisher <https-origin>] --token-env <name>
  attach-beta-application <application.hinst> --version <version> [--publisher <https-origin>] --token-env <name>
  publisher-status|catalog [--publisher <https-origin>]
  publisher-legal <product-id> [--publisher <https-origin>] [--token-env <name>]
  publisher-legal-save <product-id> --legal-documents <json> [--token-env <name>]

New installers require legalDocuments.privacyPolicy and .termsAndConditions, including both texts.
Creation options: --legal-documents <json>, --privacy-policy-file <utf8.txt|md>,
  --terms-and-conditions-file <utf8.txt|md>, --privacy-policy-url <https-url>,
  --terms-and-conditions-url <https-url>, --autofill-legal (saved publisher draft).
Files are optional: authoring JSON and the desktop/publisher editors also accept typed or pasted text.

Windows signing for build, bundle, and sign (separate from --sign-key):
  --windows-signing certificate --certificate-thumbprint <sha1> [--machine-certificate-store]
  --windows-signing microsoft --artifact-endpoint <https-url> --artifact-account <name> --artifact-profile <name>
  Optional: --signtool <signtool.exe>, --artifact-signing-dlib <Azure.CodeSigning.Dlib.dll>,
    --timestamp-url <url>. Tools are discovered automatically when installed.
Microsoft signing uses your existing Azure login or environment credentials; setup and service fees apply.
signing-check checks settings and local prerequisites without sending a signing request.
On macOS, use --macos-signing-identity <Developer ID Application identity> with build or bundle to sign the .app.

Maintenance options: --silent, --no-launch, --launch, --log <path>, --state-root <directory>,
  --allow-downgrade, --no-register, --trust-key <sha256>, --require-signature.
Validation options: --isolated (no OS integrations or external installers), --allow-loopback.
MSI compatibility retains original MSI tables and custom actions. Native authoring supports
  files, features, shortcuts, registry, environment, services, prerequisites, and explicit modules.
All machine-scope work requires an elevated process. Commands return 0 on success, 1 on failure,
  2 for invalid arguments, 130 for cancellation, and 3010 when a reboot is required.
""";

    public static async Task<int> RunAsync(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        try
        {
            var parsed = new Arguments(args);
            if (parsed.Has("help") || parsed.Positionals.FirstOrDefault() is "help" or "--help" or "-h") { Console.WriteLine(Help); return 0; }
            if (parsed.Get("wait-for-pid") is { } wait)
            {
                if (!int.TryParse(wait, out var pid) || pid == System.Environment.ProcessId) throw new ArgumentException("--wait-for-pid requires a different process ID.");
                try { using var process = Process.GetProcessById(pid); await process.WaitForExitAsync(cancellation.Token).WaitAsync(TimeSpan.FromMinutes(5), cancellation.Token); }
                catch (ArgumentException) { }
            }
            var ownPath = System.Environment.ProcessPath!;
            var command = parsed.Positionals.FirstOrDefault();
            string? bundled = null;
            if (command is null && File.Exists(ownPath) && PackageReader.HasEmbeddedPackage(ownPath))
            { bundled = ownPath; command ??= "install"; }
            if (command is null) { Console.WriteLine(Help); return 0; }
            var windowsSigning = WindowsSigningOptions(parsed);
            if (windowsSigning is not null && command.ToLowerInvariant() is not ("build" or "bundle" or "sign" or "signing-check"))
                throw new ArgumentException("Windows signing options apply to build, bundle, sign, or signing-check. A .hinst package uses --sign-key instead.");
            var macOSSigningIdentity = parsed.Get("macos-signing-identity");
            if (macOSSigningIdentity is not null && command.ToLowerInvariant() is not ("build" or "bundle"))
                throw new ArgumentException("--macos-signing-identity applies to build or bundle.");
            var options = Options(parsed);
            var progress = new InlineProgress(value =>
            {
                if (!options.Silent) Console.Error.WriteLine($"[{value.Phase}] {value.Message} ({value.Completed}/{value.Total})");
            });
            string Subject() => bundled ?? parsed.Positionals.ElementAtOrDefault(1) ?? throw new ArgumentException($"{command} requires a package path or product ID.");
            switch (command.ToLowerInvariant())
            {
                case "pack":
                    Print(PackageBuilder.Build(Subject(), parsed.Require("source"), parsed.Require("output"), await CreationOptionsAsync(parsed, Subject(), cancellation.Token))); break;
                case "pack-vst3":
                    Print(PackageBuilder.BuildVst3(Subject(), parsed.Require("source"), parsed.Require("output"), await CreationOptionsAsync(parsed, Subject(), cancellation.Token))); break;
                case "inspect-execution-level":
                {
                    var level = WindowsExecutablePrivileges.Read(Subject());
                    Print(new { executionLevel = level.ToString(), requiresAdministrator = level == WindowsExecutionLevel.RequireAdministrator });
                    break;
                }
                case "bind-bootstrap":
                {
                    using var key = System.Security.Cryptography.RSA.Create();
                    key.ImportFromPem(await File.ReadAllTextAsync(parsed.Require("sign-key"), cancellation.Token));
                    var descriptor = await File.ReadAllBytesAsync(Subject(), cancellation.Token);
                    await HeirowInstaller.BootstrapContract.WebBootstrapBindings.WriteAsync(parsed.Require("launcher"), descriptor, parsed.Require("output"), key, cancellation.Token);
                    var binding = HeirowInstaller.BootstrapContract.WebBootstrapBindings.Read(parsed.Require("output"));
                    Print(new { output = Path.GetFullPath(parsed.Require("output")), size = new FileInfo(parsed.Require("output")).Length,
                        sha256 = PackageSafety.HashFile(parsed.Require("output")), binding.PublisherKeySha256,
                        launcherSize = binding.LauncherLength, launcherSha256 = HeirowInstaller.BootstrapContract.WebBootstrapBindings.LauncherSha256(parsed.Require("output"), binding.LauncherLength) });
                    break;
                }
                case "inspect-bootstrap":
                {
                    var binding = HeirowInstaller.BootstrapContract.WebBootstrapBindings.Read(Subject(), options.TrustedPublisherKeySha256);
                    using var descriptor = JsonDocument.Parse(binding.DescriptorBytes);
                    Print(new { descriptor = descriptor.RootElement, binding.PublisherKeySha256, launcherSize = binding.LauncherLength,
                        launcherSha256 = HeirowInstaller.BootstrapContract.WebBootstrapBindings.LauncherSha256(Subject(), binding.LauncherLength) });
                    break;
                }
                case "bundle":
                {
                    var output = parsed.Require("output");
                    var launcher = parsed.Require("launcher");
                    WindowsCodeSigningResult? signature = null;
                    if (output.EndsWith(".run", StringComparison.OrdinalIgnoreCase) || output.EndsWith(".app.tar", StringComparison.OrdinalIgnoreCase) || macOSSigningIdentity is not null)
                    {
                        if (windowsSigning is { Provider: not "none" }) throw new ArgumentException("Windows signing applies only to Windows installers.");
                        await StandaloneInstallerBuilder.BundlePortableAsync(launcher, Subject(), output, macOSSigningIdentity, cancellation.Token);
                    }
                    else signature = await BundleAsync(launcher, Subject(), output, windowsSigning, progress, cancellation.Token);
                    Print(new { output = Path.GetFullPath(output), sha256 = PackageSafety.HashFile(output),
                        size = new FileInfo(output).Length, windowsSignature = signature }); break;
                }
                case "sign":
                {
                    var signature = await WindowsCodeSigner.SignAsync(Subject(), RequireWindowsSigning(windowsSigning), progress, cancellation.Token);
                    Print(new { output = Path.GetFullPath(Subject()), sha256 = PackageSafety.HashFile(Subject()), size = new FileInfo(Subject()).Length, windowsSignature = signature }); break;
                }
                case "signing-check":
                    Print(new { available = true, settings = WindowsCodeSigner.CheckAvailability(RequireWindowsSigning(windowsSigning)), signingRequestSent = false }); break;
                case "verify-windows-signature":
                    Print(new { verified = true, identity = WindowsPublisherTrust.Verify(Subject()), signingRequestSent = false }); break;
                case "build":
                    Print(await StandaloneInstallerBuilder.BuildAsync(Subject(), parsed.Require("output"), new()
                    {
                        SourceDirectory = parsed.Get("source"), ApplicationProjectPath = parsed.Get("project"), LauncherPath = parsed.Get("launcher"),
                        SigningKeyPath = parsed.Get("sign-key"), UpdateCompanionExecutablePath = parsed.Get("updater"),
                        WindowsCodeSigning = windowsSigning,
                        MacOSSigningIdentity = macOSSigningIdentity,
                        LegalDocuments = (await CreationOptionsAsync(parsed, Subject(), cancellation.Token)).LegalDocuments,
                        UpdaterDefaultSelected = parsed.Has("updater-default") ? true : null,
                        Configuration = parsed.Get("configuration") ?? "Release", Runtime = parsed.Get("runtime") ?? InstallerPlatform.RuntimeIdentifier, Framework = parsed.Get("framework")
                    }, progress, cancellation.Token)); break;
                case "compile":
                {
                    var build = new WixBuildOptions { WixExecutable = parsed.Get("wix") ?? "wix", MsBuildExecutable = parsed.Get("msbuild"),
                        Configuration = parsed.Get("configuration") ?? "Release", Architecture = parsed.Get("arch") ?? "x64", Restore = !parsed.Has("skip-restore"),
                        AdditionalArguments = parsed.CompilerArguments, Extensions = parsed.Extensions, Sources = parsed.SourceFiles,
                        BindPaths = parsed.BindPaths, IncludeDirectories = parsed.IncludeDirectories, LocalizationFiles = parsed.LocalizationFiles };
                    if (Path.GetExtension(parsed.Require("output")).ToLowerInvariant() is ".msi" or ".msp" or ".exe")
                    {
                        build.ProductId = parsed.Require("id");
                        build.LegalDocuments = LegalDocumentRules.PrepareForCreation(build.ProductId,
                            (await CreationOptionsAsync(parsed, null, cancellation.Token)).LegalDocuments);
                    }
                    foreach (var define in parsed.Defines)
                    {
                        var separator = define.IndexOf('=');
                        if (separator <= 0) throw new ArgumentException("--define requires Name=Value.");
                        build.Defines.Add(define[..separator], define[(separator + 1)..]);
                    }
                    Print(await WixCompiler.BuildAsync(Subject(), parsed.Require("output"), build, progress, cancellation.Token)); break;
                }
                case "inspect":
                    using (var package = PackageReader.Open(Subject())) Print(new { manifest = package.Manifest, signed = package.Signature is not null, publisherKeySha256 = package.PublisherKeySha256 }); break;
                case "build-update":
                    Print(await IncrementalUpdateBuilder.BuildAsync(parsed.Require("base"), Subject(), parsed.Require("output"),
                        new() { SigningKeyPath = parsed.Require("sign-key") }, cancellation.Token)); break;
                case "inspect-update":
                case "verify-update":
                    using (var update = IncrementalUpdateReader.Open(Subject()))
                    {
                        update.VerifySignature(options.TrustedPublisherKeySha256);
                        await update.VerifyAsync(progress, cancellation.Token);
                        Print(new { valid = true, transition = update.Transition, publisherKeySha256 = update.PublisherKeySha256 });
                    }
                    break;
                case "verify":
                    using (var package = PackageReader.Open(Subject()))
                    {
                        package.VerifySignature(options.TrustedPublisherKeySha256, options.RequireSignature);
                        await package.VerifyAsync(progress, cancellation.Token);
                        Print(new { valid = true, productId = package.Manifest.Id, version = package.Manifest.Version, signed = package.Signature is not null, publisherKeySha256 = package.PublisherKeySha256 });
                    }
                    break;
                case "extract":
                    using (var package = PackageReader.Open(Subject()))
                    {
                        package.VerifySignature(options.TrustedPublisherKeySha256, options.RequireSignature);
                        await package.ExtractVerifiedAsync(parsed.Require("output"), null, progress, cancellation.Token);
                    }
                    break;
                case "plan":
                    using (var package = PackageReader.Open(Subject())) Print(new InstallerEngine().Plan(package, options)); break;
                case "install":
                    using (var package = PackageReader.Open(Subject()))
                    {
                        var result = await new InstallerEngine().InstallAsync(package, options, progress, cancellation.Token);
                        Print(result); return result.RebootRequired ? 3010 : 0;
                    }
                case "repair":
                {
                    var result = await new InstallerEngine().RepairAsync(Subject(), options, progress, cancellation.Token);
                    Print(result); return result.RebootRequired ? 3010 : 0;
                }
                case "uninstall":
                {
                    var result = await new InstallerEngine().UninstallAsync(Subject(), options, progress, cancellation.Token);
                    Print(result); return result.RebootRequired ? 3010 : 0;
                }
                case "list": Print(InstallerEngine.ListInstalled(options.StateRoot)); break;
                case "check-update":
                case "update":
                {
                    var id = Subject();
                    var product = InstallerEngine.ListInstalled(options.StateRoot).SingleOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                                  ?? throw new InvalidOperationException("Product is not installed: " + id);
                    var feed = parsed.Get("feed") ?? product.UpdateUrl ?? throw new InvalidOperationException("Installed product has no update feed.");
                    using var installedPackage = PackageReader.Open(product.PackagePath);
                    installedPackage.VerifySignature(product.PublisherKeySha256, product.PublisherKeySha256 is not null);
                    using var client = new UpdateClient(parsed.Has("allow-loopback"), transport: UpdateTransport(parsed),
                        requireIncrementalUpdates: installedPackage.Manifest.UpdateCompanion?.UpdateMode == "files");
                    var check = await client.CheckAsync(feed, product.Version, product.Id, cancellation.Token);
                    if (command == "check-update" || !check.Available) { Print(check); break; }
                    var download = await client.DownloadAsync(check.Feed, parsed.Get("download-directory") ?? Path.Combine(Path.GetTempPath(), "heirowInstaller", "updates"), progress, cancellation.Token);
                    options.Scope = product.Scope;
                    if (!product.UseOriginalInstallDirectory) options.TargetDirectory ??= product.InstallDirectory;
                    options.Features ??= product.Features;
                    var result = await client.ApplyAsync(download, check.Feed, options, progress, cancellation.Token);
                    Print(result); return result.RebootRequired ? 3010 : 0;
                }
                case "import-msi":
                    Print(LegacyImporter.ImportMsi(Subject(), parsed.Require("output"), parsed.Get("id"), parsed.Get("name"), parsed.Get("version"), parsed.Get("publisher"), parsed.Get("scope") ?? "machine", await CreationOptionsAsync(parsed, null, cancellation.Token))); break;
                case "import-exe":
                    Print(ImportExecutable(Subject(), parsed, await CreationOptionsAsync(parsed, null, cancellation.Token))); break;
                case "publish":
                    Print(await PublishingCommands.PublishAsync(Subject(), new Uri(parsed.Get("publisher") ?? "https://socketjack.com"),
                        parsed.Has("github-oidc"), parsed.Has("wait-for-activation"), options, parsed.Has("allow-loopback"),
                        PublishingCommands.ReadCredentialFromEnvironment(parsed.Get("token-env")), PublishingCommands.ReadCredentialFromEnvironment(parsed.Get("cookie-env")),
                        parsed.Get("resume-upload"), cancellation.Token, parsed.Has("sealed-delivery"), parsed.Has("protected-preparation"))); break;
                case "publisher-status":
                    using (var publisher = Publisher(parsed)) Print(await publisher.GetStatusAsync(cancellation.Token)); break;
                case "attach-bootstrap":
                    using (var publisher = Publisher(parsed)) Print(await publisher.AttachWebBootstrapAsync(Subject(), parsed.Require("id"), parsed.Require("version"), cancellation.Token,
                        trustedPublisherKeySha256: parsed.Get("trust-key"))); break;
                case "attach-beta-application":
                    using (var publisher = Publisher(parsed)) Print(await publisher.AttachBetaApplicationAsync(Subject(), parsed.Require("version"), cancellation.Token,
                        trustedPublisherKeySha256: parsed.Get("trust-key"))); break;
                case "catalog":
                    using (var publisher = Publisher(parsed)) Print(await publisher.GetCatalogAsync(cancellation.Token)); break;
                case "publisher-legal":
                    using (var publisher = Publisher(parsed)) Print(await publisher.GetLegalDocumentsAsync(Subject(), cancellation.Token)); break;
                case "publisher-legal-save":
                    using (var publisher = Publisher(parsed))
                        Print(await publisher.SaveLegalDocumentsAsync(Subject(), await ReadLegalDefinitionsAsync(parsed.Require("legal-documents"), cancellation.Token), cancellation.Token));
                    break;
                default: throw new ArgumentException("Unknown command: " + command + ". Use --help.");
            }
            return 0;
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Operation cancelled; native transactional changes were rolled back. External prerequisites retain their own state."); return 130; }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static InstallOptions Options(Arguments args) => new()
    {
        TargetDirectory = args.Get("target"), StateRoot = args.Get("state-root"), Scope = args.Get("scope"),
        Features = args.Get("features")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList(),
        AllowDowngrade = args.Has("allow-downgrade"), RegisterProduct = !args.Has("no-register"),
        Silent = args.Has("silent"), Launch = args.Has("launch") && !args.Has("no-launch"), LogPath = args.Get("log"),
        RequireSignature = args.Has("require-signature"), TrustedPublisherKeySha256 = args.Get("trust-key"),
        Isolated = args.Has("isolated"), InstallerPath = AppHostPath(), LegacyArguments = args.BackendArguments.ToList()
    };
    private static string? AppHostPath()
    {
        var process = System.Environment.ProcessPath;
        if (process is not null && Path.GetFileNameWithoutExtension(process).StartsWith("heirowInstaller", StringComparison.OrdinalIgnoreCase)) return process;
        var apphost = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "heirowInstaller.Cli.exe" : "heirowInstaller.Cli");
        return File.Exists(apphost) ? apphost : null;
    }
    private static PublisherClient Publisher(Arguments args)
    {
        string? Secret(string option)
        {
            var variable = args.Get(option);
            if (variable is null) return null;
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("The configured publisher credential environment variable is empty.");
            return value;
        }
        return new(new Uri(args.Get("publisher") ?? "https://socketjack.com"), Secret("token-env"), Secret("cookie-env"), args.Has("allow-loopback"));
    }
    private static SocketJackUpdateTransport UpdateTransport(Arguments args)
    {
        string? Secret(string option)
        {
            if (args.Get(option) is not { } name) return null;
            return System.Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value
                : throw new ArgumentException("A configured updater credential environment variable is empty.");
        }
        return new(new Uri(args.Get("credential-origin") ?? "https://socketjack.com"), Secret("cookie-env"), Secret("token-env"));
    }
    private static PackageManifest ImportExecutable(string input, Arguments args, PackageBuildOptions buildOptions)
    {
        input = Path.GetFullPath(input);
        if (!input.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("import-exe requires an .exe installer.");
        List<string> ArgumentsArray(string option, bool required = false) => JsonSerializer.Deserialize<List<string>>(required ? args.Require(option) : args.Get(option) ?? "[]", InstallerJson.Options) ?? throw new ArgumentException("Installer arguments must be JSON arrays.");
        var manifest = new PackageManifest
        {
            Id = args.Require("id"), Name = args.Require("name"), Version = args.Require("version"), Publisher = args.Require("publisher"), Scope = args.Get("scope") ?? "machine",
            Payload = [new() { Source = Path.GetFileName(input), Path = Path.GetFileName(input) }],
            LegacyExecutable = new() { PayloadPath = Path.GetFileName(input), InstallArguments = ArgumentsArray("install-args", true), SilentInstallArguments = args.Get("silent-install-args") is not null ? ArgumentsArray("silent-install-args") : null, InstallDirectoryArgument = args.Get("directory-argument"), RepairArguments = ArgumentsArray("repair-args"), UninstallArguments = ArgumentsArray("uninstall-args"), UninstallExecutable = args.Get("uninstall-executable") }
        };
        var temporary = Path.Combine(Path.GetTempPath(), "heirowInstaller-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporary);
            var path = Path.Combine(temporary, "manifest.json");
            File.WriteAllText(path, JsonSerializer.Serialize(manifest, InstallerJson.Options));
            return PackageBuilder.Build(path, Path.GetDirectoryName(input)!, args.Require("output"), buildOptions);
        }
        finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
    }
    private static async Task<PackageLegalDocuments> ReadLegalDefinitionsAsync(string path, CancellationToken token)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Legal document authoring JSON exceeds 1 MiB.");
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(path, token));
        var value = json.RootElement.TryGetProperty("legalDocuments", out var nested) ? nested : json.RootElement;
        return value.Deserialize<PackageLegalDocuments>(InstallerJson.Options) ?? throw new InvalidDataException("Legal document authoring JSON is empty.");
    }
    private static async Task<PackageBuildOptions> CreationOptionsAsync(Arguments args, string? manifestPath, CancellationToken token)
    {
        var result = new PackageBuildOptions { SigningKeyPath = args.Get("sign-key") };
        if (args.Get("legal-documents") is { } definitions) result.LegalDocuments = await ReadLegalDefinitionsAsync(definitions, token);
        var privacyFile = args.Get("privacy-policy-file"); var termsFile = args.Get("terms-and-conditions-file");
        if (privacyFile is null && termsFile is null && !args.Has("autofill-legal")) return result;
        var id = args.Get("id");
        if (manifestPath is not null)
            id = JsonSerializer.Deserialize<PackageManifest>(await File.ReadAllTextAsync(manifestPath, token), InstallerJson.Options)?.Id;
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Supply --id when importing legal files or saved legal drafts without an application manifest.");
        var defaults = LegalDocumentRules.CreateDraft(id);
        result.LegalDocuments ??= new();
        if (args.Has("autofill-legal"))
        {
            using var publisher = Publisher(args);
            var saved = await publisher.GetLegalDocumentsAsync(id, token);
            result.LegalDocuments.PrivacyPolicy ??= saved.LegalDocuments?.PrivacyPolicy;
            result.LegalDocuments.TermsAndConditions ??= saved.LegalDocuments?.TermsAndConditions;
        }
        if (privacyFile is not null) result.LegalDocuments.PrivacyPolicy = await LegalDocumentRules.ImportFileAsync(privacyFile,
            args.Get("privacy-policy-url") ?? result.LegalDocuments.PrivacyPolicy?.Url ?? defaults.PrivacyPolicy!.Url, token);
        if (termsFile is not null) result.LegalDocuments.TermsAndConditions = await LegalDocumentRules.ImportFileAsync(termsFile,
            args.Get("terms-and-conditions-url") ?? result.LegalDocuments.TermsAndConditions?.Url ?? defaults.TermsAndConditions!.Url, token);
        return result;
    }
    private static void Print<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, InstallerJson.Options));

    private static WindowsCodeSigningOptions RequireWindowsSigning(WindowsCodeSigningOptions? options)
        => options is { Provider: not "none" } ? options : throw new ArgumentException("Choose --windows-signing certificate or microsoft and provide its signing settings.");

    private static WindowsCodeSigningOptions? WindowsSigningOptions(Arguments args)
    {
        string[] names = ["windows-signing", "certificate-thumbprint", "machine-certificate-store", "signtool", "artifact-signing-dlib", "artifact-endpoint", "artifact-account", "artifact-profile", "timestamp-url"];
        if (!names.Any(args.Has)) return null;
        var microsoft = new[] { "artifact-signing-dlib", "artifact-endpoint", "artifact-account", "artifact-profile" }.Any(args.Has);
        var options = new WindowsCodeSigningOptions
        {
            Provider = (args.Get("windows-signing") ?? (microsoft ? "microsoft" : "certificate")).ToLowerInvariant(),
            CertificateThumbprint = args.Get("certificate-thumbprint"), UseMachineCertificateStore = args.Has("machine-certificate-store"),
            SignToolPath = args.Get("signtool"), ArtifactSigningDlibPath = args.Get("artifact-signing-dlib"),
            Endpoint = args.Get("artifact-endpoint"), AccountName = args.Get("artifact-account"), CertificateProfileName = args.Get("artifact-profile"),
            TimestampUrl = args.Get("timestamp-url")
        };
        WindowsCodeSigner.Validate(options);
        return options;
    }

    private static async Task<WindowsCodeSigningResult?> BundleAsync(string launcher, string package, string output,
        WindowsCodeSigningOptions? signing, IProgress<InstallProgress> progress, CancellationToken token)
    {
        if (signing is null || signing.Provider == "none") { BundleBuilder.Build(launcher, package, output); return null; }
        WindowsCodeSigner.CheckAvailability(signing);
        output = Path.GetFullPath(output);
        if (output.Equals(Path.GetFullPath(launcher), StringComparison.OrdinalIgnoreCase) || output.Equals(Path.GetFullPath(package), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Bundle output must differ from its inputs.");
        PackageSafety.EnsureNoReparsePoints(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".exe";
        try
        {
            token.ThrowIfCancellationRequested();
            BundleBuilder.Build(launcher, package, temporary);
            var signature = await WindowsCodeSigner.SignAsync(temporary, signing, progress, token);
            token.ThrowIfCancellationRequested();
            PackageSafety.EnsureNoReparsePoints(output);
            File.Move(temporary, output, overwrite: true);
            return signature;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed class InlineProgress(Action<InstallProgress> report) : IProgress<InstallProgress> { public void Report(InstallProgress value) => report(value); }
    private sealed class Arguments
    {
        private readonly Dictionary<string, string?> options = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Positionals { get; } = [];
        public List<string> BackendArguments { get; } = [];
        public List<string> CompilerArguments { get; } = [];
        public List<string> Extensions { get; } = [];
        public List<string> Defines { get; } = [];
        public List<string> SourceFiles { get; } = [];
        public List<string> BindPaths { get; } = [];
        public List<string> IncludeDirectories { get; } = [];
        public List<string> LocalizationFiles { get; } = [];
        public Arguments(string[] args)
        {
            var flags = new HashSet<string>(["help", "silent", "launch", "no-launch", "no-register", "allow-downgrade", "isolated", "require-signature", "allow-loopback", "json", "skip-restore", "updater-default", "github-oidc", "wait-for-activation", "sealed-delivery", "protected-preparation", "autofill-legal", "machine-certificate-store"], StringComparer.OrdinalIgnoreCase);
            var values = new HashSet<string>(["source", "output", "sign-key", "launcher", "trust-key", "target", "state-root", "features", "scope", "log", "feed", "download-directory", "id", "name", "version", "publisher", "token-env", "cookie-env", "credential-origin", "install-args", "silent-install-args", "directory-argument", "repair-args", "uninstall-args", "uninstall-executable", "wait-for-pid", "project", "updater", "configuration", "runtime", "framework", "wix", "msbuild", "arch", "base", "resume-upload", "legal-documents", "privacy-policy-file", "terms-and-conditions-file", "privacy-policy-url", "terms-and-conditions-url"], StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "windows-signing", "certificate-thumbprint", "signtool", "artifact-signing-dlib", "artifact-endpoint", "artifact-account", "artifact-profile", "timestamp-url", "macos-signing-identity" }) values.Add(name);
            var repeated = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { ["compiler-arg"] = CompilerArguments, ["extension"] = Extensions,
                ["define"] = Defines, ["source-file"] = SourceFiles, ["bind-path"] = BindPaths, ["include"] = IncludeDirectories, ["localization"] = LocalizationFiles };
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] is "-h" or "/?") { options["help"] = null; continue; }
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) { Positionals.Add(args[i]); continue; }
                var key = args[i][2..];
                if (key.Equals("backend-arg", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) { BackendArguments.Add(args[++i]); continue; }
                if (repeated.TryGetValue(key, out var collection) && i + 1 < args.Length) { collection.Add(args[++i]); continue; }
                if (flags.Contains(key)) options[key] = null;
                else if (values.Contains(key) && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) options[key] = args[++i];
                else throw new ArgumentException("Unknown option or missing value: --" + key);
            }
        }
        public string? Get(string key) => options.GetValueOrDefault(key);
        public bool Has(string key) => options.ContainsKey(key);
        public string Require(string key) => Get(key) ?? throw new ArgumentException("Required option: --" + key);
    }
}
