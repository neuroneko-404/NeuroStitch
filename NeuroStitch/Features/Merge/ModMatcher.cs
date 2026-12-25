using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace NeuroStitch.Features.Merge;

/// <summary>Finds which mods are the same clothes for another body. Only reads the lists of options, never changes anything.</summary>
public static class ModMatcher
{
    /// <param name="Core">The words of the name without the body and the maker.</param>
    /// <param name="Models">The places of its models in the game.</param>
    /// <param name="Looks">How many textures and materials it has. An upscale often has none.</param>
    public sealed record Known(string Folder, string Name, string Author, string[] Core, HashSet<string> Models, int Looks, bool ForBody);

    private static readonly HashSet<string> BodyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "rue", "ruexb", "yab", "yas", "yabrue", "neolithe", "neo", "nl", "lavabod", "lava", "lb", "bibo", "b", "eve", "tre", "tf3", "tfgen3", "gen3", "tbse", "uranus", "urs", "larue", "omoi", "wc", "sc", "sayonara",
        "upscale", "upscaled", "upscales", "refit", "refits", "refitted", "port", "ported", "addon", "add", "on", "for", "and", "by", "the", "of", "to", "in", "a", "with", "version", "ver", "edit", "size", "sizes", "body", "bodies", "only", "original", "x",
    };

    private static readonly HashSet<string> Bodies = new(StringComparer.OrdinalIgnoreCase)
        { "rue", "ruexb", "yab", "yas", "yabrue", "neolithe", "nl", "lavabod", "lava", "lb", "bibo", "eve", "tre", "tf3", "gen3", "tbse", "uranus", "larue", "upscale", "upscaled", "refit", "refitted", "addon" };

    private static string[] Words(string text)
        => text.Split(text.Where(c => !char.IsLetterOrDigit(c)).Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Without the maker in brackets at the start, and the number of a second copy at the end.</summary>
    private static string Plain(string name)
    {
        var plain = System.Text.RegularExpressions.Regex.Replace(name, @"^\s*(\[[^\]]*\]\s*)+", string.Empty);
        plain = System.Text.RegularExpressions.Regex.Replace(plain, @"\s*\(\d+\)\s*$", string.Empty);
        return plain.Trim().Length > 0 ? plain : name;
    }

    public static string[] CoreOf(string name)
        => Words(Plain(name)).Select(w => w.ToLowerInvariant()).Where(w => !BodyWords.Contains(w)).Distinct().ToArray();

    /// <summary>A short name for an upscale, next to the mod it is for: "[Rina] L ♡ Lazy for YAB &amp; Rue" becomes "YAB &amp; Rue".</summary>
    public static string Label(string name, string main)
    {
        var known = Words(Plain(main)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var left = Plain(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(p => Words(p) is var words && (words.Length == 0 || !words.All(known.Contains))).ToList();
        while (left.Count > 0 && (Words(left[0]).Length == 0 || Words(left[0])[0].ToLowerInvariant() is "for" or "by" or "and"))
            left.RemoveAt(0);
        while (left.Count > 0 && (Words(left[^1]).Length == 0 || Words(left[^1])[^1].ToLowerInvariant() is "for" or "by" or "and"))
            left.RemoveAt(left.Count - 1);
        var label = string.Join(' ', left).Trim(' ', '-', '_', ',', ':', '|');
        // "[Tre+]" becomes "Tre+", but "Tights (Rue)" stays.
        label = Balanced(label.Trim('(', '[', ')', ']')) ? label.Trim('(', '[', ')', ']') : label;
        return label.Length is 0 or > 40 ? Plain(name).Length > 40 ? Plain(name)[..40].Trim() : Plain(name) : label;
    }

    private static bool Balanced(string text)
        => text.Count(c => c == '(') == text.Count(c => c == ')') && text.Count(c => c == '[') == text.Count(c => c == ']');

    /// <summary>Reads a mod, or null if it changes no models or can not be read.</summary>
    public static Known? Look(string folder, string name)
    {
        try
        {
            var meta = ModMerger.Load(folder);
            var paths = meta.Descendants().OfType<JProperty>().Where(p => p.Name == "Files" && p.Value is JObject).SelectMany(p => ((JObject)p.Value).Properties()).Select(p => p.Name.Replace('\\', '/').ToLowerInvariant()).ToHashSet();
            var models = paths.Where(p => p.EndsWith(".mdl", StringComparison.Ordinal)).ToHashSet();
            var looks = paths.Count(p => p.EndsWith(".mtrl", StringComparison.Ordinal) || p.EndsWith(".tex", StringComparison.Ordinal));
            return models.Count == 0 ? null : new Known(folder, name, (string?)meta["Author"] ?? string.Empty, CoreOf(name), models, looks, Words(name).Any(Bodies.Contains));
        }
        catch (Exception)
        {
            // Whatever is wrong with this one mod, such as an odd value in its lists, may not stop the search of all others.
            return null;
        }
    }

    public static List<Known> LookAll(string modRoot, IReadOnlyDictionary<string, string> mods)
    {
        var found = new System.Collections.Concurrent.ConcurrentBag<Known>();
        Parallel.ForEach(mods, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, mod =>
        {
            if (Look(Path.Combine(modRoot, mod.Key), mod.Value) is { } known)
                found.Add(known);
        });
        return found.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Whether a mod looks like an upscale of another one: the same name but for the body, for the same item.</summary>
    public static bool IsUpscaleOf(Known upscale, Known main)
        => upscale != main && main.Looks > 0 && upscale.ForBody && upscale.Core.Length > 0 && upscale.Core.Sum(w => w.Length) > 2
            && upscale.Core.ToHashSet().SetEquals(main.Core) && upscale.Looks < main.Looks && upscale.Models.Overlaps(main.Models);

    /// <summary>All mods with their upscales, for the list the user can pick from.</summary>
    public static List<(Known Main, List<Known> Upscales)> Pairs(IReadOnlyList<Known> mods)
    {
        var byName = mods.GroupBy(m => string.Join(' ', m.Core.Order(StringComparer.Ordinal))).Where(g => g.Count() > 1);
        var pairs = new List<(Known, List<Known>)>();
        foreach (var same in byName)
        {
            // Two copies of the same mod: one of them is enough.
            var mains = same.Where(m => !same.Any(o => IsUpscaleOf(m, o))).GroupBy(m => (m.Name, m.Looks, m.Models.Count)).Select(g => g.First());
            foreach (var main in mains)
            {
                var upscales = same.Where(m => IsUpscaleOf(m, main)).GroupBy(m => (m.Name, m.Models.Count)).Select(g => g.First()).ToList();
                if (upscales.Count > 0)
                    pairs.Add((main, upscales));
            }
        }

        return pairs.OrderBy(p => p.Item1.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
