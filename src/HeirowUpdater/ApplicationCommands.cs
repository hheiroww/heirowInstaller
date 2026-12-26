using System.Diagnostics;
using System.Text.Json;
using HeirowInstaller.Core;
using HeirowInstaller.Desktop;
using HeirowInstaller.Publishing;
using HeirowUpdater.SocketJack;

namespace HeirowUpdater;

internal static class ApplicationCommands
{
    private static readonly Uri AccountOrigin = new("https://socketjack.com/");

    internal static async Task<int> RunAsync(string command, UpdaterProgram.Arguments args, CancellationToken token)
    {
        if (command is "repair" or "uninstall") return await MaintainAsync(command, args, token);
        string configurationPath;
        UpdateCompanionConfiguration configuration;
        try
        {
            configurationPath = Path.GetFullPath(args.Require("config"));
            configuration = ApplicationUpdater.ReadConfiguration(configurationPath, args.Has("allow-loopback"), requireEntryPoint: command is not ("after-exit" or "stop"));
        }
        catch (Exception error) when (error is not OperationCanceledException && command == "check-for-updates" && !args.Has("no-prompt"))
        {
            await NativeManualUpdateFeedback.ShowStartupFailureAsync(token);
            throw;
        }
        if (command == "stop")
        {
            var found = await UpdateCompanionControl.StopAsync(configuration, token);
            Console.WriteLine(JsonSerializer.Serialize(new { status = found ? "stop-requested" : "not-watching", productId = configuration.ProductId }, InstallerJson.Options));
            return 0;
        }
        string? Acceptance(string key, string variable) => args.Get(key) ?? (configuration.Isolated ? System.Environment.GetEnvironmentVariable(variable) : null);
        var acceptanceChoice = Acceptance("prompt-choice", "HEIROWUPDATER_TEST_CHOICE");
        var capture = Acceptance("capture", "HEIROWUPDATER_TEST_CAPTURE");
        var promptReport = Acceptance("prompt-report", "HEIROWUPDATER_TEST_PROMPT_REPORT");
        string? PromptChoice()
        {
            var file = configuration.Isolated ? System.Environment.GetEnvironmentVariable("HEIROWUPDATER_TEST_CHOICE_FILE") : null;
            return file is not null && File.Exists(file) ? File.ReadAllText(file).Trim() : acceptanceChoice;
        }
        if (acceptanceChoice is not null && !configuration.Isolated) throw new ArgumentException("Automated prompt choices require an explicit isolated acceptance fixture.");
        if (command == "launch")
        {
            var root = configuration.InstallDirectory;
            var start = new ProcessStartInfo(PackageSafety.UnderRoot(root, configuration.EntryPoint))
            { UseShellExecute = false, WorkingDirectory = PackageSafety.ResolveWorkingDirectory(root, configuration.LaunchWorkingDirectory) };
            foreach (var argument in args.ApplicationArguments) start.ArgumentList.Add(argument);
            using var application = Process.Start(start) ?? throw new InvalidOperationException("The application did not start.");
            using var companion = StartWatcher(configuration, configurationPath, application, args);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "launched", applicationPid = application.Id, applicationStart = application.StartTime.ToUniversalTime().Ticks, companionPid = companion.Id }, InstallerJson.Options));
            return 0;
        }
        int? pid = args.Get("application-pid") is { } pidText ? int.Parse(pidText, System.Globalization.CultureInfo.InvariantCulture) : null;
        long? ticks = args.Get("application-start") is { } ticksText ? long.Parse(ticksText, System.Globalization.CultureInfo.InvariantCulture) : null;
        await using var manualFeedback = new NativeManualUpdateFeedback(configuration, configurationPath);
        var account = OperatingSystem.IsWindows() && UsesInstallerAccount(configuration) ? new RememberedPublisherAccount(AccountOrigin) : null;
        using var request = command == "install-from-app" ? await ApplicationApproval.OpenAsync(configuration, args, token) : null;
        var manual = command == "check-for-updates" || request is not null;
        var showFailure = manual;
        CompactUpdateProgress? progress = null;
        InteractiveApplicationUpdate? approved = null;
        var options = new ApplicationLifecycleOptions { AllowLoopback = args.Has("allow-loopback"), NoPrompt = args.Has("no-prompt"),
            ApplicationHost = args.Get("application-host"), StatusPath = Acceptance("status-file", "HEIROWUPDATER_TEST_STATUS_FILE"), DownloadDirectory = args.Get("download-directory"),
            FromApplication = request is not null,
            StatusChanged = request is null ? manualFeedback.ObserveStatus : null,
            ManualStatusChangedAsync = request is null ? manualFeedback.StatusChangedAsync : null,
            InteractiveStateChanged = interactive => showFailure = interactive,
            RestoreRememberedSessionAsync = account is null ? null : async (profile, cancellation) =>
            {
                if (!UsesInstallerAccount(profile)) return null;
                using var remembered = await account.RestoreAsync(cancellationToken: cancellation);
                return remembered is null ? null : new ApplicationSessionSnapshot(bearerToken: remembered.AccessToken);
            },
            RunningApplicationsPrompt = (request, cancellation) => NativeUpdatePrompt.ShowRunningApplicationsAsync(request, configuration, configurationPath, cancellation)
        };
        async Task<ApplicationUpdateChoice> ConfirmUpdateAsync(ApplicationUpdatePrompt context, CancellationToken cancellation)
        {
            var profile = context.Application;
            var feed = context.Update.Feed;
            var interactive = request is not null || OperatingSystem.IsWindows() && !profile.Isolated &&
                InteractiveApplicationUpdate.Requested(command, args, 1, InstallerEngine.IsElevated);
            var reopen = interactive && profile.SharedRuntime is not null && feed.TargetManifestSha256 is not null &&
                !UpdaterHostResolver.IsProcessInsideDirectory(profile.InstallDirectory) &&
                BootstrapProcessTrust.IsTrustedUpdaterProcess(profile, ApplicationUpdater.ResolveExecutable(profile));
            // Scope the approval to processes that predate the warning. Never pass it
            // through the command line or the staged helper to a later process scan.
            var shownAt = DateTime.UtcNow.Ticks;
            var choice = request?.Confirm(feed, reopen) ??
                await NativeUpdatePrompt.ShowAsync(context with { ReopenAfterUpdate = reopen }, PromptChoice(), capture, promptReport, cancellation, configurationPath);
            if (choice == ApplicationUpdateChoice.UpdateNow && interactive)
            {
                options.UpdateProgress = progress = new CompactUpdateProgress(profile.Name);
                if (reopen) approved = new(profile.ProductId, profile.Scope, profile.StateRoot, profile.InstallDirectory,
                    profile.PublisherKeySha256, feed.Version, feed.TargetManifestSha256!, profile.CookieEnvironmentVariable, profile.TokenEnvironmentVariable);
            }
            if (request is not null)
                options.CloseReviewedApplicationsAsync = request.CheckLocksAsync;
            else if (choice == ApplicationUpdateChoice.UpdateNow && OperatingSystem.IsWindows() &&
                !options.NoPrompt && !args.Has("silent") && !configuration.Isolated && context.ApplicationRunning)
            {
                var target = RunningApplicationTarget.FromConfiguration(context.Application)
                    .WithWaitOnlyProcesses(ApplicationHostRegistry.LiveHosts(context.Application))
                    .WithWaitOnlyExecutables(context.HostExecutable is { } host ? [host] : []);
                var review = ReviewedApplicationClosure.Once(target, shownAt, options.RunningApplicationsPrompt!);
                options.CloseReviewedApplicationsAsync = (guard, ct) => guard.EnsureClosedAsync(target, review, ct);
            }
            return choice;
        }
        try
        {
            using var result = await ApplicationUpdater.RunAsync(configurationPath, pid, ticks, manual, options, ConfirmUpdateAsync, token);
            if (request is not null && result.Handoff is null) return result.Status is "already-watching" or "update-staged" ? 32 : 1;
            if (result.Status == "manual-requested") NativeManualUpdateFeedback.TryActivateExisting(configuration, result.ManualRequestId);
            if (result.Handoff is not null)
            {
                progress?.Report(new("prepare", "", 0, 0));
                var observe = approved is not null && result.Handoff.ArgumentList.Contains("--owner-pipe") &&
                    result.Handoff.ArgumentList[0] is "apply-files" or "apply-incremental";
                if (observe) result.Handoff.ArgumentList.Add("--interactive");
                if (request is not null)
                {
                    if (!observe || result.Handoff.ArgumentList[0] != "apply-files")
                        throw new InvalidDataException("The interactive file helper is unavailable.");
                    request.BindWait(result.Handoff);
                }
                using var helper = Process.Start(result.Handoff) ?? throw new InvalidOperationException("Windows did not start the trusted application update helper.");
                try
                {
                    if (observe && helper.StartInfo.RedirectStandardOutput) helper.BeginOutputReadLine();
                    if (observe && helper.StartInfo.RedirectStandardError) helper.BeginErrorReadLine();
                    // Retain the original named-event handle until the copied helper
                    // acknowledges its own observer, including cold bundle extraction.
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
                    while (!File.Exists(result.HandoffReadyPath))
                    {
                        if (helper.HasExited) throw new InvalidOperationException("The trusted update helper exited before accepting maintenance cancellation.");
                        if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("The trusted update helper did not become ready in time.");
                        await Task.Delay(100, token);
                    }
                    if (result.StopMonitor?.StopRequested == true)
                    {
                        result.Status = "stopped";
                        if (options.StatusPath is { } statusPath) await UpdaterSchedule.WriteJsonAsync(statusPath, result, CancellationToken.None);
                    }
                    else if (observe && InteractiveApplicationUpdate.Accepted(result.HandoffReadyPath!))
                    {
                        // Retain lifecycle ownership only when this exact helper has explicitly
                        // acknowledged that it need not wait for the external progress owner.
                        await UpdaterOwnerHandshake.WaitForAcceptanceAsync(result.Handoff, token);
                        if (request is not null)
                        {
                            if (helper.HasExited) throw new OperationCanceledException();
                            await request.ReadyAsync(token);
                        }
                        if (!helper.HasExited) await ApplicationUpdater.MarkHandoffAsync(result.LifecycleStatePath!, helper, token);
                        var updated = await InteractiveApplicationUpdate.ObserveAsync(helper, result.HandoffReadyPath!, progress!, token);
                        if (result.StopMonitor!.StopRequested || helper.ExitCode == 130) return 130;
                        if (helper.ExitCode != 0) return helper.ExitCode;
                        if (!approved!.Matches(updated)) return updated?.RebootRequired == true ? 3010 : 1;
                        result.Status = "updated";
                        result.Available = false;
                        result.CurrentVersion = approved.Version;
                        await UpdaterSchedule.TryPublishFeedbackAsync(() => UpdaterSchedule.WriteJsonAsync(
                            options.StatusPath ?? Path.Combine(ApplicationUpdater.StateDirectory(configuration), "status.json"), result, token));
                        result.Ownership?.Dispose();
                        result.Ownership = null;
                        approved.Reopen(updated, progress!, result.StopMonitor.Token, options.ApplicationHost, applicationManagesChecks: request is not null);
                    }
                    else if (request is not null) throw new OperationCanceledException("The helper cannot coordinate the application restart.");
                    else await ApplicationUpdater.MarkHandoffAsync(result.LifecycleStatePath!, helper, token);
                }
                catch { result.StopMonitor?.RequestStop(); throw; }
            }
            Console.WriteLine(JsonSerializer.Serialize(result, InstallerJson.Options));
            return 0;
        }
        catch (ApplicationFilesInUseException) when (request is not null) { return 33; }
        catch (System.ComponentModel.Win32Exception error) when (request is not null && error.NativeErrorCode == 1223) { return 130; }
        catch (HttpRequestException error) when (request is not null && error.StatusCode == System.Net.HttpStatusCode.Unauthorized) { return 34; }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (request is not null || !showFailure)
            {
                Console.Error.WriteLine("The background update check could not finish.");
                return 1;
            }
            if (options.StatusPath is { } statusPath)
                await UpdaterSchedule.WriteJsonAsync(statusPath, new { status = "error", productId = configuration.ProductId, error = error.Message }, CancellationToken.None);
            if (!options.NoPrompt && !manualFeedback.HasShownError)
            {
                if (manualFeedback.WindowFailed) await NativeManualUpdateFeedback.ShowStartupFailureAsync(token, configuration);
                else if (!configuration.Isolated) await NativeUpdatePrompt.ShowFailureAsync(configuration, configurationPath, error, token);
            }
            throw;
        }
        finally { progress?.Dispose(); }
    }

    internal static Process StartWatcher(UpdateCompanionConfiguration configuration, string configurationPath, Process application,
        UpdaterProgram.Arguments? args = null, IDictionary<string, string?>? cleanEnvironment = null)
    {
        var watcher = new ProcessStartInfo(ApplicationUpdater.ResolveExecutable(configuration))
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = configuration.InstallDirectory };
        watcher.ArgumentList.Add("after-exit");
        void Value(string name, string value) { watcher.ArgumentList.Add(name); watcher.ArgumentList.Add(value); }
        Value("--config", configurationPath); Value("--application-pid", application.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Value("--application-start", application.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (cleanEnvironment is not null)
        {
            watcher.Environment.Clear();
            foreach (var variable in cleanEnvironment) watcher.Environment[variable.Key] = variable.Value;
        }
        if (args is not null)
        {
            foreach (var flag in new[] { "allow-loopback", "isolated" }) if (args.Has(flag)) watcher.ArgumentList.Add("--" + flag);
            foreach (var option in new[] { "status-file", "prompt-choice", "capture", "prompt-report" }) if (args.Get(option) is { } value) Value("--" + option, value);
        }
        return Process.Start(watcher) ?? throw new InvalidOperationException("The optional application updater did not start.");
    }

    private static bool UsesInstallerAccount(UpdateCompanionConfiguration configuration) =>
        !configuration.Isolated && configuration.ProductId.Equals("heirowinstaller", StringComparison.OrdinalIgnoreCase) &&
        configuration.AuthApplication == "heirowinstaller" && new Uri(configuration.CredentialOrigin) == AccountOrigin &&
        new Uri(configuration.FeedUrl).GetLeftPart(UriPartial.Authority) == AccountOrigin.GetLeftPart(UriPartial.Authority);

    private static async Task<int> MaintainAsync(string command, UpdaterProgram.Arguments args, CancellationToken token)
    {
        var id = args.Positionals.ElementAtOrDefault(1) ?? throw new ArgumentException("Choose the installed application ID.");
        var product = InstallerEngine.ListInstalled(args.Get("state-root")).FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("The application is not installed.");
        if (product.Scope == "machine" && !product.Isolated && !InstallerEngine.IsElevated)
        {
            var start = new ProcessStartInfo(System.Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            start.ArgumentList.Add(command); start.ArgumentList.Add(id);
            foreach (var flag in new[] { "silent", "no-prompt" }) if (args.Has(flag)) start.ArgumentList.Add("--" + flag);
            if (args.Get("state-root") is { } root) { start.ArgumentList.Add("--state-root"); start.ArgumentList.Add(root); }
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Windows did not start application maintenance.");
            await child.WaitForExitAsync(token); return child.ExitCode;
        }
        var identity = NativeUpdatePrompt.MaintenanceIdentity(product, args.Get("state-root"));
        var options = new InstallOptions { StateRoot = args.Get("state-root"), Scope = product.Scope, Isolated = product.Isolated, Silent = args.Has("silent"), InstallerPath = System.Environment.ProcessPath,
            RunningApplicationsPrompt = args.Has("silent") || args.Has("no-prompt") ? null
                : (request, cancellation) => NativeUpdatePrompt.ShowRunningApplicationsAsync(request, identity, null, cancellation) };
        InstallResult result;
        if (command == "repair" && Path.GetExtension(product.PackagePath).Equals(".hmeta", StringComparison.OrdinalIgnoreCase))
        {
            var target = UpdaterTarget.FromInstalled(product, args.Get("state-root"));
            var progress = new MaintenanceProgress();
            using var sessions = await TargetUpdateSessions.CreateAsync([target], new ScheduleConfiguration(), product.Isolated, token);
            result = await sessions[target].RunAsync(client => client.RepairAsync(target, options, progress, token), token);
        }
        else result = command == "repair" ? await new InstallerEngine().RepairAsync(id, options, cancellationToken: token) : await new InstallerEngine().UninstallAsync(id, options, cancellationToken: token);
        return result.RebootRequired ? 3010 : 0;
    }
    private sealed class MaintenanceProgress : IProgress<InstallProgress>
    {
        public void Report(InstallProgress value) => Console.Error.WriteLine($"[{value.Phase}] {value.Message}");
    }
}
