using Microsoft.Xna.Framework;
using ProjectZ.Shared.Content;
using ProjectZ.Shared.Drawing.UI.Primitives;

namespace HeirowInstaller.App;

internal sealed partial class InstallerScene
{
    // A font can retain 256 tessellated strings. Give volatile labels their
    // own fonts and limit the total text between cache replacements. Otherwise
    // even short paths can add up to hundreds of MB per size during a long job.
    private readonly Dictionary<string, ProgressFont> progressFonts = new();
    private sealed class ProgressFont(float points, bool bold)
    {
        private const int CharacterBudget = 1536;
        private readonly HashSet<string> seen = new(StringComparer.Ordinal);
        private int characters;
        internal void Prepare(Dictionary<string, VectorFont> fonts, string key, string text)
        {
            if (seen.Contains(text)) return;
            if (seen.Count == 0 || characters + text.Length > CharacterBudget)
            {
                var replacement = new VectorFont("Segoe UI", bold ? 600 : 400, points);
                if (fonts.Remove(key, out var previous)) previous.Dispose();
                fonts.Add(key, replacement);
                seen.Clear();
                characters = 0;
            }
            seen.Add(text);
            characters += text.Length;
        }
    }

    private TextElement LiveText(string text, float x, float y, float width, float height, float points,
        Color? color = null, bool bold = false, bool wrap = false)
    {
        var label = Text("", x, y, width, height, points, color, bold, wrap);
        var key = "InstallerProgress:" + label.Font;
        if (!progressFonts.ContainsKey(key)) progressFonts.Add(key, new ProgressFont(points, bold));
        progressFonts[key].Prepare(game.Services.GetService<ContentContainer>().VectorFonts, key, text);
        label.Font = key;
        label.Text = text;
        return label;
    }

    private void SetProgressText(TextElement label, string text)
    {
        progressFonts[label.Font].Prepare(game.Services.GetService<ContentContainer>().VectorFonts, label.Font, text);
        if (label.Text != text) label.Text = text;
    }

    private void DisposeProgressFonts()
    {
        if (game.Services.GetService<ContentContainer>() is { } resources)
            foreach (var key in progressFonts.Keys)
                if (resources.VectorFonts.Remove(key, out var font)) font.Dispose();
        progressFonts.Clear();
    }
}
