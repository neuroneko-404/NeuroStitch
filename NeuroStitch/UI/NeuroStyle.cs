using Dalamud.Interface;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;

namespace NeuroStitch.UI;

/// <summary>The button colors of the Neuro Bone Editor. What a button is for decides its color, and whatever is selected is pink.</summary>
public static class NeuroStyle
{
    // Soft pastels, as light as each other.
    public static Vector4 Selected
        => NeuroTheme.Accent(new(0.96f, 0.72f, 0.85f, 1f));
    public static Vector4 Choice
        => NeuroTheme.Accent(new(0.64f, 0.81f, 0.96f, 1f));
    public static Vector4 Clipboard
        => NeuroTheme.Accent(new(0.80f, 0.73f, 0.96f, 1f));
    public static Vector4 View
        => NeuroTheme.Accent(new(0.68f, 0.90f, 0.79f, 1f));
    // Only for what is wrong and why.
    public static Vector4 Wrong
        => NeuroTheme.Accent(new(1.00f, 0.42f, 0.42f, 1f));
    public static readonly Vector4 DarkText = new(0.10f, 0.08f, 0.15f, 1f);
    /// <summary>For the one button a page is about, such as Save. Only that one is filled, so it stands out.</summary>
    public static readonly Vector4 Action = new(0.95f, 0.70f, 0.83f, 1f);
    /// <summary>Only for small icons and lines, next to the other colors.</summary>
    public static Vector4 Peach
        => NeuroTheme.Accent(new(1.00f, 0.80f, 0.60f, 1f));
    public static Vector4 Bright
        => NeuroTheme.Text;

    /// <summary>How see-through the pink is behind something that is picked.</summary>
    public const float PickedFill = 0.20f;

    /// <summary>The color of text on a button of this color.</summary>
    public static Vector4 TextOn(Vector4 color)
        => color == Action ? DarkText : Vector4.Lerp(color, Bright, color == Selected ? 0.25f : 0.60f);

    /// <summary>A button in the style of the plugin. The color says what it is for, see the names above.</summary>
    public static bool Button(string label, string id, Vector4 color, Vector2 size)
    {
        // Dark and quiet. Color only shows what is picked, what the mouse is on, and the main button of a page.
        var (filled, picked) = (color == Action, color == Selected);
        using var colors = Im.Color.Push(ImGuiColor.Button, filled ? color : picked ? color with { W = PickedFill } : NeuroTheme.Ink(0.06f))
            .Push(ImGuiColor.ButtonHovered, filled ? Vector4.Lerp(color, Vector4.One, 0.35f) : color with { W = picked ? 0.32f : 0.18f })
            .Push(ImGuiColor.ButtonActive, filled ? color with { X = color.X * 0.85f, Y = color.Y * 0.85f, Z = color.Z * 0.85f } : color with { W = 0.42f })
            .Push(ImGuiColor.Border, filled ? color : picked ? color with { W = 0.70f } : NeuroTheme.Ink(0.10f))
            .Push(ImGuiColor.Text, TextOn(color));
        using var shape = Im.Style.Push(ImStyleSingle.FrameRounding, 6f * ImGuiHelpers.GlobalScale)
            .Push(ImStyleSingle.FrameBorderThickness, MathF.Max(1f, ImGuiHelpers.GlobalScale));
        return Im.Button($"{label}###{id}", size);
    }

    public static void Icon(FontAwesomeIcon icon, Vector2 center, Vector4 paint)
    {
        var symbol = new AwesomeIcon(icon);
        var color = new Rgba32((byte)(paint.X * 255), (byte)(paint.Y * 255), (byte)(paint.Z * 255), (byte)(255 * Im.Style.Alpha));
        using (AwesomeIcon.Font.Push())
            Im.Window.DrawList.Text((center - Im.Font.CalculateSize(symbol.Span) * 0.5f).Round(), color, symbol.Span);
    }

    /// <summary>A button with only a light blue picture on it. Undo and redo look like this everywhere.</summary>
    public static bool Back(string id)
        => Button("< Back to the list", id, View, new Vector2(170f * ImGuiHelpers.GlobalScale, TallButton));

    public static bool IconButton(string id, FontAwesomeIcon icon, Vector2 size, bool disabled)
    {
        using var off = Im.Disabled(disabled);
        var clicked = Button(string.Empty, id, Choice, size);
        var bounds = Im.Item.Bounds;
        Icon(icon, (bounds.Minimum + bounds.Maximum) * 0.5f, Choice);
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
        var right = Im.ContentRegion.Available.X;
        var height = Im.Font.CalculateSize("X"u8).Y;
        Im.Window.DrawList.Shape.RectangleFilled(start, start + new Vector2(4f * scale, height),
            new Rgba32((byte)(color.X * 255), (byte)(color.Y * 255), (byte)(color.Z * 255), 255), 2f * scale);
        Im.Cursor.X += 12f * scale;
        using (Im.Color.Push(ImGuiColor.Text, Bright))
            Im.Text(title);

        // A thin line to the right edge, and the explanation below it.
        var from = Im.Item.Bounds.Maximum.X + 10f * scale;
        var to = start.X + right;
        var y = MathF.Round(start.Y + height * 0.5f);
        if (to > from)
            Im.Window.DrawList.Shape.Line(new Vector2(from, y), new Vector2(to, y), NeuroTheme.InkPaint(0.12f), MathF.Max(1f, scale));
        if (explanation.Length > 0)
        {
            Im.Cursor.X += 12f * scale;
            Note(explanation);
        }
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
        using (Im.Color.Push(ImGuiColor.Button, NeuroTheme.Shade(0.28f))
                   .Push(ImGuiColor.ButtonHovered, color with { W = 0.14f })
                   .Push(ImGuiColor.ButtonActive, color with { W = 0.25f })
                   .Push(ImGuiColor.Border, Vector4.Zero))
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

        // An arrow at the right end that points down when open, and to the right when folded.
        var middle = start + new Vector2(size.X - 16f * scale, size.Y * 0.5f);
        var (wide, low) = (4f * scale, 2.5f * scale);
        var (a, b, c) = open
            ? (new Vector2(-wide, -low), new Vector2(0, low), new Vector2(wide, -low))
            : (new Vector2(-low, -wide), new Vector2(low, 0), new Vector2(-low, wide));
        var soft = NeuroTheme.Solid(NeuroTheme.Soft);
        shape.Line(middle + a, middle + b, soft, 1.5f * scale);
        shape.Line(middle + b, middle + c, soft, 1.5f * scale);

        Im.Cursor.ScreenPosition = start + new Vector2(14f * scale, (size.Y - Im.Font.CalculateSize("X"u8).Y) * 0.5f);
        using (Im.Color.Push(ImGuiColor.Text, Bright))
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

    /// <summary>A setting: its name with the explanation below it, and a switch at the right end.</summary>
    /// <returns>Whether it was changed.</returns>
    public static bool Switch(string name, string explanation, ref bool on, bool isNew = false, bool isDev = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var start = Im.Cursor.ScreenPosition;
        var width = MathF.Max(1f, Im.ContentRegion.Available.X);
        var knob = new Vector2(34f, 18f) * scale;
        var pad = 7f * scale;
        var text = MathF.Max(60f * scale, width - knob.X - 34f * scale);
        var line = Im.Font.CalculateSize("X"u8).Y;
        var below = explanation.Length > 0 ? Im.Font.CalculateSize(explanation, true, text).Y + 3f * scale : 0f;
        var height = MathF.Max(knob.Y, line + below) + 2f * pad;
        var changed = Im.InvisibleButton($"###switch{name}", new Vector2(width, height));
        if (changed)
            on = !on;

        var dl = Im.Window.DrawList;
        byte Fade(float alpha)
            => (byte)(Math.Clamp(alpha * Im.Style.Alpha, 0f, 1f) * 255f);
        Rgba32 Paint(Vector4 c, float alpha)
            => new((byte)(c.X * 255), (byte)(c.Y * 255), (byte)(c.Z * 255), Fade(alpha));
        if (Im.Item.Hovered())
            dl.Shape.RectangleFilled(start, start + new Vector2(width, height), Paint(NeuroTheme.Text, 0.05f), 6f * scale);

        dl.Text(start + new Vector2(12f * scale, pad), Paint(Bright, 1f), name);
        var tag = 22f * scale + Im.Font.CalculateSize(name).X;
        if (isNew)
            dl.Text(start + new Vector2(tag, pad), Paint(Peach, 1f), "NEW");
        if (isDev)
            dl.Text(start + new Vector2(tag + (isNew ? Im.Font.CalculateSize("NEW").X + 10f * scale : 0f), pad), Paint(View, 1f), "DEV");
        var min = start + new Vector2(width - knob.X - 10f * scale, MathF.Round((height - knob.Y) * 0.5f));
        var radius = knob.Y * 0.5f;
        dl.Shape.RectangleFilled(min, min + knob, on ? Paint(Selected, 1f) : NeuroTheme.Solid(NeuroTheme.Light ? NeuroTheme.Ink(0.28f) : new Vector4(0.27f, 0.26f, 0.33f, 1f)), radius);
        dl.Shape.CircleFilled(new Vector2(on ? min.X + knob.X - radius : min.X + radius, min.Y + radius), radius - 3f * scale, Paint(Vector4.One, 1f));
        dl.Shape.Line(start + new Vector2(0f, height), start + new Vector2(width, height), NeuroTheme.InkPaint(0.08f), MathF.Max(1f, scale));

        if (explanation.Length > 0)
            dl.Text(Im.Font.Current, Im.Font.CurrentSize, start + new Vector2(12f * scale, pad + line + 3f * scale), Paint(NeuroTheme.Soft, 1f), explanation, text);

        return changed;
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
        using var color = Im.Color.Push(ImGuiColor.Text, NeuroTheme.Soft);
        Im.TextWrapped(text, width);
    }
}
