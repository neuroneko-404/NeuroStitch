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
        "New page Idles & dances: put the idle or dance of a mod on any other one, and pick in Penumbra which it plays.",
        "New page Item & race: put a copy of a whole mod on another item, also only free ones, or make it work for more races.",
        "New page Undo saves: every save is listed, and one click puts the mod back. The last 10 saves of each mod are kept.",
        "The pages are in a menu on the left, and you can make it small for more room.",
        "Edit clothes: new brushes Puff, Crease, Pinch, Flatten and Protect. Shift smooths, Ctrl does the opposite, Ctrl+scroll changes the size.",
        "Edit clothes: only the piece you change is shown, parts have readable names, sizes are in a short list, and Save is always in view.",
        "3D view: more poses, also the Vitruvian Man with the circle and square, and a ruler in centimeters that counts the height of your character.",
        "Stitch: see how many of the 10 materials an item uses, with a warning before you stitch. Pieces with the same material share it, so more fits.",
        "Stitch: the list is shorter, the size can be picked there too, and Undo and Redo are above the picture.",
        "Merge mods: choose on the left, see everything you get on the right. You can search, and toggles that do nothing are hidden.",
        "Settings: every choice has an explanation, and Copy problem helps you to report what went wrong, without your name in it.",
        "Fixed: some items could not be found under Lands on, and versions for other bodies were sometimes left out when merging.",
        "The license is AGPL-3.0.",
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
