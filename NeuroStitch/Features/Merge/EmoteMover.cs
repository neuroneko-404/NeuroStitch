using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Enums;

namespace NeuroStitch.Features.Merge;

/// <summary>
/// Makes a copy of a mod with idles or dances, where every animation gets a list in Penumbra to pick the emote it plays on.
/// The mod it reads is never changed, and the movements stay exactly the same.
/// </summary>
public static partial class EmoteMover
{
    public enum Kind
    {
        Standing,
        GroundSit,
        ChairSit,
        Doze,
        Dance,
        Other,
    }

    /// <summary>Something your character can do that keeps playing.</summary>
    /// <param name="Key">The name the game has for it, such as emote/dance03_loop.</param>
    /// <param name="Start">How it begins, or empty.</param>
    /// <param name="Hint">What to type to see it.</param>
    /// <param name="Loops">It goes on until you stop it. Others play once, so nothing can be put on those.</param>
    public sealed record Place(string Key, string Start, string Name, string Hint, Kind Kind, bool Loops);

    /// <summary>One animation of a mod.</summary>
    /// <param name="On">What it is on in the mod.</param>
    /// <param name="Bytes">How large its files are together.</param>
    public sealed record Animation(int Number, string Name, Place On, long Bytes);

    [GeneratedRegex(@"^chara/human/c(?<race>\d{4})/animation/a0001/bt_common/(?<key>[^.]+)\.pap$")]
    private static partial Regex PapRegex();

    [GeneratedRegex(@"^emote/(?<sit>[jsl]_)?pose(?<number>\d+)_loop$")]
    private static partial Regex PoseRegex();

    [GeneratedRegex(@"^(?:chara|vfx|sound|music|ui|bg|bgcommon|shader|common|cut|exd|game_script)/")]
    private static partial Regex GamePathRegex();

    private static string Norm(string path)
        => path.Replace('\\', '/').ToLowerInvariant();

    private static string PapPath(ushort race, string key)
        => $"chara/human/c{race:D4}/animation/a0001/bt_common/{key}.pap";

    /// <summary>All idles, dances and other emotes of the game that an animation can be on.</summary>
    /// <param name="emotes">From the list of emotes of the game: the name, what to type for it, the animation, and how it begins.</param>
    public static List<Place> Places(IEnumerable<(string Name, string Command, string Key, string Start)> emotes)
    {
        var places = new Dictionary<string, Place>();
        foreach (var (name, command, key, start) in emotes)
        {
            if (!key.StartsWith("emote/", StringComparison.Ordinal) && !key.StartsWith("emote_sp/", StringComparison.Ordinal))
                continue;

            var loops = key.EndsWith("_loop", StringComparison.Ordinal);
            if (PoseRegex().Match(key) is { Success: true } pose)
            {
                var number = int.Parse(pose.Groups["number"].Value);
                var (kind, what, how) = pose.Groups["sit"].Value switch
                {
                    "j_" => (Kind.GroundSit, "Ground sit", "Type /groundsit, then /cpose until you sit like this."),
                    "s_" => (Kind.ChairSit, "Chair sit", "Sit on a chair, then type /cpose until you sit like this."),
                    "l_" => (Kind.Doze, "Doze", "Type /doze, then /cpose until you lie like this."),
                    _ => (Kind.Standing, "Standing idle", "Type /cpose until you stand like this."),
                };
                places.TryAdd(key, new Place(key, start, $"{what} {number}", how, kind, true));
            }
            else if (name.Length > 0)
            {
                places.TryAdd(key, new Place(key, start, name, command.Length > 0 ? $"Type {command}" : string.Empty, loops && key.Contains("/dance", StringComparison.Ordinal) ? Kind.Dance : Kind.Other, loops));
            }
        }

        return places.Values.OrderBy(p => p.Kind).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The animations of a mod.</summary>
    public static List<Animation> AnimationsOf(string folder, IReadOnlyList<Place> places)
        => new Work(new ModMerger.Source(folder, string.Empty), places, null).Animations();

    /// <summary>A mod with animations.</summary>
    /// <param name="On">It is turned on.</param>
    /// <param name="Uses">Every idle, dance and emote it has something for.</param>
    /// <param name="Now">The ones it has something for with the options that are picked now.</param>
    public sealed record Found(string Folder, string Name, bool On, IReadOnlyList<Place> Uses, IReadOnlyList<Place> Now);

    /// <summary>All mods that have animations. Reads a lot of files, so not for the main thread.</summary>
    /// <param name="mods">The folder and name of every mod.</param>
    /// <param name="on">The mods that are turned on, with the options that are picked in them.</param>
    /// <param name="failed">Told about every mod that could not be read. Those are left out.</param>
    public static List<Found> Find(string root, IReadOnlyDictionary<string, string> mods, IReadOnlyDictionary<string, Dictionary<string, List<string>>> on, IReadOnlyList<Place> places, Action<string, Exception> failed)
    {
        var found = new System.Collections.Concurrent.ConcurrentBag<Found>();
        System.Threading.Tasks.Parallel.ForEach(mods, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 }, mod =>
        {
            var folder = Path.Combine(root, mod.Key);
            try
            {
                // Most mods are clothes. Those are skipped without taking them apart.
                if (!Directory.Exists(folder) || !Directory.EnumerateFiles(folder, "*.json").Any(f => File.ReadAllText(f).Contains(".pap", StringComparison.OrdinalIgnoreCase)))
                    return;

                var isOn = on.TryGetValue(mod.Key, out var chosen);
                var (uses, now) = new Work(new ModMerger.Source(folder, mod.Value, isOn, chosen), places, null).Uses();
                if (uses.Count > 0)
                    found.Add(new Found(mod.Key, mod.Value, isOn, uses, now));
            }
            catch (Exception ex)
            {
                failed(mod.Key, ex);
            }
        });
        return found.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Folder, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <param name="animations">The numbers of the animations to take along.</param>
    /// <param name="onto">What each of them can be put on, next to what it is on already.</param>
    public static ModMover.Plan Make(ModMerger.Source source, string name, IReadOnlyCollection<int> animations, IReadOnlyCollection<Place> onto, IReadOnlyList<Place> places, ModMover.Game game)
        => new Work(source, places, game).Make(name, animations, onto);

    private sealed class Work
    {
        /// <summary>The files an option has for one emote, by race.</summary>
        private sealed class Part(JObject? group, int index, JObject data, Place on)
        {
            public readonly JObject? Group = group;
            public readonly int Index = index;
            public readonly JObject Data = data;
            public readonly Place On = on;
            public readonly SortedDictionary<ushort, string> Main = [];
            public readonly SortedDictionary<ushort, string> Start = [];
        }

        private readonly string _folder;
        private readonly ModMover.Game? _game;
        private readonly JObject _meta;
        private readonly JArray _groups;
        private readonly JObject _always;
        private readonly List<Part> _parts = [];
        private readonly List<string> _notes = [];
        private readonly Dictionary<string, string?> _found = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _names = [];
        private readonly Dictionary<string, (string From, string To)> _copies = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string File, string From, string To), string?> _made = [];
        private readonly List<(string From, string To, Func<byte[], byte[]> Change)> _changes = [];
        private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);

        public Work(ModMerger.Source source, IReadOnlyList<Place> places, ModMover.Game? game)
        {
            (_folder, _game) = (source.Folder, game);
            _meta = ModMerger.Load(source.Folder);
            _groups = (JArray)_meta["Groups"]!;
            if (_meta["DefaultData"] is not JObject always)
                _meta["DefaultData"] = always = new JObject();
            _always = always;
            var main = places.ToDictionary(p => p.Key);
            var starts = places.Where(p => p.Start.Length > 0).DistinctBy(p => p.Start).ToDictionary(p => p.Start);
            Look(null, 0, always);
            foreach (var group in _groups.OfType<JObject>())
            {
                ModMerger.Work.Choose(group, source.Chosen);
                // Where the files belong to a mix of options, there is nothing to make a list from.
                if (group["Containers"] is JArray { Count: > 0 })
                    continue;

                var options = ModMerger.OptionsOf(group).ToList();
                for (var i = 0; i < options.Count; i++)
                    Look(group, i, options[i]);
            }

            void Look(JObject? group, int index, JObject data)
            {
                foreach (var (path, file) in Files(data))
                {
                    if (PapRegex().Match(path) is not { Success: true } match)
                        continue;

                    var key = match.Groups["key"].Value;
                    var isMain = main.TryGetValue(key, out var on);
                    if (!isMain && !starts.TryGetValue(key, out on))
                        continue;

                    if (_parts.FirstOrDefault(p => p.Data == data && p.On == on) is not { } part)
                        _parts.Add(part = new Part(group, index, data, on!));
                    (isMain ? part.Main : part.Start)[ushort.Parse(match.Groups["race"].Value)] = file;
                }
            }
        }

        private static List<(string Path, string File)> Files(JObject data)
            => (data["Files"] as JObject)?.Properties().Where(p => p.Value.Type == JTokenType.String).Select(p => (Norm(p.Name), ((string)p.Value!).Replace('/', '\\'))).ToList() ?? [];

        private string? OnDisk(string relative)
        {
            if (_found.TryGetValue(relative, out var known))
                return known;

            var path = Path.Combine(_folder, relative.Replace('\\', Path.DirectorySeparatorChar));
            return _found[relative] = ModMerger.IsInside(_folder, path) ? SculptLive.AnyCase(path) : null;
        }

        /// <summary>The animations in the order the mod shows them. Options that only change how something begins are not animations of their own.</summary>
        private List<(Part Part, string Name)> Named()
        {
            var parts = _parts.Where(p => p.Main.Values.Any(f => OnDisk(f) != null)).OrderBy(p => p.Group == null ? -1 : _groups.IndexOf(p.Group)).ThenBy(p => p.Index).ThenBy(p => p.On.Kind).ThenBy(p => p.On.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var options = parts.Where(p => p.Group != null).Select(p => p.Data).Distinct().GroupBy(NameOf, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var named = new List<(Part, string)>();
            var taken = _groups.OfType<JObject>().Select(NameOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts)
            {
                var name = part.On.Name;
                if (part.Group != null)
                {
                    // Names such as "1" say nothing without the name of their list.
                    var option = NameOf(part.Data);
                    name = option.Length < 4 || options[option] > 1 ? $"{NameOf(part.Group)} {option}" : option;
                    if (parts.Count(p => p.Data == part.Data) > 1)
                        name += $" - {part.On.Name}";
                }

                name = name.Trim();
                var free = name;
                for (var n = 2; !taken.Add(free); n++)
                    free = $"{name} ({n})";
                named.Add((part, free));
            }

            return named;
        }

        private static string NameOf(JObject part)
            => (string?)part["Name"] ?? string.Empty;

        public List<Animation> Animations()
            => Named().Select((p, i) => new Animation(i, p.Name, p.Part.On, p.Part.Main.Values.Concat(p.Part.Start.Values).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(OnDisk).OfType<string>().Sum(f => new FileInfo(f).Length))).ToList();

        public (List<Place> All, List<Place> Now) Uses()
        {
            var parts = _parts.Where(p => p.Main.Values.Any(f => OnDisk(f) != null)).ToList();
            return (Sorted(parts), Sorted(parts.Where(IsChosen)));

            static List<Place> Sorted(IEnumerable<Part> parts)
                => parts.Select(p => p.On).Distinct().OrderBy(p => p.Kind).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private bool IsChosen(Part part)
        {
            if (part.Group is not { } group)
                return true;

            ulong chosen = 0;
            if (group["DefaultSettings"] is { Type: JTokenType.Integer } setting)
                ulong.TryParse(setting.ToString(), out chosen);
            return (string?)group["Type"] is "Multi" ? part.Index < 64 && (chosen >> part.Index & 1) == 1 : (int)Math.Min(chosen, int.MaxValue) == part.Index;
        }

        private static int PriorityOf(JObject? part)
            => part?["Priority"] is { Type: JTokenType.Integer } priority ? (int)priority : 0;

        public ModMover.Plan Make(string name, IReadOnlyCollection<int> animations, IReadOnlyCollection<Place> onto)
        {
            var named = Named();
            var picked = named.Where((_, i) => animations.Contains(i)).ToList();
            if (picked.Count == 0)
                throw new InvalidDataException("No animation was picked.");

            // Only one of them can be on the same emote at the start: the one that the mod shows now.
            var on = picked.Where(p => IsChosen(p.Part)).GroupBy(p => p.Part.On)
                .Select(g => g.OrderBy(p => PriorityOf(p.Part.Group)).ThenBy(p => PriorityOf(p.Part.Data)).ThenBy(p => p.Part.Group == null ? -1 : _groups.IndexOf(p.Part.Group)).Last().Part).ToHashSet();
            if (on.Count == 0)
                on.Add(picked[0].Part);

            // How they begin has to go along to every emote they can be put on now.
            foreach (var part in _parts.Where(p => p.Main.Count == 0 && !_parts.Any(o => o.Data == p.Data && o.Main.Count > 0)).ToList())
            {
                if (part.Data["Files"] is not JObject files)
                    continue;

                foreach (var place in onto.Where(p => p != part.On && picked.Any(a => a.Part.On == part.On)))
                {
                    foreach (var (path, file) in Moved(part.Start, part.On, part.On.Start, place, place.Start))
                        files[path] = file;
                }
            }

            var priority = _groups.OfType<JObject>().Select(g => PriorityOf(g)).DefaultIfEmpty(0).Max();
            var lists = new List<JObject>();
            var stuck = new List<string>();
            foreach (var (part, title) in picked)
            {
                var options = new JArray(NewOption("Off", "This animation does not play."));
                options.Add(Option(part, part.On, $"{part.On.Name} (as made)"));
                foreach (var place in onto.Where(p => p != part.On))
                {
                    if (Option(part, place, place.Name) is { } option)
                        options.Add(option);
                }

                if (options.Count == 2 && onto.Any(p => p != part.On))
                    stuck.Add(title);
                lists.Add(new JObject
                {
                    ["Id"] = Guid.NewGuid().ToString(), ["Name"] = title, ["Description"] = "Pick what this animation plays on.", ["Priority"] = ++priority,
                    ["Type"] = "Single", ["DefaultSettings"] = on.Contains(part) ? 1 : 0, ["Options"] = options,
                });
            }

            if (stuck.Count > 0)
                _notes.Add($"These are made in a special way, so they can only stay where they were: {string.Join(", ", stuck)}.");
            RemoveMoved();
            foreach (var list in lists)
                _groups.Add(list);
            return Finish(name);
        }

        /// <summary>Takes the animations out of where they were. What else is in there stays, except in options that became a list.</summary>
        private void RemoveMoved()
        {
            foreach (var part in _parts.Where(p => p.Main.Count > 0 && p.Group == null))
            {
                foreach (var entry in ((JObject)_always["Files"]!).Properties().Where(p => PapRegex().Match(Norm(p.Name)) is { Success: true } match
                    && (match.Groups["key"].Value == part.On.Key || match.Groups["key"].Value == part.On.Start)).ToList())
                    entry.Remove();
            }

            foreach (var group in _groups.OfType<JObject>().ToList())
            {
                var gone = _parts.Where(p => p.Main.Count > 0 && p.Group == group).Select(p => p.Data).Distinct().ToList();
                if (gone.Count == 0)
                    continue;

                var old = ModMerger.OptionsOf(group).ToList();
                var kept = old.Where(o => !gone.Contains(o)).ToList();
                if (!kept.Any(o => ((string[])["Files", "FileSwaps", "Manipulations"]).Any(k => o[k] is JContainer { Count: > 0 })))
                {
                    group.Remove();
                    continue;
                }

                ulong.TryParse(group["DefaultSettings"]?.ToString(), out var chosen);
                if ((string?)group["Type"] is "Multi")
                {
                    ulong bits = 0;
                    for (var i = 0; i < kept.Count && i < 64; i++)
                        bits |= (chosen >> old.IndexOf(kept[i]) & 1) << i;
                    group["DefaultSettings"] = bits;
                }
                else
                {
                    group["DefaultSettings"] = Math.Max(0, kept.FindIndex(o => (ulong)old.IndexOf(o) == chosen));
                }

                foreach (var data in gone)
                    data.Remove();
            }
        }

        private static JObject NewOption(string name, string description)
            => new() { ["Id"] = Guid.NewGuid().ToString(), ["Name"] = name, ["Description"] = description, ["Files"] = new JObject(), ["FileSwaps"] = new JObject(), ["Manipulations"] = new JArray() };

        /// <summary>An animation on an emote, or null if it can not be put there.</summary>
        private JObject? Option(Part part, Place place, string name)
        {
            var option = NewOption(name, place.Hint);
            var files = (JObject)option["Files"]!;
            if (place == part.On)
            {
                foreach (var (race, file) in part.Main)
                    files[PapPath(race, place.Key)] = file;
                foreach (var (race, file) in part.Start)
                    files[PapPath(race, place.Start)] = file;
            }
            else
            {
                var main = Moved(part.Main, part.On, part.On.Key, place, place.Key);
                if (main.Count == 0)
                    return null;

                foreach (var (path, file) in main.Concat(Moved(part.Start, part.On, part.On.Start, place, place.Start)))
                    files[path] = file;
            }

            // What else the option does, such as sounds and lights, goes along. What everything else needs stays where it was.
            if (part.Group == null)
                return option;

            var own = _parts.Where(p => p.Data == part.Data && p.Main.Count > 0).SelectMany(p => (string[])[p.On.Key, p.On.Start]).ToHashSet();
            foreach (var (path, file) in Files(part.Data))
            {
                if (PapRegex().Match(path) is { Success: true } match && own.Contains(match.Groups["key"].Value))
                    continue;

                var (to, value) = (path, file);
                if (path == $"chara/action/{part.On.Key}.tmb" && place != part.On)
                {
                    if (Changed(file, part.On, place, true) is not { } timeline)
                        continue;
                    (to, value) = ($"chara/action/{place.Key}.tmb", timeline);
                }

                files[to] = value;
            }

            foreach (var kind in (string[])["FileSwaps", "Manipulations"])
            {
                if (part.Data[kind] is { } same)
                    option[kind] = same.DeepClone();
            }

            return option;
        }

        /// <summary>The files for another emote. Not every race has its own version of every emote: then it uses the one of another race.</summary>
        private Dictionary<string, string> Moved(IReadOnlyDictionary<ushort, string> files, Place from, string fromKey, Place to, string toKey)
        {
            var result = new Dictionary<string, string>();
            if (files.Count == 0 || fromKey.Length == 0 || toKey.Length == 0)
                return result;

            var wants = new Dictionary<ushort, List<(ushort Race, string File)>>();
            foreach (var (race, _) in ModMover.AllRaces)
            {
                var chain = ((GenderRace)race).Dependencies().Select(r => (ushort)r).ToList();
                var now = chain.FirstOrDefault(r => files.ContainsKey(r) || _game!.InGame(PapPath(r, fromKey)));
                var then = chain.FirstOrDefault(r => _game!.InGame(PapPath(r, toKey)));
                if (now == 0 || then == 0 || !files.TryGetValue(now, out var file))
                    continue;

                if (!wants.TryGetValue(then, out var there))
                    wants[then] = there = [];
                there.Add((race, file));
            }

            foreach (var (race, there) in wants)
            {
                // The race itself decides. Without that, what most of the races that use it want.
                var file = there.FirstOrDefault(t => t.Race == race).File ?? there.GroupBy(t => t.File, StringComparer.OrdinalIgnoreCase).MaxBy(g => g.Count())!.Key;
                foreach (var (at, own) in there.Where(t => t.Race != race && !t.File.Equals(file, StringComparison.OrdinalIgnoreCase)).Append((race, file)))
                {
                    if (Changed(own, from, to, false) is { } made)
                        result[PapPath(at, toKey)] = made;
                }
            }

            return result;
        }

        /// <summary>The name the game asks for when it plays this.</summary>
        private string NameIn(string key)
        {
            if (key.Length == 0)
                return string.Empty;
            if (_names.TryGetValue(key, out var known))
                return known;

            foreach (var (race, _) in ModMover.AllRaces.OrderBy(r => r.Race))
            {
                var path = PapPath(race, key);
                if (_game!.InGame(path) && _game.Read(path) is { } bytes && PapNames.Of(bytes) is { Count: > 0 } names)
                    return _names[key] = names[0];
            }

            return _names[key] = string.Empty;
        }

        /// <summary>A file of the mod with the names of another emote in it. It is made when the mod is written.</summary>
        private string? Changed(string relative, Place from, Place to, bool timeline)
        {
            if (_made.TryGetValue((relative, from.Key, to.Key), out var known))
                return known;

            _made[(relative, from.Key, to.Key)] = null;
            if (OnDisk(relative) is not { } disk)
                return null;

            var names = new Dictionary<string, string>();
            foreach (var (old, wanted) in ((string, string)[])[(NameIn(from.Key), NameIn(to.Key)), (NameIn(from.Start), NameIn(to.Start))])
            {
                if (old.Length > 0 && wanted.Length > 0)
                    names.TryAdd(old, wanted);
            }

            byte[]? Change(byte[] bytes)
                => timeline ? PapNames.RenameTimeline(bytes, names) : PapNames.Rename(bytes, names);
            if (Change(File.ReadAllBytes(disk)) == null)
                return null;

            var place = Free($"moved\\{ModOptionWriter.SafeName(to.Name)}\\{Path.GetFileName(relative.Replace('\\', '/'))}".ToLowerInvariant());
            _changes.Add((disk, place, bytes => Change(bytes) ?? throw new IOException($"{Path.GetFileName(disk)} was changed while the mod was made.")));
            return _made[(relative, from.Key, to.Key)] = place;
        }

        private string Free(string place)
        {
            var free = place;
            for (var n = 2; !_taken.Add(free); n++)
                free = $"{Path.ChangeExtension(place, null)}_{n}{Path.GetExtension(place)}";
            return free;
        }

        private ModMover.Plan Finish(string name)
        {
            var made = _changes.Select(c => c.To).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = 0;
            foreach (var data in _groups.OfType<JObject>().SelectMany(ModMerger.DataOf).Append(_always))
            {
                foreach (var file in (data["Files"] as JObject)?.Properties().ToList() ?? [])
                {
                    // Some mods have leftovers with paths the game does not have, which only take space.
                    var relative = ((string?)file.Value ?? string.Empty).Replace('/', '\\');
                    if (!GamePathRegex().IsMatch(Norm(file.Name)))
                    {
                        file.Remove();
                    }
                    else if (!made.Contains(relative))
                    {
                        if (OnDisk(relative) is not { } disk)
                        {
                            missing++;
                            file.Remove();
                            continue;
                        }

                        _copies.TryAdd(relative, (disk, relative));
                    }
                }
            }

            if (missing > 0)
                _notes.Add($"The mod misses {missing} of its own files, so those are left out.");
            if ((string?)_meta["Image"] is { Length: > 0 } image && ModModels.StaysInside(image) && OnDisk(image.Replace('/', '\\')) is { } picture)
                _copies.TryAdd(image.Replace('/', '\\'), (picture, image.Replace('/', '\\')));

            var old = (string?)_meta["Name"] ?? string.Empty;
            _meta["FileVersion"] = 4;
            _meta["Identifier"] = Guid.NewGuid().ToString();
            _meta["LastWrite"] = DateTime.UtcNow.ToString("O");
            _meta["Name"] = name.Trim().Length > 0 ? name.Trim() : old;
            _meta["Description"] = $"Every animation has a list to pick what it plays on. If two are on the same one, the last in the lists plays.\nMade with Neuro Stitch, from: {old}\n\n{(string?)_meta["Description"]}".Trim();
            return new ModMover.Plan(_meta, _copies.Values.ToList(), [], _notes.Distinct().ToList()) { Changes = _changes };
        }
    }
}
