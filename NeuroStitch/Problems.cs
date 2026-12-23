using System.Text.RegularExpressions;

namespace NeuroStitch;

/// <summary>What went wrong since the game started, to copy and send to the maker. Folders are left out, as they can hold someone's name.</summary>
public static partial class Problems
{
    private const int Most = 15;
    private const int Longest = 2500;

    private static readonly List<(DateTime Time, string Text)> Known = [];

    /// <summary>Something went wrong that was not told on the bar at the top yet.</summary>
    public static bool Unread { get; set; }

    /// <summary>Writes an error in the log, and remembers it for the report.</summary>
    public static void Problem(this Logger logger, string text)
    {
        logger.Error(text);
        Remember(text);
        Unread = true;
    }

    /// <summary>Remembers what the user was told, without a bar at the top.</summary>
    public static void Remember(string text)
    {
        lock (Known)
        {
            if (Known.Count > 0 && Known[^1].Text == text)
                return;

            Known.Add((DateTime.Now, text));
            if (Known.Count > Most)
                Known.RemoveAt(0);
        }
    }

    public static string Report(string version)
    {
        lock (Known)
        {
            var lines = Known.AsEnumerable().Reverse().Select(k => $"[{k.Time:HH:mm:ss}] {Clean(k.Text)}");
            return $"Neuro Stitch {version}\n{(Dalamud.Utility.Util.IsWine() ? "Linux or Mac" : "Windows")}, Dalamud {typeof(Dalamud.Plugin.IDalamudPlugin).Assembly.GetName().Version}\n\n"
                + (Known.Count == 0 ? "Nothing went wrong since the game started." : string.Join("\n\n", lines));
        }
    }

    /// <summary>Only the name of a file stays of a whole path, and the name of the computer's user goes.</summary>
    public static string Clean(string text)
    {
        text = PathRegex().Replace(text, m => m.Value[(m.Value.LastIndexOfAny(['/', '\\']) + 1)..]);
        if (Environment.UserName is { Length: > 2 } user)
            text = Regex.Replace(text, $@"\b{Regex.Escape(user)}\b", "user", RegexOptions.IgnoreCase);
        return text.Length > Longest ? text[..Longest] + "..." : text;
    }

    // From the start of a path to the last slash on the line. Names of folders can have spaces and quotes in them, so nothing before that is safe to keep.
    [GeneratedRegex(@"(?:\b[A-Za-z]:[\\/]|\\\\|(?<![\w.])/(?:home|users|mnt|media|run|tmp|var|opt|root)/)[^\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex PathRegex();
}
