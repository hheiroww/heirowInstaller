using HeirowInstaller.Core;

namespace HeirowInstaller.Desktop;

/// <summary>One interactive confirmation, scoped to the reviewed product and its existing app instances.</summary>
internal static class ReviewedApplicationClosure
{
    internal const string Warning = "Save your work first. Continuing will force close this product’s apps and stop its services.";
    internal const string DataLoss = "Unsaved changes will be lost.";

    internal static Func<RunningApplicationsRequest, CancellationToken, Task<RunningApplicationsChoice>> Once(
        RunningApplicationTarget target, long confirmedUtcTicks,
        Func<RunningApplicationsRequest, CancellationToken, Task<RunningApplicationsChoice>> prompt)
    {
        int answered = 0;
        return (request, token) =>
        {
            token.ThrowIfCancellationRequested();
            // Never reuse an approval on a retry, a later guard, or a restarted application.
            // Core independently revalidates the exact process handle before closing it.
            if (Interlocked.Exchange(ref answered, 1) == 0 && !request.Completed && !request.IsRetry &&
                !request.InspectionTimedOut && Guid.TryParseExact(request.GuardId, "N", out _) &&
                request.ProductId.Equals(target.ProductId, StringComparison.OrdinalIgnoreCase) &&
                request.Operation == target.Operation && (request.Operation is "install" or "update") &&
                request.Applications.Any(app => app.CanForceClose) &&
                request.Applications.All(app => !app.CanForceClose ||
                    app.Kind == "application" && app.ProcessId > 0 && app.ProcessId != Environment.ProcessId &&
                    app.StartTimeUtcTicks > 0 && app.StartTimeUtcTicks <= confirmedUtcTicks &&
                    target.OwnedApplicationImages.Contains(app.ExecutablePath) &&
                    app.ExecutablePath.Equals(app.AffectedPath, StringComparison.OrdinalIgnoreCase) &&
                    !target.WaitOnlyExecutables.Contains(app.ExecutablePath, StringComparer.OrdinalIgnoreCase) &&
                    !target.WaitOnlyProcesses.Any(item => item.ProcessId == app.ProcessId && item.StartTimeUtcTicks == app.StartTimeUtcTicks)))
                return Task.FromResult(RunningApplicationsChoice.ForceCloseListedApps);

            return prompt(request, token);
        };
    }
}
