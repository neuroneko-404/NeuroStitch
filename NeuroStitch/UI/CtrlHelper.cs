namespace NeuroStitch.UI;

public static class CtrlHelper
{
    public static bool Checkbox(string label, ref bool value)
        => Im.Checkbox(label, ref value);

    public static void AddHoverText(string text)
        => Im.Tooltip.OnHover(text);
}
