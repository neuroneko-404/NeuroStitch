using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Data;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;

namespace NeuroStitch.Features.Merge;

/// <summary>
/// Makes a copy of a whole mod, with all its sizes and options, that is on another item of the game, works for more races, or both.
/// The mod it reads is never changed. For another item the models stay exactly the same.
/// </summary>
public static partial class ModMover
{
    /// <summary>One piece of clothing or jewelry in a mod.</summary>
    /// <param name="Key">Such as e6039_top.</param>
    /// <param name="Races">The races the mod has a model for.</param>
    public sealed record Piece(string Key, IReadOnlyList<ushort> Races)
    {
        public string Id
            => Key[..5];

        public string Slot
            => Key[6..];
    }

    /// <param name="Moves">The new item for each piece that moves, such as e0052.</param>
    /// <param name="Races">The races it has to work for too.</param>
    public sealed record Wish(IReadOnlyDictionary<string, string> Moves, IReadOnlyCollection<ushort> Races);

    /// <param name="Read">Reads a file of the game.</param>
    /// <param name="InGame">Whether the game has a file.</param>
    /// <param name="Shapes">How the game changes a model from one race to another, or null if that could not be read.</param>
    public sealed record Game(Func<string, byte[]?> Read, Func<string, bool> InGame, PbdFile? Shapes, IReadOnlyDictionary<string, string> BoneParents);

    /// <param name="Copies">The files to copy: from where, and where to in the new mod.</param>
    /// <param name="Written">The files that are made new.</param>
    public sealed record Plan(JObject Meta, List<(string From, string To)> Copies, Dictionary<string, byte[]> Written, List<string> Notes)
    {
        /// <summary>Files that are read, changed and written one at a time, because together they would not fit in the memory.</summary>
        public List<(string From, string To, Func<byte[], byte[]> Change)> Changes { get; init; } = [];
    }

    public static readonly (ushort Race, string Name)[] AllRaces =
    [
        (201, "Midlander, female"), (401, "Highlander, female"), (601, "Elezen, female"), (801, "Miqo'te, female"), (1001, "Roegadyn, female"),
        (1201, "Lalafell, female"), (1401, "Au Ra, female"), (1601, "Hrothgar, female"), (1801, "Viera, female"),
        (101, "Midlander, male"), (301, "Highlander, male"), (501, "Elezen, male"), (701, "Miqo'te, male"), (901, "Roegadyn, male"),
        (1101, "Lalafell, male"), (1301, "Au Ra, male"), (1501, "Hrothgar, male"), (1701, "Viera, male"),
    ];

    [GeneratedRegex(@"^chara/(?:equipment/e\d{4}|accessory/a\d{4})/model/c(?<race>\d{4})(?<key>[ea]\d{4}_(?:met|top|glv|dwn|sho|ear|nek|wrs|rir|ril))\.mdl$")]
    private static partial Regex ModelRegex();

    [GeneratedRegex(@"^chara/(?:equipment|accessory)/(?<id>[ea]\d{4})/(?:(?<kind>\w+)/)?")]
    private static partial Regex ItemRegex();

    [GeneratedRegex(@"""(chara[^""]+)""\s*:")]
    private static partial Regex GamePathRegex();

    [GeneratedRegex(@"[ea]\d{4}_(?:met|top|glv|dwn|sho|ear|nek|wrs|rir|ril)(?![a-z0-9])")]
    private static partial Regex KeyRegex();

    private static string Norm(string path)
        => path.Replace('\\', '/').ToLowerInvariant();

    private static IEnumerable<JObject> AllData(JObject meta)
        => ((meta["Groups"] as JArray)?.OfType<JObject>().SelectMany(ModMerger.DataOf) ?? []).Append(meta["DefaultData"] as JObject).OfType<JObject>();

    private static List<JProperty> Entries(JObject data, string list)
        => (data[list] as JObject)?.Properties().Where(p => p.Value.Type == JTokenType.String).ToList() ?? [];

    /// <summary>The pieces of clothing and jewelry a mod has models for.</summary>
    public static List<Piece> PiecesOf(string folder)
        => PiecesOf(ModMerger.Load(folder));

    private static List<Piece> PiecesOf(JObject meta)
        => AllData(meta).SelectMany(d => Entries(d, "Files")).Select(f => ModelRegex().Match(Norm(f.Name))).Where(m => m.Success)
            .GroupBy(m => m.Groups["key"].Value).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new Piece(g.Key, g.Select(m => ushort.Parse(m.Groups["race"].Value)).Distinct().Order().ToList())).ToList();

    /// <summary>
    /// Every item that a mod changes already, with the folders of those mods. The game has the two rings of an item apart, so they count apart too.
    /// </summary>
    public static Dictionary<string, List<string>> UsedItems(string root, IEnumerable<string> folders)
    {
        var used = new ConcurrentDictionary<string, ConcurrentBag<string>>();
        Parallel.ForEach(folders, new ParallelOptions { MaxDegreeOfParallelism = 4 }, folder =>
        {
            try
            {
                var keys = new HashSet<string>();
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.json"))
                {
                    foreach (Match path in GamePathRegex().Matches(File.ReadAllText(file)))
                        keys.UnionWith(KeyRegex().Matches(path.Groups[1].Value.ToLowerInvariant()).Select(m => m.Value));
                }

                foreach (var key in keys)
                    used.GetOrAdd(key, _ => []).Add(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A mod that can not be read does nothing in the game either.
            }
        });
        return used.ToDictionary(u => u.Key, u => u.Value.Order(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Whether a race sees a piece already, because the mod has a model for it or for one it borrows from.</summary>
    public static bool Fits(Piece piece, ushort race)
        => ((GenderRace)race).Dependencies().Any(r => piece.Races.Contains((ushort)r));

    public static Plan Make(ModMerger.Source source, string name, Wish wish, Game game)
        => new Work(source, wish, game).Make(name);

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
            string Target(string to)
            {
                var target = Path.Combine(temporary, to.Replace('\\', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                return target;
            }

            foreach (var (from, to) in plan.Copies)
                File.Copy(from, Target(to), true);
            foreach (var (from, to, change) in plan.Changes)
                File.WriteAllBytes(Target(to), change(File.ReadAllBytes(from)));
            foreach (var (to, bytes) in plan.Written)
                File.WriteAllBytes(Target(to), bytes);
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

    private sealed class Work
    {
        private readonly string _folder;
        private readonly Wish _wish;
        private readonly Game _game;
        private readonly JObject _meta;
        private readonly JObject _always;
        private readonly List<JObject> _data;
        private readonly List<Piece> _pieces;
        private readonly List<string> _notes = [];
        private readonly Dictionary<string, byte[]> _written = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> _found = new(StringComparer.OrdinalIgnoreCase);

        // The new items, by the old one: a top and gloves of the same set can go to different ones.
        private readonly Dictionary<string, List<Piece>> _movedOf;
        private readonly Dictionary<string, List<Piece>> _keptOf;

        // The names of the materials that the models of a piece ask for.
        private readonly Dictionary<string, HashSet<string>> _materials = [];

        // Textures that were taken away from an item that moved.
        private readonly List<(JObject Data, string List, string Path, string Value)> _left = [];

        public Work(ModMerger.Source source, Wish wish, Game game)
        {
            (_folder, _wish, _game) = (source.Folder, wish, game);
            _meta = ModMerger.Load(source.Folder);
            if (_meta["DefaultData"] is not JObject always)
                _meta["DefaultData"] = always = new JObject();
            _always = always;
            foreach (var group in ((JArray)_meta["Groups"]!).OfType<JObject>())
                ModMerger.Work.Choose(group, source.Chosen);
            _data = AllData(_meta).ToList();
            _pieces = PiecesOf(_meta);
            bool Moves(Piece p)
                => wish.Moves.TryGetValue(p.Key, out var to) && to != p.Id;
            _movedOf = _pieces.Where(Moves).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.ToList());
            _keptOf = _pieces.Where(p => !Moves(p)).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.ToList());
        }

        private string To(Piece piece)
            => _wish.Moves[piece.Key];

        /// <summary>The file on disk for what an option says, or null.</summary>
        private string? OnDisk(string relative)
        {
            relative = relative.Replace('/', '\\');
            if (_found.TryGetValue(relative, out var known))
                return known;

            var path = Path.Combine(_folder, relative.Replace('\\', Path.DirectorySeparatorChar));
            return _found[relative] = ModMerger.IsInside(_folder, path) ? SculptLive.AnyCase(path) : null;
        }

        public Plan Make(string name)
        {
            foreach (var piece in _movedOf.Values.SelectMany(p => p))
                _materials[piece.Key] = MaterialsOf(piece);
            foreach (var piece in _keptOf.Where(k => _movedOf.ContainsKey(k.Key)).SelectMany(k => k.Value))
                _materials[piece.Key] = MaterialsOf(piece);

            foreach (var (id, pieces) in _movedOf)
                MoveSet(id, pieces, _keptOf.GetValueOrDefault(id) ?? []);
            KeepShared();
            foreach (var piece in _pieces)
                AddRaces(piece);
            return Finish(name);
        }

        private IEnumerable<(JObject Data, JProperty File, ushort Race)> ModelsOf(string key)
        {
            foreach (var data in _data)
            {
                foreach (var file in Entries(data, "Files"))
                {
                    if (ModelRegex().Match(Norm(file.Name)) is { Success: true } match && match.Groups["key"].Value == key)
                        yield return (data, file, ushort.Parse(match.Groups["race"].Value));
                }
            }
        }

        private HashSet<string> MaterialsOf(Piece piece)
        {
            var names = new ConcurrentDictionary<string, byte>();
            var files = ModelsOf(piece.Key).Select(m => OnDisk((string)m.File.Value!)).OfType<string>().Distinct().ToList();
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 4 }, file =>
            {
                try
                {
                    foreach (var material in new MdlFile(File.ReadAllBytes(file)).Materials.Where(m => m.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)))
                        names[Path.GetFileName(Norm(material))] = 0;
                }
                catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException))
                {
                    // A model that can not be read is copied as it is.
                }
            });
            return names.Keys.ToHashSet();
        }

        /// <summary>Moves pieces of one item to others: everything an option has for the old one, it gets for the new one.</summary>
        private void MoveSet(string from, List<Piece> moved, List<Piece> kept)
        {
            var kind = from[0] == 'a' ? "accessory" : "equipment";
            string Onto(string path, string to)
                => path.Replace($"/{from}/", $"/{to}/");

            var made = new Dictionary<(string File, string To), string>();
            var textures = new Dictionary<string, HashSet<string>>();
            string Material(byte[] bytes, string source, string to, string file)
            {
                if (made.TryGetValue((source, to), out var known))
                    return known;

                var asked = textures.TryGetValue(to, out var there) ? there : textures[to] = [];
                bytes = WithTextures(bytes, from, to, asked, file);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..12].ToLowerInvariant();
                var place = $"items\\{to}\\{hash}_{file}";
                _written[place] = bytes;
                return made[(source, to)] = place;
            }

            foreach (var data in _data)
            {
                foreach (var list in (string[])["Files", "FileSwaps"])
                {
                    foreach (var entry in Entries(data, list))
                    {
                        var path = Norm(entry.Name);
                        if (ItemRegex().Match(path) is not { Success: true } match || match.Groups["id"].Value != from)
                            continue;

                        var own = (JObject)data[list]!;
                        var value = (string)entry.Value!;
                        if (ModelRegex().Match(path) is { Success: true } model)
                        {
                            if (moved.FirstOrDefault(p => p.Key == model.Groups["key"].Value) is not { } piece)
                                continue;

                            entry.Remove();
                            own[StitchWriter.TargetPath(path, To(piece), piece.Slot)] = value;
                            continue;
                        }

                        var file = Path.GetFileName(path);
                        var isMaterial = match.Groups["kind"].Value == "material" && file.EndsWith(".mtrl", StringComparison.Ordinal);
                        // A material goes along with the pieces that use it. Anything else goes with all of them.
                        var takers = isMaterial && moved.Concat(kept).Any(p => _materials[p.Key].Contains(file)) ? moved.Where(p => _materials[p.Key].Contains(file)).ToList() : moved;
                        var stays = kept.Count > 0 && (takers.Count == 0 || kept.Any(p => !isMaterial || _materials[p.Key].Contains(file)) || takers == moved);
                        foreach (var to in takers.Select(To).Distinct())
                        {
                            var bytes = !isMaterial ? null : list == "Files" ? OnDisk(value) is { } disk ? File.ReadAllBytes(disk) : null : _game.Read(Norm(value));
                            if (bytes == null)
                            {
                                own[Onto(path, to)] = value;
                                continue;
                            }

                            // A swap that is a material of the game becomes a file, as its textures have other names now.
                            if (data["Files"] is not JObject files)
                                data["Files"] = files = new JObject();
                            files[Onto(path, to)] = Material(bytes, $"{list}:{Norm(value)}", to, file);
                        }

                        if (stays)
                            continue;

                        entry.Remove();
                        if (path.EndsWith(".tex", StringComparison.Ordinal))
                            _left.Add((data, list, entry.Name, value));
                    }
                }
            }

            foreach (var piece in moved)
            {
                TellAbout(piece, out var versions);
                var to = To(piece);
                // Materials of the game that the mod only borrows are not on the new item, so they go along.
                foreach (var version in versions)
                {
                    foreach (var file in _materials[piece.Key])
                    {
                        var (old, target) = ($"chara/{kind}/{from}/material/v{version:D4}/{file}", $"chara/{kind}/{to}/material/v{version:D4}/{file}");
                        if (_always["Files"]?[target] == null && _always["FileSwaps"]?[target] == null && _game.InGame(old) && _game.Read(old) is { } bytes)
                            List(_always, "Files")[target] = Material(bytes, $"game:{old}", to, file);
                    }
                }
            }

            // The same for textures.
            foreach (var (to, asked) in textures)
            {
                foreach (var old in asked)
                {
                    var target = Onto(old, to);
                    if (_always["Files"]?[target] == null && _always["FileSwaps"]?[target] == null && _game.InGame(old))
                        List(_always, "FileSwaps")[target] = old;
                }
            }
        }

        /// <summary>Textures of an item that moved can also be used by a piece of another item. Those stay where they were too.</summary>
        private void KeepShared()
        {
            if (_left.Count == 0)
                return;

            var asked = new ConcurrentDictionary<string, byte>();
            var materials = _data.SelectMany(d => Entries(d, "Files")).Where(f => f.Name.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase)).Select(f => ((string)f.Value!).Replace('/', '\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(f => (File: f, Disk: _written.ContainsKey(f) ? null : OnDisk(f))).ToList();
            Parallel.ForEach(materials, new ParallelOptions { MaxDegreeOfParallelism = 4 }, material =>
            {
                try
                {
                    if ((_written.GetValueOrDefault(material.File) ?? (material.Disk == null ? null : File.ReadAllBytes(material.Disk))) is not { } bytes)
                        return;

                    foreach (var texture in new MtrlFile(bytes).Textures)
                        asked[Norm(StitchWriter.TexturePath(texture))] = 0;
                }
                catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException))
                {
                    // A material that can not be read is copied as it is.
                }
            });
            foreach (var (data, list, path, value) in _left.Where(l => asked.ContainsKey(Norm(l.Path))))
                List(data, list)[path] = value;
        }

        private static JObject List(JObject data, string list)
        {
            if (data[list] is not JObject there)
                data[list] = there = new JObject();
            return there;
        }

        private static JArray Told(JObject data)
        {
            if (data["Manipulations"] is not JArray there)
                data["Manipulations"] = there = new JArray();
            return there;
        }

        /// <summary>A material that looks for the textures of the old item in the folder of the new one.</summary>
        /// <param name="asked">Gets the old names of those textures.</param>
        private byte[] WithTextures(byte[] bytes, string from, string to, HashSet<string> asked, string name)
        {
            try
            {
                var mtrl = new MtrlFile(bytes);
                var changed = false;
                foreach (ref var texture in mtrl.Textures.AsSpan())
                {
                    var path = Norm(texture.Path);
                    if (!path.Contains($"/{from}/", StringComparison.Ordinal))
                        continue;

                    asked.Add(Norm(StitchWriter.TexturePath(texture)));
                    texture.Path = path.Replace($"/{from}/", $"/{to}/");
                    changed = true;
                }

                return changed ? mtrl.Write() : bytes;
            }
            catch (Exception)
            {
                _notes.Add($"The material {name} could not be read, so it is copied as it is.");
                return bytes;
            }
        }

        private static int Number(JToken? token)
            => token != null && int.TryParse((string?)token, out var number) ? number : -1;

        /// <summary>What the game has to know about the new item: which materials it uses, what it hides, and for which races it is.</summary>
        /// <param name="versions">The folders the materials can be in.</param>
        private void TellAbout(Piece piece, out SortedSet<int> versions)
        {
            var to = To(piece);
            var accessory = to[0] == 'a';
            var glasses = ModModels.IsGlasses(piece.Key);
            var (slot, id) = ModModels.TargetOf(piece.Key)!.Value;
            var target = int.Parse(to[1..]);
            var (oldPath, newPath) = ($"chara/{(accessory ? "accessory" : "equipment")}/{piece.Id}/model/c0101{piece.Key}.mdl", $"chara/{(accessory ? "accessory" : "equipment")}/{to}/model/c0101{to}_{piece.Slot}.mdl");
            var kind = accessory ? "Accessory" : "Equipment";
            byte[]? Read(string file, string path)
                => _game.Read(path);

            bool OfItem(JObject what)
                => (string?)what["ObjectType"] == kind && Number(what["PrimaryId"]) == id && (string?)what["EquipSlot"] == slot;
            var groups = ((JArray)_meta["Groups"]!).OfType<JObject>().Where(g => (string?)g["Type"] == "Imc" && g["Identifier"] is JObject what && OfItem(what)).ToList();
            List<(JObject Change, JObject What)> Imc(JObject data)
                => (data["Manipulations"] as JArray)?.OfType<JObject>().Where(c => (string?)c["Type"] == "Imc" && c["Manipulation"] is JObject what && OfItem(what))
                    .Select(c => (c, (JObject)c["Manipulation"]!)).ToList() ?? [];

            // Every color of the new item shows the same one of the old: the first that the mod is about.
            var own = StitchWriter.Entries(oldPath, Read);
            var said = _data.SelectMany(Imc).Select(c => c.What).ToList();
            var variant = said.Select(w => Number(w["Variant"])).Where(v => v > 0).DefaultIfEmpty(1).Min();
            var colors = StitchWriter.Entries(newPath, Read).Select(e => e.Variant).DefaultIfEmpty(1).ToList();
            var first = own.Where(e => e.Variant == variant).Concat(own.Where(e => e.Variant == 1)).Concat(own).Select(e => e.Entry).FirstOrDefault();
            var sound = first == null ? 0 : BitConverter.ToUInt16(first, 2);
            var entry = new JObject
            {
                ["MaterialId"] = first?[0] ?? 1, ["DecalId"] = first?[1] ?? 0, ["VfxId"] = first?[4] ?? 0, ["MaterialAnimationId"] = first?[5] ?? 0,
                ["AttributeMask"] = first == null ? 1023 : sound & 1023, ["SoundId"] = sound >> 10,
            };

            // The mod can have its materials in another folder than the one the game would look in for this color.
            var folders = _data.SelectMany(d => Entries(d, "Files").Concat(Entries(d, "FileSwaps"))).Select(f => Norm(f.Name))
                .Select(p => Regex.Match(p, $"/{to}/material/v(\\d{{4}})/(.+)$")).Where(m => m.Success && _materials[piece.Key].Contains(m.Groups[2].Value))
                .Select(m => int.Parse(m.Groups[1].Value)).Distinct().Order().ToList();
            if (folders.Count > 0 && !folders.Contains((int)entry["MaterialId"]!) && said.Count == 0 && groups.Count == 0)
                entry["MaterialId"] = folders[0];
            versions = [(int)entry["MaterialId"]!, .. said.Select(w => Number(w["Entry"]?["MaterialId"])).Concat(groups.Select(g => Number(g["DefaultEntry"]?["MaterialId"]))).Where(v => v > 0)];

            IEnumerable<JObject> ForAll(JObject what)
                => colors.Select(color => new JObject
                {
                    ["Type"] = "Imc",
                    ["Manipulation"] = new JObject { ["ObjectType"] = kind, ["PrimaryId"] = target, ["Variant"] = color, ["EquipSlot"] = slot, ["Entry"] = what.DeepClone() },
                });

            foreach (var data in _data)
            {
                if (Imc(data) is not { Count: > 0 } changes)
                    continue;

                var best = changes.FirstOrDefault(c => Number(c.What["Variant"]) == variant).What ?? changes[0].What;
                foreach (var (change, _) in changes)
                    change.Remove();
                foreach (var change in ForAll((JObject)best["Entry"]!))
                    Told(data).Add(change);
            }

            if (!_always["Manipulations"].HasImc(target, slot, kind))
            {
                foreach (var change in ForAll(entry))
                    Told(_always).Add(change);
            }

            foreach (var group in groups)
            {
                group["Identifier"]!["PrimaryId"] = target;
                group["Identifier"]!["Variant"] = 1;
                group["AllVariants"] = true;
            }

            // What the item hides, how a visor moves, and the extra bones. First as the game has it for the old item, then what the mod says.
            if (!accessory && !glasses)
                Told(_always).AddFirstAll(OfGame(slot, id, target));

            var ringOf = slot switch { "Ears" => "DoNotHideEarrings", "Neck" => "DoNotHideNecklace", "Wrists" => "DoNotHideBracelets", "RFinger" => "DoNotHideRingR", "LFinger" => "DoNotHideRingL", _ => null };
            foreach (var data in _data)
            {
                foreach (var change in (data["Manipulations"] as JArray)?.OfType<JObject>().ToList() ?? [])
                {
                    if (change["Manipulation"] is not JObject what)
                        continue;

                    switch ((string?)change["Type"])
                    {
                        // Made new for the new item, see AddRaces.
                        case "Eqdp" when Number(what["SetId"]) == id && (string?)what["Slot"] == slot:
                            change.Remove();
                            break;
                        case "Eqp" or "Est" when !accessory && Number(what["SetId"]) == id && (string?)what["Slot"] == slot:
                        case "Gmp" when !accessory && slot == "Head" && Number(what["SetId"]) == id:
                            what["SetId"] = target;
                            break;
                        case "Atr" or "Shp" when what["Id"] != null && Number(what["Id"]) == id && (string?)what["Slot"] == (glasses ? "Glasses" : slot):
                            what["Id"] = target;
                            break;
                        case "GlobalEqp" when (string?)what["Type"] == ringOf && Number(what["Condition"]) == id:
                            what["Condition"] = target;
                            break;
                    }
                }
            }

            _always["Manipulations"] = new JArray(LastOfEach(Told(_always)));
        }

        /// <summary>Only the last of changes that are about the same thing.</summary>
        private static IEnumerable<JObject> LastOfEach(JArray changes)
            => changes.OfType<JObject>().Reverse().DistinctBy(c =>
            {
                var about = (JObject)c.DeepClone();
                (about["Manipulation"] as JObject)?.Remove("Entry");
                return about.ToString(Formatting.None);
            }).Reverse().Select(c => (JObject)c.DeepClone()).ToList();

        private List<JObject> OfGame(string slot, int from, int to)
        {
            var found = new List<JObject>();
            if (Block(_game.Read("chara/xls/equipmentparameter/equipmentparameter.eqp"), from) is var hides)
            {
                var value = (hides == null ? (ulong)Eqp.DefaultEntry : BitConverter.ToUInt64(hides)) & (ulong)Eqp.Mask(Enum.Parse<EquipSlot>(slot));
                found.Add(new JObject { ["Type"] = "Eqp", ["Manipulation"] = new JObject { ["SetId"] = to, ["Slot"] = slot, ["Entry"] = value } });
            }

            if (slot == "Head")
            {
                var bits = Block(_game.Read("chara/xls/equipmentparameter/gimmickparameter.gmp"), from) is { } visor ? BitConverter.ToUInt64(visor) : 0;
                found.Add(new JObject
                {
                    ["Type"] = "Gmp",
                    ["Manipulation"] = new JObject
                    {
                        ["SetId"] = to,
                        ["Entry"] = new JObject
                        {
                            ["Enabled"] = (bits & 1) != 0, ["Animated"] = (bits & 2) != 0, ["RotationA"] = bits >> 2 & 1023, ["RotationB"] = bits >> 12 & 1023,
                            ["RotationC"] = bits >> 22 & 1023, ["UnknownA"] = bits >> 32 & 15, ["UnknownB"] = bits >> 36 & 15,
                        },
                    },
                });
            }

            if (slot is "Head" or "Body" && _game.Read($"chara/xls/charadb/extra_{(slot == "Head" ? "met" : "top")}.est") is { Length: >= 4 } est)
            {
                var count = BitConverter.ToInt32(est, 0);
                var bones = new Dictionary<(int Id, ushort Race), ushort>();
                for (var i = 0; i < count && 4 + 6 * count <= est.Length; i++)
                    bones[(BitConverter.ToUInt16(est, 4 + 4 * i), BitConverter.ToUInt16(est, 6 + 4 * i))] = BitConverter.ToUInt16(est, 4 + 4 * count + 2 * i);
                foreach (var race in AllRaces.Select(r => r.Race))
                {
                    var (old, now) = (bones.GetValueOrDefault((from, race)), bones.GetValueOrDefault((to, race)));
                    if (old == now)
                        continue;

                    var (gender, model) = ((GenderRace)race).Split();
                    found.Add(new JObject
                    {
                        ["Type"] = "Est",
                        ["Manipulation"] = new JObject { ["Gender"] = gender.ToString(), ["Race"] = model.ToString(), ["SetId"] = to, ["Slot"] = slot, ["Entry"] = old },
                    });
                }
            }

            return found;
        }

        /// <summary>The eight bytes the game has for an item in a file that leaves out blocks of 160 items without anything in them.</summary>
        private static byte[]? Block(byte[]? file, int id)
        {
            if (file is not { Length: >= 1280 })
                return null;

            var there = BitConverter.ToUInt64(file, 0);
            var block = id / 160;
            if (block > 63 || (there >> block & 1) == 0)
                return null;

            var at = (BitOperations.PopCount(there & ((1ul << block) - 1)) * 160 + id % 160) * 8;
            return at + 8 <= file.Length ? file[at..(at + 8)] : null;
        }

        /// <summary>Makes a piece work for the races that were asked for, and tells the game which models there are.</summary>
        private void AddRaces(Piece piece)
        {
            var moved = _wish.Moves.TryGetValue(piece.Key, out var to) && to != piece.Id;
            var key = moved ? $"{to}_{piece.Slot}" : piece.Key;
            var races = piece.Races.ToHashSet();
            var made = new List<ushort>();
            var models = ModelsOf(key).ToList();
            foreach (var race in _wish.Races.Where(r => !Fits(piece, r)))
            {
                // The closest one the mod has: first of the same gender, then the plainest.
                var order = piece.Races.OrderBy(r => r / 100 % 2 == race / 100 % 2 ? 0 : 1).ThenBy(r => r).ToList();
                if (Reshape(models, order, race))
                {
                    races.Add(race);
                    made.Add(race);
                }
                else
                {
                    _notes.Add($"{ModModels.SlotName(piece.Key)} could not be made for {AllRaces.First(r => r.Race == race).Name}.");
                }
            }

            var (slot, id) = ModModels.TargetOf(key)!.Value;
            var both = slot switch { "Head" or "Ears" => 3, "Body" or "Neck" => 12, "Hands" or "Wrists" => 48, "Legs" or "RFinger" => 192, _ => 768 };
            var told = new Dictionary<ushort, int>();
            foreach (var race in moved ? AllRaces.Select(r => r.Race) : _wish.Races)
            {
                // Every race on the way to the one that has a model has none of its own.
                var way = ((GenderRace)race).Dependencies().Select(r => (ushort)r).ToList();
                if (way.FindIndex(races.Contains) is not (>= 0 and var at))
                    continue;

                foreach (var without in way.Take(at))
                    told[without] = 0;
                told[way[at]] = both;
            }

            if (told.Count > 0)
            {
                foreach (var data in _data)
                {
                    foreach (var change in (data["Manipulations"] as JArray)?.OfType<JObject>().ToList() ?? [])
                    {
                        if ((string?)change["Type"] == "Eqdp" && change["Manipulation"] is JObject what && Number(what["SetId"]) == id && (string?)what["Slot"] == slot
                            && told.Keys.Select(r => ((GenderRace)r).Split()).Any(r => r.Item1.ToString() == (string?)what["Gender"] && r.Item2.ToString() == (string?)what["Race"]))
                            change.Remove();
                    }
                }

                foreach (var (race, entry) in told)
                {
                    var (gender, model) = ((GenderRace)race).Split();
                    Told(_always).Add(new JObject
                    {
                        ["Type"] = "Eqdp",
                        ["Manipulation"] = new JObject { ["Gender"] = gender.ToString(), ["Race"] = model.ToString(), ["SetId"] = id, ["Slot"] = slot, ["Entry"] = entry },
                    });
                }
            }

            // The game leaves out most hats for these two, also when there is a model.
            if (slot == "Head" && !ModModels.IsGlasses(key))
            {
                var show = _wish.Races.Aggregate((EqpEntry)0, (e, r) => e | (r is 1501 or 1601 ? EqpEntry.HeadShowHrothgarHat : r is 1701 or 1801 ? EqpEntry.HeadShowVieraHat : 0));
                if (show != 0)
                    ShowHat(id, (ulong)show);
            }
        }

        private void ShowHat(int id, ulong show)
        {
            List<JObject> Said()
                => _data.SelectMany(d => (d["Manipulations"] as JArray)?.OfType<JObject>() ?? []).Where(c => (string?)c["Type"] == "Eqp").Select(c => c["Manipulation"]).OfType<JObject>()
                    .Where(w => Number(w["SetId"]) == id && (string?)w["Slot"] == "Head").ToList();
            if ((_always["Manipulations"] as JArray)?.OfType<JObject>().Any(c => (string?)c["Type"] == "Eqp" && c["Manipulation"] is JObject w && Number(w["SetId"]) == id && (string?)w["Slot"] == "Head") != true)
                Told(_always).Add(OfGame("Head", id, id).First(c => (string?)c["Type"] == "Eqp"));
            foreach (var what in Said())
                what["Entry"] = ((ulong?)what["Entry"] ?? 0) | show;
        }

        /// <summary>Adds a model for another race next to every one of a piece, in every option.</summary>
        private bool Reshape(List<(JObject Data, JProperty File, ushort Race)> models, List<ushort> order, ushort race)
        {
            if (_game.Shapes is not { } shapes)
                return false;

            var jobs = models.GroupBy(m => m.Data).Select(g => g.OrderBy(m => order.IndexOf(m.Race)).First()).ToList();
            var results = new ConcurrentDictionary<(string File, ushort From), byte[]?>();
            Parallel.ForEach(jobs.Select(j => (File: Norm((string)j.File.Value!), Disk: OnDisk((string)j.File.Value!), From: j.Race)).DistinctBy(j => (j.File, j.From)), new ParallelOptions { MaxDegreeOfParallelism = 3 }, job =>
            {
                try
                {
                    results[(job.File, job.From)] = job.Disk == null ? null : ModelMeshLoader.BetweenRaces(File.ReadAllBytes(job.Disk), shapes, job.From, race, _game.BoneParents);
                }
                catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException))
                {
                    results[(job.File, job.From)] = null;
                }
            });
            if (results.Values.All(r => r == null))
                return false;

            var failed = 0;
            foreach (var (data, file, from) in jobs)
            {
                var source = Norm((string)file.Value!);
                if (results[(source, from)] is not { } bytes)
                {
                    failed++;
                    continue;
                }

                var path = StitchWriter.ForRace(file.Name, race);
                var hash = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..12].ToLowerInvariant();
                var place = $"races\\c{race:D4}\\{hash}_{Path.GetFileName(path)}";
                _written[place] = bytes;
                List(data, "Files")[path] = place;
            }

            if (failed > 0)
                _notes.Add($"{failed} models could not be read, so those are not made for {AllRaces.First(r => r.Race == race).Name}.");
            return true;
        }

        private Plan Finish(string name)
        {
            var copies = new Dictionary<string, (string From, string To)>(StringComparer.OrdinalIgnoreCase);
            // The saves of this plugin become a normal part of the new mod, else it would mix them up with those of the old one.
            string Place(string relative)
                => relative.StartsWith(ModOptionWriter.Folder + "\\", StringComparison.OrdinalIgnoreCase) ? "fits" + relative[ModOptionWriter.Folder.Length..] : relative;
            var missing = 0;
            foreach (var data in _data)
            {
                foreach (var file in Entries(data, "Files"))
                {
                    var relative = ((string)file.Value!).Replace('/', '\\');
                    if (_written.ContainsKey(relative))
                        continue;

                    if (OnDisk(relative) is not { } disk)
                    {
                        missing++;
                        file.Remove();
                        continue;
                    }

                    var to = Place(relative);
                    copies.TryAdd(to, (disk, to));
                    file.Value = to;
                }
            }

            if (missing > 0)
                _notes.Add($"The mod misses {missing} of its own files, so those are left out.");
            if ((string?)_meta["Image"] is { Length: > 0 } image && ModModels.StaysInside(image) && OnDisk(image) is { } picture)
                copies.TryAdd(image.Replace('/', '\\'), (picture, image.Replace('/', '\\')));

            foreach (var group in ((JArray)_meta["Groups"]!).OfType<JObject>())
            {
                var plain = (string?)group["Name"] switch { ModOptionWriter.GroupName => "Fit", ModOptionWriter.SwitchGroup => "Show and hide", _ => null };
                if (plain == null)
                    continue;

                var taken = ((JArray)_meta["Groups"]!).OfType<JObject>().Select(g => (string?)g["Name"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var free = plain;
                for (var n = 2; taken.Contains(free); n++)
                    free = $"{plain} {n}";
                group["Name"] = free;
            }

            var old = (string?)_meta["Name"] ?? string.Empty;
            _meta["FileVersion"] = 4;
            _meta["Identifier"] = Guid.NewGuid().ToString();
            _meta["LastWrite"] = DateTime.UtcNow.ToString("O");
            _meta["Name"] = name.Trim().Length > 0 ? name.Trim() : old;
            _meta["Description"] = $"Changed with Neuro Stitch, from: {old}\n\n{(string?)_meta["Description"]}".Trim();
            return new Plan(_meta, copies.Values.ToList(), _written, _notes.Distinct().ToList());
        }
    }

    private static bool HasImc(this JToken? told, int id, string slot, string kind)
        => (told as JArray)?.OfType<JObject>().Any(c => (string?)c["Type"] == "Imc" && c["Manipulation"] is JObject what && (string?)what["ObjectType"] == kind
            && Number(what["PrimaryId"]) == id && (string?)what["EquipSlot"] == slot) == true;

    private static int Number(JToken? token)
        => token != null && int.TryParse((string?)token, out var number) ? number : -1;

    private static void AddFirstAll(this JArray list, List<JObject> added)
    {
        for (var i = added.Count - 1; i >= 0; i--)
            list.Insert(0, added[i]);
    }
}
