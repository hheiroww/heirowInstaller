using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using HeirowInstaller.Core;
using HeirowInstaller.Desktop;
using HeirowUpdater.SocketJack;

namespace HeirowUpdater;

/// <summary>Tracks one approved version. Helper status is feedback, never authority to run a file.</summary>
internal sealed record InteractiveApplicationUpdate(string ProductId, string Scope, string StateRoot,
    string Directory, string Publisher, string Version, string ManifestSha256,
    string? PreviousCookieVariable = null, string? PreviousTokenVariable = null)
{
    internal static bool Requested(string command, UpdaterProgram.Arguments args, int count, bool elevated) =>
        !elevated && count == 1 && !args.Has("all") && !args.Has("background") && !args.Has("silent") &&
        !args.Has("no-prompt") && !args.Has("isolated") && !args.Has("allow-unsigned") && !args.Has("elevated-child") &&
        !args.Has("prompt-choice") &&
        (command is "check-for-updates" or "after-exit" or "install-from-app" ||
            command == "update" && args.Has("interactive") && !args.Has("profile") && !args.Has("feed"));

    private sealed record HelperStatus(string Status, bool Observing, InstallProgress? Progress, InstallResult? Result);
    private static HelperStatus? Read(string path)
    {
        try
        {
            PackageSafety.EnsureNoReparsePoints(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return stream.Length is > 0 and <= 65536 ? JsonSerializer.Deserialize<HelperStatus>(stream, InstallerJson.Options) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal static bool Accepted(string path) => Read(path) is { Status: "ready", Observing: true };
    internal static string ProgressPath(string statusPath) => Path.Combine(Path.GetDirectoryName(statusPath)!, "progress.json");

    internal static async Task<InstallResult?> ObserveAsync(Process helper, string readyPath,
        IProgress<InstallProgress> progress, CancellationToken token)
    {
        var path = Path.Combine(Path.GetDirectoryName(readyPath)!, "status.json");
        var progressPath = ProgressPath(path);
        progress.Report(new("install", "", 0, 0));
        var exit = helper.WaitForExitAsync(token);
        while (!exit.IsCompleted)
        {
            if (Read(progressPath) is { Status: "installing", Progress: { } value }) progress.Report(value);
            await Task.WhenAny(exit, Task.Delay(180, token));
        }
        await exit;
        return helper.ExitCode == 0 && Read(path) is { Status: "updated", Result: { } result } ? result : null;
    }

    internal bool Matches(InstallResult? result) => result is { Success: true, RebootRequired: false } &&
        ProductId.Equals(result.ProductId, StringComparison.OrdinalIgnoreCase) && Version == result.Version &&
        Directory.Equals(result.InstallDirectory, InstallerPlatform.PathComparison);

    // Keep a read-only handle through Process.Start so the checked image cannot be replaced.
    internal FileStream? OpenVerifiedImage(PackageReader package) =>
        VerifiedUpdateLaunch.OpenVerifiedImage(package, ProductId, Version, Directory, Publisher, ManifestSha256);

    internal void Reopen(InstallResult? result, IProgress<InstallProgress> progress, CancellationToken token,
        string? previousHost = null, bool applicationManagesChecks = false)
    {
        if (!OperatingSystem.IsWindows() || InstallerEngine.IsElevated || token.IsCancellationRequested || !Matches(result)) return;
        try
        {
            var installed = InstallerEngine.ListInstalled(StateRoot).Single(item => item.Scope == Scope &&
                ProductId.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
            if (installed.Isolated || installed.IsMsi || installed.IsExecutable || installed.Version != Version ||
                !Directory.Equals(installed.InstallDirectory, InstallerPlatform.PathComparison) ||
                !PackageSafety.HashEquals(installed.PublisherKeySha256 ?? "", Publisher)) return;
            PackageSafety.EnsureNoReparsePoints(installed.PackagePath);
            using var package = PackageReader.Open(installed.PackagePath);
            using var image = OpenVerifiedImage(package);
            if (image is null) return;
            var manifest = package.Manifest;
            var executable = image.Name;
            var start = new ProcessStartInfo(executable) { UseShellExecute = false,
                WorkingDirectory = PackageSafety.ResolveWorkingDirectory(Directory, manifest.LaunchWorkingDirectory) };
            VerifiedUpdateLaunch.CleanEnvironment(start, manifest.UpdateCompanion?.CookieEnvironmentVariable, manifest.UpdateCompanion?.TokenEnvironmentVariable);
            if (PreviousCookieVariable is { } cookie) start.Environment.Remove(cookie);
            if (PreviousTokenVariable is { } bearer) start.Environment.Remove(bearer);
            // App-integrated checks supply a process host. It remains a wait-only
            // dependency and is never a launch path or source of arguments.
            if (token.IsCancellationRequested || ApplicationProcesses.AnyRunning(executable, previousHost)) return;
            progress.Report(new("launch", "", 0, 0));
            using var application = Process.Start(start);
            if (application is null || applicationManagesChecks || previousHost is not null || manifest.UpdateCompanion is not { } companion) return;
            var profilePath = PackageSafety.UnderRoot(Directory, companion.ConfigurationPath);
            if (!File.Exists(profilePath)) return;
            var profile = ApplicationUpdater.ReadConfiguration(profilePath);
            if (profile.ProductId != installed.Id || profile.Scope != Scope || profile.CurrentVersion != Version ||
                !PackageSafety.HashEquals(profile.PublisherKeySha256, Publisher) ||
                !Path.GetFullPath(profile.StateRoot).Equals(Path.GetFullPath(StateRoot), InstallerPlatform.PathComparison)) return;
            using var watcher = ApplicationCommands.StartWatcher(profile, profilePath, application, cleanEnvironment: start.Environment);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
            InvalidDataException or CryptographicException or JsonException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            // A failed launch cannot roll back an already committed update.
            Console.Error.WriteLine("The update completed. The application or its update companion could not be opened automatically.");
        }
    }
}
