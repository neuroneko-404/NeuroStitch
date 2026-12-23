using System.Diagnostics;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;

namespace NeuroStitch.UI;

/// <summary>The button colors of the Neuro Bone Editor. What a button is for decides its color, and whatever is selected is pink.</summary>
public static class NeuroStyle
{
    // Soft pastels, as light as each other.
    public static readonly Vector4 Selected = new(0.96f, 0.72f, 0.85f, 1f);
    public static readonly Vector4 Choice = new(0.64f, 0.81f, 0.96f, 1f);
    public static readonly Vector4 Clipboard = new(0.80f, 0.73f, 0.96f, 1f);
    public static readonly Vector4 View = new(0.68f, 0.90f, 0.79f, 1f);
    // Only for what is wrong and why.
    public static readonly Vector4 Wrong = new(1.00f, 0.42f, 0.42f, 1f);
    public static readonly Vector4 DarkText = new(0.10f, 0.08f, 0.15f, 1f);

    public static bool Button(string label, string id, Vector4 color, Vector2 size)
    {
        using var colors = Im.Color.Push(ImGuiColor.Button, color)
            .Push(ImGuiColor.ButtonHovered, Vector4.Lerp(color, Vector4.One, 0.45f))
            .Push(ImGuiColor.ButtonActive, color with { X = color.X * 0.85f, Y = color.Y * 0.85f, Z = color.Z * 0.85f })
            .Push(ImGuiColor.Text, DarkText);
        return Im.Button($"{label}###{id}", size);
    }

    public static void Icon(FontAwesomeIcon icon, Vector2 center)
    {
        var symbol = new AwesomeIcon(icon);
        var color = new Rgba32((byte)(DarkText.X * 255), (byte)(DarkText.Y * 255), (byte)(DarkText.Z * 255), (byte)(255 * Im.Style.Alpha));
        using (AwesomeIcon.Font.Push())
            Im.Window.DrawList.Text((center - Im.Font.CalculateSize(symbol.Span) * 0.5f).Round(), color, symbol.Span);
    }

    /// <summary>A light blue button with only a picture on it. Undo and redo look like this everywhere.</summary>
    public static bool IconButton(string id, FontAwesomeIcon icon, Vector2 size, bool disabled)
    {
        using var off = Im.Disabled(disabled);
        var clicked = Button(string.Empty, id, Choice, size);
        var bounds = Im.Item.Bounds;
        Icon(icon, (bounds.Minimum + bounds.Maximum) * 0.5f);
        return clicked;
    }

    /// <summary>Wide enough for a text of so many letters, also with a large font, and never less than this.</summary>
    public static float RoomFor(int letters, float least)
        => MathF.Max(least * ImGuiHelpers.GlobalScale, letters * Im.Font.CalculateSize("n"u8).X + 2f * Im.Style.FramePadding.X);

    public static float TallButton
        => Im.Style.FrameHeight * 1.4f;

    /// <summary>The title of a part of a page, with a colored bar in front of it and a short explanation behind it.</summary>
    public static void Section(string title, string explanation, Vector4 color)
    {
        var scale = ImGuiHelpers.GlobalScale;
        Im.Line.Spacing();
        var start = Im.Cursor.ScreenPosition;
        var height = Im.Font.CalculateSize("X"u8).Y;
        Im.Window.DrawList.Shape.RectangleFilled(start, start + new Vector2(4f * scale, height),
            new Rgba32((byte)(color.X * 255), (byte)(color.Y * 255), (byte)(color.Z * 255), 255), 2f * scale);
        Im.Cursor.X += 12f * scale;
        using (Im.Color.Push(ImGuiColor.Text, color))
            Im.Text(title);

        Im.Line.Same();
        Note(explanation);
        Im.Line.Spacing();
    }

    /// <summary>The same title, but a click on it folds that part of the page away. It stays that way after a restart.</summary>
    /// <param name="key">What to remember it by.</param>
    /// <returns>Whether that part is open, so has to be drawn.</returns>
    public static bool Fold(PluginConfiguration configuration, string key, string title, string explanation, Vector4 color)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var folded = configuration.UISettings.FoldedSections;
        Im.Line.Spacing();
        var start = Im.Cursor.ScreenPosition;
        var size = new Vector2(MathF.Max(Im.ContentRegion.Available.X, 1f), Im.Style.FrameHeight);
        using (Im.Color.Push(ImGuiColor.Button, color with { W = 0.10f })
                   .Push(ImGuiColor.ButtonHovered, color with { W = 0.25f })
                   .Push(ImGuiColor.ButtonActive, color with { W = 0.35f }))
        {
            if (Im.Button($"###fold{key}", size))
            {
                if (!folded.Remove(key))
                    folded.Add(key);
                configuration.Save();
            }
        }

        var open = !folded.Contains(key);
        var end = Im.Cursor.ScreenPosition;
        var paint = new Rgba32((byte)(color.X * 255), (byte)(color.Y * 255), (byte)(color.Z * 255), 255);
        var shape = Im.Window.DrawList.Shape;
        shape.RectangleFilled(start, start + new Vector2(4f * scale, size.Y), paint, 2f * scale);

        // An arrow that points down when open, and to the right when folded.
        var middle = start + new Vector2(16f * scale, size.Y * 0.5f);
        var (wide, low) = (4f * scale, 2.5f * scale);
        var (a, b, c) = open
            ? (new Vector2(-wide, -low), new Vector2(0, low), new Vector2(wide, -low))
            : (new Vector2(-low, -wide), new Vector2(low, 0), new Vector2(-low, wide));
        shape.Line(middle + a, middle + b, paint, 2f * scale);
        shape.Line(middle + b, middle + c, paint, 2f * scale);

        Im.Cursor.ScreenPosition = start + new Vector2(28f * scale, (size.Y - Im.Font.CalculateSize("X"u8).Y) * 0.5f);
        using (Im.Color.Push(ImGuiColor.Text, color))
            Im.Text(title);
        if (explanation.Length > 0)
        {
            Im.Line.Same();
            Note(explanation);
        }

        Im.Cursor.ScreenPosition = end;
        Im.Line.Spacing();
        return open;
    }

    /// <summary>From the settings: delete buttons work on the first click.</summary>
    public static bool DeleteWithoutAsking { get; set; }

    /// <summary>Whether a click on a delete button deletes now: the second click, a Ctrl+click, or the setting says not to ask.</summary>
    /// <param name="asking">Whether the button already asked "Sure?".</param>
    public static bool SureToDelete(bool asking)
        => asking || DeleteWithoutAsking || Im.Io.KeyControl;

    /// <summary>Red text that tells what is wrong, and why.</summary>
    public static void Problem(string text)
    {
        using var red = Im.Color.Push(ImGuiColor.Text, Wrong);
        Im.TextWrapped(text);
    }

    private static readonly SlowGame Slow = new();
    private static long _lastView;

    /// <summary>A tip in the free corner of a 3D view, only while the game itself is slow.</summary>
    /// <param name="corner">The top left of the view.</param>
    public static void QuietPlaceTip(Vector2 corner)
    {
        var now = Stopwatch.GetTimestamp();
        var slow = Slow.Next(Stopwatch.GetElapsedTime(_lastView, now).TotalMilliseconds);
        _lastView = now;
        if (!slow)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var at = corner + new Vector2(12f, 10f) * scale;
        var dl = Im.Window.DrawList;
        dl.Text(at, new Rgba32(255, 214, 140, 255), $"Low fps");
        dl.Text(at + new Vector2(0f, Im.Font.CalculateSize("X"u8).Y + 2f * scale), new Rgba32(225, 222, 235, 255), $"Editing is smoothest in a quiet place.");
    }

    /// <summary>Quiet text that explains something.</summary>
    public static void Note(string text)
        => Note(text, 0f);

    /// <summary>
    /// The same in a box that pops up at the mouse. Its lines break at a fixed width: a box that has to find its own width
    /// starts with that of the last one, and is far too big for a moment.
    /// </summary>
    public static void TipNote(string text)
        => Note(text, 340f * Im.Style.GlobalScale);

    private static void Note(string text, float width)
    {
        using var color = Im.Color.Push(ImGuiColor.Text, new Vector4(0.62f, 0.60f, 0.70f, 1f));
        Im.TextWrapped(text, width);
    }
}
