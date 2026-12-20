using System.Diagnostics;
using System.Security.Cryptography;
using HeirowInstaller.Core;
using HeirowUpdater.SocketJack;

namespace HeirowInstaller.Desktop;

internal static class VerifiedUpdateLaunch
{
    internal static void CleanEnvironment(ProcessStartInfo start, string? cookie, string? token)
    {
        ApplicationUpdater.SetSessionEnvironment(start, null, null, replace: false);
        foreach (var name in start.Environment.Keys.Where(key => key.StartsWith("SOCKETJACK_BOOTSTRAP_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        foreach (var name in new[] { cookie, token, "SOCKETJACK_PUBLISHER_TOKEN", "SOCKETJACK_PUBLISHER_COOKIE",
            "SOCKETJACK_DOWNLOAD_TOKEN", "SOCKETJACK_DOWNLOAD_COOKIE", "HEIROWINSTALLER_PREPARED_READY" })
            if (name is not null) start.Environment.Remove(name);
    }

    // Keep the read-only handle through Process.Start so the checked image cannot be replaced.
    internal static FileStream? OpenVerifiedImage(PackageReader package, string productId, string version,
        string directory, string publisher, string manifestSha256)
    {
        package.VerifySignature(publisher, true);
        var manifest = package.Manifest;
        if (!PackageSafety.HashEquals(package.ReadSignedManifestSha256(), manifestSha256) ||
            !productId.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase) || manifest.Version != version ||
            manifest.ApplicationLaunch?.RequiresAdministrator == true || !manifest.EntryPoint.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        var payload = manifest.Payload.SingleOrDefault(file => file.TargetRoot is null &&
            file.Path.Equals(manifest.EntryPoint, InstallerPlatform.PathComparison));
        if (payload is null) return null;
        var path = PackageSafety.UnderRoot(directory, manifest.EntryPoint);
        PackageSafety.EnsureNoReparsePoints(path);
        var image = File.OpenRead(path);
        try
        {
            if (image.Length == payload.Size && PackageSafety.HashEquals(Convert.ToHexString(SHA256.HashData(image)), payload.Sha256))
                return image;
        }
        catch { image.Dispose(); throw; }
        image.Dispose();
        return null;
    }
}
