using System.Diagnostics;
using HeirowInstaller.Core;
using HeirowInstaller.Desktop;
using HeirowUpdater.SocketJack;

namespace HeirowInstaller.App;

/// <summary>The receipt-bound launch used by Finish and the medium-integrity post-install action.</summary>
internal static class InstalledApplicationLaunch
{
    internal static bool ReopenUpdate(InstallResult result, string productId, string version, string scope, string directory,
        string? stateRoot, string publisher, string manifestSha256, bool isolated, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || InstallerEngine.IsElevated || token.IsCancellationRequested ||
            !result.Success || result.RebootRequired || result.Version != version || result.ProductId != productId ||
            !directory.Equals(result.InstallDirectory, InstallerPlatform.PathComparison)) return false;
        var installed = InstallerEngine.ListInstalled(stateRoot).SingleOrDefault(item => item.Scope == scope && item.Id == productId);
        if (installed is null || installed.Isolated != isolated || installed.IsMsi || installed.IsExecutable ||
            installed.Version != version || !directory.Equals(installed.InstallDirectory, InstallerPlatform.PathComparison) ||
            !PackageSafety.HashEquals(installed.PublisherKeySha256 ?? "", publisher)) return false;
        PackageSafety.EnsureNoReparsePoints(installed.PackagePath);
        using var package = PackageReader.Open(installed.PackagePath);
        using var image = VerifiedUpdateLaunch.OpenVerifiedImage(package, productId, version, directory, publisher, manifestSha256);
        if (image is null) return false;
        var manifest = package.Manifest;
        if (!installed.Files.Any(file => file.TargetRoot is null && file.Path.Equals(manifest.EntryPoint, InstallerPlatform.PathComparison)))
            return false;
        var start = new ProcessStartInfo(image.Name) { UseShellExecute = false, CreateNoWindow = isolated,
            WorkingDirectory = PackageSafety.ResolveWorkingDirectory(directory, manifest.LaunchWorkingDirectory) };
        VerifiedUpdateLaunch.CleanEnvironment(start, manifest.UpdateCompanion?.CookieEnvironmentVariable, manifest.UpdateCompanion?.TokenEnvironmentVariable);
        var host = manifest.ApplicationLaunch is { } launch ? PackageSafety.UnderRoot(directory, launch.ExecutablePath) : null;
        if (ApplicationProcesses.AnyRunning(image.Name, host)) return true;
        if (token.IsCancellationRequested) return false;
        using var application = Process.Start(start);
        return application is not null;
    }

    internal static ProcessStartInfo Create(InstalledProduct product, bool updaterEnabled)
    {
        using var package = PackageReader.Open(product.PackagePath);
        package.VerifySignature(product.PublisherKeySha256, product.PublisherKeySha256 is not null);
        var manifest = package.Manifest;
        if (manifest.Id != product.Id || manifest.Version != product.Version || manifest.EntryPoint.Length == 0)
            throw new InvalidDataException("The installed application differs from its verified repair package.");
        var executable = PackageSafety.UnderRoot(product.InstallDirectory, manifest.EntryPoint);
        if (!File.Exists(executable)) throw new FileNotFoundException("The installed application executable is missing.", executable);
        if (product.Files.FirstOrDefault(file => file.Path.Equals(manifest.EntryPoint, StringComparison.OrdinalIgnoreCase)) is { } owned &&
            !PackageSafety.HashEquals(PackageSafety.HashFile(executable), owned.Sha256))
            throw new InvalidDataException("The installed application changed after installation. Repair it before opening it.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = true,
            WorkingDirectory = PackageSafety.ResolveWorkingDirectory(product.InstallDirectory, manifest.LaunchWorkingDirectory) };
        if (updaterEnabled && manifest.UpdateCompanion is { } companion)
        {
            var profilePath = PackageSafety.UnderRoot(product.InstallDirectory, companion.ConfigurationPath);
            _ = ApplicationUpdater.ReadConfiguration(profilePath);
            start.FileName = UpdaterHostResolver.FindExecutable(executable, product.InstallDirectory)
                ?? throw new FileNotFoundException("The optional updater is missing. Repair this application before opening it.");
            start.ArgumentList.Add("launch"); start.ArgumentList.Add("--config"); start.ArgumentList.Add(profilePath);
        }
        return start;
    }
}
