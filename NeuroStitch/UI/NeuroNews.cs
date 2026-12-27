namespace NeuroStitch.UI;

/// <summary>
/// New functions. As long as one is in this list, it has a colored NEW with it. The menu has a dot on the page it is on, until that was opened once.
/// Take it out of the list at the next big version, when <see cref="PatchNotes"/> are cleaned up too.
/// </summary>
public static class NeuroNews
{
    public const string Motion = "motion_3d";

    public const string Battle = "battle_idles";

    public const string Hands = "ring_hands";

    public const string Slots = "any_slot";

    public const string Colors = "own_colors";

    private static readonly (string Id, MainWindow.Page Page)[] All =
    [
        (Motion, MainWindow.Page.Emotes),
        (Battle, MainWindow.Page.Emotes),
        (Hands, MainWindow.Page.Change),
        (Slots, MainWindow.Page.Change),
        (Colors, MainWindow.Page.Settings),
    ];

    public static bool IsNew(string id)
        => All.Any(n => n.Id == id);

    /// <summary>Whether there is something new on this page that was not on the screen yet.</summary>
    public static bool HasDot(PluginConfiguration configuration, MainWindow.Page page)
        => All.Any(n => n.Page == page && !configuration.UISettings.SeenNews.Contains(n.Id));

    /// <summary>The page is open now, so its dot goes away for good.</summary>
    public static void Seen(PluginConfiguration configuration, MainWindow.Page page)
    {
        var added = false;
        foreach (var (id, _) in All.Where(n => n.Page == page))
            added |= configuration.UISettings.SeenNews.Add(id);
        if (added)
            configuration.Save();
    }
}
