using System.Diagnostics;
using System.Globalization;
using HeirowInstaller.Core;
using HeirowInstaller.Desktop;
using HeirowUpdater.SocketJack;

namespace HeirowUpdater;

/// <summary>One authenticated choice from the installed entry point, valid for one signed file transition.</summary>
internal sealed class ApplicationApproval : IDisposable
{
    private readonly UpdaterOwnerHandshake.AuthenticatedOwner owner;
    private readonly Process application;
    private readonly long started;
    private readonly string version, digest;
    private readonly RunningApplicationTarget target;

    private ApplicationApproval(UpdaterOwnerHandshake.AuthenticatedOwner owner, Process application, long started,
        string version, string digest, RunningApplicationTarget target)
    {
        this.owner = owner; this.application = application; this.started = started;
        this.version = version; this.digest = digest; this.target = target;
    }

    internal static async Task<ApplicationApproval> OpenAsync(UpdateCompanionConfiguration profile,
        UpdaterProgram.Arguments args, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || InstallerEngine.IsElevated || profile.Isolated ||
            profile.SharedRuntime is null || profile.UpdateProtocol != "hfiles1" ||
            args.Has("application-host") || args.Has("prompt-choice") || args.Has("download-directory") ||
            args.Has("status-file") || args.Has("allow-loopback") ||
            !InteractiveApplicationUpdate.Requested("install-from-app", args, 1, false) ||
            !BootstrapProcessTrust.IsTrustedUpdaterProcess(profile, ApplicationUpdater.ResolveExecutable(profile)))
            throw new InvalidDataException("An installed application and its verified shared updater are required.");

        var pid = int.Parse(args.Require("owner-pid"), CultureInfo.InvariantCulture);
        var ticks = long.Parse(args.Require("owner-start"), CultureInfo.InvariantCulture);
        var version = args.Require("expected-version");
        var digest = args.Require("target-manifest-sha256");
        var binding = new UpdaterOwnerHandshake.Binding(profile.ProductId, profile.InstallDirectory, profile.StateRoot,
            profile.Scope, digest, version);
        var owner = await UpdaterOwnerHandshake.AuthenticateAsync(args.Require("owner-pipe"), args.Require("owner-nonce"),
            pid, ticks, binding, token) ?? throw new InvalidDataException("Missing application approval.");
        try
        {
            var installed = InstallerEngine.ListInstalled(profile.StateRoot).Single(p => p.Id == profile.ProductId && p.Scope == profile.Scope);
            using var package = PackageReader.Open(installed.PackagePath);
            using var image = VerifiedUpdateLaunch.OpenVerifiedImage(package, profile.ProductId, profile.CurrentVersion,
                profile.InstallDirectory, profile.PublisherKeySha256, package.ReadSignedManifestSha256());
            if (owner.User.IsDifferentAccount || image is null || !installed.RegisteredProduct ||
                !image.Name.Equals(owner.User.ProcessImagePath, InstallerPlatform.PathComparison) ||
                PackageVersion.Parse(version).CompareTo(PackageVersion.Parse(installed.Version)) <= 0)
                throw new InvalidDataException("This update must be selected by the installed application.");
            var target = RunningApplicationTarget.FromConfiguration(profile)
                .WithWaitOnlyProcesses(ApplicationHostRegistry.LiveHosts(profile));
            return new(owner, Process.GetProcessById(pid), ticks, version, digest, target);
        }
        catch { owner.Dispose(); throw; }
    }

    internal static bool Matches(UpdateFeed feed, string version, string digest) =>
        feed.PackageType == "hfiles" && feed.Version == version && feed.TargetManifestSha256 is { } hash &&
        PackageSafety.HashEquals(digest, hash);

    internal ApplicationUpdateChoice Confirm(UpdateFeed feed, bool canReopen)
    {
        if (!canReopen || !Matches(feed, version, digest)) throw new InvalidDataException("Check for updates again.");
        return ApplicationUpdateChoice.UpdateNow;
    }

    internal async Task CheckLocksAsync(UpdateProcessGuard guard, CancellationToken token)
    {
        if (application.HasExited || application.StartTime.ToUniversalTime().Ticks != started)
            throw new OperationCanceledException("The requesting application exited.");
        if ((await guard.InspectAsync(target, token)).Any(p => p.ProcessId != application.Id || p.StartTimeUtcTicks != started))
            throw new ApplicationFilesInUseException();
    }

    internal void BindWait(ProcessStartInfo helper)
    {
        helper.ArgumentList.Add("--application-pid");
        helper.ArgumentList.Add(application.Id.ToString(CultureInfo.InvariantCulture));
        helper.ArgumentList.Add("--application-start");
        helper.ArgumentList.Add(started.ToString(CultureInfo.InvariantCulture));
    }

    // The app keeps its owner pipe open through download, signature checks and UAC.
    // A cancelled request closes the pipe and never receives permission to exit.
    internal Task ReadyAsync(CancellationToken token) => owner.AcceptAsync(token);

    public void Dispose() { application.Dispose(); owner.Dispose(); }
}

internal sealed class ApplicationFilesInUseException : IOException { }
