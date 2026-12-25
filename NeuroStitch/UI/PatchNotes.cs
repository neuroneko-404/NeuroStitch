namespace NeuroStitch.UI;

/// <summary>
/// What is new, shown once in the window after an update. For big versions, and for small ones with a new function. At a big version only the big ones stay.
/// </summary>
public static class PatchNotes
{
    /// <summary>The big version these notes are about. Empty while there has not been one.</summary>
    public const string Version = "0.2.1.4";

    /// <summary>Behind every line: the version it came in.</summary>
    public static readonly string[] Lines =
    [
        "New: Idles & dances has battle idles for every job, and the normal standing idle. (0.2.1.4)",
        "Idles & dances: sort the list by mod name, or by idle and dance. (0.2.1.4)",
        "Idles & dances shows your character doing the animation in 3D, with or without your weapon. (0.2.1.3)",
        "Idles & dances: finds your mods by itself. Pick on the left what to move, and on the right where it has to play. (0.2.1.3)",
        "Merge mods: put a mod and its upscales together into one mod. (0.1.0.2) Choose on the left, see everything you get on the right. (0.1.0.9)",
        "Edit clothes: only the piece you change is shown. (0.1.0.9)",
        "Edit clothes: new brushes Puff, Crease, Pinch, Flatten and Protect. (0.1.0.10)",
        "Undo saves: one click puts a mod back. The last 10 saves of each mod are kept. (0.1.0.12)",
        "Item & race: put a copy of a whole mod on another item, or make it work for more races. (0.1.0.12)",
        "Stitch: see how many of the 10 materials an item uses, before you stitch. (0.1.0.13)",
        "Idles & dances: put the idle or dance of a mod on any other one, and pick in Penumbra which it plays. (0.2.0.0)",
        "3D view: more poses, and a ruler next to your body. (0.2.0.0)",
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
