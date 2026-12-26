using HeirowInstaller.Core;
#if WINDOWS
using System.Drawing;
using System.Windows.Forms;
#endif

namespace HeirowUpdater;

/// <summary>A single small progress window for the approved download and signed helper.</summary>
internal sealed class CompactUpdateProgress : IProgress<InstallProgress>, IDisposable
{
    private volatile InstallProgress latest = new("download", "", 0, 0);
    private volatile bool finished;
    public void Report(InstallProgress value) => latest = value;
    public void Dispose() => finished = true;

    internal CompactUpdateProgress(string name)
    {
#if WINDOWS
        var thread = new Thread(() => Show(name)) { IsBackground = true, Name = "Update progress" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
#endif
    }

#if WINDOWS
    private void Show(string name)
    {
        try
        {
            using var window = new Form
            {
                Text = "heirowUpdater", FormBorderStyle = FormBorderStyle.FixedDialog, ControlBox = false,
                StartPosition = FormStartPosition.CenterScreen, AutoScaleDimensions = new(96, 96),
                AutoScaleMode = AutoScaleMode.Dpi, ClientSize = new(382, 94),
                BackColor = Color.FromArgb(16, 22, 31), ForeColor = Color.WhiteSmoke
            };
            using var titleFont = new Font("Segoe UI", 10f, FontStyle.Bold);
            var title = new Label { Bounds = new(18, 13, 346, 24), Font = titleFont,
                Text = "Updating " + name, AutoEllipsis = true, UseMnemonic = false };
            var detail = new Label { Bounds = new(18, 40, 346, 23), ForeColor = Color.FromArgb(186, 208, 223) };
            var bar = new ProgressBar { Bounds = new(18, 65, 346, 11), MarqueeAnimationSpeed = 22 };
            window.Controls.AddRange([title, detail, bar]);
            void Refresh()
            {
                var value = latest;
                var phase = value.Phase switch
                {
                    "download" or "manifest" or "network" => "Downloading update",
                    "diff" => "Checking installed files",
                    "verify" or "verify-update" or "verify-stage" => "Verifying files",
                    "prepare" or "extract" or "stage" => "Preparing update",
                    "applications" => "Checking for files in use",
                    "metadata" or "complete" => "Finishing update",
                    "launch" => "Opening application",
                    _ => "Installing update"
                };
                var showFraction = value.Total > 0 && value.Completed < value.Total;
                bar.Style = showFraction ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
                bar.Value = (int)(value.Fraction * 100);
                detail.Text = showFraction ? $"{phase}    {bar.Value}%" : phase + "…";
            }
            using var timer = new System.Windows.Forms.Timer { Interval = 100 };
            timer.Tick += (_, _) => { if (finished) window.Close(); else Refresh(); };
            if (finished) return;
            Refresh();
            timer.Start();
            Application.Run(window);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        { /* A display failure must not interrupt a signed transaction. */ }
    }
#endif
}
