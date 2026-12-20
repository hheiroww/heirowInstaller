#if WINDOWS
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace HeirowInstaller.App;

internal sealed partial class CpuInstallerForm
{
    private bool applyingUpdate;
    private string? updateOutcome;
    private string UpdateTitle => "Updating " + Controller.SetupProductName;
    internal int UpdateExitCode { get; private set; } = 1602;

    private string UpdateStatus => closePending && !controllerExitRequested ? "Canceling safely…" :
        viewError is not null || Controller.Failed ? "Update needs attention" :
        updateOutcome ?? (Controller.Busy ? Controller.Status :
        Controller.LicenseText is not null && !Controller.LicenseAccepted ? "Review the license to continue." :
        "Preparing the update…");

    private async Task ApplyPreparedUpdateAsync()
    {
        if (applyingUpdate || closePending || Controller.Busy) return;
        applyingUpdate = true;
        // No review-button consent is implied. Any remaining running applications
        // must go through the normal interactive, file-based guard.
        await Controller.InstallAsync();
        if (closePending || Controller.Failed) return;
        if (Controller.LastInstallation is not { Success: true } result)
        {
            // A declined administrator request must release the waiting app.
            await OnUiAsync(Exit);
            return;
        }
        if (result.RebootRequired)
        {
            UpdateExitCode = 3010;
            updateOutcome = "Restart Windows to finish the update.";
            return;
        }
        if (!Controller.CanOpenInstalledApplication)
            throw new InvalidDataException("The update finished but the application is missing. Repair it before opening it.");
        await Controller.FinishAsync();
        if (!Controller.Failed && controllerExitRequested) UpdateExitCode = 0;
    }

    private void RenderPreparedUpdate()
    {
        Text = UpdateTitle;
        FormBorderStyle = Forms.FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimumSize = Drawing.Size.Empty;
        var running = Controller.RunningApplicationsDialog is not null;
        var failed = viewError is not null || Controller.Failed;
        var license = !failed && !applyingUpdate && Controller.LicenseText is not null;
        body.Visible = running || license || failed;
        var size = LogicalToDeviceUnits(running ? new Drawing.Size(850, 590) : license ? new Drawing.Size(560, 352) :
            failed ? new Drawing.Size(540, 238) : new Drawing.Size(450, 126));
        if (ClientSize != size)
        {
            ClientSize = size;
            if (Visible) CenterToScreen();
        }
        if (running)
        {
            BuildRunningApplications(NewPage());
            return;
        }
        if (failed)
        {
            UpdateExitCode = 1;
            AddRow(NewPage(), ReadOnlyText("update.error", viewError ?? Controller.StatusDetail), 84);
        }
        else if (license)
        {
            var page = NewPage();
            AddLicense(page, accept: false);
            AddLegalButtons(page);
            ActionButton("update.accept", "Accept license and update", () =>
            {
                Controller.LicenseAccepted = true;
                _ = RunCommandAsync(ApplyPreparedUpdateAsync);
            });
        }
        ActionButton("update.cancel", failed || updateOutcome is not null ? "Close" : "Cancel", RequestClose,
            enabled: (!controllerExitRequested && Controller.LastInstallation is null) || failed || updateOutcome is not null);
    }
}
#endif
