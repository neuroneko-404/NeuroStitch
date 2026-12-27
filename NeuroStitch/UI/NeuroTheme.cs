namespace NeuroStitch.UI;

/// <summary>
/// The colors behind and around everything. Either the plugin's own dark look, or the theme picked in Dalamud.
/// Nothing in the plugin writes a fixed light or dark letter: it asks here, so it can be read on every theme.
/// </summary>
public static class NeuroTheme
{
    /// <summary>From the settings: keep the dark look of the plugin, whatever theme Dalamud has.</summary>
    public static bool OwnColors { get; set; } = true;

    /// <summary>Whether what is being drawn now is on a light background.</summary>
    public static bool Light
    {
        get
        {
            var back = Im.Style[ImGuiColor.WindowBackground];
            return 0.30f * back.X + 0.59f * back.Y + 0.11f * back.Z > 0.55f;
        }
    }

    /// <summary>The color of normal text.</summary>
    public static Vector4 Text
        => Im.Style[ImGuiColor.Text] with { W = 1f };

    /// <summary>Quieter text, for explanations.</summary>
    public static Vector4 Soft
        => Vector4.Lerp(Text, Im.Style[ImGuiColor.WindowBackground], Light ? 0.20f : 0.28f) with { W = 1f };

    /// <summary>A see-through layer that shows on the background: light on dark, dark on light. For buttons, borders and lines.</summary>
    public static Vector4 Ink(float alpha)
        => Text with { W = alpha };

    /// <summary>The same for drawing by hand.</summary>
    public static Rgba32 InkPaint(float alpha)
    {
        var c = Ink(alpha);
        return new((byte)(c.X * 255), (byte)(c.Y * 255), (byte)(c.Z * 255), (byte)(Math.Clamp(c.W * Im.Style.Alpha, 0f, 1f) * 255));
    }

    /// <summary>A color for drawing by hand.</summary>
    public static Rgba32 Solid(Vector4 c)
        => new((byte)(c.X * 255), (byte)(c.Y * 255), (byte)(c.Z * 255), (byte)(Math.Clamp(c.W * Im.Style.Alpha, 0f, 1f) * 255));

    /// <summary>A darker card behind a part of a page. Much weaker on a light theme, or it turns muddy.</summary>
    public static Vector4 Shade(float alpha)
        => new(0f, 0f, 0f, Light ? alpha * 0.35f : alpha);

    /// <summary>The pastel colors of the plugin are too pale to read on a light theme, so there they get deeper.</summary>
    public static Vector4 Accent(Vector4 pastel)
    {
        if (!Light)
            return pastel;

        var grey = new Vector3(0.30f * pastel.X + 0.59f * pastel.Y + 0.11f * pastel.Z);
        var deep = Vector3.Clamp(Vector3.Lerp(grey, new Vector3(pastel.X, pastel.Y, pastel.Z), 2f), Vector3.Zero, Vector3.One) * 0.55f;
        return new Vector4(deep, pastel.W);
    }

    /// <summary>For the whole plugin: its own dark look, if that is picked. Otherwise nothing changes.</summary>
    public static IDisposable? Push()
        => OwnColors ? Dark() : null;

    /// <summary>For the 3D views, which always have a dark studio behind the body.</summary>
    public static IDisposable? OnDark()
        => Light ? Dark() : null;

    private static IDisposable Dark()
    {
        var pink = new Vector4(0.96f, 0.72f, 0.85f, 1f);
        var white = Vector4.One;
        var panel = new Vector4(0.075f, 0.068f, 0.10f, 1f);
        return Im.Color.Push(ImGuiColor.Text, new Vector4(0.93f, 0.92f, 0.97f, 1f))
            .Push(ImGuiColor.TextDisabled, new Vector4(0.55f, 0.53f, 0.62f, 1f))
            .Push(ImGuiColor.WindowBackground, panel with { W = 0.97f })
            .Push(ImGuiColor.ChildBackground, Vector4.Zero)
            .Push(ImGuiColor.PopupBackground, panel with { W = 0.98f })
            .Push(ImGuiColor.Border, white with { W = 0.12f })
            .Push(ImGuiColor.BorderShadow, Vector4.Zero)
            .Push(ImGuiColor.FrameBackground, white with { W = 0.07f })
            .Push(ImGuiColor.FrameBackgroundHovered, white with { W = 0.12f })
            .Push(ImGuiColor.FrameBackgroundActive, white with { W = 0.17f })
            .Push(ImGuiColor.TitleBackground, panel)
            .Push(ImGuiColor.TitleBackgroundActive, new Vector4(0.15f, 0.13f, 0.20f, 1f))
            .Push(ImGuiColor.TitleBackgroundCollapsed, panel with { W = 0.75f })
            .Push(ImGuiColor.MenuBarBg, panel)
            .Push(ImGuiColor.ScrollbarBg, new Vector4(0f, 0f, 0f, 0.20f))
            .Push(ImGuiColor.ScrollbarGrab, white with { W = 0.18f })
            .Push(ImGuiColor.ScrollbarGrabHovered, white with { W = 0.28f })
            .Push(ImGuiColor.ScrollbarGrabActive, white with { W = 0.38f })
            .Push(ImGuiColor.CheckMark, pink)
            .Push(ImGuiColor.SliderGrab, pink with { W = 0.75f })
            .Push(ImGuiColor.SliderGrabActive, pink)
            .Push(ImGuiColor.Button, white with { W = 0.08f })
            .Push(ImGuiColor.ButtonHovered, pink with { W = 0.22f })
            .Push(ImGuiColor.ButtonActive, pink with { W = 0.40f })
            .Push(ImGuiColor.Header, pink with { W = 0.18f })
            .Push(ImGuiColor.HeaderHovered, pink with { W = 0.26f })
            .Push(ImGuiColor.HeaderActive, pink with { W = 0.36f })
            .Push(ImGuiColor.Separator, white with { W = 0.12f })
            .Push(ImGuiColor.SeparatorHovered, pink with { W = 0.55f })
            .Push(ImGuiColor.SeparatorActive, pink)
            .Push(ImGuiColor.ResizeGrip, white with { W = 0.10f })
            .Push(ImGuiColor.ResizeGripHovered, pink with { W = 0.55f })
            .Push(ImGuiColor.ResizeGripActive, pink)
            .Push(ImGuiColor.Tab, white with { W = 0.06f })
            .Push(ImGuiColor.TabHovered, pink with { W = 0.30f })
            .Push(ImGuiColor.TabSelected, pink with { W = 0.22f })
            .Push(ImGuiColor.TabDimmed, white with { W = 0.04f })
            .Push(ImGuiColor.TabDimmedSelected, pink with { W = 0.15f })
            .Push(ImGuiColor.TableHeaderBackground, new Vector4(0f, 0f, 0f, 0.38f))
            .Push(ImGuiColor.TableBorderStrong, white with { W = 0.14f })
            .Push(ImGuiColor.TableBorderLight, white with { W = 0.08f })
            .Push(ImGuiColor.TableRowBackground, Vector4.Zero)
            .Push(ImGuiColor.TableRowBackgroundAlt, white with { W = 0.03f })
            .Push(ImGuiColor.TextSelectedBackground, pink with { W = 0.35f })
            .Push(ImGuiColor.DragDropTarget, pink)
            .Push(ImGuiColor.NavHighlight, pink)
            .Push(ImGuiColor.ModalWindowDimBackground, new Vector4(0f, 0f, 0f, 0.55f));
    }
}
