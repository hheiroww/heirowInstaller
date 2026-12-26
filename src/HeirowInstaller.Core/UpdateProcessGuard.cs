using System.Security.Cryptography;
using System.Text.Json;

namespace HeirowInstaller.Core;

/// <summary>Signed resources that an upgrade can leave in place while checking all other application locks.</summary>
public sealed class UpdateProcessGuard
{
    private sealed record RetainedFile(string Path, long Size, string Sha256);
    private readonly List<RetainedFile> retained = [];
    private readonly string? productId;
    private readonly string? installDirectory;
    private UpdateProcessGuard(InstalledProduct? owner = null)
    {
        productId = owner?.Id;
        installDirectory = owner is null ? null : Path.GetFullPath(owner.InstallDirectory);
    }
    public static UpdateProcessGuard None { get; } = new();
    internal static bool IsObserver(string path) =>
        Path.GetFileName(path).Equals("ProjectZ.Diagnostics.exe", StringComparison.OrdinalIgnoreCase);

    public static UpdateProcessGuard ForPackage(InstalledProduct? installed, PackageReader package,
        IEnumerable<string> features, IReadOnlyList<string>? requestedPaths = null)
    {
        if (installed?.PublisherKeySha256 is not { } pin ||
            requestedPaths is null && !installed.Files.Any(file => IsObserver(file.Path))) return None;
        package.VerifySignature(pin, true);
        using var prior = PackageReader.Open(installed.PackagePath);
        prior.VerifySignature(pin, true);
        // PackageReader.Manifest is editable by callers. Use only authenticated bytes.
        return Create(installed, JsonSerializer.Deserialize<PackageManifest>(prior.ReadManifestBytes(), InstallerJson.Options),
            JsonSerializer.Deserialize<PackageManifest>(package.ReadManifestBytes(), InstallerJson.Options)!, pin, features, requestedPaths);
    }

    public static UpdateProcessGuard ForIncremental(InstalledProduct installed, IncrementalUpdateReader delta)
    {
        if (installed.PublisherKeySha256 is not { } pin || installed.Version != delta.Transition.FromVersion) return None;
        delta.VerifySignature(pin, true);
        using var prior = PackageReader.Open(installed.PackagePath);
        prior.VerifySignature(pin, true);
        if (!PackageSafety.HashEquals(prior.ReadSignedManifestSha256(), delta.Transition.BaseManifestSha256)) return None;
        return Create(installed, delta.BaseManifest, delta.TargetManifest, pin, installed.Features);
    }

    internal static UpdateProcessGuard Create(InstalledProduct? installed, PackageManifest? before, PackageManifest after,
        string? publisher, IEnumerable<string> features, IReadOnlyList<string>? requestedPaths = null)
    {
        if (!OperatingSystem.IsWindows() || before is null || installed?.PublisherKeySha256 is not { } pin ||
            publisher is null || !PackageSafety.HashEquals(pin, publisher) || before.Id != installed.Id || after.Id != installed.Id ||
            before.Version != installed.Version || PackageVersion.Parse(after.Version).CompareTo(PackageVersion.Parse(before.Version)) <= 0 ||
            installed.IsExecutable || installed.IsMsi || before.LegacyExecutable is not null || before.LegacyMsi is not null ||
            after.LegacyExecutable is not null || after.LegacyMsi is not null) return None;

        var guard = new UpdateProcessGuard(installed);
        // A sparse stage keeps each unrequested file at its installed destination.
        // Bind it to both signed inventories and the receipt, then pin the verified
        // bytes through the transaction. Explicit hosts, plug-ins and affected
        // resources still participate in the process check.
        var requested = requestedPaths?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var priorFiles = before.Payload.ToDictionary(file => file.Path, InstallerPlatform.PathComparer);
        var installedFiles = installed.Files.ToDictionary(file => file.Path, InstallerPlatform.PathComparer);
        foreach (var file in after.Payload)
        {
            if (!IsObserver(file.Path) && (requested is null ||
                Path.GetExtension(file.Path).ToLowerInvariant() is not (".dll" or ".exe"))) continue;
            if (requested?.Contains(file.Path) == true ||
                !priorFiles.TryGetValue(file.Path, out var old) || !installedFiles.TryGetValue(file.Path, out var owned) ||
                !string.Equals(old.TargetRoot, file.TargetRoot, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(owned.TargetRoot, file.TargetRoot, StringComparison.OrdinalIgnoreCase) ||
                old.Feature is not null && !installed.Features.Contains(old.Feature, StringComparer.OrdinalIgnoreCase) ||
                file.Feature is not null && !features.Contains(file.Feature, StringComparer.OrdinalIgnoreCase) ||
                old.Size != file.Size || !PackageSafety.HashEquals(old.Sha256, file.Sha256) ||
                !PackageSafety.HashEquals(owned.Sha256, file.Sha256)) continue;
            // A component archive name is not its destination. Even if two known
            // folders resolve alike in isolation, the signed roots must agree.
            if (file.TargetRoot is { } root)
            {
                var priorRoot = before.InstallationRoots?.SingleOrDefault(item => item.Id.Equals(root, StringComparison.OrdinalIgnoreCase));
                var nextRoot = after.InstallationRoots?.SingleOrDefault(item => item.Id.Equals(root, StringComparison.OrdinalIgnoreCase));
                if (priorRoot is null || nextRoot is null || priorRoot.KnownFolder != nextRoot.KnownFolder ||
                    !priorRoot.RelativeDirectory.Equals(nextRoot.RelativeDirectory, InstallerPlatform.PathComparison)) continue;
            }
            var destination = PayloadDestinations.Resolve(after, installed.InstallDirectory, installed.Scope, installed.Isolated, file);
            var prior = PayloadDestinations.Resolve(before, installed.InstallDirectory, installed.Scope, installed.Isolated, old);
            if (!destination.Equals(prior, InstallerPlatform.PathComparison) ||
                !destination.Equals(PayloadDestinations.ResolveInstalled(installed, owned), InstallerPlatform.PathComparison)) continue;
            guard.retained.Add(new(destination, file.Size, file.Sha256));
        }
        return guard;
    }

    /// <summary>Inspect update locks without prompting or requesting closure of any application.</summary>
    public async Task<IReadOnlyList<RunningApplication>> InspectAsync(RunningApplicationTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var held = Hold();
        return await RunningApplications.InspectAsync(held.Filter(target), token).ConfigureAwait(false);
    }

    /// <summary>Apply the same file-level guard in the user session before a worker takes over.</summary>
    public async Task EnsureClosedAsync(RunningApplicationTarget target,
        Func<RunningApplicationsRequest, CancellationToken, Task<RunningApplicationsChoice>>? prompt, CancellationToken token)
    {
        using var held = Hold();
        await RunningApplications.EnsureClosedAsync(held.Filter(target), prompt, token);
    }

    // Hold each unchanged image read-only until the transaction or preflight ends.
    // A process loading any other affected file remains visible to Restart Manager.
    internal Lease Hold(IEnumerable<string>? restoring = null)
    {
        var lease = new Lease(productId, installDirectory);
        try
        {
            foreach (var item in retained)
            {
                if (restoring?.Contains(item.Path, InstallerPlatform.PathComparer) == true) continue;
                FileStream? stream = null;
                try
                {
                    PackageSafety.EnsureNoReparsePoints(item.Path);
                    stream = File.OpenRead(item.Path);
                    if (stream.Length != item.Size || !PackageSafety.HashEquals(Convert.ToHexString(SHA256.HashData(stream)), item.Sha256)) continue;
                    lease.Images.Add(stream);
                    stream = null;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
                { /* Keep the path in the ordinary lock check if verification is unavailable. */ }
                finally { stream?.Dispose(); }
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal sealed class Lease(string? productId, string? installDirectory) : IDisposable
    {
        internal readonly List<FileStream> Images = [];
        internal RunningApplicationTarget Filter(RunningApplicationTarget target) =>
            Images.Count == 0 || target.ProductId != productId || !target.InstallDirectory.Equals(installDirectory, InstallerPlatform.PathComparison)
                ? target : target.RetainUnchangedFiles(Images.Select(image => image.Name));
        public void Dispose() { foreach (var image in Images) image.Dispose(); }
    }
}
