using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HeirowInstaller.BootstrapContract;

namespace HeirowInstaller.Core;

public static class PackageBuilder
{
    public static PackageManifest Build(string manifestPath, string sourceDirectory, string outputPath, PackageBuildOptions? options = null) =>
        Build(manifestPath, sourceDirectory, outputPath, options, vst3Bundle: false);

    public static PackageManifest BuildVst3(string manifestPath, string bundleDirectory, string outputPath, PackageBuildOptions options) =>
        Build(manifestPath, bundleDirectory, outputPath, options, vst3Bundle: true);

    private static PackageManifest Build(string manifestPath, string sourceDirectory, string outputPath, PackageBuildOptions? options, bool vst3Bundle)
    {
        sourceDirectory = Path.GetFullPath(sourceDirectory);
        outputPath = Path.GetFullPath(outputPath);
        var signingKeyPath = options?.SigningKeyPath is { } keyPath ? Path.GetFullPath(keyPath) : null;
        if (outputPath.Equals(signingKeyPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Output cannot overwrite the signing key.");
        PackageSafety.EnsureNoReparsePoints(sourceDirectory);
        var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(manifestPath), InstallerJson.Options)
                       ?? throw new InvalidDataException("Manifest is empty.");
        if (vst3Bundle)
        {
            if (manifest.Payload.Count != 0 || manifest.InstallationRoots?.Count > 0 || manifest.EntryPoint.Length > 0 || manifest.Shortcuts.Count > 0)
                throw new InvalidDataException("VST3 package authoring generates its payload and component root from the bundle. Leave payload, installationRoots, entryPoint and shortcuts empty.");
            var bundleDirectory = Path.TrimEndingDirectorySeparator(sourceDirectory);
            var bundlePrefix = bundleDirectory + Path.DirectorySeparatorChar;
            if (outputPath.StartsWith(bundlePrefix, InstallerPlatform.PathComparison) ||
                Path.GetFullPath(manifestPath).StartsWith(bundlePrefix, InstallerPlatform.PathComparison))
                throw new InvalidDataException("Keep the VST3 authoring manifest and output package outside the plug-in bundle.");
            var root = new InstallationRootDefinition { Id = "plugin", KnownFolder = PortableVst3.KnownFolder, RelativeDirectory = Path.GetFileName(bundleDirectory) };
            manifest.InstallationRoots = [root];
            foreach (var path in EnumerateSafeFiles(sourceDirectory).Order(StringComparer.Ordinal))
            {
                var relative = PackageSafety.NormalizeRelativePath(Path.GetRelativePath(sourceDirectory, path));
                manifest.Payload.Add(new()
                {
                    Source = relative,
                    Path = root.Id + "/" + relative,
                    TargetRoot = root.Id,
                    UnixMode = OperatingSystem.IsWindows() && manifest.TargetPlatform == "macos" && PortableVst3.IsMacModule(relative) ? 493 : null
                });
            }
            if (manifest.Payload.Count == 0) throw new InvalidDataException("The VST3 bundle is empty.");
        }
        manifest.LegalDocuments = LegalDocumentRules.PrepareForCreation(manifest.Id, options?.LegalDocuments is { } suppliedLegal
            ? new() { PrivacyPolicy = suppliedLegal.PrivacyPolicy ?? manifest.LegalDocuments?.PrivacyPolicy,
                TermsAndConditions = suppliedLegal.TermsAndConditions ?? manifest.LegalDocuments?.TermsAndConditions }
            : manifest.LegalDocuments);
        if (manifest.UpdateCompanion is { RuntimeMode: null } companion) companion.RuntimeMode = "shared";
        if (manifest.UpdateCompanion is { RuntimeMode: "shared", UpdateMode: null } fileUpdater && manifest.LegacyMsi is null && manifest.LegacyExecutable is null)
            fileUpdater.UpdateMode = "files";
        if (manifest.UpdateCompanion is { SharedPackageId: not null, UpdateProtocol: null } downloadedUpdater) downloadedUpdater.UpdateProtocol = "hfiles1";
        if (manifest.InstallationRoots?.Count > 0 || manifest.UpdateCompanion is { RuntimeMode: "shared" } or { UpdateMode: "files" })
            manifest.FormatVersion = Math.Max(manifest.FormatVersion, 2);
        if (manifest.NativeMigration is not null || manifest.Prerequisites.Any(x => x.Detection is not null) ||
            manifest.LaunchWorkingDirectory is not null || manifest.Shortcuts.Any(x => x.WorkingDirectory is not null))
            manifest.FormatVersion = Math.Max(manifest.FormatVersion, 3);
        if (manifest.TargetRuntime is not null || manifest.TargetPlatform != "windows" || manifest.Payload.Any(x => x.UnixMode is not null) || manifest.Shortcuts.Any(x => x.ArgumentList is not null))
            manifest.FormatVersion = Math.Max(manifest.FormatVersion, 4);
        if (manifest.SharedPackages?.Count > 0) manifest.FormatVersion = Math.Max(manifest.FormatVersion, 5);
        if (manifest.UpdateCompanion?.UpdateProtocol is not null) manifest.FormatVersion = Math.Max(manifest.FormatVersion, 4);
        if (manifest.TargetPlatform == "windows" && manifest.ApplicationLaunch is { } applicationLaunch)
            applicationLaunch.RequiresAdministrator |= WindowsExecutablePrivileges.Read(Path.Combine(sourceDirectory, applicationLaunch.ExecutablePath.Replace('/', Path.DirectorySeparatorChar))) == WindowsExecutionLevel.RequireAdministrator;
        if (manifest.TargetPlatform == "windows" && manifest.LegacyExecutable is { } backend)
            manifest.RequiresAdministrator |= WindowsExecutablePrivileges.Read(Path.Combine(sourceDirectory, backend.PayloadPath.Replace('/', Path.DirectorySeparatorChar))) == WindowsExecutionLevel.RequireAdministrator;
        if (manifest.TargetPlatform == "windows")
            foreach (var prerequisite in manifest.Prerequisites.Where(item => item.Executable is { Length: > 0 }))
                prerequisite.RequiresAdministrator |= WindowsExecutablePrivileges.Read(Path.Combine(sourceDirectory, prerequisite.Executable!.Replace('/', Path.DirectorySeparatorChar))) == WindowsExecutionLevel.RequireAdministrator;
        if (manifest.RequiresAdministrator || manifest.ApplicationLaunch?.RequiresAdministrator == true || manifest.Prerequisites.Any(item => item.RequiresAdministrator)) manifest.FormatVersion = Math.Max(manifest.FormatVersion, 5);
        if (manifest.ApplicationLaunch is not null) manifest.FormatVersion = Math.Max(manifest.FormatVersion, 5);
        if (manifest.SharedPackages?.Count > 0 && signingKeyPath is null)
            throw new CryptographicException("Shared dependency declarations require a signed application package.");
        if (manifest.InstallationRoots?.Any(root => root.KnownFolder == PortableVst3.KnownFolder) == true && signingKeyPath is null)
            throw new CryptographicException("VST3 component declarations require a signed package.");
        if (manifest.Payload.Count == 0)
        {
            foreach (var path in EnumerateSafeFiles(sourceDirectory).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (Path.GetFullPath(path).Equals(outputPath, StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFullPath(path).Equals(Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase)) continue;
                var relative = PackageSafety.NormalizeRelativePath(Path.GetRelativePath(sourceDirectory, path));
                manifest.Payload.Add(new() { Source = relative, Path = relative });
            }
        }
        foreach (var file in manifest.Payload)
        {
            if (file.Path.Length == 0) file.Path = file.Source;
            if (file.Source.Length == 0) file.Source = file.Path;
            var input = PackageSafety.UnderRoot(sourceDirectory, file.Source);
            if (input.Equals(signingKeyPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The signing key cannot be included as a payload source.");
            if (!File.Exists(input)) throw new FileNotFoundException($"Payload source does not exist: {file.Source}");
            if (input.Equals(outputPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Output cannot be a payload source.");
            if (manifest.TargetPlatform != "windows" && file.UnixMode is null)
                file.UnixMode = !OperatingSystem.IsWindows() ? ((int)File.GetUnixFileMode(input) & 0x1ed)
                    : file.Path == manifest.EntryPoint || file.Path == manifest.UpdateCompanion?.ExecutablePath ? 493 : 420;
            file.Size = new FileInfo(input).Length;
            file.Sha256 = PackageSafety.HashFile(input);
        }
        PackageSafety.ValidateManifest(manifest, true);
        if (signingKeyPath is null) InnoOwnedPolicy.RequirePackageSignature(manifest, null);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, InstallerJson.Options);
        if (manifestBytes.Length > IncrementalPackageIO.MaximumManifestBytes) throw new InvalidDataException("Package manifest exceeds its supported size.");
        PackageSafety.EnsureNoReparsePoints(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temporary = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteEntry(archive, "manifest.json", manifestBytes);
                foreach (var file in manifest.Payload)
                {
                    var entry = archive.CreateEntry("payload/" + file.Path, CompressionLevel.Optimal);
                    entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var input = File.OpenRead(PackageSafety.UnderRoot(sourceDirectory, file.Source));
                    using var output = entry.Open();
                    input.CopyTo(output);
                }
                if (signingKeyPath is not null)
                {
                    using var rsa = RSA.Create();
                    rsa.ImportFromPem(File.ReadAllText(signingKeyPath));
                    if (rsa.KeySize < 2048) throw new InvalidDataException("RSA signing keys must be at least 2048 bits.");
                    SharedPackages.ValidatePublisher(manifest, Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo())).ToLowerInvariant());
                    InnoOwnedPolicy.RequirePackageSignature(manifest, Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo())));
                    var signature = new PackageSignature
                    {
                        Algorithm = "RSA-PSS-SHA256",
                        PublicKey = rsa.ExportSubjectPublicKeyInfoPem(),
                        Signature = Convert.ToBase64String(rsa.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                    };
                    WriteEntry(archive, "signature.json", JsonSerializer.SerializeToUtf8Bytes(signature, InstallerJson.Options));
                }
            }
            using (var verification = PackageReader.Open(temporary)) verification.VerifyAsync().GetAwaiter().GetResult();
            File.Move(temporary, outputPath, true);
            return manifest;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var output = entry.Open();
        output.Write(bytes);
    }

    private static IEnumerable<string> EnumerateSafeFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Package sources cannot contain symbolic links or reparse points: " + path);
            if ((attributes & FileAttributes.Directory) != 0)
            { foreach (var child in EnumerateSafeFiles(path)) yield return child; }
            else yield return path;
        }
    }
}

public sealed class PackageSignature
{
    public string Algorithm { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string Signature { get; set; } = "";
}

public sealed class PackageReader : IDisposable
{
    private readonly Stream stream;
    private readonly ZipArchive archive;
    private readonly byte[] manifestBytes;
    private readonly Dictionary<string, ZipArchiveEntry> entries;
    public string PackagePath { get; }
    public PackageManifest Manifest { get; }
    public PackageSignature? Signature { get; }
    public string? PublisherKeySha256 { get; }
    public bool IsMetadataOnly { get; }

    private PackageReader(string path, bool metadataOnly = false)
    {
        IsMetadataOnly = metadataOnly;
        PackagePath = Path.GetFullPath(path);
        stream = BundleBuilder.OpenPackageStream(PackagePath, out var macSetup);
        try
        {
            archive = OpenArchive(stream, PackagePath);
            entries = new(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                if (!entries.TryAdd(entry.FullName, entry)) throw new InvalidDataException("Duplicate package entry.");
            }
            if (!entries.TryGetValue("manifest.json", out var manifestEntry) || manifestEntry.Length > 4 * 1024 * 1024)
                throw new InvalidDataException("Missing or oversized package manifest.");
            using (var source = manifestEntry.Open())
            using (var buffer = new MemoryStream()) { source.CopyTo(buffer); manifestBytes = buffer.ToArray(); }
            Manifest = JsonSerializer.Deserialize<PackageManifest>(manifestBytes, InstallerJson.Options) ?? throw new InvalidDataException("Empty package manifest.");
            PackageSafety.ValidateManifest(Manifest, true);
            if (macSetup is { } setup && (metadataOnly || Manifest.TargetPlatform != "macos" ||
                Manifest.TargetRuntime != setup.Runtime || Manifest.Id != setup.ProductId))
                throw new InvalidDataException("The macOS setup executable and signed package must target the same product and runtime.");
            if (Manifest.NativeMigration?.Baselines.Any(x => x.Backend == InnoOwnedPolicy.Backend) == true)
                IncrementalPackageIO.ValidateJson(manifestBytes);
            var permitted = new HashSet<string>(Manifest.Payload.Select(x => "payload/" + x.Path), StringComparer.OrdinalIgnoreCase) { "manifest.json", "signature.json" };
            if (metadataOnly) permitted.Add("file-source.json");
            if (entries.Keys.Any(x => !permitted.Contains(x))) throw new InvalidDataException("Package contains undeclared entries.");
            foreach (var file in Manifest.Payload)
                if ((!entries.TryGetValue("payload/" + file.Path, out var entry) && !metadataOnly) || entry is not null && entry.Length != file.Size)
                    throw new InvalidDataException($"Missing payload or size mismatch: {file.Path}");
            if (entries.TryGetValue("signature.json", out var signatureEntry))
            {
                if (signatureEntry.Length > 64 * 1024) throw new InvalidDataException("Signature entry is too large.");
                using var source = signatureEntry.Open();
                Signature = JsonSerializer.Deserialize<PackageSignature>(source, InstallerJson.Options) ?? throw new InvalidDataException("Invalid signature.");
                using var rsa = RSA.Create();
                rsa.ImportFromPem(Signature.PublicKey);
                PublisherKeySha256 = Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
                VerifySignature();
            }
            InnoOwnedPolicy.RequirePackageSignature(Manifest, PublisherKeySha256);
        }
        catch { stream.Dispose(); throw; }
    }

    public static PackageReader Open(string path) => new(path, Path.GetExtension(path).Equals(".hmeta", StringComparison.OrdinalIgnoreCase));
    /// <summary>Opens a signed manifest-only archive for planning and online file repair; it cannot supply absent payload bytes.</summary>
    public static PackageReader OpenMetadata(string path) => new(path, metadataOnly: true);
    public static bool HasEmbeddedPackage(string path) => BundleBuilder.HasEmbeddedPackage(path);

    private static ZipArchive OpenArchive(Stream input, string path)
    {
        try { return new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true); }
        catch (InvalidDataException error) when (HasSignedWebSetupBinding(path))
        {
            throw new InvalidDataException("Run the Web Setup .exe from File Explorer. To open a package here, select the full setup or .hinst file from the publisher.", error);
        }
    }

    // Invalid bindings leave the original archive error intact through the exception filter.
    private static bool HasSignedWebSetupBinding(string path)
    {
        var binding = WebBootstrapBindings.Read(path);
        using var descriptor = JsonDocument.Parse(binding.DescriptorBytes);
        return descriptor.RootElement.TryGetProperty("hostKind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "installer";
    }

    /// <summary>Hashes the exact package archive, independently of a containing Setup executable or its Windows signature.</summary>
    public string ComputePackageSha256()
    {
        var position = stream.Position;
        try
        {
            stream.Position = 0;
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        finally { stream.Position = position; }
    }

    public async Task<string> ComputePackageSha256Async(CancellationToken cancellationToken = default)
    {
        var position = stream.Position;
        try
        {
            stream.Position = 0;
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
        }
        finally { stream.Position = position; }
    }

    // This immutable copy is the exact manifest read from this verified, open archive.
    // Reading it must not reopen and rehash a potentially very large setup executable.
    internal byte[] ReadManifestBytes() => manifestBytes.ToArray();
    public string ReadSignedManifestSha256() => IncrementalPackageIO.Hash(manifestBytes);

    public void VerifySignature(string? trustedPublicKeySha256 = null, bool requireSignature = false)
    {
        if (Signature is null)
        {
            if (requireSignature || trustedPublicKeySha256 is not null) throw new CryptographicException("This package is unsigned.");
            return;
        }
        if (Signature.Algorithm != "RSA-PSS-SHA256") throw new CryptographicException("Unsupported package signature algorithm.");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(Signature.PublicKey);
        if (rsa.KeySize < 2048 || !rsa.VerifyData(manifestBytes, Convert.FromBase64String(Signature.Signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("Package signature is invalid.");
        if (trustedPublicKeySha256 is not null && !PackageSafety.HashEquals(trustedPublicKeySha256, PublisherKeySha256!))
            throw new CryptographicException("Package publisher key does not match the trusted fingerprint.");
    }

    public async Task VerifyAsync(IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < Manifest.Payload.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = Manifest.Payload[i];
            if (!entries.ContainsKey("payload/" + file.Path)) throw new InvalidOperationException("This metadata cache requires online file repair; it does not contain application payload bytes.");
            using var input = entries["payload/" + file.Path].Open();
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken)).ToLowerInvariant();
            if (!PackageSafety.HashEquals(hash, file.Sha256)) throw new CryptographicException($"Payload hash mismatch: {file.Path}");
            progress?.Report(new("verify", file.Path, i + 1, Manifest.Payload.Count));
        }
    }

    public async Task ExtractVerifiedAsync(string destinationDirectory, IEnumerable<PayloadFile>? files = null,
        IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        VerifySignature();
        var selected = (files ?? Manifest.Payload).ToList();
        for (var i = 0; i < selected.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = selected[i];
            if (!entries.ContainsKey("payload/" + file.Path)) throw new InvalidOperationException("This metadata cache requires online file repair; it does not contain application payload bytes.");
            var declared = Manifest.Payload.SingleOrDefault(x => x.Path.Equals(file.Path, StringComparison.OrdinalIgnoreCase));
            if (declared is null || !PackageSafety.HashEquals(file.Sha256, declared.Sha256)) throw new InvalidDataException("Extraction requested an undeclared file.");
            var outputPath = PackageSafety.UnderRoot(destinationDirectory, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            using (var input = entries["payload/" + file.Path].Open())
            using (var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, FileOptions.Asynchronous))
                await input.CopyToAsync(output, cancellationToken);
            if (!PackageSafety.HashEquals(PackageSafety.HashFile(outputPath), file.Sha256)) throw new CryptographicException($"Payload hash mismatch: {file.Path}");
            if (!OperatingSystem.IsWindows() && declared.UnixMode is { } mode) File.SetUnixFileMode(outputPath, (UnixFileMode)mode);
            progress?.Report(new("extract", file.Path, i + 1, selected.Count));
        }
    }

    public void Dispose() { archive.Dispose(); stream.Dispose(); }
}

public static class BundleBuilder
{
    private const int FooterSize = 64;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("HINSTEND");
    private static readonly byte[] Header = Encoding.ASCII.GetBytes("HINST01\0");

    internal static long LauncherLength(string path)
    {
        using var file = File.OpenRead(path);
        return TryReadFooter(file, out var offset, out _, out _) ? offset : file.Length;
    }

    public static void Build(string launcherExePath, string packagePath, string outputExePath)
    {
        var launcher = Path.GetFullPath(launcherExePath);
        var package = Path.GetFullPath(packagePath);
        var output = Path.GetFullPath(outputExePath);
        if (output.Equals(launcher, StringComparison.OrdinalIgnoreCase) || output.Equals(package, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Bundle output must differ from its inputs.");
        string platform;
        using (var reader = PackageReader.Open(package))
        {
            platform = reader.Manifest.TargetPlatform;
            if (platform == "macos") throw new PlatformNotSupportedException("Use the standalone builder to create a macOS setup app archive.");
            LegalDocumentRules.RequireForCreation(reader.Manifest);
            reader.VerifyAsync().GetAwaiter().GetResult();
        }
        PackageSafety.EnsureNoReparsePoints(output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var input = File.OpenRead(launcher)) CopyLauncherWithoutSignature(input, destination);
                var offset = destination.Position;
                using (var input = OpenPackageStream(package))
                {
                    var digest = SHA256.HashData(input);
                    input.Position = 0;
                    input.CopyTo(destination);
                    var length = destination.Position - offset;
                    destination.Write(Header);
                    using var writer = new BinaryWriter(destination, Encoding.UTF8, leaveOpen: true);
                    writer.Write(offset);
                    writer.Write(length);
                    writer.Write(digest);
                    writer.Write(Magic);
                }
            }
            using (var verify = PackageReader.Open(temporary)) verify.VerifyAsync().GetAwaiter().GetResult();
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(launcher);
                if (platform == "linux") mode |= UnixFileMode.UserExecute;
                File.SetUnixFileMode(temporary, mode);
            }
            File.Move(temporary, output, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void CopyLauncherWithoutSignature(Stream input, Stream destination)
    {
        // Appending a package invalidates the launcher's signature. Remove only a valid trailing
        // certificate table in the output copy; the original launcher is never modified.
        if (!TryGetSecurityDirectory(input, out var directory, out var offset, out var size, out var minimumOffset) || (offset == 0 && size == 0))
        {
            input.Position = 0; input.CopyTo(destination); return;
        }
        if (offset % 8 != 0 || size < 8 || offset < minimumOffset || (long)offset + size != input.Length)
            throw new InvalidDataException("The launcher has an invalid or non-trailing Authenticode certificate table. Use a clean published launcher.");
        input.Position = 0;
        var buffer = new byte[128 * 1024]; long remaining = offset;
        while (remaining > 0)
        {
            var count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (count == 0) throw new EndOfStreamException("The launcher changed while bundling.");
            destination.Write(buffer, 0, count); remaining -= count;
        }
        var end = destination.Position;
        destination.Position = directory;
        destination.Write(new byte[8]);
        destination.Position = end;
    }

    public static bool HasEmbeddedPackage(string path)
    {
        using var file = File.OpenRead(path);
        return TryReadFooter(file, out _, out _, out _) || MacSetupArchive.TryGetPayload(file, out _);
    }

    internal static bool HasAuthenticodeTable(string path)
    {
        using var file = File.OpenRead(path);
        return TryGetCertificateOffset(file, out _);
    }

    internal static Stream OpenPackageStream(string path) => OpenPackageStream(path, out _);

    internal static Stream OpenPackageStream(string path, out MacSetupArchive.Payload? macSetup)
    {
        macSetup = null;
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!TryReadFooter(file, out var offset, out var length, out var digest))
            {
                if (MacSetupArchive.TryGetPayload(file, out var setup))
                {
                    macSetup = setup;
                    return new BoundedReadStream(file, setup.Offset, setup.Length);
                }
                file.Position = 0;
                return file;
            }
            var bounded = new BoundedReadStream(file, offset, length);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bounded), digest))
                throw new CryptographicException("Embedded package digest mismatch.");
            bounded.Position = 0;
            return bounded;
        }
        catch { file.Dispose(); throw; }
    }

    private static bool TryReadFooter(Stream file, out long offset, out long length, out byte[] digest)
    {
        offset = length = 0; digest = [];
        if (TryReadFooterAt(file, file.Length, out offset, out length, out digest)) return true;
        // Authenticode appends an aligned WIN_CERTIFICATE table after an existing overlay.
        // Locate the footer before that table, without interpreting certificate bytes as package data.
        if (TryGetCertificateOffset(file, out var certificateOffset))
            for (var padding = 0; padding < 8; padding++)
            {
                var end = certificateOffset - padding;
                if (end < FooterSize) break;
                var zeros = true;
                file.Position = end;
                for (var i = 0; i < padding; i++) if (file.ReadByte() != 0) { zeros = false; break; }
                if (zeros && TryReadFooterAt(file, end, out offset, out length, out digest)) return true;
            }
        return false;
    }

    private static bool TryReadFooterAt(Stream file, long footerEnd, out long offset, out long length, out byte[] digest)
    {
        offset = length = 0; digest = [];
        if (footerEnd < FooterSize || footerEnd > file.Length) return false;
        file.Position = footerEnd - 8;
        Span<byte> magic = stackalloc byte[8]; file.ReadExactly(magic);
        if (!magic.SequenceEqual(Magic)) return false;
        file.Position = footerEnd - FooterSize;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(8).SequenceEqual(Header)) throw new InvalidDataException("Invalid embedded package footer.");
        offset = reader.ReadInt64(); length = reader.ReadInt64(); digest = reader.ReadBytes(32);
        if (offset < 0 || length < 1 || offset > footerEnd - FooterSize || length != footerEnd - FooterSize - offset)
            throw new InvalidDataException("Invalid embedded package bounds.");
        return true;
    }

    private static bool TryGetCertificateOffset(Stream file, out long certificateOffset)
    {
        certificateOffset = 0;
        if (!TryGetSecurityDirectory(file, out _, out var offset, out var size, out var minimumOffset) ||
            offset < minimumOffset || offset % 8 != 0 || size < 8 || (long)offset + size != file.Length) return false;
        certificateOffset = offset;
        return true;
    }

    private static bool TryGetSecurityDirectory(Stream file, out long directory, out uint offset, out uint size, out long minimumOffset)
    {
        directory = minimumOffset = 0; offset = size = 0;
        if (file.Length < 64) return false;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        file.Position = 0;
        if (reader.ReadUInt16() != 0x5a4d) return false;
        file.Position = 0x3c;
        var peOffset = reader.ReadInt32();
        if (peOffset < 64 || peOffset > file.Length - 24) return false;
        file.Position = peOffset;
        if (reader.ReadUInt32() != 0x00004550) return false;
        file.Position = peOffset + 20;
        var optionalSize = reader.ReadUInt16();
        var optionalStart = (long)peOffset + 24;
        if (optionalSize < 2 || optionalStart > file.Length - optionalSize) return false;
        file.Position = optionalStart;
        var magic = reader.ReadUInt16();
        var directoriesOffset = magic switch { 0x10b => 96, 0x20b => 112, _ => 0 };
        if (directoriesOffset == 0 || optionalSize < directoriesOffset + 40) return false;
        file.Position = optionalStart + directoriesOffset - 4;
        if (reader.ReadUInt32() < 5) return false;
        file.Position = optionalStart + directoriesOffset + 32;
        directory = file.Position;
        minimumOffset = optionalStart + optionalSize;
        offset = reader.ReadUInt32();
        size = reader.ReadUInt32();
        return true;
    }

    private sealed class BoundedReadStream(Stream inner, long offset, long length) : Stream
    {
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set { if (value < 0 || value > length) throw new ArgumentOutOfRangeException(nameof(value)); position = value; } }
        public override int Read(byte[] buffer, int bufferOffset, int count) => Read(buffer.AsSpan(bufferOffset, count));
        public override int Read(Span<byte> buffer)
        {
            inner.Position = offset + position;
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, length - position)]);
            position += read; return read;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            inner.Position = offset + position;
            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, length - position)], cancellationToken);
            position += read; return read;
        }
        public override long Seek(long value, SeekOrigin origin) { Position = origin switch { SeekOrigin.Begin => value, SeekOrigin.Current => position + value, SeekOrigin.End => length + value, _ => throw new ArgumentOutOfRangeException(nameof(origin)) }; return position; }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offsetValue, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
