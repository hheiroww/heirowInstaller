using System.Globalization;
using ProjectZ.Shared.Drawing.UI.Primitives;
using Button = ProjectZ.Shared.Drawing.UI.Input.Button;

namespace HeirowInstaller.App;

internal sealed partial class InstallerScene
{
    private Action? refreshActivityRows;
    private ActivityEntry[]? pausedActivity;
    internal int ActivityPageIndex { get; private set; }
    internal int ActivityRowCount { get; private set; }

    // Project-Z caches tessellated text by string. Keep each mesh to a single
    // bounded line, even for log messages with embedded newlines or long paths.
    private void SetLiveLabel(TextElement? label, string value)
    {
        if (label is null) return;
        SetProgressText(label, ActivityLine(label, value));
    }

    private string ActivityLine(TextElement label, string value)
    {
        const int limit = 160;
        var length = value.Length <= limit ? value.Length : limit - 1;
        if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        if (length == 0) return "";
        var line = value[..length].ReplaceLineEndings(" ").Replace('\t', ' ');
        if (label.TextWrapping == TextWrapping.Wrap)
            return length == value.Length ? line : line.TrimEnd() + "…";
        if (length == value.Length && MeasureText(label.Font, line).X <= label.MaxWidth) return line;

        var boundaries = StringInfo.ParseCombiningCharacters(line);
        var low = 0;
        var high = boundaries.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (MeasureText(label.Font, line[..boundaries[middle]] + "…").X <= label.MaxWidth)
                low = middle + 1;
            else high = middle;
        }
        return line[..boundaries[Math.Max(0, low - 1)]].TrimEnd() + "…";
    }

    private sealed record ActivityRow(RectangleElement Card, RectangleElement Dot,
        TextElement Title, TextElement Time, TextElement Detail);

    // Copy the original visible entries on request without sending a joined log to the renderer.
    private sealed class ActivityCopy(InstallerScene scene, IEnumerable<ActivityEntry> entries) : TextElement(scene)
    {
        public override string GetCopyText() => string.Join(Environment.NewLine,
            entries.Select(entry => $"{entry.Time:HH:mm:ss}  {entry.Title}: {entry.Detail}"));
    }

    private void BuildActivityRows(string id, int left, int top, int width, int footer, bool wizard)
    {
        var stride = wizard ? 68 : 78;
        var count = Math.Clamp((footer - top) / stride, 1, 10);
        var rows = new ActivityRow[count];
        var displayed = new ActivityEntry?[count];
        for (var i = 0; i < count; i++)
        {
            var y = top + i * stride;
            rows[i] = new(
                Box(left, y, width, stride - 9, wizard ? Theme.Field : Theme.Surface, 9),
                Box(left + 16, y + 17, 6, 6, Theme.Lime, 3, Color.Transparent),
                LiveText("", left + 34, y + 9, width - 132, 23, 10.5f, bold: true),
                LiveText("", left + width - 80, y + 11, 69, 22, 8.5f, Theme.Muted),
                LiveText("", left + 34, y + stride - 35, width - 54, 21, 9.5f, Theme.Muted));
        }
        controls[id] = rows[0].Detail;
        var newer = Action(id + ".previous", "Newer", left, footer, 100, () => GoTo(ActivityPageIndex - 1));
        var older = Action(id + ".next", "Older", left + 110, footer, 100, () => GoTo(ActivityPageIndex + 1));
        var caption = Text("", left + 226, footer + 12, 124, 24, 9.5f, Theme.Muted);
        var copy = Action(id + ".copy", "Copy page", left + 360, footer, 122, CopyPage);
        ActivityRowCount = count;
        refreshActivityRows = Refresh;
        Refresh();

        IReadOnlyList<ActivityEntry> Entries() => pausedActivity is null ? Controller.Activity : pausedActivity;

        void GoTo(int page)
        {
            // Hold the bounded history while reading older entries. A live feed
            // inserting at the front would otherwise move the user's page.
            pausedActivity = page <= 0 ? null : pausedActivity ?? Controller.Activity.ToArray();
            ActivityPageIndex = Math.Max(0, page);
            refreshActivityRows?.Invoke();
        }

        void Refresh()
        {
            if (pausedActivity is not null && pausedActivity.Length <= count)
            {
                pausedActivity = null;
                ActivityPageIndex = 0;
            }
            var entries = Entries();
            var pages = Math.Max(1, (entries.Count + count - 1) / count);
            ActivityPageIndex = Math.Min(ActivityPageIndex, pages - 1);
            for (var i = 0; i < count; i++)
            {
                var row = rows[i];
                var index = ActivityPageIndex * count + i;
                var visible = index < entries.Count;
                row.Card.isVisible = row.Dot.isVisible = row.Title.isVisible =
                    row.Time.isVisible = row.Detail.isVisible = visible;
                if (!visible) { displayed[i] = null; continue; }
                var entry = entries[index];
                displayed[i] = entry;
                row.Dot.BackgroundColor = entry.Error ? Theme.Danger : Theme.Lime;
                row.Title.ForegroundColor = entry.Error ? Theme.Danger : Theme.Text;
                SetLiveLabel(row.Title, entry.Title);
                SetProgressText(row.Time, entry.Time.ToLocalTime().ToString("HH:mm:ss"));
                SetLiveLabel(row.Detail, entry.Detail);
            }
            caption.Text = $"Page {ActivityPageIndex + 1} of {pages}";
            Enable(newer, ActivityPageIndex > 0);
            Enable(older, ActivityPageIndex + 1 < pages);
            Enable(copy, entries.Count > 0);
        }

        void Enable(Button button, bool enabled)
        {
            button.isEnabled = enabled && Controller.RunningApplicationsDialog is null;
            button.ForegroundColor = button.isEnabled ? Theme.Lime : Theme.Muted;
        }

        void CopyPage()
        {
            using var page = new ActivityCopy(this, displayed.OfType<ActivityEntry>());
            try { page.Copy(); }
            catch (System.Runtime.InteropServices.ExternalException) { caption.Text = "Clipboard busy"; }
        }
    }
}
