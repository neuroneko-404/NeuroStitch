using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeuroStitch.Features.Sculpt;

/// <summary>One list of options of a mod, as Penumbra shows it.</summary>
public sealed record ModOptionGroup(string Name, bool OnlyOne, string[] Options);

/// <summary>
/// The models of a Penumbra mod, and which of them its options turn on. The mod folder is only read.
/// </summary>
public sealed partial class ModModels
{
    private sealed record Choice(string Name, int Priority, JObject Data);

    private sealed record Group(string Name, string Type, int Priority, ulong Default, List<Choice> Options, List<JObject> Containers, JObject Data);

    private readonly string _folder;
    private readonly JObject? _always;
    private readonly List<Group> _groups = new();

    // Copies with toggles, and the file of the mod they were made from: that one is what everything here is about.
    private readonly Dictionary<string, string> _madeFrom;

    private string Untouched(string file)
        => _madeFrom.Count > 0 && _madeFrom.TryGetValue(file.Replace('\\', '/').ToLowerInvariant(), out var from) ? from : file;

    /// <summary>One model of the mod.</summary>
    /// <param name="Attributes">Which parts of the model are shown, one bit each, or null if the mod does not say.</param>
    /// <param name="Off">Attributes by name that the options turn off.</param>
    /// <param name="Shapes">Other shapes of the model that the options turn on.</param>
    public readonly record struct Model(string GamePath, string File, ushort? Attributes, IReadOnlySet<string>? Off = null, IReadOnlySet<string>? Shapes = null);

    public IReadOnlyList<ModOptionGroup> Groups { get; }

    /// <summary>Reads the lists of options of a mod. Throws nothing for what is missing: that is just not there.</summary>
    public ModModels(string folder)
    {
        _folder = folder;
        _madeFrom = ModOptionWriter.MadeFrom(folder);
        var meta = Read(Path.Combine(folder, "meta.json")) ?? new JObject();

        // Newer mods keep everything in one file, older ones have a file for every group.
        _always = meta["DefaultData"] as JObject ?? Read(Path.Combine(folder, "default_mod.json"));
        var groups = meta["Groups"] is JArray list
            ? list.OfType<JObject>()
            : Directory.EnumerateFiles(folder, "group_*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).Select(ReadGroup).OfType<JObject>();
        // Penumbra leaves out a group with a name that is there already.
        foreach (var group in groups.DistinctBy(g => (string?)g["Name"] ?? string.Empty))
        {
            var options = (group["Options"] as JArray)?.OfType<JObject>().Select(o => new Choice((string?)o["Name"] ?? string.Empty, Number(o["Priority"]), o)).ToList() ?? [];
            _groups.Add(new Group((string?)group["Name"] ?? string.Empty, (string?)group["Type"] ?? "Single", Number(group["Priority"]),
                (ulong?)group["DefaultSettings"] ?? 0, options, (group["Containers"] as JArray)?.OfType<JObject>().ToList() ?? [], group));
        }

        Groups = _groups.Where(g => !ModOptionWriter.IsOwnGroup(g.Name) && g.Options.Count > 0 && Matters(g)).Select(g => new ModOptionGroup(g.Name, g.Type == "Single", g.Options.Select(o => o.Name).ToArray())).ToList();
    }

    private static JObject? Read(string file)
        => File.Exists(file) ? JObject.Parse(File.ReadAllText(file)) : null;

    /// <summary>A group in a file of its own. One that is empty or broken is left out, as Penumbra does, so the rest of the mod still works.</summary>
    private static JObject? ReadGroup(string file)
    {
        try
        {
            return Read(file);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a file a mod points to is in its own folder. Names with dots in them, such as "Hmm... top", are fine.</summary>
    public static bool StaysInside(string relative)
        => !Path.IsPathRooted(relative) && !relative.Contains(':') && !relative.Split('/', '\\').Contains("..");

    private static int Number(JToken? token)
        => token is { Type: JTokenType.Integer } ? (int)token : 0;

    /// <summary>Options that only change colors or sounds make no difference here.</summary>
    private static bool Matters(Group group)
        => group.Type == "Imc" || group.Options.Select(o => o.Data).Concat(group.Containers)
            .Any(d => (d["Files"] as JObject)?.Properties().Any(p => IsItem(p.Name)) == true || Masks(d).Any() || Switches(d).Any());

    /// <summary>
    /// Whether another plugin (Proteus) made this option by bending the clothes to a body. Its wrinkles are in the file,
    /// so fitting has to start from a size of the maker instead.
    /// </summary>
    public bool IsRetargeted(string group, string option)
        => _groups.Where(g => g.Name == group).SelectMany(g => g.Options).Where(o => o.Name == option)
            .Any(o => (o.Data["Files"] as JObject)?.Properties().Any(f => Untouched((string?)f.Value ?? string.Empty).Replace('\\', '/').StartsWith("Body Retarget/", StringComparison.OrdinalIgnoreCase)) == true);

    /// <summary>What is chosen in every group when nobody chose anything.</summary>
    public Dictionary<string, List<string>> Defaults()
    {
        var chosen = new Dictionary<string, List<string>>();
        foreach (var group in _groups)
        {
            chosen[group.Name] = group.Type == "Single"
                ? group.Options.Skip((int)Math.Min(group.Default, 1000)).Take(1).Select(o => o.Name).ToList()
                : group.Options.Where((_, i) => i < 64 && (group.Default >> i & 1) != 0).Select(o => o.Name).ToList();
        }

        return chosen;
    }

    /// <summary>The models that are on with these options. Follows the order Penumbra uses: the highest priority wins, then the last group.</summary>
    /// <param name="fits">Also look at the options this plugin added. Without them, it finds the models as the mod came.</param>
    /// <param name="changes">If given, gets everything these options tell the game about items, the most important first.</param>
    /// <param name="all">If given, gets every file of these options, by game path: also materials and textures. One without a folder on disk is a file of the game itself.</param>
    public List<Model> Find(IReadOnlyDictionary<string, List<string>> chosen, bool fits = false, Dictionary<string, string>? all = null, List<JObject>? changes = null)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var masks = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);

        var switches = new Dictionary<(string Type, string Slot, int Id, string Name), bool>();

        void Add(JObject? data)
        {
            if (data?["Files"] is JObject list)
            {
                foreach (var (gamePath, file) in list)
                {
                    if (all != null && (string?)file is { Length: > 0 } any && StaysInside(any))
                        all.TryAdd(gamePath.Replace('\\', '/').ToLowerInvariant(), Path.Combine(_folder, Untouched(any).Replace('\\', '/')));
                    if (IsItem(gamePath) && (string?)file is { Length: > 0 } path && StaysInside(path))
                        files.TryAdd(gamePath.Replace('\\', '/').ToLowerInvariant(), Untouched(path).Replace('\\', '/'));
                }
            }

            if (data == null)
                return;

            // "Use this file of the game there instead", which mods made with an item swap often have for their textures.
            foreach (var (gamePath, other) in data["FileSwaps"] as JObject ?? [])
            {
                if ((string?)other is { Length: > 0 } swap)
                    all?.TryAdd(gamePath.Replace('\\', '/').ToLowerInvariant(), swap.Replace('\\', '/').ToLowerInvariant());
            }

            if (data["Manipulations"] is JArray told)
                changes?.AddRange(told.OfType<JObject>());
            foreach (var (item, mask) in Masks(data))
                masks.TryAdd(item, mask);
            foreach (var (target, on) in Switches(data))
                switches.TryAdd(target, on);
        }

        // The most exact one counts: for this item, then for the slot, then for everything.
        HashSet<string> Named(string type, string gamePath, bool wanted)
        {
            var key = KeyOf(gamePath);
            // Penumbra calls tails and ears by the same name.
            var slot = IsGlasses(key) ? "gls" : key.Split('_')[^1] is var end && end == "til" ? "zer" : end;
            var id = key.Length > 5 && int.TryParse(key.AsSpan(1, 4), out var number) ? number : -1;
            return switches.Keys.Where(s => s.Type == type && (s.Slot.Length == 0 || s.Slot == slot) && (s.Id < 0 || s.Id == id))
                .GroupBy(s => s.Name).Where(g => switches[g.OrderByDescending(s => s.Id >= 0).ThenByDescending(s => s.Slot.Length > 0).First()] == wanted)
                .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var group in _groups.AsEnumerable().Reverse().OrderByDescending(g => g.Priority))
        {
            if (!fits && ModOptionWriter.IsOwnGroup(group.Name))
                continue;

            var on = chosen.GetValueOrDefault(group.Name) ?? [];
            switch (group.Type)
            {
                case "Single":
                    Add(group.Options.FirstOrDefault(o => on.Contains(o.Name))?.Data);
                    break;
                case "Combining":
                {
                    var index = 0;
                    for (var i = 0; i < Math.Min(group.Options.Count, 20); i++)
                        index |= on.Contains(group.Options[i].Name) ? 1 << i : 0;
                    Add(group.Containers.ElementAtOrDefault(index));
                    break;
                }
                case "Imc":
                {
                    var picked = group.Options.Where(o => on.Contains(o.Name)).ToList();
                    if (picked.Any(o => (bool?)o.Data["IsDisableSubMod"] == true) || group.Data["Identifier"] is not JObject target || ItemOf(target) is not { } item)
                        break;

                    // Options switch parts over: something that is on by default goes off.
                    var mask = picked.Aggregate(Number(group.Data["DefaultEntry"]?["AttributeMask"]), (m, o) => m ^ Number(o.Data["AttributeMask"]));
                    masks.TryAdd(item, (ushort)mask);
                    break;
                }
                default:
                    foreach (var option in group.Options.Where(o => on.Contains(o.Name)).OrderByDescending(o => o.Priority))
                        Add(option.Data);
                    break;
            }
        }

        Add(_always);
        return files.Select(f => new Model(f.Key, Path.Combine(_folder, f.Value), masks.TryGetValue(KeyOf(f.Key), out var mask) ? mask : null, Named("Atr", f.Key, false), Named("Shp", f.Key, true)))
            .Where(m => File.Exists(m.File)).ToList();
    }

    /// <summary>All clothes models of the mod, whatever the options are. Only tops and legs, as those bring the skin of a body along.</summary>
    public List<Model> WithSkin()
        => _groups.SelectMany(g => g.Name == ModOptionWriter.GroupName ? [] : g.Options.Select(o => o.Data).Concat(g.Containers)).Append(_always)
            .SelectMany(d => (d?["Files"] as JObject)?.Properties() ?? [])
            .Where(p => IsItem(p.Name) && KeyOf(p.Name).Split('_')[^1] is "top" or "dwn" && (string?)p.Value is { Length: > 0 } file && StaysInside(file))
            .Select(p => new Model(p.Name.Replace('\\', '/').ToLowerInvariant(), Path.Combine(_folder, Untouched((string?)p.Value ?? string.Empty).Replace('\\', '/')), null))
            .Where(m => File.Exists(m.File)).DistinctBy(m => m.File.ToLowerInvariant()).Take(12).ToList();

    private static IEnumerable<(string Item, ushort Mask)> Masks(JObject data)
    {
        if (data["Manipulations"] is not JArray list)
            yield break;

        foreach (var change in list.OfType<JObject>())
        {
            if ((string?)change["Type"] == "Imc" && change["Manipulation"] is JObject what && ItemOf(what) is { } item && what["Entry"]?["AttributeMask"] is { } mask)
                yield return (item, (ushort)Number(mask));
        }
    }

    /// <summary>Parts and shapes that are switched by name. Those that depend on something else, such as a race, are left out.</summary>
    private static IEnumerable<((string Type, string Slot, int Id, string Name) Target, bool On)> Switches(JObject data)
    {
        if (data["Manipulations"] is not JArray list)
            yield break;

        foreach (var change in list.OfType<JObject>())
        {
            var type = (string?)change["Type"];
            if (type is not ("Atr" or "Shp") || change["Manipulation"] is not JObject what || what["GenderRaceCondition"] is { } race && Number(race) != 0
                || (string?)what["ConnectorCondition"] is { Length: > 0 } and not "None" || (string?)what[type == "Atr" ? "Attribute" : "Shape"] is not { } name)
                continue;

            var place = (string?)what["Slot"] is { Length: > 0 } slot and not "Unknown" ? SlotOf(slot) ?? "other" : string.Empty;
            yield return ((type, place, int.TryParse((string?)what["Id"], out var id) ? id : -1, name), (bool?)what["Entry"] ?? true);
        }
    }

    private static string? SlotOf(string? slot)
        => slot switch
        {
            "Head" => "met", "Body" => "top", "Hands" => "glv", "Legs" => "dwn", "Feet" => "sho",
            "Ears" => "ear", "Neck" => "nek", "Wrists" => "wrs", "RFinger" => "rir", "LFinger" => "ril", "Hair" => "hir", "Ear" => "zer", "Glasses" => "gls",
            _ => null
        };

    /// <summary>How Penumbra calls the slot and number of an item, or null if it is no clothing or jewelry.</summary>
    public static (string Slot, int Id)? TargetOf(string key)
    {
        var slot = key.Split('_')[^1] switch
        {
            "met" => "Head", "top" => "Body", "glv" => "Hands", "dwn" => "Legs", "sho" => "Feet",
            "ear" => "Ears", "nek" => "Neck", "wrs" => "Wrists", "rir" => "RFinger", "ril" => "LFinger",
            _ => null
        };
        return slot != null && key[0] is 'e' or 'a' && int.TryParse(key.AsSpan(1, Math.Min(4, key.Length - 1)), out var id) ? (slot!, id) : null;
    }

    /// <summary>Where Penumbra looks for the parts of a model that a toggle hides. Hair, tails and ears can have those too. The number is null if it is not needed.</summary>
    public static (string Slot, int? Id)? SwitchTargetOf(string key)
    {
        if (TargetOf(key) is { } item)
            return (IsGlasses(key) ? "Glasses" : item.Slot, item.Id);

        return key.Split('_')[^1] switch
        {
            "hir" when key[0] == 'h' && int.TryParse(key.AsSpan(1, Math.Min(4, key.Length - 1)), out var id) => ("Hair", id),
            "til" or "zer" => ("Ear", null),
            _ => null
        };
    }

    private static string? ItemOf(JObject target)
    {
        var slot = SlotOf((string?)target["EquipSlot"]);
        var kind = (string?)target["ObjectType"] switch { "Equipment" => "e", "Accessory" => "a", _ => null };
        return slot == null || kind == null ? null : $"{kind}{Number(target["PrimaryId"]):D4}_{slot}";
    }

    /// <summary>Clothes, jewelry, hair, tails and ears: the things a mod can bring for the body.</summary>
    public static bool IsItem(string gamePath)
        => ItemRegex().IsMatch(gamePath.Replace('\\', '/'));

    /// <summary>The same for every race, such as e6039_met.</summary>
    public static string KeyOf(string gamePath)
    {
        var name = Path.GetFileNameWithoutExtension(gamePath.Replace('\\', '/')).ToLowerInvariant();
        return name.Length > 5 && name[0] == 'c' ? name[5..] : name;
    }

    /// <summary>Glasses and other facewear. The game names their models like hats, but they have a slot of their own and these numbers.</summary>
    public static bool IsGlasses(string key)
        => key.StartsWith("e55", StringComparison.OrdinalIgnoreCase) && key.EndsWith("_met", StringComparison.OrdinalIgnoreCase);

    public static string SlotName(string key)
        => IsGlasses(key) ? "Glasses" : key.Split('_')[^1] switch
        {
            "met" => "Hat", "top" => "Top", "glv" => "Gloves", "dwn" => "Legs", "sho" => "Shoes", "ear" => "Earrings",
            "nek" => "Necklace", "wrs" => "Bracelets", "rir" => "Right ring", "ril" => "Left ring", "hir" => "Hair",
            "til" => "Tail", "zer" => "Ears",
            var other => other
        };

    [GeneratedRegex(@"^chara/(equipment/e\d{4}|accessory/a\d{4}|human/c\d{4}/obj/(hair/h|tail/t|zear/z)\d{4})/model/c\d{4}\w+\.mdl$", RegexOptions.IgnoreCase)]
    private static partial Regex ItemRegex();
}
