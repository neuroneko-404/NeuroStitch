using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.Features.Merge;

/// <summary>
/// Puts a mod and its upscales (the same clothes for other bodies) together into one new mod. The mods it reads are never changed.
/// Sizes of an upscale go into the size list of the mod where that is possible. Anything else of it only shows when one of its sizes is chosen.
/// </summary>
public static class ModMerger
{
    /// <param name="Folder">The full path of the mod.</param>
    /// <param name="Enabled">Whether it is on now. The new mod starts with what is chosen now.</param>
    /// <param name="Chosen">The options that are chosen now, or null for those of the maker.</param>
    public sealed record Source(string Folder, string Name, bool Enabled = false, IReadOnlyDictionary<string, List<string>>? Chosen = null);

    /// <param name="Copies">The files to copy: from where, and where to in the new mod.</param>
    /// <param name="Lists">What the options of the new mod will look like. Added are those that came from an upscale.</param>
    public sealed record Plan(JObject Meta, List<(string From, string To)> Copies, List<(string Name, string[] Options, HashSet<string> Added, bool Later)> Lists, List<string> Notes);

    private const string VersionGroup = "Version";
    private const string Original = "Original";
    private const string ExtraGroup = "Extras";
    private const int MaxMultiOptions = 32;

    private static readonly string[] DataKeys = ["Files", "FileSwaps", "Manipulations"];

    public static Plan Make(Source main, IReadOnlyList<Source> upscales, string name)
    {
        var work = new Work(main);
        foreach (var upscale in upscales)
            work.Add(upscale);
        return work.Finish(name, [main, .. upscales]);
    }

    /// <summary>Writes the new mod into its own folder. It still has to be added to Penumbra.</summary>
    public static void Write(string modRoot, string folder, Plan plan)
    {
        var root = Path.Combine(modRoot, folder);
        if (Directory.Exists(root))
            throw new IOException($"{folder} is there already.");

        // Written next to it first, so a half written mod never shows up in Penumbra.
        var temporary = root + ".writing";
        if (Directory.Exists(temporary))
            Directory.Delete(temporary, true);
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (var (from, to) in plan.Copies)
            {
                var target = Path.Combine(temporary, to.Replace('\\', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(from, target, true);
            }

            File.WriteAllText(Path.Combine(temporary, "meta.json"), plan.Meta.ToString(Formatting.Indented));
            Directory.Move(temporary, root);
        }
        catch
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, true);
            throw;
        }
    }

    /// <summary>The options of a mod in the newest form, with everything in one object, also if it is still in separate files.</summary>
    public static JObject Load(string folder)
    {
        var meta = Read(Path.Combine(folder, "meta.json")) ?? throw new InvalidDataException("This mod has no meta.json.");
        if (meta["Groups"] is not JArray && (int?)meta["FileVersion"] is not >= 4)
        {
            meta["DefaultData"] = Read(Path.Combine(folder, "default_mod.json")) is { } always
                ? new JObject(DataKeys.Where(k => always[k] != null).Select(k => new JProperty(k, always[k])))
                : new JObject();
            var groups = new JArray();
            foreach (var file in Directory.EnumerateFiles(folder, "group_*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (ReadGroup(file) is not { } group)
                    continue;

                group.Remove("Version");
                groups.Add(group);
            }

            meta["Groups"] = groups;
        }

        if (meta["Groups"] is not JArray list)
            meta["Groups"] = list = new JArray();
        foreach (var broken in list.Where(g => g is not JObject).ToList())
            broken.Remove();
        foreach (var part in list.OfType<JObject>().SelectMany(g => OptionsOf(g).Prepend(g)))
        {
            if (!Guid.TryParse((string?)part["Id"], out var id) || id == Guid.Empty)
                part["Id"] = Guid.NewGuid().ToString();
        }

        return meta;
    }

    /// <summary>A mod only gets its own files. One that points out of its folder, by mistake or not, does not get others copied, or written somewhere else.</summary>
    internal static bool IsInside(string folder, string file)
        => Path.GetFullPath(file).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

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

    private static JObject? Read(string file)
    {
        if (!File.Exists(file))
            return null;

        using var reader = new JsonTextReader(new StringReader(File.ReadAllText(file))) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }

    public static IEnumerable<JObject> OptionsOf(JObject group)
        => (group["Options"] as JArray)?.OfType<JObject>() ?? [];

    /// <summary>Everything in a group that can hold files: its options, or for some kinds a list of its own.</summary>
    internal static IEnumerable<JObject> DataOf(JObject group)
        => OptionsOf(group).Concat((group["Containers"] as JArray)?.OfType<JObject>() ?? []);

    private static IEnumerable<JProperty> FilesOf(JObject? data)
        => (data?["Files"] as JObject)?.Properties().Where(p => p.Value.Type == JTokenType.String) ?? [];

    private static HashSet<string> PathsOf(JObject? data)
        => FilesOf(data).Concat((data?["FileSwaps"] as JObject)?.Properties() ?? []).Select(p => PathKey(p.Name)).ToHashSet();

    /// <summary>What an option tells the game about, without what it tells.</summary>
    private static IEnumerable<string> ChangesOf(JObject data)
        => (data["Manipulations"] as JArray)?.OfType<JObject>().Select(ChangeKey) ?? [];

    private static string ChangeKey(JObject change)
    {
        var about = (JObject)change.DeepClone();
        (about["Manipulation"] as JObject)?.Remove("Entry");
        return about.ToString(Formatting.None);
    }

    private static string PathKey(string gamePath)
        => gamePath.Replace('\\', '/').ToLowerInvariant();

    private static bool HasData(JObject? data)
        => data != null && DataKeys.Any(k => data[k] is JContainer { Count: > 0 });

    private static string NameOf(JObject part)
        => (string?)part["Name"] ?? string.Empty;

    private static string IdOf(JObject part)
        => (string?)part["Id"] ?? string.Empty;

    private static int PriorityOf(JObject group)
        => group["Priority"] is { Type: JTokenType.Integer } p ? (int)p : 0;

    private static bool IsSingle(JObject group)
        => ((string?)group["Type"] ?? "Single") == "Single";

    private static bool Depends(JObject part)
        => part["Condition"] is JObject || part["ParentSetting"] is { Type: JTokenType.String };

    private static JObject When(string option)
        => new() { ["Type"] = "Setting", ["Setting"] = option };

    private static readonly HashSet<string> SizeWords = new(StringComparer.OrdinalIgnoreCase)
        { "size", "sizes", "option", "options", "top", "tops", "bottom", "bottoms", "body", "bodies", "chest", "legs", "leg", "pants", "gloves", "shoes", "model", "models", "the", "of", "for", "select", "choose" };

    /// <summary>"Small" from a list "Size Rue" becomes "Rue Small", as it now stands between the sizes of other bodies.</summary>
    private static string OptionName(string group, string option)
    {
        static string Bare(string text)
            => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        var words = group.Split([' ', '-', '_', '(', ')', '[', ']', ':', '/', '|'], StringSplitOptions.RemoveEmptyEntries).Where(w => !SizeWords.Contains(w) && Bare(w).Length > 0).ToList();
        return words.Count is 0 or > 3 || words.Any(w => Bare(option).Contains(Bare(w), StringComparison.Ordinal)) ? option : $"{string.Join(' ', words)} {option}";
    }

    internal sealed class Work
    {
        private readonly string _mainFolder;
        private readonly JObject _meta;
        private readonly JArray _groups;
        private readonly List<(string From, string To)> _copies = [];
        private readonly List<string> _notes = [];

        // What is in every file of the new mod, and where something is that is in it already.
        private readonly Dictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _known = [];
        private readonly HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _added = [];
        private readonly HashSet<string> _extras = [];

        /// <summary>Starts with a copy of everything in the main mod.</summary>
        public Work(Source main)
        {
            _mainFolder = main.Folder;
            _meta = Load(main.Folder);
            _groups = (JArray)_meta["Groups"]!;
            _meta["DefaultData"] ??= new JObject();

            // The mod is copied as it is, without the lists of options, as those are written anew, and without old copies of them.
            foreach (var file in Directory.EnumerateFiles(main.Folder, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(main.Folder, file).Replace('/', '\\');
                if (!relative.Contains('\\') && (relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
                    continue;

                _copies.Add((file, relative));
                _folders.Add(relative.Split('\\')[0]);
            }

            var hashes = new ConcurrentDictionary<string, string>();
            Parallel.ForEach(_copies, copy => hashes[copy.To] = HashOf(copy.From));
            foreach (var (_, to) in _copies)
            {
                _hashes[to] = hashes[to];
                _known.TryAdd(hashes[to], to);
            }

            foreach (var group in _groups.OfType<JObject>())
                Choose(group, main.Chosen);
        }

        private static string HashOf(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        /// <summary>The new mod starts with what is chosen now.</summary>
        public static void Choose(JObject group, IReadOnlyDictionary<string, List<string>>? chosen)
        {
            if (chosen?.GetValueOrDefault(NameOf(group)) is not { } names)
                return;

            var options = OptionsOf(group).Select(NameOf).ToList();
            if (IsSingle(group))
            {
                if (names.Count > 0 && options.IndexOf(names[0]) is >= 0 and var index)
                    group["DefaultSettings"] = index;
                return;
            }

            ulong bits = 0;
            for (var i = 0; i < options.Count && i < 64; i++)
                bits |= names.Contains(options[i]) ? 1ul << i : 0;
            group["DefaultSettings"] = bits;
        }

        private static JObject? ChosenOf(JObject group)
            => OptionsOf(group).ElementAtOrDefault((int)Math.Min((ulong?)group["DefaultSettings"] ?? 0, 100000));

        /// <summary>Puts one more mod in it. A list of options with the same meaning gets its new sizes, others are added as new lists.</summary>
        public void Add(Source source)
        {
            var label = ModMatcher.Label(source.Name, NameOf(_meta));
            var mod = WithOwnIds(Load(source.Folder));
            var groups = ((JArray)mod["Groups"]!).OfType<JObject>().ToList();
            var always = mod["DefaultData"] as JObject ?? new JObject();
            TakeFiles(source, label, groups, always);
            foreach (var group in groups)
            {
                Choose(group, source.Chosen);
                group.Remove("Page");
            }

            groups = WithoutSame(mod, groups);
            DropKnown(always);

            // Something else than the mod itself, like shoes for a top: both can be on at the same time.
            var present = _groups.OfType<JObject>().SelectMany(DataOf).Append(_meta["DefaultData"] as JObject).SelectMany(PathsOf).ToHashSet();
            var apart = !groups.SelectMany(DataOf).Append(always).SelectMany(PathsOf).Any(present.Contains);
            var joined = Join(groups, always, source.Enabled);
            foreach (var (group, _) in joined)
                groups.Remove(group);
            KeepLoose(always);

            // The rest wins from everything that is there already, as it did as a mod of its own.
            var top = _groups.OfType<JObject>().Select(PriorityOf).DefaultIfEmpty(0).Max() + 1;
            var low = groups.Select(PriorityOf).DefaultIfEmpty(0).Min();
            foreach (var group in groups)
                group["Priority"] = top + 1 + PriorityOf(group) - low;

            if (joined.Count > 0)
            {
                // Only there when one of its sizes is chosen.
                var ids = joined.SelectMany(j => j.Options).Distinct().ToList();
                if (HasData(always))
                {
                    var option = new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = label };
                    CopyData(always, option);
                    groups.Insert(0, new JObject
                    {
                        ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString(), ["Name"] = $"{label} files", ["Priority"] = top, ["Options"] = new JArray(option),
                    });
                }

                OnlyAll(groups, ids);
            }
            else if (groups is [{ } only] && IsSingle(only) && !HasData(always) && !Depends(only) && OptionsOf(only).Any())
            {
                var options = (JArray)only["Options"]!;
                var off = OptionsOf(only).ToList().FindIndex(o => !HasData(o));
                if (off < 0)
                {
                    options.Insert(0, new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = Free(apart ? "Off" : Original, OptionsOf(only)) });
                    only["DefaultSettings"] = ((ulong?)only["DefaultSettings"] ?? 0) + 1;
                    off = 0;
                }

                if (!source.Enabled)
                    only["DefaultSettings"] = off;
            }
            else if (apart && (groups.Count > 0 || HasData(always)))
            {
                var extra = _groups.OfType<JObject>().FirstOrDefault(g => _extras.Contains(IdOf(g)) && OptionsOf(g).Count() < MaxMultiOptions);
                if (extra == null)
                {
                    extra = new JObject
                    {
                        ["Type"] = "Multi", ["Id"] = Guid.NewGuid().ToString(), ["Name"] = Free(ExtraGroup, _groups.OfType<JObject>()), ["Priority"] = top, ["DefaultSettings"] = 0, ["Options"] = new JArray(),
                    };
                    _groups.Add(extra);
                    _extras.Add(IdOf(extra));
                }

                var option = new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = Free(label, OptionsOf(extra)) };
                CopyData(always, option);
                if (source.Enabled)
                    extra["DefaultSettings"] = ((ulong?)extra["DefaultSettings"] ?? 0) | 1ul << OptionsOf(extra).Count();
                ((JArray)extra["Options"]!).Add(option);
                _added.Add(IdOf(option));
                OnlyAll(groups, [IdOf(option)]);
            }
            else if (groups.Count > 0 || HasData(always))
            {
                var version = _groups.OfType<JObject>().FirstOrDefault(g => NameOf(g) == VersionGroup && IsSingle(g) && OptionsOf(g).FirstOrDefault() is { } first && NameOf(first) == Original && !HasData(first));
                if (version == null)
                {
                    version = new JObject
                    {
                        ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString(), ["Name"] = Free(VersionGroup, _groups.OfType<JObject>()), ["Priority"] = top, ["DefaultSettings"] = 0,
                        ["Options"] = new JArray(new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = Original }),
                    };
                    _groups.Add(version);
                }

                var option = new JObject { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = Free(label, OptionsOf(version)) };
                CopyData(always, option);
                ((JArray)version["Options"]!).Add(option);
                _added.Add(IdOf(option));
                if (source.Enabled)
                    version["DefaultSettings"] = OptionsOf(version).Count() - 1;
                OnlyAll(groups, [IdOf(option)]);
            }

            foreach (var group in groups)
            {
                if (_groups.OfType<JObject>().Any(g => NameOf(g).Equals(NameOf(group), StringComparison.OrdinalIgnoreCase)))
                    group["Name"] = Free($"{NameOf(group)} ({label})", _groups.OfType<JObject>());
                _groups.Add(group);
                _added.UnionWith(OptionsOf(group).Where(o => NameOf(o) != Original).Select(IdOf));
            }

            if (mod["RequiredFeatures"] is JArray needs)
                _meta["RequiredFeatures"] = new JArray(((_meta["RequiredFeatures"] as JArray)?.Values<string>() ?? []).Concat(needs.Values<string>()).Distinct());
        }

        /// <summary>
        /// Groups that are only there when one of these options is chosen. Toggles of the mod itself that would do nothing then,
        /// as the new ones are about the same item and win from them, are not shown at that moment.
        /// </summary>
        private void OnlyAll(IEnumerable<JObject> groups, IReadOnlyList<string> options)
        {
            foreach (var group in groups)
            {
                var always = !Depends(group) && (string?)group["Type"] == "Imc" && OptionsOf(group).All(o => (bool?)o["IsDisableSubMod"] != true && !Depends(o));
                Only(group, options);
                if (!always)
                    continue;

                foreach (var rival in _groups.OfType<JObject>().Where(g => (string?)g["Type"] == "Imc" && !OptionsOf(g).Any(o => _added.Contains(IdOf(o)))
                             && PriorityOf(g) < PriorityOf(group) && JToken.DeepEquals(g["Identifier"], group["Identifier"])
                             && ((bool?)group["AllVariants"] ?? false) == ((bool?)g["AllVariants"] ?? false)))
                {
                    var not = new JObject { ["Type"] = "Not", ["Condition"] = AnyOf(options) };
                    rival["Condition"] = rival["Condition"] is JObject own ? new JObject { ["Type"] = "And", ["Conditions"] = new JArray(not, own) } : not;
                }
            }
        }

        private static JObject AnyOf(IReadOnlyList<string> options)
            => options.Count == 1 ? When(options[0]) : new JObject { ["Type"] = "Or", ["Conditions"] = new JArray(options.Select(When)) };

        /// <summary>Makes a group depend on one of these options being chosen, next to what it depended on already.</summary>
        private static void Only(JObject group, IReadOnlyList<string> options)
        {
            var condition = AnyOf(options);
            group["Condition"] = group["Condition"] is JObject own ? new JObject { ["Type"] = "And", ["Conditions"] = new JArray(condition, own) } : condition;
        }

        private static void CopyData(JObject from, JObject to)
        {
            foreach (var key in DataKeys)
            {
                if (from[key] is JContainer { Count: > 0 } data)
                    to[key] = data.DeepClone();
            }
        }

        private static string Free(string wanted, IEnumerable<JObject> others)
        {
            var taken = others.Select(NameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = wanted;
            for (var n = 2; taken.Contains(name); n++)
                name = $"{wanted} {n}";
            return name;
        }

        /// <summary>An upscale can be made from a copy of the mod, and then has the same ids.</summary>
        private JObject WithOwnIds(JObject mod)
        {
            var taken = _groups.OfType<JObject>().SelectMany(g => OptionsOf(g).Prepend(g)).Select(IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var same = ((JArray)mod["Groups"]!).OfType<JObject>().SelectMany(g => OptionsOf(g).Prepend(g)).Select(IdOf).Where(taken.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Renamed(mod, same.ToDictionary(id => id, _ => Guid.NewGuid().ToString(), StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>Gives another id to everything in the lists of a mod that uses one, so two mods can not clash.</summary>
        private static JObject Renamed(JObject mod, IReadOnlyDictionary<string, string> ids)
        {
            if (ids.Count == 0)
                return mod;

            foreach (var value in mod.Descendants().OfType<JValue>().Where(v => v.Type == JTokenType.String).ToList())
            {
                if (ids.TryGetValue((string)value.Value!, out var id))
                    value.Value = id;
            }

            return mod;
        }

        /// <summary>Points the upscale to where its files will be. What the new mod has already is not copied again.</summary>
        private void TakeFiles(Source source, string label, List<JObject> groups, JObject always)
        {
            var clean = new string(label.Select(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '+' ? c : '_').Take(24).ToArray()).Trim(' ', '.');
            var own = clean.Length > 0 ? clean : "upscale";
            for (var n = 2; !_folders.Add(own); n++)
                own = $"{(clean.Length > 0 ? clean : "upscale")} {n}";

            var files = groups.SelectMany(DataOf).Append(always).SelectMany(FilesOf).ToList();
            var found = new ConcurrentDictionary<string, (string File, string Hash)?>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(files.Select(f => ((string)f.Value!).Replace('/', '\\')).Distinct(StringComparer.OrdinalIgnoreCase), relative =>
            {
                var path = Path.Combine(source.Folder, relative.Replace('\\', Path.DirectorySeparatorChar));
                var file = IsInside(source.Folder, path) ? SculptLive.AnyCase(path) : null;
                found[relative] = file == null ? null : (file, HashOf(file));
            });

            var missing = 0;
            foreach (var file in files)
            {
                if (found[((string)file.Value!).Replace('/', '\\')] is not { } there)
                {
                    missing++;
                    file.Remove();
                    continue;
                }

                if (!_known.TryGetValue(there.Hash, out var to))
                {
                    to = $"{own}\\{Path.GetRelativePath(source.Folder, there.File).Replace('/', '\\')}";
                    _known[there.Hash] = to;
                    _hashes[to] = there.Hash;
                    _copies.Add((there.File, to));
                }

                file.Value = to;
            }

            if (missing > 0)
                _notes.Add($"{source.Name} misses {missing} of its own files, so those are left out.");
        }

        private string Content(string relative)
            => _hashes.GetValueOrDefault(relative.Replace('/', '\\')) ?? relative;

        private Dictionary<string, string> ContentsOf(JObject? data)
        {
            var contents = new Dictionary<string, string>();
            foreach (var file in FilesOf(data))
                contents[PathKey(file.Name)] = Content((string)file.Value!);
            foreach (var swap in (data?["FileSwaps"] as JObject)?.Properties() ?? [])
                contents.TryAdd(PathKey(swap.Name), $">{PathKey((string?)swap.Value ?? string.Empty)}");
            return contents;
        }

        private bool SameData(JObject one, JObject two)
        {
            var (a, b) = (ContentsOf(one), ContentsOf(two));
            return a.Count == b.Count && a.All(f => b.GetValueOrDefault(f.Key) == f.Value) && SameChanges(one, two);
        }

        private static bool SameChanges(JObject one, JObject two)
            => JToken.DeepEquals(one["Manipulations"] as JArray ?? [], two["Manipulations"] as JArray ?? []);

        /// <summary>Leaves out lists that the mod has in just the same way, such as its colors.</summary>
        private List<JObject> WithoutSame(JObject mod, List<JObject> groups)
        {
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var kept = new List<JObject>();
            foreach (var group in groups)
            {
                if (_groups.OfType<JObject>().FirstOrDefault(g => IsSame(g, group)) is not { } there || IsReplaced(there))
                {
                    kept.Add(group);
                    continue;
                }

                ids[IdOf(group)] = IdOf(there);
                foreach (var (mine, other) in OptionsOf(group).Zip(OptionsOf(there)))
                    ids[IdOf(mine)] = IdOf(other);
            }

            Renamed(mod, ids);
            return kept;
        }

        /// <summary>Whether another list of the mod can put something else in the place of what this one brings.</summary>
        private bool IsReplaced(JObject group)
        {
            var paths = DataOf(group).SelectMany(PathsOf).ToHashSet();
            var told = DataOf(group).SelectMany(ChangesOf).ToHashSet();
            var parts = (string?)group["Type"] == "Imc" || DataOf(group).Any(d => d["Manipulations"] is JArray list && list.OfType<JObject>().Any(m => (string?)m["Type"] == "Imc"));
            return _groups.OfType<JObject>().Any(g => g != group && (DataOf(g).SelectMany(PathsOf).Any(paths.Contains) || DataOf(g).SelectMany(ChangesOf).Any(told.Contains)
                || parts && DataOf(g).Any(d => d["Manipulations"] is JArray list && list.OfType<JObject>().Any(m => (string?)m["Type"] == "Imc"))));
        }

        private bool IsSame(JObject one, JObject two)
        {
            if (Depends(one) || Depends(two) || !new[] { "Type", "Identifier", "DefaultEntry", "AllVariants", "OnlyAttributes" }.All(k => JToken.DeepEquals(one[k], two[k])))
                return false;

            var (a, b) = (OptionsOf(one).ToList(), OptionsOf(two).ToList());
            var (x, y) = (DataOf(one).ToList(), DataOf(two).ToList());
            return a.Count == b.Count && x.Count == y.Count && x.Zip(y).All(d => SameData(d.First, d.Second))
                && a.Zip(b).All(o => !Depends(o.First) && !Depends(o.Second) && NameOf(o.First).Equals(NameOf(o.Second), StringComparison.OrdinalIgnoreCase)
                    && JToken.DeepEquals(o.First["AttributeMask"], o.Second["AttributeMask"]) && JToken.DeepEquals(o.First["IsDisableSubMod"], o.Second["IsDisableSubMod"]));
        }

        /// <summary>What the mod always has too does not have to be there twice, unless an option of the mod can put something else in its place.</summary>
        private void DropKnown(JObject always)
        {
            var there = ContentsOf(_meta["DefaultData"] as JObject);
            var options = _groups.OfType<JObject>().SelectMany(DataOf).ToList();
            var replaced = options.SelectMany(PathsOf).ToHashSet();
            foreach (var file in FilesOf(always).Where(f => !replaced.Contains(PathKey(f.Name)) && there.GetValueOrDefault(PathKey(f.Name)) == Content((string)f.Value!)).ToList())
                file.Remove();
            if (always["Manipulations"] is not JArray changes || _meta["DefaultData"]?["Manipulations"] is not JArray known)
                return;

            var told = options.SelectMany(ChangesOf).ToHashSet();
            var parts = _groups.OfType<JObject>().Any(g => (string?)g["Type"] == "Imc");
            foreach (var change in changes.OfType<JObject>().Where(c => !(parts && (string?)c["Type"] == "Imc") && !told.Contains(ChangeKey(c)) && known.Any(k => JToken.DeepEquals(c, k))).ToList())
                change.Remove();
        }

        /// <summary>Textures and materials that nothing in the mod uses the place of are only for the upscale, so they can always be there.</summary>
        private void KeepLoose(JObject always)
        {
            var used = _groups.OfType<JObject>().SelectMany(DataOf).Append(_meta["DefaultData"] as JObject).SelectMany(PathsOf).ToHashSet();
            var loose = FilesOf(always).Where(f => PathKey(f.Name) is var path && !path.StartsWith("chara/human/", StringComparison.Ordinal)
                && (path.EndsWith(".tex", StringComparison.Ordinal) || path.EndsWith(".mtrl", StringComparison.Ordinal)) && !used.Contains(path)).ToList();
            if (loose.Count == 0)
                return;

            if (_meta["DefaultData"]!["Files"] is not JObject files)
                _meta["DefaultData"]!["Files"] = files = new JObject();
            foreach (var file in loose)
            {
                files[file.Name] = (string)file.Value!;
                file.Remove();
            }
        }

        /// <summary>Puts the sizes of the upscale into the size list of the mod, where choosing one of them does the same as it did before.</summary>
        /// <returns>The lists of the upscale that are not needed anymore, with the ids of their options.</returns>
        private List<(JObject Group, List<string> Options)> Join(List<JObject> groups, JObject always, bool enabled)
        {
            var into = new Dictionary<JObject, JObject>();
            foreach (var group in groups)
            {
                if (Host(group, groups) is { } host)
                    into[group] = host;
            }

            // A list that shares files with another one that stays apart has to stay too, or it is not clear which one wins.
            while (into.Keys.FirstOrDefault(g => groups.Any(o => o != g && into.GetValueOrDefault(o) != into[g] && Overlaps(o, g))) is { } torn)
                into.Remove(torn);

            // What stays apart shows with these sizes, so then they can not be sizes the mod has itself.
            var reuse = into.Count == groups.Count && !HasData(always);
            var joined = new List<(JObject, List<string>)>();
            var winner = new Dictionary<JObject, (int Priority, string Id)>();
            foreach (var (group, host) in groups.Where(into.ContainsKey).Select(g => (g, into[g])))
            {
                var chosen = ChosenOf(group);
                var ids = new List<string>();
                var options = (JArray)host["Options"]!;
                var changes = OptionsOf(host).FirstOrDefault(HasData)?["Manipulations"] as JArray;
                foreach (var option in OptionsOf(group).Where(HasData).ToList())
                {
                    var id = IdOf(option);
                    if (reuse && OptionsOf(host).FirstOrDefault(o => HasData(o) && SameData(o, option)) is { } same)
                    {
                        id = IdOf(same);
                    }
                    else
                    {
                        option.Remove();
                        option["Name"] = Free(OptionName(NameOf(group), NameOf(option)), OptionsOf(host));
                        // What all sizes of the mod tell the game about the item, these have to tell too.
                        if (changes is { Count: > 0 })
                        {
                            var own = option["Manipulations"] as JArray ?? [];
                            option["Manipulations"] = new JArray(own.Concat(changes.Where(c => !own.Any(o => JToken.DeepEquals(o, c)))).Select(c => c.DeepClone()));
                        }

                        options.Add(option);
                        _added.Add(id);
                    }

                    ids.Add(id);
                    if (enabled && option == chosen && (!winner.TryGetValue(host, out var best) || PriorityOf(group) >= best.Priority))
                        winner[host] = (PriorityOf(group), id);
                }

                // Every one of these sizes brings these files, so what was below them can not be seen.
                var paths = OptionsOf(group).Concat(OptionsOf(host).Where(o => ids.Contains(IdOf(o)))).Where(HasData).Select(PathsOf).Aggregate((a, b) => a.Intersect(b).ToHashSet());
                foreach (var hidden in FilesOf(always).Concat((always["FileSwaps"] as JObject)?.Properties() ?? []).Where(f => paths.Contains(PathKey(f.Name))).ToList())
                    hidden.Remove();
                joined.Add((group, ids));
            }

            foreach (var (host, (_, id)) in winner)
                host["DefaultSettings"] = OptionsOf(host).ToList().FindIndex(o => IdOf(o) == id);
            return joined;
        }

        private static bool Overlaps(JObject one, JObject two)
        {
            var paths = DataOf(one).SelectMany(PathsOf).ToHashSet();
            return DataOf(two).SelectMany(PathsOf).Any(paths.Contains);
        }

        /// <summary>The list of the mod that a list of the upscale can go into, or null.</summary>
        private JObject? Host(JObject group, List<JObject> all)
        {
            var options = OptionsOf(group).Where(HasData).ToList();
            if (!IsSingle(group) || Depends(group) || OptionsOf(group).Any(Depends) || options.Count == 0 || options.Any(o => PathsOf(o).Count == 0)
                || all.Any(g => g != group && g.Descendants().OfType<JValue>().Any(v => v.Type == JTokenType.String && (string)v.Value! == IdOf(group))))
                return null;

            var paths = options.Select(PathsOf).ToList();
            var mine = _groups.OfType<JObject>().ToList();
            for (var i = mine.Count - 1; i >= 0; i--)
            {
                var host = mine[i];
                if (!IsSingle(host) || ModOptionWriter.IsOwnGroup(NameOf(host)) || Depends(host) || OptionsOf(host).Any(Depends))
                    continue;

                var theirs = OptionsOf(host).Where(HasData).ToList();
                // Only what came with the mod counts: an upscale before this one may bring more files.
                var first = theirs.Where(o => !_added.Contains(IdOf(o))).ToList();
                var needed = first.SelectMany(PathsOf).ToHashSet();
                if (needed.Count == 0 || !paths.All(needed.IsSubsetOf) || first.Any(o => !SameChanges(o, first[0])))
                    continue;

                // Something in the mod only shows with some of its own sizes, so those have to stay chosen.
                var own = OptionsOf(host).Select(IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (mine.SelectMany(g => OptionsOf(g).Prepend(g)).Select(p => p["Condition"]).OfType<JObject>().SelectMany(c => c.Descendants()).OfType<JValue>()
                    .Any(v => v.Type == JTokenType.String && own.Contains((string)v.Value!)))
                    continue;

                // Nothing else in the mod may win from this list.
                var used = paths.SelectMany(p => p).ToHashSet();
                var told = options.SelectMany(ChangesOf).ToHashSet();
                if (!mine.Where((g, n) => n != i && !ModOptionWriter.IsOwnGroup(NameOf(g)) && (PriorityOf(g) > PriorityOf(host) || PriorityOf(g) == PriorityOf(host) && n > i))
                        .Any(g => DataOf(g).SelectMany(PathsOf).Any(used.Contains) || DataOf(g).SelectMany(ChangesOf).Any(told.Contains)
                            || (string?)g["Type"] == "Imc" && options.Any(o => o["Manipulations"] is JArray list && list.OfType<JObject>().Any(m => (string?)m["Type"] == "Imc"))))
                    return host;
            }

            return null;
        }

        /// <summary>Gives the new mod its name, its own id and the names of all makers.</summary>
        public Plan Finish(string name, IReadOnlyList<Source> from)
        {
            _meta["FileVersion"] = 4;
            _meta["Identifier"] = Guid.NewGuid().ToString();
            _meta["LastWrite"] = DateTime.UtcNow.ToString("O");
            _meta["Name"] = name.Trim().Length > 0 ? name.Trim() : NameOf(_meta);
            _meta["Description"] = $"Merged with Neuro Stitch, from: {string.Join(", ", from.Select(f => f.Name))}\n\n{(string?)_meta["Description"]}".Trim();
            var authors = new[] { (string?)_meta["Author"] }.Concat(from.Skip(1).Select(f => (string?)Read(Path.Combine(f.Folder, "meta.json"))?["Author"])).OfType<string>().Where(a => a.Trim().Length > 0).Distinct();
            _meta["Author"] = string.Join(", ", authors);

            var lists = _groups.OfType<JObject>().Where(g => OptionsOf(g).Any() && !(IsSingle(g) && OptionsOf(g).Count() < 2))
                .Select(g => (NameOf(g), OptionsOf(g).Select(NameOf).ToArray(), OptionsOf(g).Where(o => _added.Contains(IdOf(o))).Select(NameOf).ToHashSet(), g["Condition"] is JObject)).ToList();
            return new Plan(_meta, _copies, lists, _notes);
        }
    }
}
