using System.IO;
using System.Text.RegularExpressions;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>Another body to fit clothes to, from a body mod such as Rue+ or Bibo+, in one of its sizes.</summary>
public sealed class FitBody
{
    /// <summary>The folder of the body mod.</summary>
    public string Mod { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>The size chosen in each option group of the body mod.</summary>
    public Dictionary<string, List<string>> Options { get; set; } = new();

    /// <summary>Short, for names: such as "Bibo+ Large".</summary>
    public string Label { get; set; } = string.Empty;

    public string Key
        => $"{Mod}|{string.Join(";", Options.OrderBy(o => o.Key).Select(o => $"{o.Key}={string.Join(",", o.Value)}"))}";
}

/// <summary>Finds the body mods in Penumbra and the sizes they have. They hold the same shapes as the devkits of their makers.</summary>
public static partial class SculptBodies
{
    [GeneratedRegex(@"e0000_top\.mdl", RegexOptions.IgnoreCase)]
    private static partial Regex TopRegex();

    [GeneratedRegex(@"e0000_dwn\.mdl", RegexOptions.IgnoreCase)]
    private static partial Regex LegsRegex();

    // Only the well-known bodies, not character copies or other mods that also change the body.
    [GeneratedRegex(@"^\s*(bibo\+|eve\+|lavabod\+|larue\+?|neolithe\+?|rue\+|ruexb\+|uranus rs\+?|yab\+?|yet another body\+?|tre|bibo\+? tre|muse\+?|pythia|dionys|the body se|tbse|gen3|tight ?& ?firm)\s*(v?[\d.]+)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex KnownBodyRegex();

    /// <summary>Whether this is one of the bodies offered: the about 15 public bodies people download: Bibo+, Eve+, LavaBod+, LaRue, Neolithe+, Rue+, RUEXB+, Uranus RS+, YAB+, Tre, Muse+, Pythia, Dionys, TBSE, Gen3 and Tight&Firm. Test builds are left out.</summary>
    public static bool IsKnownBody(string name)
        => KnownBodyRegex().IsMatch(name);

    /// <summary>Mods that change both the upper and the lower body. Only reads their settings files.</summary>
    public static List<(string Folder, string Name)> FindBodyMods(string modRoot, IReadOnlyDictionary<string, string> mods)
    {
        var found = new List<(string, string)>();
        foreach (var (folder, name) in mods)
        {
            if (!IsKnownBody(name))
                continue;

            try
            {
                var path = Path.Combine(modRoot, folder);
                if (!Directory.Exists(path))
                    continue;

                var (top, legs) = (false, false);
                foreach (var file in Directory.EnumerateFiles(path, "*.json"))
                {
                    var text = File.ReadAllText(file);
                    top |= TopRegex().IsMatch(text);
                    legs |= LegsRegex().IsMatch(text);
                    if (top && legs)
                        break;
                }

                if (top && legs)
                    found.Add((folder, name));
            }
            catch
            {
                // A mod that can not be read is not offered.
            }
        }

        return found.OrderBy(f => f.Item2, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsBody(string gamePath)
        => gamePath.Contains("e0000_", StringComparison.OrdinalIgnoreCase) && gamePath.StartsWith("chara/equipment/e0000/", StringComparison.OrdinalIgnoreCase);

    private static bool IsChestOrLegs(string gamePath)
        => IsBody(gamePath) && (gamePath.EndsWith("_top.mdl", StringComparison.OrdinalIgnoreCase) || gamePath.EndsWith("_dwn.mdl", StringComparison.OrdinalIgnoreCase));

    private static string Files(ModModels mod, Dictionary<string, List<string>> options)
        => string.Join("|", mod.Find(options).Where(m => IsChestOrLegs(m.GamePath)).Select(m => $"{m.GamePath}>{m.File}").Order(StringComparer.OrdinalIgnoreCase));

    /// <summary>The option groups that change the size of the chest or the legs. Nails, hands and feet are not sizes.</summary>
    public static List<ModOptionGroup> SizeGroups(ModModels mod)
    {
        var groups = new List<ModOptionGroup>();
        var defaults = mod.Defaults();
        foreach (var group in mod.Groups.Where(g => g.Options.Length > 1 && g.Name != ModOptionWriter.GroupName))
        {
            var seen = new HashSet<string>();
            foreach (var option in group.Options)
            {
                var chosen = new Dictionary<string, List<string>>(defaults) { [group.Name] = [option] };
                seen.Add(Files(mod, chosen));
                if (seen.Count > 1)
                    break;
            }

            if (seen.Count > 1)
                groups.Add(group);
        }

        return groups;
    }

    /// <summary>The undressed body with the models of the body mod in their place, slot by slot.</summary>
    public static List<(string Resolved, string GamePath)> BodyFiles(ModModels mod, IReadOnlyDictionary<string, List<string>> options,
        IReadOnlyList<(string Resolved, string GamePath)> baseBody)
    {
        var chosen = mod.Defaults();
        foreach (var (group, picked) in options)
            chosen[group] = picked;
        var models = mod.Find(chosen).Where(m => IsBody(m.GamePath)).ToList();
        var files = new List<(string, string)>();
        foreach (var (resolved, gamePath) in baseBody)
        {
            var slot = gamePath[(gamePath.LastIndexOf("e0000_", StringComparison.OrdinalIgnoreCase) + 6)..];
            var same = models.Where(m => m.GamePath.EndsWith("e0000_" + slot, StringComparison.OrdinalIgnoreCase)).ToList();
            var pick = same.FirstOrDefault(m => m.GamePath.Equals(gamePath, StringComparison.OrdinalIgnoreCase));
            if (pick.File is not { Length: > 0 })
                pick = same.FirstOrDefault(m => m.GamePath.Contains("c0201", StringComparison.OrdinalIgnoreCase));
            files.Add(pick.File is { Length: > 0 } ? (pick.File, pick.GamePath) : (resolved, gamePath));
        }

        return files;
    }

    /// <summary>A short name for a size: the body and the chosen options.</summary>
    public static string LabelOf(string modName, IReadOnlyDictionary<string, List<string>> options)
    {
        var body = Regex.Replace(modName, @"^hs-|-[\d.]+-\w+$", string.Empty).Trim();
        var sizes = options.SelectMany(o => o.Value).Where(v => v.Length > 0).Distinct().ToList();
        return sizes.Count == 0 ? body : $"{body} {string.Join(" ", sizes)}";
    }
}
