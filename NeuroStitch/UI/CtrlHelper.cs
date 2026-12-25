namespace NeuroStitch.UI;

/// <summary>Short names for small controls. The code that is shared with Neuro Bone Editor uses the same names there.</summary>
public static class CtrlHelper
{
    public static bool Checkbox(string label, ref bool value)
        => Im.Checkbox(label, ref value);

    public static void AddHoverText(string text)
        => Im.Tooltip.OnHover(text);
}
