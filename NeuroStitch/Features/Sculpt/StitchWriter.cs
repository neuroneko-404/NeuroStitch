using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace NeuroStitch.Features.Sculpt;

/// <summary>NeuroStitch: puts pieces of different mods together into one new mod. The mods they came from are not changed.</summary>
public static partial class StitchWriter
{
    /// <summary>The start of the folder name of every mod made here.</summary>
    public const string Prefix = "NeuroStitch - ";

    /// <summary>
    /// Adds what a model needs to look the same in the new mod: its materials, and the textures those use,
    /// as far as the mod it came from has them. Files of the game itself are not copied, the game has them already.
    /// </summary>
    /// <param name="gamePath">Where the model goes in the game.</param>
    /// <param name="part">The model, read by <see cref="ModelMeshLoader"/>, for the names of its materials.</param>
    /// <param name="files">The files of the mod it came from: the file on disk for each game path.</param>
    /// <param name="read">Reads a file: the file on disk, and its game path.</param>
    /// <param name="into">The files of the new mod, by game path.</param>
    /// <param name="owner">Which piece put each file in <paramref name="into"/>, to say which ones clash.</param>
    /// <param name="name">What to call this piece when telling about a clash.</param>
    /// <param name="number">A number no other piece of this mod has.</param>
    /// <param name="problems">What went wrong, said simply.</param>
    public static void AddNeeded(string gamePath, int number, ViewerModelPart part, IReadOnlyDictionary<string, string> files, Func<string, string, byte[]?> read,
        Dictionary<string, byte[]> into, Dictionary<string, string> owner, string name, List<string> problems)
    {
        // Every version of each material the mod has, such as v0001 and v0002, as the game picks one by the item it is on.
        var materials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, material) in part.Materials)
        {
            var file = Path.GetFileName(material);
            materials.UnionWith(files.Keys.Where(k => k.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase)));
            var guess = SeeThrough.MaterialPath(part, gamePath, files, material);
            if (files.ContainsKey(guess))
                materials.Add(guess);
            // The name the game really asks for, which can be another than the model says.
            materials.UnionWith(files.Keys.Where(k => k.EndsWith("/" + GameName(gamePath, file), StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var material in materials)
        {
            // Two mods that bring skin along: one is enough, and it is not what they are for.
            var skin = SkinRegex().IsMatch(material);
            if (skin && into.ContainsKey(material.ToLowerInvariant()) || !files.TryGetValue(material, out var file) || !IsChanged(material, file))
                continue;

            if (read(file, material) is not { Length: > 0 } bytes)
                problems.Add($"{name}: {Path.GetFileName(material)} could not be read");
            else
                Put(material, WithTextures(bytes, skin ? string.Empty : $"_p{number}", false, files, read, into, owner, name, problems), into, owner, name, problems);
        }
    }

    /// <summary>Copies the textures of a material into the new mod.</summary>
    /// <param name="suffix">Goes behind their names, so they can not change or be changed by those of another mod.</param>
    /// <param name="always">Always give them that name. Else only when another piece has the same name for another picture.</param>
    /// <returns>The material, with those names in it.</returns>
    private static byte[] WithTextures(byte[] material, string suffix, bool always, IReadOnlyDictionary<string, string> files, Func<string, string, byte[]?> read,
        Dictionary<string, byte[]> into, Dictionary<string, string> owner, string name, List<string> problems)
    {
        MtrlFile mtrl;
        try
        {
            mtrl = new MtrlFile(material);
        }
        catch (Exception)
        {
            problems.Add($"{name}: a material could not be read, so its textures may be missing");
            return material;
        }

        string Renamed(string path)
            => path.Insert(path.LastIndexOf('.'), suffix);
        var changed = false;
        foreach (ref var entry in mtrl.Textures.AsSpan())
        {
            // Textures of the game itself stay where they are.
            var texture = TexturePath(entry);
            if (!texture.Contains('.') || !files.TryGetValue(texture, out var file) || !IsChanged(texture, file))
                continue;

            if (read(file, texture) is not { Length: > 0 } picture)
            {
                problems.Add($"{name}: {Path.GetFileName(texture)} could not be read");
                continue;
            }

            var taken = into.TryGetValue(texture.Replace('\\', '/').ToLowerInvariant(), out var there) && !there.AsSpan().SequenceEqual(picture);
            if (suffix.Length == 0 || !always && !taken)
            {
                if (!taken)
                    Put(texture, picture, into, owner, name, problems);
                continue;
            }

            if (!Put(Renamed(texture), picture, into, owner, name, problems))
                continue;

            entry.Path = Renamed(entry.Path.Replace('\\', '/')).ToLowerInvariant();
            changed = true;
        }

        return changed ? mtrl.Write() : material;
    }

    /// <summary>Whether a mod puts something else in this place: a file of its own, or another file of the game.</summary>
    public static bool IsChanged(string gamePath, string file)
        => Path.IsPathRooted(file) || !file.Replace('\\', '/').Equals(gamePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The name the game asks for: older materials have a mark that puts two dashes in front of the name of the file.</summary>
    public static string TexturePath(MtrlFile.Texture texture)
        => texture.DX11 && texture.Path.Contains('/') ? texture.Path.Insert(texture.Path.LastIndexOf('/') + 1, "--") : texture.Path;

    /// <summary>
    /// The game does not show a model at all when one of its materials or textures is missing, so that is checked before the mod is made.
    /// Textures another mod brings are copied along.
    /// </summary>
    /// <param name="inGame">Whether the game itself has a file. Only asked, as reading them all is slow, and a few of its textures can not be read from here.</param>
    /// <param name="resolve">What the game uses for a path now: a file of a mod, another file of the game, or the path itself.</param>
    /// <returns>The files that are nowhere, with the piece they belong to.</returns>
    public static List<(string File, string Piece)> Missing(Dictionary<string, byte[]> into, Dictionary<string, string> owner, Func<string, string, byte[]?> read, Func<string, bool> inGame,
        Func<string, string> resolve)
    {
        var missing = new List<(string, string)>();
        foreach (var (path, bytes) in into.Where(f => f.Key.EndsWith(".mdl", StringComparison.Ordinal)).ToList())
        {
            var mdl = new MdlFile(bytes);
            var folders = MaterialFolders(path, mdl.Materials, into, read);
            foreach (var material in ModelJoiner.UsedMaterials(mdl).Where(m => !SkinRegex().IsMatch(m) && !m.Contains("chara/", StringComparison.OrdinalIgnoreCase) && m.Contains('.')))
            {
                var places = folders.Select(f => $"{f}/{GameName(path, Path.GetFileName(material))}".ToLowerInvariant()).ToList();
                if (places.Any(p => into.ContainsKey(p) || inGame(p)))
                    continue;

                var copied = false;
                foreach (var place in places)
                {
                    if (resolve(place) is var file && IsChanged(place, file) && read(file, place) is { Length: > 0 } other)
                        (into[place], owner[place], copied) = (other, owner[path], true);
                }

                if (!copied)
                    missing.Add((Path.GetFileName(material), owner[path]));
            }
        }

        foreach (var (path, bytes) in into.Where(f => f.Key.EndsWith(".mtrl", StringComparison.Ordinal)).ToList())
        {
            foreach (var texture in TexturesOf(bytes).Select(TexturePath).Where(t => t.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)))
            {
                if (into.ContainsKey(texture.ToLowerInvariant()) || inGame(texture))
                    continue;

                var now = resolve(texture);
                if (IsChanged(texture, now) && read(now, texture) is { Length: > 0 } other)
                    (into[texture.ToLowerInvariant()], owner[texture.ToLowerInvariant()]) = (other, owner[path]);
                else
                    missing.Add((Path.GetFileName(texture), owner[path]));
            }
        }

        return missing.Distinct().ToList();
    }

    /// <summary>Nothing for a damaged material. That was told already when it was copied, and is no reason to stop.</summary>
    private static MtrlFile.Texture[] TexturesOf(byte[] material)
    {
        try
        {
            return new MtrlFile(material).Textures;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// The name of a material the game really asks for. For tails, ears and hair it puts the number of the model itself in the name,
    /// whatever the model says: tail 2 with "mt_c0801t0001_b.mtrl" gets "mt_c0801t0002_b.mtrl".
    /// </summary>
    private static string GameName(string gamePath, string file)
    {
        file = file.ToLowerInvariant();
        return IdOf(gamePath) is ['t' or 'z' or 'h', ..] ? OwnerRegex().Replace(file, OwnStart(gamePath), 1) : file;
    }

    /// <summary>What the names of the materials of a model start with, such as "mt_c0801t0002".</summary>
    private static string OwnStart(string gamePath)
    {
        var (id, race) = (IdOf(gamePath)!, ModelMeshLoader.ModelRace(gamePath));
        if (id[0] == 'h')
            race = (ushort)global::Penumbra.GameData.Data.MaterialHandling.GetGameGenderRace((GenderRace)race, ushort.Parse(id[1..]));
        return $"mt_c{race:D4}{id}";
    }

    /// <summary>A name for a material on another model, that the game asks for just like that.</summary>
    private static string NameOn(string target, string file)
    {
        file = file.ToLowerInvariant();
        if (OwnerRegex().Match(file) is not { Success: true } start)
            return IdOf(target) is ['t' or 'z' or 'h', ..] ? $"{OwnStart(target)}_{(file.StartsWith("mt_", StringComparison.Ordinal) ? file[3..] : file)}" : file;

        // Clothes can use the names of any other clothes.
        return IdOf(target) is ['e' or 'a', ..] && (start.Groups["kind"].Value is "e" or "a") ? file : OwnerRegex().Replace(file, OwnStart(target), 1);
    }

    /// <summary>Where the material of a model is: in the mod it came from, else in the game.</summary>
    private static string SourceOf(string gamePath, string file, IReadOnlyDictionary<string, string> files, Func<string, string, byte[]?> read)
    {
        var (folder, name) = (Folder(gamePath) + "/", GameName(gamePath, file));
        bool Ends(string key, string end)
            => key.EndsWith("/" + end, StringComparison.OrdinalIgnoreCase);
        var found = files.Keys.Where(k => Ends(k, name) || Ends(k, file))
            .OrderBy(k => Ends(k, name) ? 0 : 1).ThenBy(k => k.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(k => k.Contains("/v0001/") ? 0 : 1).ThenBy(k => k, StringComparer.Ordinal).FirstOrDefault();
        return found ?? OfGame(gamePath, name, read);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^mt_c\d{4}(?<kind>[a-z])\d{4}", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex OwnerRegex();

    /// <summary>Puts a file in the new mod, unless another piece already put another file there.</summary>
    /// <returns>Whether it is in the new mod now.</returns>
    public static bool Put(string gamePath, byte[] bytes, Dictionary<string, byte[]> into, Dictionary<string, string> owner, string name, List<string> problems)
    {
        gamePath = gamePath.Replace('\\', '/').ToLowerInvariant();
        // The path becomes a file in the new mod, and comes from a mod someone else made: it may never point out of that folder.
        if (!ModModels.StaysInside(gamePath))
        {
            problems.Add($"{name}: {Path.GetFileName(gamePath)} has a path that is not allowed, so it is left out");
            return false;
        }

        if (into.TryGetValue(gamePath, out var there))
        {
            if (there.AsSpan().SequenceEqual(bytes))
                return true;

            problems.Add($"{owner[gamePath]} and {name} both change {Path.GetFileName(gamePath)}. Leave one of them out, or put one on another item: press Change, then Lands on.");
            return false;
        }

        into[gamePath] = bytes;
        owner[gamePath] = name;
        return true;
    }

    /// <summary>The id in a game path that says which item, tail or ears it is, such as e0052, a0012, t0004, z0001, or h0110 for hair. Null for anything else.</summary>
    public static string? IdOf(string gamePath)
        => IdRegex().Match(gamePath.Replace('\\', '/')) is { Success: true } found ? found.Groups["id"].Value.ToLowerInvariant() : null;

    /// <summary>The same game path, moved to another item, tail or ears of the same kind.</summary>
    public static string MoveTo(string gamePath, string from, string to)
        => gamePath.Replace('\\', '/').ToLowerInvariant().Replace(from, to);

    /// <summary>Where a piece goes on another item, also one of another slot, such as a ring that goes on glasses.</summary>
    /// <param name="slot">As in the names of models, such as "met". Glasses use that of hats.</param>
    public static string TargetPath(string gamePath, string id, string slot)
    {
        if (id[0] is not ('e' or 'a'))
            return MoveTo(gamePath, IdOf(gamePath)!, id);

        return $"chara/{(id[0] == 'a' ? "accessory" : "equipment")}/{id}/model/c{ModelMeshLoader.ModelRace(gamePath):D4}{id}_{slot}.mdl";
    }

    /// <summary>
    /// The race a model has to be made for, or this character would not see it: tails, ears and hair always for the very race,
    /// clothes and jewelry for one of those the game borrows from.
    /// </summary>
    /// <param name="character">The race of the character, such as 801. Zero if it is not known.</param>
    public static ushort RaceFor(string gamePath, ushort character)
    {
        var made = ModelMeshLoader.ModelRace(gamePath);
        if (character == 0 || made == 0 || made == character)
            return made;

        return IdOf(gamePath) is ['e' or 'a', ..] && ((GenderRace)character).Dependencies().Contains((GenderRace)made) ? made : character;
    }

    /// <summary>The same path for another race.</summary>
    public static string ForRace(string gamePath, ushort race)
        => gamePath.Replace('\\', '/').ToLowerInvariant().Replace($"c{ModelMeshLoader.ModelRace(gamePath):D4}", $"c{race:D4}");

    /// <summary>Whether two models are in the same slot. Hats and glasses are not, although they are named the same.</summary>
    public static bool SameSlot(string one, string other)
    {
        var (a, b) = (ModModels.KeyOf(one), ModModels.KeyOf(other));
        return a.Split('_')[^1] == b.Split('_')[^1] && ModModels.IsGlasses(a) == ModModels.IsGlasses(b);
    }

    /// <summary>
    /// Moves a model onto another item, tail or ears, the same way the item swap of Penumbra does: the names of its materials
    /// get the new id, and those materials go into the folder of the new one. Skin keeps its own material.
    /// </summary>
    /// <param name="gamePath">Where the model is now.</param>
    /// <param name="model">The model, already fitted.</param>
    /// <param name="files">The files of the mod it came from.</param>
    /// <param name="read">Reads a file of a mod or of the game: the file, and its game path.</param>
    /// <param name="target">Where it goes, see <see cref="TargetPath"/>.</param>
    /// <param name="number">A number no other piece of this mod has.</param>
    /// <returns>Where the model goes now.</returns>
    /// <exception cref="InvalidOperationException">It does not fit in the other slot.</exception>
    public static string? Move(string gamePath, byte[] model, string target, int number, IReadOnlyDictionary<string, string> files, Func<string, string, byte[]?> read,
        Dictionary<string, byte[]> into, Dictionary<string, string> owner, string name, List<string> problems)
    {
        gamePath = gamePath.Replace('\\', '/').ToLowerInvariant();
        if (IdOf(gamePath) is not { } from || IdOf(target) is not { } to)
        {
            problems.Add($"{name} can not be moved there");
            return null;
        }

        if (!SameSlot(gamePath, target))
            model = ModelJoiner.ForOtherSlot(NoSkin(model, target, name, problems));
        var mdl = new MdlFile(model);
        var newFolder = Folder(target);
        var used = ModelJoiner.UsedMaterials(mdl);
        var materials = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < mdl.Materials.Length; i++)
        {
            var material = mdl.Materials[i];
            if (!used.Contains(material) || SkinRegex().IsMatch(material) || material.Contains("chara/", StringComparison.OrdinalIgnoreCase) || !material.Contains('.'))
                continue;

            var source = SourceOf(gamePath, Path.GetFileName(material), files, read);
            var renamed = NameOn(target, Path.GetFileName(material).Replace(from, to, StringComparison.OrdinalIgnoreCase));
            // Two materials that would get the same name keep apart.
            for (var n = 2; materials.TryGetValue(renamed, out var other) && other != source; n++)
                renamed = NameOn(target, Path.GetFileName(material).Replace(from, to, StringComparison.OrdinalIgnoreCase)).Replace(".mtrl", $"_{n}.mtrl");
            materials[renamed] = source;
            mdl.Materials[i] = "/" + renamed;
        }

        // The game wants every material in the list, also those of parts that are gone.
        if (Array.FindIndex(mdl.Materials, m => materials.ContainsKey(Path.GetFileName(m))) is >= 0 and var first)
            mdl.Materials = mdl.Materials.Select(m => used.Contains(m) || materials.ContainsKey(Path.GetFileName(m)) ? m : mdl.Materials[first]).ToArray();

        mdl.Bones = mdl.Bones.Select(ModelJoiner.CommonBone).ToArray();

        if (!Put(target, mdl.Write(), into, owner, name, problems))
            return null;

        foreach (var (renamed, source) in materials)
        {
            if (read(files.GetValueOrDefault(source, source), source) is not { Length: > 0 } bytes)
            {
                problems.Add($"{name}: its material {Path.GetFileName(source)} could not be found");
                continue;
            }

            Put($"{newFolder}/material/v0001/{renamed}", WithTextures(bytes, $"_p{number}", true, files, read, into, owner, name, problems), into, owner, name, problems);
        }

        return target;
    }

    /// <summary>
    /// The game only finds the skin of the body for clothes. On jewelry, glasses, hair and tails it looks for a skin that does not exist, so skin stays out there.
    /// </summary>
    private static byte[] NoSkin(byte[] model, string target, string name, List<string> problems)
    {
        if (IdOf(target) is ['e', ..] && !ModModels.IsGlasses(ModModels.KeyOf(target)) || !ModelJoiner.UsedMaterials(new MdlFile(model)).Any(m => SkinRegex().IsMatch(m)))
            return model;

        problems.Add($"{name} has bits of skin, which only work on clothes, so those are left out");
        return ModelJoiner.Without(model, m => SkinRegex().IsMatch(m));
    }

    /// <summary>Whether another tail or ears are in this spot of the new mod already, so this one has to be joined with them.</summary>
    public static bool NeedsJoin(string target, byte[] model, IReadOnlyDictionary<string, byte[]> into)
        => IdOf(target) is ['t' or 'z', ..] && into.TryGetValue(target.Replace('\\', '/').ToLowerInvariant(), out var there) && !there.AsSpan().SequenceEqual(model);

    /// <summary>
    /// Joins a tail or ears with those already in that spot of the new mod. Its materials and textures get names of their own,
    /// so both keep their own colors even when the two mods use the same names.
    /// </summary>
    /// <param name="gamePath">Where the model is in its own mod.</param>
    /// <param name="target">Where it goes, which has a model already.</param>
    /// <param name="number">A number no other joined piece of this mod has.</param>
    /// <param name="foreign">It comes from another slot, such as a hat that goes on a top.</param>
    /// <returns>What went wrong, said simply, or empty if it worked.</returns>
    public static string Join(string gamePath, string target, byte[] model, int number, bool foreign, IReadOnlyDictionary<string, string> files, Func<string, string, byte[]?> read,
        Dictionary<string, byte[]> into, Dictionary<string, string> owner, string name, List<string> problems)
    {
        gamePath = gamePath.Replace('\\', '/').ToLowerInvariant();
        target = target.Replace('\\', '/').ToLowerInvariant();
        if (foreign)
            model = NoSkin(model, target, name, problems);
        var mdl = new MdlFile(model);
        var used = ModelJoiner.UsedMaterials(mdl);
        var folders = MaterialFolders(target, new MdlFile(into[target]).Materials, into, read);
        for (var i = 0; i < mdl.Materials.Length; i++)
        {
            var material = mdl.Materials[i];
            if (!used.Contains(material) || SkinRegex().IsMatch(material) || material.Contains("chara/", StringComparison.OrdinalIgnoreCase) || !material.Contains('.'))
                continue;

            var file = Path.GetFileName(material);
            var source = SourceOf(gamePath, file, files, read);
            if (read(files.GetValueOrDefault(source, source), source) is not { Length: > 0 } bytes)
            {
                problems.Add($"{name}: its material {file} could not be found");
                continue;
            }

            // The number keeps names apart from those that are there, and the place in the list from each other.
            var renamed = NameOn(target, file).Replace(".mtrl", $"_s{number}{(char)('a' + i % 26)}.mtrl");
            mdl.Materials[i] = "/" + renamed;
            var written = WithTextures(bytes, $"_s{number}", true, files, read, into, owner, name, problems);
            foreach (var folder in folders)
                Put($"{folder}/{renamed}", written, into, owner, name, problems);
        }

        try
        {
            var there = into[target];
            var needed = ModelJoiner.UsedMaterials(new MdlFile(there)).Union(ModelJoiner.UsedMaterials(mdl), StringComparer.OrdinalIgnoreCase).ToList();
            var same = needed.Count > ModelJoiner.MaxMaterials ? SameMaterials(target, needed, folders, into) : [];
            into[target] = ModelJoiner.Join(WithNames(there, same), WithNames(mdl.Write(), same), foreign);
            foreach (var gone in same.Keys)
                Forget(gone, folders, into, owner);
            owner[target] = $"{owner[target]} with {name}";
            return string.Empty;
        }
        catch (InvalidOperationException ex)
        {
            return $"{owner[target]} and {name} can not become one: {ex.Message}.";
        }
    }

    /// <summary>
    /// Materials that look exactly the same, such as those of two pieces of one mod. They can share one of the few places a model has for them.
    /// </summary>
    /// <returns>For each material that is not needed: the one to use instead.</returns>
    private static Dictionary<string, string> SameMaterials(string target, List<string> materials, List<string> folders, IReadOnlyDictionary<string, byte[]> into)
    {
        var looks = new Dictionary<string, (string Name, int Folders)>(StringComparer.Ordinal);
        var alike = new List<(string Name, string Look)>();
        foreach (var material in materials.Where(m => !SkinRegex().IsMatch(m)))
        {
            var name = GameName(target, Path.GetFileName(material));
            var files = folders.Select(f => into.GetValueOrDefault($"{f}/{name}".ToLowerInvariant())).OfType<byte[]>().ToList();
            var all = files.Select(f => LookOf(f, into)).Distinct().ToList();
            // One that differs by the color of the item has to stay on its own.
            if (all.Count != 1 || all[0] is not { } look)
                continue;

            alike.Add((material, look));
            // The one that is there for the most colors stays.
            if (!looks.TryGetValue(look, out var best) || files.Count > best.Folders)
                looks[look] = (material, files.Count);
        }

        return alike.Where(m => looks[m.Look].Name != m.Name).ToDictionary(m => m.Name, m => looks[m.Look].Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The same text for two materials that look the same, also when their textures have other names. Null if it can not be read.</summary>
    private static string? LookOf(byte[] material, IReadOnlyDictionary<string, byte[]> into)
    {
        try
        {
            var mtrl = new MtrlFile(material);
            foreach (ref var entry in mtrl.Textures.AsSpan())
            {
                var texture = TexturePath(entry).Replace('\\', '/').ToLowerInvariant();
                entry.Path = into.TryGetValue(texture, out var picture) ? Hash(picture) : texture;
            }

            return Hash(mtrl.Write());
        }
        catch (Exception)
        {
            return null;
        }

        static string Hash(byte[] bytes)
            => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    private static byte[] WithNames(byte[] model, Dictionary<string, string> names)
    {
        if (names.Count == 0)
            return model;

        var mdl = new MdlFile(model);
        mdl.Materials = mdl.Materials.Select(m => names.GetValueOrDefault(m, m)).ToArray();
        return mdl.Write();
    }

    /// <summary>Takes a material that was made for a joined piece out of the new mod again, with the textures nothing else uses.</summary>
    private static void Forget(string material, List<string> folders, Dictionary<string, byte[]> into, Dictionary<string, string> owner)
    {
        if (!JoinedRegex().IsMatch(material))
            return;

        var textures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in folders.Select(f => $"{f}/{Path.GetFileName(material)}".ToLowerInvariant()))
        {
            if (!into.Remove(path, out var bytes))
                continue;

            owner.Remove(path);
            textures.UnionWith(TexturesOf(bytes).Select(t => TexturePath(t).Replace('\\', '/').ToLowerInvariant()).Where(t => JoinedRegex().IsMatch(t)));
        }

        if (textures.Count == 0)
            return;

        textures.ExceptWith(into.Where(f => f.Key.EndsWith(".mtrl", StringComparison.Ordinal)).SelectMany(f => TexturesOf(f.Value)).Select(t => TexturePath(t).Replace('\\', '/').ToLowerInvariant()));
        foreach (var texture in textures)
        {
            into.Remove(texture);
            owner.Remove(texture);
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"_s\d+[a-z]?\.(mtrl|tex)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex JoinedRegex();

    /// <summary>
    /// The materials a piece needs, to count them before anything is made. The same text for two pieces means that they can share it.
    /// Counted in the model itself, the same way as when it is stitched.
    /// </summary>
    /// <param name="sewn">It goes onto another piece. What is not seen now is then left out, and does not count.</param>
    public static HashSet<string> MaterialsOf(SculptPiece piece, byte[] model, bool sewn)
    {
        var part = piece.Part;
        var filled = part.TriangleParts.ToHashSet();
        var gone = part.PartNames.Where((p, i) => piece.IsOff(p.Id) || piece.ModTurnsOff(p.Attributes) || sewn && !filled.Contains(i)).Select(p => p.Id).ToHashSet();
        var mdl = new MdlFile(ModelMeshLoader.Hide(model, gone) ?? model);
        return ModelJoiner.UsedMaterials(mdl).Select(material =>
        {
            if (SkinRegex().IsMatch(material))
                return material;

            var file = Path.GetFileName(material);
            var name = GameName(piece.Source.GamePath, file);
            var versions = piece.Files.Where(f => f.Key.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase) || f.Key.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // With another look for each color of the item it can not be shared.
            return versions.Count == 1 ? $"{piece.Item.GetHashCode()} {versions[0]}" : $"{piece.Item.GetHashCode()} {piece.Key} {material}";
        }).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The folders the game can look in for the materials of a model. Every color of an item can have its own,
    /// and many hairstyles use the folder of another race. Tails and ears only have one.
    /// </summary>
    /// <param name="own">The materials the model has already.</param>
    private static List<string> MaterialFolders(string target, IEnumerable<string> own, IReadOnlyDictionary<string, byte[]> into, Func<string, string, byte[]?> read)
    {
        var id = IdOf(target);
        if (id is ['h', ..])
        {
            var race = ModelMeshLoader.ModelRace(target);
            var races = own.Select(m => HairRaceRegex().Match(m)).Where(m => m.Success).Select(m => ushort.Parse(m.Groups[1].Value))
                .Append(race).Append((ushort)global::Penumbra.GameData.Data.MaterialHandling.GetGameGenderRace((GenderRace)race, ushort.Parse(id[1..])));
            return races.Distinct().Select(r => $"chara/human/c{r:D4}/obj/hair/{id}/material/v0001").ToList();
        }

        var found = new SortedSet<int> { 1 };
        if (id is not ['e' or 'a', ..])
            return [$"{Folder(target)}/material/v0001"];

        var folder = Folder(target) + "/material/v";
        foreach (var path in into.Keys.Where(k => k.StartsWith(folder, StringComparison.Ordinal) && k.Length > folder.Length + 4))
        {
            if (int.TryParse(path.AsSpan(folder.Length, 4), out var version))
                found.Add(version);
        }

        found.UnionWith(Entries(target, read).Select(e => (int)e.Entry[0]).Where(v => v > 0));
        return found.Select(v => $"{folder}{v:D4}").ToList();
    }

    /// <summary>Where the game itself has a material of a model. Not every item has one in the first folder.</summary>
    private static string OfGame(string gamePath, string file, Func<string, string, byte[]?> read)
    {
        var folders = MaterialFolders(gamePath, [file], new Dictionary<string, byte[]>(), read).Select(f => $"{f}/{file}".ToLowerInvariant()).ToList();
        return folders.FirstOrDefault(f => read(f, f) is { Length: > 0 }) ?? folders[0];
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"mt_c(\d{4})h\d{4}", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex HairRaceRegex();

    /// <summary>What the game knows about every color of an item: six bytes for each, from its .imc file.</summary>
    public static List<(int Variant, byte[] Entry)> Entries(string gamePath, Func<string, string, byte[]?> read)
    {
        var found = new List<(int, byte[])>();
        if (ModModels.TargetOf(ModModels.KeyOf(gamePath)) is not { } item || IdOf(gamePath) is not { } id)
            return found;

        var slot = Array.IndexOf(id[0] == 'a' ? ["Ears", "Neck", "Wrists", "RFinger", "LFinger"] : new[] { "Head", "Body", "Hands", "Legs", "Feet" }, item.Slot);
        var path = $"chara/{(id[0] == 'a' ? "accessory" : "equipment")}/{id}/{id}.imc";
        if (slot < 0 || read(path, path) is not { Length: >= 4 } imc)
            return found;

        for (var variant = 0; variant <= BitConverter.ToUInt16(imc, 0); variant++)
        {
            var at = 4 + (variant * 5 + slot) * 6;
            if (at + 6 > imc.Length)
                break;

            found.Add((variant, imc[at..(at + 6)]));
        }

        return found;
    }

    /// <summary>
    /// What the mod told the game about the item of a piece, such as "hides the hair", so the new mod does the same.
    /// </summary>
    /// <param name="target">Where the piece goes in the new mod.</param>
    /// <param name="changes">The changes of the options that were picked, the most important first.</param>
    public static List<JObject> Carry(string gamePath, string target, IEnumerable<JObject> changes)
    {
        var found = new List<JObject>();
        // For hair: how it swings, and which parts are on.
        if (IdOf(gamePath) is ['h', ..] hair && hair == IdOf(target))
        {
            var number = int.Parse(hair[1..]).ToString();
            return changes.Where(c => c["Manipulation"] is JObject what && (string?)what["Slot"] == "Hair"
                && ((string?)c["Type"] == "Est" && (string?)what["SetId"] == number || (string?)c["Type"] is "Atr" or "Shp" && (what["Id"] == null || (string?)what["Id"] == number))).ToList();
        }

        if (ModModels.TargetOf(ModModels.KeyOf(gamePath)) is not { } from || ModModels.TargetOf(ModModels.KeyOf(target)) is not { } to || !SameSlot(gamePath, target))
            return found;

        var moved = from.Id != to.Id;
        var accessory = IdOf(gamePath) is ['a', ..];
        foreach (var change in changes)
        {
            if (change["Manipulation"] is not JObject what)
                continue;

            static int Number(JToken? token)
                => token != null && int.TryParse((string?)token, out var number) ? number : -1;
            var type = (string?)change["Type"];
            var sameSlot = (string?)what["Slot"] == from.Slot;
            var switchSlot = ModModels.IsGlasses(ModModels.KeyOf(gamePath)) ? "Glasses" : from.Slot;
            var ours = type switch
            {
                // For another item these are made new, see Versions and Races.
                "Imc" => !moved && (string?)what["ObjectType"] == (accessory ? "Accessory" : "Equipment") && Number(what["PrimaryId"]) == from.Id && (string?)what["EquipSlot"] == from.Slot,
                "Eqdp" => !moved && sameSlot && Number(what["SetId"]) == from.Id,
                "Eqp" or "Est" => sameSlot && Number(what["SetId"]) == from.Id,
                "Gmp" => from.Slot == "Head" && !accessory && Number(what["SetId"]) == from.Id,
                "Atr" or "Shp" => ((string?)what["Slot"] == switchSlot || (string?)what["Slot"] is null or "" or "Unknown") && (what["Id"] == null || Number(what["Id"]) == from.Id),
                _ => false,
            };
            if (!ours)
                continue;

            var copy = (JObject)change.DeepClone();
            var inside = (JObject)copy["Manipulation"]!;
            if (type is "Atr" or "Shp")
                (inside["Slot"], inside["Id"]) = (ModModels.IsGlasses(ModModels.KeyOf(target)) ? "Glasses" : to.Slot, to.Id);
            else if (type != "Imc")
                inside["SetId"] = to.Id;
            found.Add(copy);
        }

        return found;
    }

    /// <summary>Tells the game which race the model on this item is made for. Without it the game could look for the model of another race.</summary>
    public static List<JObject> Races(string target, ushort character)
    {
        var found = new List<JObject>();
        var made = (GenderRace)ModelMeshLoader.ModelRace(target);
        if (ModModels.TargetOf(ModModels.KeyOf(target)) is not { } item || made == 0)
            return found;

        var both = item.Slot switch { "Head" or "Ears" => 3, "Body" or "Neck" => 12, "Hands" or "Wrists" => 48, "Legs" or "RFinger" => 192, _ => 768 };
        var races = character == 0 ? [] : ((GenderRace)character).Dependencies().TakeWhile(r => r != made).ToList();
        // Not one of the races this character takes its models from: then only say it is there.
        if (character != 0 && !((GenderRace)character).Dependencies().Contains(made))
            races.Clear();
        foreach (var race in races.Append(made))
        {
            var (gender, model) = race.Split();
            found.Add(new JObject
            {
                ["Type"] = "Eqdp",
                ["Manipulation"] = new JObject { ["Gender"] = gender.ToString(), ["Race"] = model.ToString(), ["SetId"] = item.Id, ["Slot"] = item.Slot, ["Entry"] = race == made ? both : 0 },
            });
        }

        return found;
    }

    /// <summary>Only the first of changes that are about the same thing.</summary>
    private static IEnumerable<JObject> Once(IEnumerable<JObject> changes)
        => changes.DistinctBy(c =>
        {
            var copy = (JObject)c.DeepClone();
            (copy["Manipulation"] as JObject)?.Remove("Entry");
            return copy.ToString();
        });

    /// <summary>
    /// For clothes and jewelry: what the game needs to know about the item it was moved onto, for every version of it.
    /// All versions use the material that was put in v0001, and show the parts this piece shows.
    /// </summary>
    /// <param name="gamePath">Where the model went.</param>
    /// <param name="parts">The parts the piece shows, one bit for each. Null for all.</param>
    /// <param name="keepMaterials">Every color keeps its own material: for a piece that stays on its own item.</param>
    /// <returns>Nothing for tails and ears, which have no versions.</returns>
    public static List<JObject> Versions(string gamePath, ushort? parts, Func<string, string, byte[]?> read, bool keepMaterials = false)
    {
        if (ModModels.TargetOf(ModModels.KeyOf(gamePath)) is not { } item)
            return [];

        return Entries(gamePath, read).Select(e =>
        {
            var sound = BitConverter.ToUInt16(e.Entry, 2);
            return new JObject
            {
                ["Type"] = "Imc",
                ["Manipulation"] = new JObject
                {
                    ["ObjectType"] = IdOf(gamePath) is ['a', ..] ? "Accessory" : "Equipment",
                    ["PrimaryId"] = item.Id,
                    ["Variant"] = e.Variant,
                    ["EquipSlot"] = item.Slot,
                    ["Entry"] = new JObject
                    {
                        ["MaterialId"] = keepMaterials ? e.Entry[0] : 1,
                        ["DecalId"] = e.Entry[1],
                        ["VfxId"] = keepMaterials ? e.Entry[4] : 0,
                        ["MaterialAnimationId"] = keepMaterials ? e.Entry[5] : 0,
                        ["AttributeMask"] = parts ?? 1023,
                        ["SoundId"] = sound >> 10,
                    },
                },
            };
        }).ToList();
    }

    private static string Folder(string gamePath)
        => gamePath[..Math.Max(0, gamePath.IndexOf("/model/", StringComparison.OrdinalIgnoreCase))];

    [System.Text.RegularExpressions.GeneratedRegex(@"^chara/(?:equipment/(?<id>e\d{4})|accessory/(?<id>a\d{4})|human/c\d{4}/obj/(?:tail/(?<id>t\d{4})|zear/(?<id>z\d{4})|hair/(?<id>h\d{4})))/model/", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex IdRegex();

    // The skin of the body, which a model of clothes can bring along. It is found by its own name, wherever the model is.
    [System.Text.RegularExpressions.GeneratedRegex(@"mt_c\d{4}b\d{4}", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SkinRegex();

    /// <summary>A folder name for the new mod that is not taken yet.</summary>
    public static string FreeFolder(string modRoot, string name)
    {
        var clean = new string(name.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        var folder = Prefix + (clean.Length > 0 ? clean : "My stitch");
        for (var n = 2; Directory.Exists(Path.Combine(modRoot, folder)); n++)
            folder = $"{Prefix}{(clean.Length > 0 ? clean : "My stitch")} {n}";
        return folder;
    }

    /// <summary>Writes the new mod into its own folder in the folder of Penumbra. It still has to be added to Penumbra.</summary>
    /// <param name="files">Every file of the mod by its game path.</param>
    /// <param name="from">The names of the mods its pieces came from, for its description.</param>
    /// <param name="versions">From <see cref="Versions"/>, for the items pieces were moved onto.</param>
    public static void Write(string modRoot, string folder, string name, IReadOnlyDictionary<string, byte[]> files, IEnumerable<string> from, IEnumerable<JObject>? versions = null)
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
            var redirections = new JObject();
            foreach (var (gamePath, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                var relative = Path.Combine(gamePath.Split('/'));
                var target = Path.Combine(temporary, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
                redirections[gamePath] = relative;
            }

            var meta = new JObject
            {
                ["FileVersion"] = 3,
                ["Name"] = name.Trim().Length > 0 ? name.Trim() : "My stitch",
                ["Author"] = "NeuroStitch",
                ["Description"] = "Made with Neuro Stitch, from: " + string.Join(", ", from.Distinct()),
                ["Version"] = "1.0",
                ["Website"] = string.Empty,
                ["ModTags"] = new JArray("NeuroStitch"),
            };
            var main = new JObject
            {
                ["Name"] = string.Empty,
                ["Priority"] = 0,
                ["Files"] = redirections,
                ["FileSwaps"] = new JObject(),
                ["Manipulations"] = new JArray(Once(versions ?? [])),
            };
            File.WriteAllText(Path.Combine(temporary, "meta.json"), meta.ToString(), Encoding.UTF8);
            File.WriteAllText(Path.Combine(temporary, "default_mod.json"), main.ToString(), Encoding.UTF8);
            Directory.Move(temporary, root);
        }
        catch
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, true);
            throw;
        }
    }
}
