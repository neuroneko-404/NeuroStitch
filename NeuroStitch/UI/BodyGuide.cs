using Dalamud.Interface;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;

namespace NeuroStitch.UI;

/// <summary>What can be drawn with a body in a 3D view to compare sizes: a ruler, and the circle and square of the Vitruvian Man.</summary>
public static class BodyGuide
{
    private const float CmPerInch = 2.54f;

    private static readonly float[] RulerSteps = [0.1f, 0.5f, 1f, 5f, 10f, 50f, 100f];
    private static readonly float[] InchSteps = [0.1f, 0.5f, 1f, 6f, 12f, 60f, 120f];

    /// <summary>Feet and inches in place of centimeters. Follows the settings.</summary>
    public static bool Imperial { get; set; }

    public static float RulerWidth
        => Im.Font.CalculateSize(Imperial ? "000.0\""u8 : "000.0"u8).X + 12f * ImGuiHelpers.GlobalScale;

    public static float RulerHeight
        => Im.Font.CalculateSize("0"u8).Y + 10f * ImGuiHelpers.GlobalScale;

    /// <summary>The button that turns the ruler on and off. It is as high as the other buttons in its row.</summary>
    /// <returns>Whether it was clicked.</returns>
    public static bool RulerButton(bool shown, float height)
    {
        var color = shown ? NeuroStyle.Selected : NeuroStyle.View;
        var clicked = NeuroStyle.Button(string.Empty, "ruler", color, new Vector2(30f * ImGuiHelpers.GlobalScale, height));
        var bounds = Im.Item.Bounds;
        NeuroStyle.Icon(FontAwesomeIcon.Ruler, (bounds.Minimum + bounds.Maximum) * 0.5f, color);
        CtrlHelper.AddHoverText($"Ruler: shows {(Imperial ? "feet and inches" : "centimeters")} next to the body, and at your mouse. The pink mark is the top of the head.\nPick a still pose for the best measure. The height slider of the game is not counted.\nCentimeters or feet and inches: pick it in the settings.");
        return clicked;
    }

    /// <summary>The button with the list of poses. It is as high as the other buttons in its row.</summary>
    /// <param name="name">The pose that is shown now.</param>
    /// <param name="isPicked">Whether it is another one than at the start.</param>
    /// <returns>Whether it was clicked.</returns>
    public static bool PoseButton(string name, bool isPicked, float height, string help)
    {
        var color = isPicked ? NeuroStyle.Selected : NeuroStyle.View;
        var clicked = NeuroStyle.Button(string.Empty, "pose", color, new Vector2(30f * ImGuiHelpers.GlobalScale, height));
        var bounds = Im.Item.Bounds;
        NeuroStyle.Icon(FontAwesomeIcon.Child, (bounds.Minimum + bounds.Maximum) * 0.5f, color);
        CtrlHelper.AddHoverText($"Pose: {name}\n{help}");
        return clicked;
    }

    // The boxes that can be behind a body, in the order the button goes through them.
    private static readonly (int Studio, string Name)[] Studios = [(0, "Dark"), (5, "Grey gradient"), (6, "Purple night"), (7, "Cotton candy")];

    /// <summary>The button with the list of boxes behind the body. It is as high as the other buttons in its row.</summary>
    /// <returns>The box that was picked from the list, or null if none was.</returns>
    public static int? StudioButton(int now, float height, bool isDev)
    {
        // Cotton candy is for the dev build only.
        var offered = Studios.Where(s => isDev || s.Studio != 7).ToArray();
        var at = Math.Max(0, Array.FindIndex(offered, s => s.Studio == now));
        if (NeuroStyle.Button(string.Empty, "studio", NeuroStyle.View, new Vector2(30f * ImGuiHelpers.GlobalScale, height)))
            Im.Popup.Open("##studiomenu"u8);
        var bounds = Im.Item.Bounds;
        NeuroStyle.Icon(FontAwesomeIcon.Palette, (bounds.Minimum + bounds.Maximum) * 0.5f, NeuroStyle.View);
        CtrlHelper.AddHoverText($"Background: {offered[at].Name}");

        using var menu = Im.Popup.Begin("##studiomenu"u8);
        if (!menu)
            return null;

        int? picked = null;
        for (var i = 0; i < offered.Length; i++)
        {
            if (Im.Selectable(offered[i].Name, i == at))
                picked = offered[i].Studio;
        }

        return picked;
    }

    /// <summary>Centimeters, or feet and inches, along the left and the bottom of a 3D view, and at the mouse.</summary>
    /// <param name="zero">Where the ground between the feet is on the screen.</param>
    /// <param name="perCm">How many pixels a centimeter is.</param>
    /// <param name="pitch">How far the view looks down.</param>
    /// <param name="head">The height of the top of the head on the screen, and in centimeters.</param>
    /// <param name="atMouse">Whether to tell the place of the mouse too.</param>
    public static void DrawRuler(Vector2 min, Vector2 max, Vector2 zero, float perCm, float pitch, (float Y, float Cm)? head, Vector2 mouse, bool atMouse)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var dl = Im.Window.DrawList;
        var tilt = MathF.Cos(pitch);
        var perCmUp = perCm * tilt;
        // The marks are in the unit of the settings.
        var perMark = Imperial ? perCm * CmPerInch : perCm;
        var perMarkUp = perMark * tilt;
        var (width, line) = (RulerWidth, Im.Font.CalculateSize("0"u8).Y);
        var (left, bottom) = (min.X + width, max.Y - RulerHeight);
        var (back, tick, text) = (new Rgba32(22, 18, 28, 215), new Rgba32(200, 200, 230, 150), new Rgba32(235, 235, 255, 230));

        // From above or below, heights say nothing.
        var heights = tilt > 0.5f;
        if (heights)
        {
            dl.Shape.RectangleFilled(min, new Vector2(left, max.Y), back);
            var (step, every) = Steps(perMarkUp, line * 1.6f);
            for (var i = (int)MathF.Ceiling((zero.Y - bottom) / perMarkUp / step); i * step * perMarkUp <= zero.Y - min.Y; i++)
            {
                var y = zero.Y - i * step * perMarkUp;
                var named = i % every == 0;
                dl.Shape.Line(new Vector2(left - (named ? 8f : 4f) * scale, y), new Vector2(left, y), tick, 1f);
                if (named)
                    dl.Text(new Vector2(min.X + 3f * scale, y - line * 0.5f), text, Number(i * step, step * every));
            }
        }

        dl.Shape.RectangleFilled(new Vector2(min.X, bottom), max, back);
        var (sideStep, sideEvery) = Steps(perMark, width);
        for (var i = (int)MathF.Ceiling((left - zero.X) / perMark / sideStep); i * sideStep * perMark <= max.X - zero.X; i++)
        {
            var x = zero.X + i * sideStep * perMark;
            var named = i % sideEvery == 0;
            dl.Shape.Line(new Vector2(x, bottom), new Vector2(x, bottom + (named ? 8f : 4f) * scale), tick, 1f);
            if (!named)
                continue;

            var name = Number(MathF.Abs(i * sideStep), sideStep * sideEvery);
            dl.Text(new Vector2(x - Im.Font.CalculateSize(name).X * 0.5f, bottom + 9f * scale), text, name);
        }

        if (heights && head is var (crown, tall))
        {
            if (crown > min.Y && crown < bottom)
            {
                var pink = new Rgba32(255, 145, 200, 255);
                // A short mark at the top of the head, with the height just above it: the marks of the ruler stay free, and so
                // does the square, whose top is at the same height.
                var name = Length(tall);
                var at = new Vector2(left + 8f * scale, crown - line - 5f * scale);
                var edge = new Vector2(5f, 2f) * scale;
                dl.Shape.Line(new Vector2(left - 8f * scale, crown), new Vector2(left + 8f * scale, crown), pink, 2f * scale);
                dl.Shape.RectangleFilled(at - edge, at + Im.Font.CalculateSize(name) + edge, back, 7f * scale);
                dl.Text(at, pink, name);
            }
        }

        if (!atMouse || mouse.X <= left || mouse.Y >= bottom)
            return;

        var faint = new Rgba32(140, 185, 225, 90);
        if (heights)
            dl.Shape.Line(new Vector2(left, mouse.Y), mouse, faint, 1f);
        dl.Shape.Line(mouse, new Vector2(mouse.X, bottom), faint, 1f);
        var away = $"{Length(MathF.Abs(mouse.X - zero.X) / perCm)} from the middle";
        var says = heights ? $"{Length((zero.Y - mouse.Y) / perCmUp)} high, {away}" : away;
        var room = Im.Font.CalculateSize(says);
        var place = new Vector2(MathF.Min(mouse.X + 14f * scale, max.X - room.X - 4f * scale), MathF.Max(mouse.Y - room.Y - 8f * scale, min.Y));
        dl.Shape.RectangleFilled(place - new Vector2(3f * scale), place + room + new Vector2(3f * scale), back, 3f * scale);
        dl.Text(place, text, says);
    }

    /// <summary>The circle and square, in the colors of the icon. They turn with the body.</summary>
    /// <param name="project">Where a point is on the screen.</param>
    public static void DrawFrame(VitruvianFrame frame, Func<Vector3, Vector2> project)
    {
        const int Steps = 128;
        var shape = Im.Window.DrawList.Shape;
        var thick = 2.5f * ImGuiHelpers.GlobalScale;
        var (pink, blue) = (new Rgba32(255, 145, 200, 190), new Rgba32(140, 185, 225, 190));
        var low = frame.SquareLow;
        Span<Vector2> corners =
        [
            project(low), project(low + new Vector3(frame.Side, 0f, 0f)),
            project(low + new Vector3(frame.Side, frame.Side, 0f)), project(low + new Vector3(0f, frame.Side, 0f))
        ];
        for (var i = 0; i < corners.Length; i++)
            shape.Line(corners[i], corners[(i + 1) % corners.Length], blue, thick);

        var last = OnCircle(0);
        for (var i = 1; i <= Steps; i++)
        {
            var next = OnCircle(i);
            shape.Line(last, next, pink, thick);
            last = next;
        }

        Vector2 OnCircle(int step)
        {
            var (sin, cos) = MathF.SinCos(step * MathF.Tau / Steps);
            return project(frame.CircleMiddle + new Vector3(cos, sin, 0f) * frame.Radius);
        }
    }

    /// <summary>How many centimeters or inches between two marks, and after how many marks there is a number.</summary>
    internal static (float Step, int Every) Steps(float perCm, float room)
    {
        var steps = Imperial ? InchSteps : RulerSteps;
        var step = steps.FirstOrDefault(s => s * perCm >= 6f, steps[^1]);
        var named = steps.FirstOrDefault(s => s >= step && s * perCm >= room && MathF.Abs(s / step - MathF.Round(s / step)) < 0.01f, steps[^1]);
        return (step, Math.Max(1, (int)MathF.Round(named / step)));
    }

    /// <summary>A length to read: 167.9 cm, or 5'6.1".</summary>
    internal static string Length(float cm)
        => Imperial ? Feet(cm / CmPerInch, true) : $"{cm:0.0} cm";

    /// <summary>The number next to a mark. Between small marks there is no room for feet, so those stay inches.</summary>
    internal static string Number(float at, float between)
        => Imperial ? between < 1f ? $"{at:0.0}\"" : Feet(at, false)
            : between < 1f ? $"{at:0.0}" : $"{at:0}";

    /// <summary>Rounded first and split after, so 71.97 inches is 6'0.0" and never 5'12.0".</summary>
    private static string Feet(float inches, bool tenths)
    {
        var all = tenths ? MathF.Round(MathF.Abs(inches), 1) : MathF.Round(MathF.Abs(inches));
        var minus = inches < 0f && all > 0f ? "-" : string.Empty;
        var feet = (int)(all / 12f + 0.0001f);
        var rest = MathF.Max(0f, all - feet * 12f);
        var name = tenths ? $"{rest:0.0}\"" : $"{rest:0}\"";
        return feet == 0 ? minus + name : $"{minus}{feet}'{name}";
    }
}
