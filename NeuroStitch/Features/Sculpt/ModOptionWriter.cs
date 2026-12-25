using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeuroStitch.Features.Sculpt;

/// <summary>
/// Adds changed models to a Penumbra mod as a new option. The files of the mod stay as they are: the models go into a folder of their own,
/// and the list of options is copied to a safe place before anything is added to it.
/// </summary>
public static class ModOptionWriter
{
    public const string Folder = "neuro_fit";
    public const string GroupName = "Neuro fit";

    // With a dot, which the folder of a fit never has.
    private const string Originals = "original.off";
    public const string Off = "Off";

    /// <summary>The group with the ticks that hide parts.</summary>
    public const string SwitchGroup = "Neuro show and hide";
    private const int MaxSwitches = 32;

    public static bool IsOwnGroup(string name)
        => name is GroupName or SwitchGroup;

    /// <param name="mod">The folder of the mod.</param>
    /// <param name="option">The name of the option. If it exists already, its models are replaced.</param>
    /// <param name="models">The changed model for every game path.</param>
    /// <param name="backups">Where to keep the old list of options.</param>
    /// <param name="original">Game paths that have no changes any more. If the option has a model for them from an earlier save, it goes.</param>
    public static void Add(string mod, string option, IReadOnlyDictionary<string, byte[]> models, string backups, IReadOnlyCollection<string>? original = null)
    {
        if (option.Equals(Off, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("This name is taken.", nameof(option));

        Changing(mod, backups, () => AddModels(mod, option, models, original ?? [], backups));
    }

    /// <summary>Runs a change to the options of a mod. When it goes wrong halfway, the toggles that were in the mod keep working.</summary>
    private static void Changing(string mod, string backups, Action change)
    {
        try
        {
            Listen(mod, backups, restore: true);
            change();
        }
        catch (Exception)
        {
            try
            {
                Listen(mod, backups);
            }
            catch (Exception)
            {
                // What went wrong first is what has to be told.
            }

            throw;
        }
    }

    /// <summary>Writes the models into the mod and adds the option, or replaces one with the same name. First the files, then the list, so a list never points to files that are not there.</summary>
    private static void AddModels(string mod, string option, IReadOnlyDictionary<string, byte[]> models, IReadOnlyCollection<string> original, string backups)
    {
        var (meta, together, groupFiles, groups) = Open(mod);
        var metaFile = Path.Combine(mod, "meta.json");
        var (file, group) = groups.FirstOrDefault(g => (string?)g.Group["Name"] == GroupName);
        var first = group == null;
        if (group == null)
        {
            group = new JObject
            {
                ["Version"] = 0,
                ["Name"] = GroupName,
                ["Description"] = "Changed with Neuro Stitch.",
                ["Type"] = "Single",
                ["DefaultSettings"] = 0,
                ["Options"] = new JArray(NewOption(Off, together))
            };
            if (together)
            {
                group.Remove("Version");
                group["Id"] = Guid.NewGuid().ToString();
                if (meta["Groups"] is not JArray list)
                    meta["Groups"] = list = new JArray();
                list.Add(group);
                file = metaFile;
            }
            else
            {
                var number = groupFiles.Select(f => Path.GetFileName(f).Split('_')).Select(p => p.Length > 1 && int.TryParse(p[1], out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
                file = Path.Combine(mod, $"group_{number:D3}_{GroupName.ToLowerInvariant()}.json");
            }
        }

        // It has to win from the options the mod came with.
        var others = groups.Where(g => g.Group != group).Select(g => g.Group["Priority"] is { Type: JTokenType.Integer } p ? (int)p : 0).DefaultIfEmpty(0).Max();
        if (first || (int?)group["Priority"] is not { } own || own <= others)
            group["Priority"] = others + 1;

        if (group["Options"] is not JArray options)
            group["Options"] = options = new JArray(NewOption(Off, together));
        var entry = options.OfType<JObject>().FirstOrDefault(o => (string?)o["Name"] == option);
        if (entry == null)
            options.Add(entry = NewOption(option, together));
        if (entry["Files"] is not JObject files)
            entry["Files"] = files = new JObject();

        // Models first: if something goes wrong here, the mod does not know about them yet.
        var place = Path.Combine(Folder, SafeName(option));
        Directory.CreateDirectory(Path.Combine(mod, place));
        var replaced = new List<string>();
        foreach (var (gamePath, bytes) in models)
        {
            // Named after what is in it too: the game keeps files it knows by name, so a new shape needs a new name.
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..8];
            var relative = Path.Combine(place, $"{Path.GetFileNameWithoutExtension(gamePath)}_{hash}.mdl");
            var target = Path.Combine(mod, relative);
            File.WriteAllBytes(target + ".tmp", bytes);
            File.Move(target + ".tmp", target, true);
            if ((string?)files[gamePath] is { } old)
                replaced.Add(old);
            files[gamePath] = relative.Replace('/', '\\');
        }

        // A piece that was put back to how the mod had it may not keep what was saved for it before.
        foreach (var gamePath in original.Where(p => !models.ContainsKey(p)))
        {
            if ((string?)files[gamePath] is { } old)
                replaced.Add(old);
            files.Remove(gamePath);
        }

        Backup(mod, file, backups);
        Write(file, together ? meta : group);
        DeleteUnused(mod, replaced, group, backups);
    }

    /// <summary>The fits this plugin saved in a mod, by name. Empty if there are none, or the mod can not be read.</summary>
    public static List<string> FitOptions(string mod)
    {
        // Every fit brings its models into this folder, so without it there is nothing to look for.
        if (!Directory.Exists(Path.Combine(mod, Folder)))
            return [];

        try
        {
            var (_, _, _, groups) = Open(mod);
            return groups.FirstOrDefault(g => (string?)g.Group["Name"] == GroupName).Group?["Options"] is JArray options
                ? options.OfType<JObject>().Select(o => (string?)o["Name"]).OfType<string>().Where(n => n != Off).ToList()
                : [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Takes an option made by <see cref="Add"/> out of the mod again, with its models. The last one takes the whole group along.</summary>
    /// <returns>False if the mod does not have it.</returns>
    public static bool Remove(string mod, string option, string backups)
    {
        if (option == Off)
            return false;

        var removed = false;
        Changing(mod, backups, () => removed = RemoveModels(mod, option, backups));
        return removed;
    }

    /// <summary>Takes an option out of the mod, and deletes its models if nothing else uses them. False if it was not there.</summary>
    private static bool RemoveModels(string mod, string option, string backups)
    {
        var (meta, together, _, groups) = Open(mod);
        var (file, group) = groups.FirstOrDefault(g => (string?)g.Group["Name"] == GroupName);
        if (group?["Options"] is not JArray options || options.OfType<JObject>().FirstOrDefault(o => (string?)o["Name"] == option) is not { } entry)
            return false;

        var models = (entry["Files"] as JObject)?.Properties().Select(p => (string?)p.Value).OfType<string>().ToList() ?? [];
        Backup(mod, file, backups);
        entry.Remove();
        group["DefaultSettings"] = 0;
        if (options.OfType<JObject>().Any(o => (string?)o["Name"] != Off))
        {
            Write(file, together ? meta : group);
        }
        else if (together)
        {
            group.Remove();
            Write(file, meta);
        }
        else
        {
            File.Delete(file);
        }

        // The mod does not know about them anymore, so now they can go.
        DeleteUnused(mod, models, group, backups);
        return true;
    }

    /// <summary>Adds ticks that hide parts of the models made by <see cref="Add"/>. Those that are there already keep their place.</summary>
    /// <param name="dropped">Attributes that should have no tick anymore.</param>
    /// <returns>The names of those that did not fit, as Penumbra has room for 32 in one mod.</returns>
    public static List<string> AddSwitches(string mod, IReadOnlyList<PartSwitch> switches, IReadOnlySet<string> dropped, string backups)
    {
        var left = new List<string>();
        if (switches.Count == 0 && dropped.Count == 0)
            return left;

        var (meta, together, groupFiles, groups) = Open(mod);
        var (file, group) = groups.FirstOrDefault(g => (string?)g.Group["Name"] == SwitchGroup);
        if (group == null && switches.Count == 0)
            return left;

        if (group == null)
        {
            group = new JObject
            {
                ["Version"] = 0,
                ["Name"] = SwitchGroup,
                ["Description"] = string.Empty,
                ["Priority"] = 0,
                ["Type"] = "Multi",
                ["DefaultSettings"] = 0,
                ["Options"] = new JArray()
            };
            if (together)
            {
                group.Remove("Version");
                group["Id"] = Guid.NewGuid().ToString();
                if (meta["Groups"] is not JArray list)
                    meta["Groups"] = list = new JArray();
                list.Add(group);
                file = Path.Combine(mod, "meta.json");
            }
            else
            {
                var number = groupFiles.Select(f => Path.GetFileName(f).Split('_')).Select(p => p.Length > 1 && int.TryParse(p[1], out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
                file = Path.Combine(mod, $"group_{number:D3}_{SwitchGroup.ToLowerInvariant()}.json");
            }
        }

        // Groups from before had a text here, which showed as an info icon in Penumbra.
        group["Description"] = string.Empty;
        if (group["Options"] is not JArray options)
            group["Options"] = options = new JArray();
        foreach (var old in options.OfType<JObject>().Where(o => AttributeOf(o) is { } name && dropped.Contains(name)).ToList())
            old.Remove();
        if (options.Count == 0 && switches.Count == 0)
        {
            RemoveSwitches(mod, backups);
            return left;
        }

        string Free(string wanted, JObject? self)
        {
            var name = wanted;
            for (var n = 2; options.OfType<JObject>().Any(o => o != self && (string?)o["Name"] == name); n++)
                name = $"{wanted} {n}";
            return name;
        }

        foreach (var part in switches)
        {
            if (options.OfType<JObject>().FirstOrDefault(o => AttributeOf(o) == part.Attribute) is { } there)
            {
                there["Name"] = Free(part.Name, there);
                continue;
            }

            if (options.Count >= MaxSwitches || ModModels.SwitchTargetOf(part.Key) is not { } target)
            {
                left.Add(part.Name);
                continue;
            }

            var option = NewOption(Free(part.Name, null), together);
            option["Priority"] = 0;
            var what = new JObject { ["Entry"] = false, ["Slot"] = target.Slot, ["Attribute"] = part.Attribute };
            if (target.Id is { } id)
                what["Id"] = id.ToString();
            option["Manipulations"] = new JArray(new JObject { ["Type"] = "Atr", ["Manipulation"] = what });
            options.Add(option);
        }

        Backup(mod, file, backups);
        Write(file, together ? meta : group);
        return left;
    }

    private static string? AttributeOf(JObject option)
        => (string?)(option["Manipulations"] as JArray)?.OfType<JObject>().FirstOrDefault()?["Manipulation"]?["Attribute"];

    /// <summary>The names of the ticks in the mod, by the attribute they belong to.</summary>
    public static Dictionary<string, string> SwitchNames(string mod)
    {
        var names = new Dictionary<string, string>();
        if (Open(mod).Groups.FirstOrDefault(g => (string?)g.Group["Name"] == SwitchGroup).Group?["Options"] is JArray options)
        {
            foreach (var option in options.OfType<JObject>())
                if (AttributeOf(option) is { } attribute && (string?)option["Name"] is { } name)
                    names[attribute] = name;
        }

        return names;
    }

    /// <summary>
    /// Makes the toggles work by themselves, whatever size or fit is chosen: every version of a piece with a toggle gets a copy that
    /// listens to it, and the options point to that copy. The files of the mod stay, and <see cref="NotesFile"/> remembers which one it was.
    /// Without toggles, everything points to the files of the mod again.
    /// </summary>
    /// <param name="restore">Point everything to the files of the mod for now, to change the options. Call it again without this afterwards.</param>
    public static void Listen(string mod, string backups, bool restore = false)
    {
        var folder = Path.Combine(mod, Folder, Originals);
        var (meta, together, _, groups) = Open(mod);
        var metaFile = Path.Combine(mod, "meta.json");
        var switchGroup = groups.FirstOrDefault(g => (string?)g.Group["Name"] == SwitchGroup).Group;
        if (switchGroup == null && !Directory.Exists(folder))
            return;

        // The attributes with a toggle, by the item they belong to: atrx_neuro_e6039_top_all.
        var prefix = ModelMeshLoader.SwitchAttribute(string.Empty, string.Empty).TrimEnd('_') + "_";
        var wanted = ((switchGroup?["Options"] as JArray)?.OfType<JObject>() ?? []).Select(AttributeOf).OfType<string>()
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.LastIndexOf('_') > prefix.Length)
            .GroupBy(n => n[prefix.Length..n.LastIndexOf('_')]).ToDictionary(g => g.Key, g => g.ToHashSet());

        // Everything that can point to a model, with the file it is written in.
        var places = new List<(string File, JObject Root, JObject Files)>();
        void Look(string file, JObject root, JObject? data)
        {
            if (data?["Files"] is JObject files)
                places.Add((file, root, files));
        }

        var changed = new Dictionary<string, JObject>();
        var defaultFile = Path.Combine(mod, "default_mod.json");
        if (together)
            Look(metaFile, meta, meta["DefaultData"] as JObject);
        else if (Read(defaultFile) is { } always)
            Look(defaultFile, always, always);
        foreach (var (file, group) in groups)
        {
            var root = together ? meta : group;
            foreach (var data in ((group["Options"] as JArray)?.OfType<JObject>() ?? []).Concat((group["Containers"] as JArray)?.OfType<JObject>() ?? []))
            {
                // 0.2.0.8 put the original here, which is not needed anymore.
                if ((string?)group["Name"] == GroupName && (string?)data["Name"] == Off)
                {
                    if (data["Files"] is JObject { Count: > 0 } old)
                    {
                        old.RemoveAll();
                        changed[file] = root;
                    }
                }
                else
                {
                    Look(file, root, data);
                }
            }
        }

        var notes = Notes(mod);
        var entries = places.SelectMany(p => p.Files.Properties().Where(f => ModModels.IsItem(f.Name) && f.Value.Type == JTokenType.String).Select(f =>
        {
            var now = (string)f.Value!;
            return (p.File, p.Root, Entry: f, Now: now, From: notes.TryGetValue(Same(now), out var note) && File.Exists(OnDisk(mod, note.From)) ? note.From : now, Key: ModModels.KeyOf(f.Name));
        })).ToList();

        // Copies that were made before are used again, unless the mod has a newer file.
        var made = new System.Collections.Concurrent.ConcurrentDictionary<(string From, string Key), string?>();
        var before = notes.GroupBy(n => (Same(n.Value.From), n.Value.Key)).ToDictionary(g => g.Key, g => g.First().Key);
        if (!restore && wanted.Count > 0)
        {
            Directory.CreateDirectory(folder);
            System.Threading.Tasks.Parallel.ForEach(entries.Where(e => wanted.ContainsKey(e.Key)).DistinctBy(e => (Same(e.From), e.Key)), new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 }, e =>
            {
                var source = OnDisk(mod, e.From);
                if (!ModModels.StaysInside(e.From) || !source.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase) || !File.Exists(source))
                    return;

                var id = (Same(e.From), e.Key);
                if (before.GetValueOrDefault(id) is { } there && File.Exists(OnDisk(mod, there)) && File.GetLastWriteTimeUtc(OnDisk(mod, there)) >= File.GetLastWriteTimeUtc(source))
                {
                    made[id] = there.Replace('/', '\\');
                    return;
                }

                byte[] bytes;
                List<PartSwitch> parts;
                try
                {
                    var original = File.ReadAllBytes(source);
                    // Fits that were saved with toggles listen already.
                    if (new Penumbra.GameData.Files.MdlFile(original).Attributes.Any(wanted[e.Key].Contains))
                        return;

                    (bytes, parts) = ModelMeshLoader.AddSwitches(original, e.Entry.Name);
                }
                catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException))
                {
                    // A model that can not be read stays as it is.
                    return;
                }

                if (!parts.Any(p => wanted[e.Key].Contains(p.Attribute)))
                    return;

                // Named after where it came from too, so two sizes with the same shape do not share a file.
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([.. System.Security.Cryptography.SHA256.HashData(bytes), .. System.Text.Encoding.UTF8.GetBytes(Same(e.From))]))[..12];
                var relative = Path.Combine(Folder, Originals, $"{Path.GetFileNameWithoutExtension(e.Entry.Name)}_{hash}.mdl".ToLowerInvariant());
                var target = Path.Combine(mod, relative);
                File.WriteAllBytes(target + ".tmp", bytes);
                File.Move(target + ".tmp", target, true);
                made[id] = relative.Replace('/', '\\');
            });
        }

        foreach (var e in entries)
        {
            var copy = made.GetValueOrDefault((Same(e.From), e.Key));
            var value = copy ?? e.From;
            if (copy != null)
                notes[Same(copy)] = (e.From, e.Key);
            if (value == e.Now)
                continue;

            e.Entry.Value = value;
            changed[e.File] = e.Root;
        }

        // The notes are complete before anything points to a copy.
        if (notes.Count > 0)
            WriteNotes(mod, notes);
        foreach (var (file, root) in changed)
        {
            Backup(mod, file, backups);
            Write(file, root);
        }

        if (!restore)
            TidyCopies(mod, notes, places.SelectMany(p => p.Files.Properties()).Select(p => Same((string?)p.Value ?? string.Empty)).ToHashSet(), backups);
    }

    /// <summary>Which file of the mod every listening copy was made from.</summary>
    private const string NotesFile = "made_from.json";

    /// <summary>The same, from the folder of the mod.</summary>
    public static readonly string NotesPath = Path.Combine(Folder, Originals, NotesFile);

    private static string Same(string file)
        => file.Replace('\\', '/').ToLowerInvariant();

    /// <summary>Where a file of the mod is. Mods do not always write the capitals the way the file has them.</summary>
    private static string OnDisk(string mod, string relative)
        => Path.Combine(mod, relative.Replace('\\', '/')) is var path && SculptLive.AnyCase(path) is { } file ? file : path;

    /// <summary>The list of which model was made from which, for the copies of originals. Empty if it can not be read.</summary>
    private static Dictionary<string, (string From, string Key)> Notes(string mod)
    {
        try
        {
            return Read(Path.Combine(mod, Folder, Originals, NotesFile))?.Properties().Where(p => p.Value is JObject)
                .Select(p => (p.Name, From: (string?)p.Value["From"], Key: (string?)p.Value["Key"])).Where(p => p.From != null && p.Key != null && ModModels.StaysInside(p.From))
                .ToDictionary(p => Same(p.Name), p => (p.From!, p.Key!)) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void WriteNotes(string mod, Dictionary<string, (string From, string Key)> notes)
        => Write(Path.Combine(mod, Folder, Originals, NotesFile), new JObject(notes.OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => new JProperty(n.Key, new JObject { ["From"] = n.Value.From, ["Key"] = n.Value.Key }))));

    /// <summary>Deletes listening copies that nothing points to anymore. Never touches anything outside of their own folder.</summary>
    private static void TidyCopies(string mod, Dictionary<string, (string From, string Key)> notes, HashSet<string> used, string backups)
    {
        var folder = Path.Combine(mod, Folder, Originals);
        if (!Directory.Exists(folder))
            return;

        try
        {
            foreach (var file in Directory.GetFiles(folder, "*.mdl").Where(f => !used.Contains(Same($"{Folder}/{Originals}/{Path.GetFileName(f)}"))))
                ModHistory.Retire(mod, file, backups);
            var left = notes.Where(n => used.Contains(n.Key)).ToDictionary(n => n.Key, n => n.Value);
            if (left.Count > 0)
            {
                if (left.Count != notes.Count)
                    WriteNotes(mod, left);
                return;
            }

            File.Delete(Path.Combine(folder, NotesFile));
            foreach (var empty in new[] { folder, Path.Combine(mod, Folder) })
                if (Directory.Exists(empty) && !Directory.EnumerateFileSystemEntries(empty).Any())
                    Directory.Delete(empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A copy that is left behind is not used by anything.
        }
    }

    /// <summary>For every listening copy in a mod, the file of the mod it was made from. Both relative, with forward slashes; the copy in lower case.</summary>
    public static Dictionary<string, string> MadeFrom(string mod)
        => Directory.Exists(Path.Combine(mod, Folder, Originals))
            ? Notes(mod).Where(n => File.Exists(OnDisk(mod, n.Value.From))).ToDictionary(n => n.Key, n => n.Value.From.Replace('\\', '/'))
            : [];

    /// <summary>The file of the mod that a listening copy was made from, or the same file if it is no such copy.</summary>
    public static string Untouched(string file)
    {
        var path = file.Replace('\\', '/');
        var at = path.IndexOf($"/{Folder}/{Originals}/", StringComparison.OrdinalIgnoreCase);
        return at > 0 && MadeFrom(path[..at]).GetValueOrDefault(Same(path[(at + 1)..])) is { } from ? Path.Combine(path[..at], from) : file;
    }

    /// <summary>Gives a fit another name. Its place in the list stays, so Penumbra keeps wearing it.</summary>
    /// <returns>What is wrong with the name, or null if it worked.</returns>
    public static string? RenameFit(string mod, string option, string name, string backups)
    {
        name = name.Trim();
        if (name.Length == 0)
            return "Type a name first.";
        if (option == Off || name.Equals(Off, StringComparison.OrdinalIgnoreCase))
            return $"\"{Off}\" is the choice without a fit. Pick another name.";

        return Rename(mod, GroupName, o => (string?)o["Name"] == option, name, backups);
    }

    /// <summary>Gives a tick another name.</summary>
    /// <returns>What is wrong with the name, or null if it worked.</returns>
    public static string? RenameSwitch(string mod, string attribute, string name, string backups)
        => name.Trim() is { Length: > 0 } wanted ? Rename(mod, SwitchGroup, o => AttributeOf(o) == attribute, wanted, backups) : "Type a name first.";

    /// <summary>Gives an option another name. Returns what went wrong, or null.</summary>
    private static string? Rename(string mod, string groupName, Func<JObject, bool> which, string name, string backups)
    {
        var (meta, together, _, groups) = Open(mod);
        var (file, group) = groups.FirstOrDefault(g => (string?)g.Group["Name"] == groupName);
        var options = (group?["Options"] as JArray)?.OfType<JObject>().ToList() ?? [];
        if (options.FirstOrDefault(which) is not { } entry)
            return "That is not in the mod anymore.";
        if (options.Any(o => o != entry && name.Equals((string?)o["Name"], StringComparison.OrdinalIgnoreCase)))
            return $"There already is a \"{name}\" in this mod. Pick another name.";

        Backup(mod, file, backups);
        entry["Name"] = name;
        Write(file, together ? meta : group!);
        return null;
    }

    /// <summary>Takes the ticks out of the mod again. The parts are then always shown.</summary>
    /// <param name="keep">Attributes of which the tick stays.</param>
    public static bool RemoveSwitches(string mod, string backups, IReadOnlySet<string>? keep = null)
    {
        var (meta, together, _, groups) = Open(mod);
        var (file, group) = groups.FirstOrDefault(g => (string?)g.Group["Name"] == SwitchGroup);
        if (group == null)
            return false;

        Backup(mod, file, backups);
        if (keep != null && group["Options"] is JArray options && options.OfType<JObject>().Any(o => AttributeOf(o) is { } name && keep.Contains(name)))
        {
            foreach (var old in options.OfType<JObject>().Where(o => AttributeOf(o) is not { } name || !keep.Contains(name)).ToList())
                old.Remove();
            Write(file, together ? meta : group);
        }
        else if (together)
        {
            group.Remove();
            Write(file, meta);
        }
        else
        {
            File.Delete(file);
        }

        return true;
    }

    /// <summary>Reads the lists of a mod, of the new kind (all in meta.json) or the old kind (a file for each group).</summary>
    private static (JObject Meta, bool Together, string[] GroupFiles, List<(string File, JObject Group)> Groups) Open(string mod)
    {
        var metaFile = Path.Combine(mod, "meta.json");
        var meta = Read(metaFile) ?? throw new InvalidDataException("This mod has no meta.json.");

        // Newer mods keep all options in one file, older ones have a file for every group.
        var together = meta["Groups"] is JArray || (int?)meta["FileVersion"] >= 4;
        var groupFiles = together ? [] : Directory.GetFiles(mod, "group_*.json");
        var groups = together
            ? (meta["Groups"] as JArray)?.OfType<JObject>().Select(g => (File: metaFile, Group: g)).ToList() ?? []
            : groupFiles.Select(f => (File: f, Group: ReadGroup(f))).Where(g => g.Group != null).Select(g => (g.File, Group: g.Group!)).ToList();
        return (meta, together, groupFiles, groups);
    }

    /// <summary>Deletes models made by this class that no option uses anymore. Never touches anything outside of its own folder.</summary>
    private static void DeleteUnused(string mod, List<string> files, JObject group, string backups)
    {
        var used = (group["Options"] as JArray)?.OfType<JObject>().SelectMany(o => (o["Files"] as JObject)?.Properties() ?? [])
            .Select(p => Same((string?)p.Value ?? string.Empty)).ToHashSet() ?? [];
        var own = Path.GetFullPath(Path.Combine(mod, Folder)) + Path.DirectorySeparatorChar;
        foreach (var file in files.Where(f => !used.Contains(Same(f))))
        {
            var full = Path.GetFullPath(Path.Combine(mod, file.Replace('\\', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(own, StringComparison.OrdinalIgnoreCase) || !full.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                ModHistory.Retire(mod, full, backups);
                for (var folder = Path.GetDirectoryName(full)!; folder.Length >= own.Length - 1 && !Directory.EnumerateFileSystemEntries(folder).Any(); folder = Path.GetDirectoryName(folder)!)
                    Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A model that is left behind is not used by anything.
            }
        }
    }

    /// <summary>Copies a list before it is changed. Of all copies of one save the first is kept, as that is how it really was.</summary>
    private static void Backup(string mod, string file, string backups)
    {
        if (File.Exists(file))
        {
            var safe = Path.Combine(backups, SafeName(Path.GetFileName(mod)), DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss"));
            Directory.CreateDirectory(safe);

            // The oldest one is the one to keep.
            if (Path.Combine(safe, Path.GetFileName(file)) is var copy && !File.Exists(copy))
                File.Copy(file, copy);
        }
    }

    private static void Write(string file, JObject data)
    {
        File.WriteAllText(file + ".tmp", data.ToString(Formatting.Indented));
        File.Move(file + ".tmp", file, true);
    }

    /// <summary>Whether a file was made by this class, so it already has the fit in it.</summary>
    public static bool IsOurs(string file)
        => file.Replace('\\', '/').Contains($"/{Folder}/", StringComparison.OrdinalIgnoreCase);

    private static JObject NewOption(string name, bool together)
    {
        var option = new JObject { ["Name"] = name, ["Description"] = string.Empty, ["Files"] = new JObject(), ["FileSwaps"] = new JObject(), ["Manipulations"] = new JArray() };
        if (together)
            option["Id"] = Guid.NewGuid().ToString();
        return option;
    }

    public static string SafeName(string name)
    {
        var kept = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_').Take(40).ToArray()).Trim();
        if (kept == name)
            return kept;

        // Names that only differ in signs that can not be kept still need a folder of their own.
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..8];
        return $"{(kept.Length == 0 ? "fit" : kept)}_{hash}";
    }

    /// <summary>A group in a file of its own. One that is empty or broken is left alone, as Penumbra does.</summary>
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

    // Dates stay the text they are, instead of being read and written back in another form.
    private static JObject? Read(string file)
    {
        if (!File.Exists(file))
            return null;

        using var reader = new JsonTextReader(new StringReader(File.ReadAllText(file))) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }
}
