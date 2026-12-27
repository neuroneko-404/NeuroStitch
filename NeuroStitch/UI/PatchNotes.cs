namespace NeuroStitch.UI;

/// <summary>
/// What is new, shown once in the window after an update. For big versions, and for small ones with a new function. At a big version only the big ones stay.
/// </summary>
public static class PatchNotes
{
    /// <summary>The big version these notes are about. Empty while there has not been one.</summary>
    public const string Version = "1.0";

    /// <summary>Behind every line: the version it came in.</summary>
    public static readonly string[] Lines =
    [
        "1.0.1: readable with every Dalamud theme, also light ones. Settings has a switch for it. (1.0.1.4)",
        "New in 1.0: the 3D views can show your mods in full color, with your skin, hair, eyes and dyes. Off at first: Settings. (1.0.0.0)",
        "A faster 3D view. It can also be drawn on your graphics card: Settings. (1.0.0.0)",
        "New backgrounds: the palette button next to the 3D view. (1.0.0.0)",
        "The brush strength goes from blue to pink, and shows on black too. (1.0.0.0)",
        "Edit clothes and Stitch show your own body shape, and brushes work in every pose. (1.0.0.0)",
        "Edit clothes shows the chest and hips that come with the clothes, as in the game. (1.0.0.0)",
        "Idles & dances shows your own body shape, and a modded idle no longer gives a long neck. (1.0.0.0)",
        "0.2: Idles & dances puts the idle or dance of a mod on any other one, also battle idles, and shows it in 3D. (0.2.0.0)",
        "0.2: more poses, and a ruler next to your body. (0.2.0.0)",
        "0.1: Edit clothes, Stitch, Merge mods, Item & race and Undo saves. (0.1.0.12)",
    ];

    /// <summary>Whether these notes have to be shown now. Asking marks them as read, so they never come a second time.</summary>
    /// <param name="version">The version of the notes, <see cref="Version"/>.</param>
    public static bool TakeUnread(PluginConfiguration configuration, string version)
    {
        if (version.Length == 0 || configuration.UISettings.ReadNotes == version)
            return false;

        // Someone who just installed it has nothing to compare with.
        var show = !configuration.IsNew;
        configuration.UISettings.ReadNotes = version;
        configuration.Save();
        return show;
    }
}
