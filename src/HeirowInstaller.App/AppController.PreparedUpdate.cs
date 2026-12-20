using System.Diagnostics;
using System.Net;
using HeirowInstaller.Core;

namespace HeirowInstaller.App;

internal sealed partial class AppController
{
    private void BindPreparedUpdate(PackageReader package, InstallOptions options)
    {
        package.VerifySignature(arguments.TrustedPublisherKeySha256, requireSignature: true);
        var product = InstallerEngine.ListInstalled(arguments.StateRoot).SingleOrDefault(item =>
            item.Id == package.Manifest.Id && item.Scope == arguments.Scope &&
            string.Equals(item.InstallDirectory, arguments.TargetDirectory, StringComparison.OrdinalIgnoreCase));
        if (product?.PublisherKeySha256 is not { } pin || product.IsMsi || product.IsExecutable ||
            !PackageSafety.HashEquals(pin, package.PublisherKeySha256!) ||
            PackageVersion.Parse(package.Manifest.Version).CompareTo(PackageVersion.Parse(product.Version)) <= 0 ||
            package.Manifest.LegacyMsi is not null || package.Manifest.LegacyExecutable is not null ||
            arguments.CompactPreparedUpdate && (product.Isolated != arguments.Isolated || !product.Isolated && !product.RegisteredProduct))
            throw new InvalidDataException("The prepared update no longer matches a signed installation. Check for updates again.");

        options.TargetDirectory = product.InstallDirectory;
        options.Scope = product.Scope;
        options.RegisterProduct = product.RegisteredProduct;
        options.Features = product.Features.Where(id => package.Manifest.Features.Any(feature =>
            feature.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    internal const string PreparedReadyVariable = "HEIROWINSTALLER_PREPARED_READY";

    private static EventWaitHandle? OpenPreparedReadyEvent()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable(PreparedReadyVariable) is not { } name)
            return null; // Older applications use the regular interactive running-apps guard.
        Environment.SetEnvironmentVariable(PreparedReadyVariable, null);
        const string prefix = @"Local\HeirowInstaller.Prepared.";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || name.Length != prefix.Length + 32 ||
            name[prefix.Length..].Any(c => !char.IsAsciiHexDigitLower(c)))
            throw new InvalidDataException("The application supplied an invalid update signal.");
        if (!EventWaitHandle.TryOpenExisting(name, out var ready))
            throw new OperationCanceledException("The application is no longer waiting for this update.");
        return ready;
    }

    private async Task PrepareUpdateHandoffAsync(InstallPlan plan, bool useWorker, CancellationToken token)
    {
        if (!plan.IsUpgrade || !plan.Files.Any(file => file.TargetRoot is null &&
            file.Path.Equals(plan.Manifest.EntryPoint, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("This update does not include the installed application's startup file.");

        using var ready = OpenPreparedReadyEvent();
        if (useWorker)
        {
            await game.OnUiAsync(() => { Status = "Waiting for administrator approval"; Notify(); });
            // Request UAC while the app is still open. Only the existing authenticated
            // installation worker may perform a machine-scope update.
            await ElevatedInstallWorker.PrepareAdministratorAsync(arguments.TrustedPublisherKeySha256, token, plan.Manifest.Id);
        }
        if (ready is null) return;
        await game.OnUiAsync(() => { Status = "Waiting for " + SetupProductName + " to close"; Notify(); });
        token.ThrowIfCancellationRequested();
        ready.Set();
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(45) &&
            TryReadDependency(arguments.WaitForPid!.Value, arguments.WaitForStartTicks, out _, out _))
            await Task.Delay(150, token);
        // Never close the supplied PID. If still running, the usual file-based
        // guard below can ask the user for permission to close affected apps.
    }

    // The original user's setup can serve staged dependencies to the existing
    // download broker. Core still checks each archive's signed length and hash.
    internal sealed class PreparedDependencyTransport(PackageManifest manifest, string packagePath) : IUpdateTransport
    {
        public Task<HttpResponseMessage> GetAsync(Uri uri, long maximumResponseBytes,
            IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dependency = manifest.SharedPackages?.FirstOrDefault(item =>
                new Uri(item.DownloadUrl).AbsoluteUri == uri.AbsoluteUri);
            if (dependency is null || dependency.Size > maximumResponseBytes)
                throw new InvalidDataException("Setup requested a download outside the prepared shared dependencies.");

            var directory = Path.GetDirectoryName(packagePath)!;
            var path = PackageSafety.UnderRoot(directory, "dependencies/" + dependency.Sha256.ToLowerInvariant() + ".hinst");
            PackageSafety.EnsureNoReparsePoints(path);
            if (!File.Exists(path))
                throw new InvalidDataException("A bundled dependency is missing. Download and extract the complete setup or prepare the update again from the application.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    131072, FileOptions.Asynchronous | FileOptions.SequentialScan))
            });
        }
    }
}
