namespace NeuroStitch.UI;

/// <summary>
/// What is new, shown once in the window after an update. Only for big versions: small ones do not touch this list, so nothing pops up for them.
/// </summary>
public static class PatchNotes
{
    /// <summary>The big version these notes are about. Empty while there has not been one.</summary>
    public const string Version = "";

    public static readonly string[] Lines = [];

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
