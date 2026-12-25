namespace NeuroStitch.UI;

/// <summary>
/// What is new, shown once in the window after an update. Only for big versions: small ones do not touch this list, so nothing pops up for them.
/// </summary>
public static class PatchNotes
{
    /// <summary>The big version these notes are about. Empty while there has not been one.</summary>
    public const string Version = "0.2.0.0";

    public static readonly string[] Lines =
    [
        "Idles & dances: put the idle or dance of a mod on any other one, and pick in Penumbra which it plays.",
        "Item & race: put a copy of a whole mod on another item, or make it work for more races.",
        "Undo saves: one click puts a mod back. The last 10 saves of each mod are kept.",
        "Edit clothes: new brushes Puff, Crease, Pinch, Flatten and Protect, and only the piece you change is shown.",
        "3D view: more poses, and a ruler next to your body.",
        "Stitch: see how many of the 10 materials an item uses, before you stitch.",
        "Merge mods: choose on the left, see everything you get on the right.",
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
