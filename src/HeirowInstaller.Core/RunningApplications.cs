using System.ComponentModel;
using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace HeirowInstaller.Core;

public enum RunningApplicationsChoice { CloseAppsAndContinue, Cancel, CheckAgain, ForceCloseListedApps }

/// <summary>A process observed using this application's exact executable or installed resources.</summary>
public sealed record RunningApplication(int ProcessId, long StartTimeUtcTicks, string ExecutablePath,
    string DisplayName, string AffectedPath, string Kind, bool CanRequestClose)
{
    public bool CanForceClose { get; init; }
}

public sealed record RunningApplicationsRequest(string ProductId, string ProductName, string Operation,
    IReadOnlyList<RunningApplication> Applications, bool IsRetry, string Message)
{
    public bool InspectionTimedOut { get; init; }
    /// <summary>Correlates retries and the terminal notification for one process guard.</summary>
    public string GuardId { get; init; } = "";
    /// <summary>Informational only: the guard has ended. The callback's return value is ignored.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Completed { get; init; }
    /// <summary>UI adapters opt in during a prompt; legacy consent callbacks receive no terminal event.</summary>
    [JsonIgnore]
    public bool NotifyCompletion { get; set; }
}

public sealed class RunningApplicationsException : InvalidOperationException
{
    public IReadOnlyList<RunningApplication> Applications { get; }
    public RunningApplicationsException(IReadOnlyList<RunningApplication> applications)
        : base("Close the applications using this installation and try again: " +
            string.Join(", ", applications.Select(x => $"{x.DisplayName} (PID {x.ProcessId})"))) => Applications = applications;
}

/// <summary>Constructed from verified package/profile metadata; a PID or host name is never a closure target.</summary>
public sealed class RunningApplicationTarget
{
    public string ProductId { get; }
    public string ProductName { get; }
    public string Operation { get; }
    public string InstallDirectory { get; }
    public string? ExecutablePath { get; }
    public IReadOnlyList<string> AffectedResourceFiles { get; }
    /// <summary>Exact selected package files to inspect; null preserves legacy directory discovery.</summary>
    public IReadOnlyList<string>? InspectionResourceFiles { get; private init; }
    public IReadOnlyList<string> WaitOnlyExecutables { get; } = [];
    public IReadOnlyList<RunningApplication> WaitOnlyProcesses { get; private init; } = [];
    internal IReadOnlySet<string> ExcludedExecutables { get; }
    internal string? DeferredMachineMsi { get; private init; }
    public IReadOnlySet<string> OwnedApplicationImages { get; }

    private RunningApplicationTarget(string id, string name, string operation, string directory, string entryPoint,
        IEnumerable<string> resources, IEnumerable<string> excluded, IEnumerable<string>? ownedImages = null,
        IEnumerable<string>? inspectionResources = null)
    {
        PackageSafety.ValidateId(id);
        ProductId = id; ProductName = name; Operation = operation;
        InstallDirectory = Path.GetFullPath(directory);
        PackageSafety.EnsureNoReparsePoints(InstallDirectory);
        var folderRoots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86,
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.UserProfile };
        if (Path.GetDirectoryName(InstallDirectory) is null || IsSystemPath(InstallDirectory) ||
            folderRoots.Select(Environment.GetFolderPath).Any(x => x.Length > 0 && x.Equals(InstallDirectory, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("An application process guard requires an application directory outside Windows system directories.");
        ExecutablePath = entryPoint.Length == 0 ? null : PackageSafety.UnderRoot(InstallDirectory, entryPoint);
        AffectedResourceFiles = resources.Select(ValidateResourceFile).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        ExcludedExecutables = excluded.ToHashSet(StringComparer.OrdinalIgnoreCase);
        OwnedApplicationImages = (ownedImages ?? []).Select(ValidateResourceFile)
            .Concat(ExecutablePath is null ? [] : [ExecutablePath]).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        InspectionResourceFiles = inspectionResources?.Select(ValidateResourceFile).Concat(AffectedResourceFiles)
            .Concat(OwnedApplicationImages).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static RunningApplicationTarget FromPlan(InstallPlan plan, string operation = "install") =>
        FromPlan(plan, operation, isolated: false);

    public static RunningApplicationTarget FromPlan(InstallPlan plan, string operation, bool isolated) =>
        FromManifest(plan.Manifest, plan.InstallDirectory, operation, plan.Features, plan.Scope, isolated);

    public static RunningApplicationTarget FromManifest(PackageManifest manifest, string installDirectory,
        string operation = "install", IEnumerable<string>? features = null) =>
        FromManifest(manifest, installDirectory, operation, features, manifest.Scope, isolated: false);

    public static RunningApplicationTarget FromManifest(PackageManifest manifest, string installDirectory,
        string operation, IEnumerable<string>? features, string scope, bool isolated)
    {
        var selected = (features ?? manifest.Features.Where(x => x.Default || x.Required).Select(x => x.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excluded = manifest.Services.Select(x => PackageSafety.UnderRoot(installDirectory, x.Executable)).ToList();
        if (manifest.UpdateCompanion is { } companion) excluded.Add(PackageSafety.UnderRoot(installDirectory, companion.ExecutablePath));
        var owned = manifest.Payload.Where(file => file.TargetRoot != null && InstallerEngine.IsSelected(file.Feature, selected) &&
            Path.GetFileName(file.Path).Equals(Path.GetFileName(manifest.EntryPoint), StringComparison.OrdinalIgnoreCase))
            .Select(file => PayloadDestinations.Resolve(manifest, installDirectory, scope, isolated, file))
            .Concat(manifest.ApplicationLaunch is { } launch ? [PackageSafety.UnderRoot(installDirectory, launch.ExecutablePath)] : Array.Empty<string>()).ToArray();
        return new(manifest.Id, manifest.Name, operation, installDirectory, manifest.EntryPoint,
            manifest.AffectedResources.Where(x => InstallerEngine.IsSelected(x.Feature, selected))
                .Select(x => ResolveResourceFile(x.Path, installDirectory))
                .Concat(owned), excluded, owned,
            manifest.Payload.Count == 0 || manifest.LegacyMsi is not null || manifest.LegacyExecutable is not null
                ? null : manifest.Payload.Where(file => IsResourceExtension(file.Path) &&
                InstallerEngine.IsSelected(file.Feature, selected) && !SharedUpdaterRuntime.IsRuntimePayload(manifest, file.Path))
                .Select(file => PayloadDestinations.Resolve(manifest, installDirectory, scope, isolated, file)));
    }

    public static RunningApplicationTarget FromConfiguration(UpdateCompanionConfiguration configuration, string operation = "update") =>
        new(configuration.ProductId, configuration.Name, operation, configuration.InstallDirectory, configuration.EntryPoint,
            configuration.AffectedResourceFiles, [PackageSafety.UnderRoot(configuration.InstallDirectory, "heirowUpdater.exe")],
            configuration.VerifiedOwnedApplicationImages, configuration.VerifiedInspectionResourceFiles)
        { DeferredMachineMsi = configuration.VerifiedMachineMsiProductCode };

    private RunningApplicationTarget(RunningApplicationTarget source, IReadOnlyList<string> waitOnly)
    {
        ProductId = source.ProductId; ProductName = source.ProductName; Operation = source.Operation;
        InstallDirectory = source.InstallDirectory; ExecutablePath = source.ExecutablePath;
        AffectedResourceFiles = source.AffectedResourceFiles; ExcludedExecutables = source.ExcludedExecutables;
        InspectionResourceFiles = source.InspectionResourceFiles;
        DeferredMachineMsi = source.DeferredMachineMsi;
        OwnedApplicationImages = source.OwnedApplicationImages;
        WaitOnlyExecutables = waitOnly;
        WaitOnlyProcesses = source.WaitOnlyProcesses;
    }

    internal bool Covers(RunningApplicationTarget other) =>
        ProductId == other.ProductId && Operation == other.Operation && InstallDirectory == other.InstallDirectory &&
        ExecutablePath == other.ExecutablePath && DeferredMachineMsi == other.DeferredMachineMsi &&
        other.WaitOnlyExecutables.Count == 0 && other.WaitOnlyProcesses.Count == 0 &&
        OwnedApplicationImages.SetEquals(other.OwnedApplicationImages) && ExcludedExecutables.SetEquals(other.ExcludedExecutables) &&
        AffectedResourceFiles.SequenceEqual(other.AffectedResourceFiles, InstallerPlatform.PathComparer) &&
        InspectionResourceFiles is { } files && other.InspectionResourceFiles is { } incoming &&
        files.ToHashSet(InstallerPlatform.PathComparer).SetEquals(incoming);

    internal RunningApplicationTarget RetainUnchangedFiles(IEnumerable<string> retained)
    {
        if (InspectionResourceFiles is null) return this;
        var skip = retained.ToHashSet(InstallerPlatform.PathComparer);
        skip.ExceptWith(AffectedResourceFiles);
        skip.ExceptWith(OwnedApplicationImages);
        skip.ExceptWith(WaitOnlyExecutables);
        skip.ExceptWith(WaitOnlyProcesses.Select(process => process.ExecutablePath));
        return new(this, WaitOnlyExecutables)
        {
            InspectionResourceFiles = InspectionResourceFiles.Where(path => !skip.Contains(path)).ToArray()
        };
    }

    /// <summary>Registered host paths can require manual closure, but never authorize sending a close request.</summary>
    public RunningApplicationTarget WithWaitOnlyExecutables(IEnumerable<string> executables) =>
        new(this, WaitOnlyExecutables.Concat(executables).Select(ValidateResourceFile).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

    /// <summary>A dependency on one exact process never grants closure authority to it or other users of its executable.</summary>
    public RunningApplicationTarget WithWaitOnlyProcesses(IEnumerable<RunningApplication> processes)
    {
        var identities = WaitOnlyProcesses.Concat(processes).Select(identity =>
        {
            if (identity.ProcessId <= 0 || identity.StartTimeUtcTicks <= 0 || !Path.IsPathFullyQualified(identity.ExecutablePath))
                throw new InvalidDataException("A wait-only dependency requires an exact process identity.");
            var image = Path.GetFullPath(identity.ExecutablePath); PackageSafety.EnsureNoReparsePoints(image);
            return identity with { ExecutablePath = image, Kind = "manual", CanRequestClose = false, CanForceClose = false };
        }).DistinctBy(x => (x.ProcessId, x.StartTimeUtcTicks)).ToArray();
        if (identities.Length > 16) throw new InvalidDataException("Too many explicit updater process dependencies.");
        return new(this, WaitOnlyExecutables) { WaitOnlyProcesses = identities };
    }

    /// <summary>Only fixed Windows folders and the authored application root can be substituted.</summary>
    public static string ResolveResourceFile(string value, string installDirectory)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("An affected resource must name an exact installed file.");
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CommonProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles),
            ["CommonProgramFiles(x86)"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
            ["ProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            ["ProgramFiles(x86)"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            ["LocalAppData"] = InstallerPlatform.UserData
        };
        value = value.Replace("{app}", Path.GetFullPath(installDirectory), StringComparison.OrdinalIgnoreCase);
        value = Regex.Replace(value, "%([^%]+)%", match => folders.TryGetValue(match.Groups[1].Value, out var folder) && folder.Length > 0
            ? folder : throw new InvalidDataException("Unsupported affected-resource folder variable."));
        return ValidateResourceFile(value);
    }

    internal static string ValidateResourceFile(string value)
    {
        if (value.IndexOfAny(['*', '?', '%', '{', '}', '"', '\0']) >= 0 || !Path.IsPathFullyQualified(value) ||
            value.Split(['/', '\\']).Any(x => x is "." or "..") ||
            (OperatingSystem.IsWindows() && (value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] is not ('\\' or '/'))) ||
            value.Skip(OperatingSystem.IsWindows() ? 2 : 0).Contains(':'))
            throw new InvalidDataException("Affected resources must be exact absolute local file paths without traversal, streams or wildcards.");
        var path = Path.GetFullPath(value);
        if (IsSystemPath(path) || !IsResourceExtension(path) || Directory.Exists(path))
            throw new InvalidDataException("Affected resources must name application executable, library or plugin files outside Windows system directories.");
        PackageSafety.EnsureNoReparsePoints(path);
        return path;
    }

    internal static bool IsResourceExtension(string path) => Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll" or ".vst3" or ".clap";
    internal static bool IsWithin(string path, string directory) => path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static bool IsSystemPath(string path)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return windows.Length > 0 && (path.Equals(windows, StringComparison.OrdinalIgnoreCase) || IsWithin(path, windows));
    }
}

/// <summary>Bounded discovery, normal closure, and confirmed closure of exact owned application identities.</summary>
public static partial class RunningApplications
{
    // Query-only inventory guard. A file in a signed cleanup inventory never grants process closure authority.
    internal static bool HasResourceUsers(IReadOnlyList<string> files)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Legacy staging activity checks require Windows Restart Manager.");
        if (files.Count > 4096) throw new InvalidDataException("Too many legacy staging resources.");
        foreach (var path in files)
        {
            if (!Path.IsPathFullyQualified(path) || RunningApplicationTarget.IsSystemPath(path) || Directory.Exists(path))
                throw new InvalidDataException("A cleanup resource must be an exact application file.");
            PackageSafety.EnsureNoReparsePoints(path);
        }
        foreach (var batch in files.Chunk(256))
            if (RestartManager.Query(batch).Count != 0) return true;
        return false;
    }

    public static Task<IReadOnlyList<RunningApplication>> InspectAsync(RunningApplicationTarget target, CancellationToken cancellationToken = default) =>
        InspectWithinAsync(target, InspectionTimeout, cancellationToken);

    public static async Task EnsureClosedAsync(RunningApplicationTarget target,
        Func<RunningApplicationsRequest, CancellationToken, Task<RunningApplicationsChoice>>? prompt = null,
        CancellationToken cancellationToken = default)
    {
        var retry = false;
        var inspectionTimedOut = false;
        var observerGrace = true;
        IReadOnlyList<RunningApplication> applications = [];
        var guardId = Guid.NewGuid().ToString("N");
        var notifyCompletion = false;
        try
        {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!inspectionTimedOut)
            {
                try { applications = await InspectAsync(target, cancellationToken); }
                catch (TimeoutException) when (prompt is not null) { inspectionTimedOut = true; }
            }
            if (applications.Count == 0 && !inspectionTimedOut)
            {
                // A short quiet interval catches an application restarting during the transition.
                await Task.Delay(750, cancellationToken);
                try { applications = await InspectAsync(target, cancellationToken); }
                catch (TimeoutException) when (prompt is not null) { inspectionTimedOut = true; }
                if (applications.Count == 0 && !inspectionTimedOut) return;
            }
            // The shared Project-Z observer exits on its own after the last client
            // detaches. Give it one bounded chance to finish, including after a
            // foreground app closes. A remaining lock still requires consent.
            if (observerGrace && !inspectionTimedOut && applications.Count > 0 &&
                applications.All(app => app.Kind == "manual" && UpdateProcessGuard.IsObserver(app.ExecutablePath) &&
                    app.ExecutablePath.Equals(app.AffectedPath, InstallerPlatform.PathComparison)))
            {
                observerGrace = false;
                await Task.Delay(1500, cancellationToken);
                continue;
            }
            if (prompt is null) throw new RunningApplicationsException(applications);
            var message = inspectionTimedOut && applications.Count == 0 ? "Windows has not confirmed whether files are in use. Check again to resume safely."
                : inspectionTimedOut ? "Windows took too long to check application status. Check again, close a verified listed app, or cancel."
                : retry
                ? "Some applications are still open or restarted. Save your work, finish any save dialogs, then retry or cancel installation."
                : "These applications use files that must be updated. Save your work before closing them. Applications that cannot be verified must be closed manually.";
            var request = new RunningApplicationsRequest(target.ProductId, target.ProductName, target.Operation, applications, retry, message)
                { InspectionTimedOut = inspectionTimedOut, GuardId = guardId };
            RunningApplicationsChoice choice;
            try { choice = await prompt(request, cancellationToken); }
            finally { notifyCompletion |= request.NotifyCompletion; }
            cancellationToken.ThrowIfCancellationRequested();
            inspectionTimedOut = false;
            if (choice == RunningApplicationsChoice.Cancel)
                throw new OperationCanceledException("Installation cancelled before changing application files.", cancellationToken);
            retry = true;
            if (choice == RunningApplicationsChoice.CheckAgain) continue;
            if (choice == RunningApplicationsChoice.ForceCloseListedApps)
            {
                // This exact displayed snapshot is the entire consent boundary. A blocked
                // read-only RM scan cannot grant authority over other processes or trees.
                applications = applications.Where(application => !application.CanForceClose ||
                    !TryForceClose(target, application, cancellationToken)).ToArray();
                continue;
            }
            if (choice != RunningApplicationsChoice.CloseAppsAndContinue) throw new InvalidDataException("Unknown application-close choice.");
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(CloseAttemptTimeout);
            try { await CloseGracefullyAsync(target, applications, attempt.Token); }
            // An eight-second close attempt already used its entire inspection
            // budget. Return to consent immediately instead of starting another scan.
            catch (TimeoutException) { inspectionTimedOut = true; }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { inspectionTimedOut = true; }
        }
        }
        finally
        {
            if (notifyCompletion && prompt is not null)
            {
                // Presentation cleanup cannot mask a guard failure, alter its result,
                // or hold installation open after a window/IPC peer has disappeared.
                try
                {
                    using var notificationTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await prompt(new(target.ProductId, target.ProductName, target.Operation, [], false, "")
                        { GuardId = guardId, Completed = true }, notificationTimeout.Token).WaitAsync(notificationTimeout.Token);
                }
                catch (Exception) { }
            }
        }
    }

    private static bool SameIdentity(RunningApplication left, RunningApplication right) =>
        left.ProcessId == right.ProcessId && left.StartTimeUtcTicks == right.StartTimeUtcTicks &&
        left.ExecutablePath.Equals(right.ExecutablePath, StringComparison.OrdinalIgnoreCase);

    private static async Task CloseGracefullyAsync(RunningApplicationTarget target, IReadOnlyList<RunningApplication> applications, CancellationToken token)
    {
        var fresh = await InspectWithinAsync(target, CloseAttemptTimeout, token);
        // A replacement process needs new consent; no action runs on the read-only scan worker.
        if (fresh.Any(x => !applications.Any(y => SameIdentity(x, y)))) return;
        foreach (var application in fresh)
        {
            token.ThrowIfCancellationRequested();
            if (application.CanRequestClose) RequestClose(target, application, token);
        }
        while (true)
        {
            await Task.Delay(200, token);
            var remaining = await InspectWithinAsync(target, CloseAttemptTimeout, token);
            if (remaining.Count == 0 || remaining.Any(x => !fresh.Any(y => SameIdentity(x, y)))) return;
        }
    }

    private static IReadOnlyList<RunningApplication> Inspect(RunningApplicationTarget target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return InspectPortable(target, token);
        var resources = new HashSet<string>((target.InspectionResourceFiles ?? target.AffectedResourceFiles).Where(File.Exists), StringComparer.OrdinalIgnoreCase);
        if (target.ExecutablePath is { } entry && File.Exists(entry)) resources.Add(entry);
        // Signed payload paths describe the files maintenance can change. Historical
        // backups and unrelated runtimes under the same root are not update resources.
        if (target.InspectionResourceFiles is null && Directory.Exists(target.InstallDirectory))
        {
            var enumeration = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in Directory.EnumerateFiles(target.InstallDirectory, "*", enumeration))
            {
                token.ThrowIfCancellationRequested();
                if (!RunningApplicationTarget.IsResourceExtension(file)) continue;
                PackageSafety.EnsureNoReparsePoints(file);
                resources.Add(Path.GetFullPath(file));
                if (resources.Count > 8192) throw new InvalidDataException("The application has too many executable resources to inspect safely.");
            }
        }
        if (resources.Count > 8192) throw new InvalidDataException("The application has too many executable resources to inspect safely.");
        var candidates = resources.Count == 0 ? new Dictionary<int, RestartManager.Candidate>() : RestartManager.Query(resources.ToArray());
        // Explicit executable matching also covers very short-lived startup transitions before RM reports the image.
        foreach (var executable in target.WaitOnlyExecutables.Concat(target.OwnedApplicationImages).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
                using (process)
                {
                    token.ThrowIfCancellationRequested();
                    // A matching basename alone does not establish a lock. Restart
                    // Manager candidates still block when their image cannot be read.
                    if (TryReadProcessImage(process.Id, out var image, out var started) &&
                        image.Equals(executable, StringComparison.OrdinalIgnoreCase))
                        candidates.TryAdd(process.Id, new(process.Id, started, "", 0));
                }
        var found = new List<RunningApplication>();
        using var currentProcess = Process.GetCurrentProcess();
        var currentSession = currentProcess.SessionId;
        // The non-elevated updater cannot stop a Session 0 service. Defer only
        // registered MSI services to the elevated engine, which rechecks all
        // locks independently before changing files.
        var deferred = target.DeferredMachineMsi is { } productCode
            ? WindowsMsiServices.Discover(productCode, target.InstallDirectory) : [];
        foreach (var candidate in candidates.Values)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.Id == Environment.ProcessId) continue;
            if (candidate.ApplicationType == 3 && candidate.ServiceName.Length > 0 &&
                !target.WaitOnlyProcesses.Any(p => p.ProcessId == candidate.Id) &&
                deferred.Any(service => service.Name.Equals(candidate.ServiceName, StringComparison.OrdinalIgnoreCase) &&
                    !target.WaitOnlyExecutables.Contains(service.Executable, StringComparer.OrdinalIgnoreCase))) continue;
            try
            {
                using var process = Process.GetProcessById(candidate.Id);
                if (process.HasExited) continue;
                if (candidate.StartTicks == 0) { found.Add(Manual(candidate)); continue; }
                if (process.StartTime.ToUniversalTime().Ticks != candidate.StartTicks) continue;
                var image = process.MainModule?.FileName;
                if (image is null) { found.Add(Manual(candidate)); continue; }
                image = Path.GetFullPath(image); PackageSafety.EnsureNoReparsePoints(image);
                var excluded = target.ExcludedExecutables.Contains(image);
                if (excluded && !target.WaitOnlyExecutables.Contains(image, StringComparer.OrdinalIgnoreCase)) continue;
                var isEntry = target.OwnedApplicationImages.Contains(image);
                string? affected = isEntry ? image : null;
                var plugin = false;
                if (!isEntry)
                    foreach (ProcessModule module in process.Modules)
                    {
                        var modulePath = Path.GetFullPath(module.FileName);
                        if (!resources.Contains(modulePath)) continue;
                        affected ??= modulePath;
                        // Only plugin modules (or explicitly authored library resources) identify an external GUI host.
                        if (Path.GetExtension(modulePath).ToLowerInvariant() is ".vst3" or ".clap" ||
                            target.AffectedResourceFiles.Contains(modulePath, StringComparer.OrdinalIgnoreCase)) plugin = true;
                    }
                affected ??= resources.Contains(image) || target.WaitOnlyExecutables.Contains(image, StringComparer.OrdinalIgnoreCase) ? image : null;
                // RM may report a file handle rather than a mapped module. It can block replacement, but cannot grant closure.
                var waitOnly = target.WaitOnlyExecutables.Contains(image, StringComparer.OrdinalIgnoreCase) ||
                    target.WaitOnlyProcesses.Any(dependency => dependency.ProcessId == candidate.Id && dependency.StartTimeUtcTicks == candidate.StartTicks);
                var safeSession = !excluded && !waitOnly && affected is not null && !RunningApplicationTarget.IsSystemPath(image) &&
                    candidate.ApplicationType is not (3 or 4 or 1000) && process.SessionId == currentSession &&
                    process.SessionId != 0;
                var canClose = safeSession && (isEntry || plugin) && process.MainWindowHandle != IntPtr.Zero;
                var display = candidate.Name.Length > 0 ? candidate.Name : Path.GetFileName(image);
                found.Add(new(candidate.Id, candidate.StartTicks, image, display, affected ?? "Installed resource (manual closure required)",
                    isEntry ? "application" : plugin ? "plugin-host" : "manual", canClose)
                    { CanForceClose = safeSession && isEntry });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException) { found.Add(Manual(candidate)); }
        }
        foreach (var dependency in target.WaitOnlyProcesses)
        {
            token.ThrowIfCancellationRequested();
            if (dependency.ProcessId == Environment.ProcessId || found.Any(x => x.ProcessId == dependency.ProcessId)) continue;
            try
            {
                using var process = Process.GetProcessById(dependency.ProcessId);
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != dependency.StartTimeUtcTicks) continue;
                if (process.MainModule?.FileName is { } image && Path.GetFullPath(image).Equals(dependency.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    found.Add(dependency with { CanRequestClose = false, CanForceClose = false, Kind = "manual" });
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
            { found.Add(dependency with { CanRequestClose = false, CanForceClose = false, Kind = "manual" }); }
        }
        return found.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.ProcessId).ToArray();
    }

    private static IReadOnlyList<RunningApplication> InspectPortable(RunningApplicationTarget target, CancellationToken token)
    {
        var images = target.OwnedApplicationImages.Concat(target.WaitOnlyExecutables).ToHashSet(InstallerPlatform.PathComparer);
        var found = new List<RunningApplication>();
        foreach (var process in Process.GetProcesses())
            using (process)
            {
                token.ThrowIfCancellationRequested();
                if (process.Id == Environment.ProcessId) continue;
                try
                {
                    var image = process.MainModule?.FileName;
                    if (image is null || !images.Contains(Path.GetFullPath(image))) continue;
                    found.Add(new(process.Id, process.StartTime.ToUniversalTime().Ticks, image, Path.GetFileName(image), image, "application", false));
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException) { }
            }
        foreach (var dependency in target.WaitOnlyProcesses)
        {
            try
            {
                using var process = Process.GetProcessById(dependency.ProcessId);
                if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == dependency.StartTimeUtcTicks && !found.Any(x => x.ProcessId == process.Id))
                    found.Add(dependency with { CanRequestClose = false, CanForceClose = false });
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException) { }
        }
        return found;
    }

    private static RunningApplication Manual(RestartManager.Candidate candidate) =>
        new(candidate.Id, candidate.StartTicks, "", candidate.Name.Length > 0 ? candidate.Name : $"Process {candidate.Id}",
            "Installed resource (identity cannot be inspected)", "manual", false);

    private static void RequestClose(RunningApplicationTarget target, RunningApplication application, CancellationToken cancellationToken)
    {
        // A single bounded fresh inspection already checked resources. Never repeat an
        // unbounded RM/module scan on the action path or run late actions on scan workers.
        var verified = application;
        if (!verified.CanRequestClose) return;
        try
        {
            using var process = Process.GetProcessById(verified.ProcessId);
            _ = process.SafeHandle; // Pin the original process object while inspecting its identity.
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != verified.StartTimeUtcTicks) return;
            var image = process.MainModule?.FileName;
            if (image is null || !Path.GetFullPath(image).Equals(verified.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return;
            cancellationToken.ThrowIfCancellationRequested();
            process.CloseMainWindow(); // A refusal/save dialog stays open. No Kill, service stop or Restart Manager shutdown.
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
    }

    private static class RestartManager
    {
        internal sealed record Candidate(int Id, long StartTicks, string Name, int ApplicationType, string ServiceName = "");
        internal static Dictionary<int, Candidate> Query(string[] files)
        {
            var key = new StringBuilder(33);
            var error = RmStartSession(out var session, 0, key);
            if (error != 0) throw new Win32Exception(error, "Unable to inspect applications using the installed files.");
            try
            {
                error = RmRegisterResources(session, (uint)files.Length, files, 0, IntPtr.Zero, 0, null);
                if (error != 0) throw new Win32Exception(error, "Unable to register exact installed resources for inspection.");
                // RmGetList scans all registered files on each call. Supply space
                // for the usual case immediately, including the requesting app.
                uint count = 32;
                for (var attempt = 0; attempt < 5; attempt++)
                {
                    var entries = new ProcessInfo[count];
                    error = RmGetList(session, out var needed, ref count, entries, out _);
                    if (error == 0)
                        return entries.Take((int)count).ToDictionary(x => x.Process.Id, x => new Candidate(x.Process.Id,
                            DateTime.FromFileTimeUtc(((long)x.Process.Start.dwHighDateTime << 32) | (uint)x.Process.Start.dwLowDateTime).Ticks,
                            x.Name ?? "", x.ApplicationType, x.ServiceName ?? ""));
                    if (error != 234) break;
                    count = needed;
                }
                throw new Win32Exception(error, "Unable to finish inspecting applications using installed resources.");
            }
            finally { RmEndSession(session); }
        }

        [StructLayout(LayoutKind.Sequential)] private struct UniqueProcess { public int Id; public System.Runtime.InteropServices.ComTypes.FILETIME Start; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct ProcessInfo
        {
            public UniqueProcess Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
            public int ApplicationType;
            public uint AppStatus;
            public uint SessionId;
            [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
        }
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmRegisterResources(uint session, uint count, string[] files, uint applications, IntPtr processes, uint services, string[]? serviceNames);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? applications, out uint reasons);
        [DllImport("rstrtmgr.dll")] private static extern int RmEndSession(uint session);
    }
}
