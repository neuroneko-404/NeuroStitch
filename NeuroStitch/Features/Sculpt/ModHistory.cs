using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeuroStitch.Features.Sculpt;

/// <summary>
/// Remembers how a mod was before every save, so a save can be taken back. The lists of options are copied, and models that a save
/// makes useless are kept here instead of deleted. Everything is outside of the mod.
/// </summary>
public static class ModHistory
{
    private const string Folder = "history";
    private const string Models = "models";
    private const string Info = "undo.json";
    private const string NotesCopy = "made_from.copy";

    /// <summary>How many saves of one mod can be taken back.</summary>
    public const int Most = 10;

    /// <param name="Place">The folder with the copies.</param>
    /// <param name="Mod">The folder name of the mod.</param>
    /// <param name="What">What was done, said simply.</param>
    /// <param name="On">The fit that was on before it.</param>
    /// <param name="Ticked">The toggles that were ticked before it.</param>
    /// <param name="After">How the mod was right after it, to notice changes made elsewhere.</param>
    public sealed record Entry(string Place, string Mod, string Name, string What, DateTime Time, string On, HashSet<string> Ticked, string After);

    private static string HomeOf(string mod, string backups)
        => Path.Combine(backups, ModOptionWriter.SafeName(Path.GetFileName(Path.TrimEndingDirectorySeparator(mod))), Folder);

    private static string Notes(string mod)
        => Path.Combine(mod, ModOptionWriter.NotesPath);

    private static List<string> Lists(string mod)
        => Directory.EnumerateFiles(mod, "*.json").Where(f => IsList(Path.GetFileName(f))).OrderBy(f => f, StringComparer.Ordinal).ToList();

    private static bool IsList(string name)
        => name.Equals("meta.json", StringComparison.OrdinalIgnoreCase) || name.Equals("default_mod.json", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("group_", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    /// <summary>What is in the lists of a mod now, as one short text.</summary>
    public static string StateOf(string mod)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var file in Lists(mod))
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(file)));
            hash.AppendData(File.ReadAllBytes(file));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Copies the lists of a mod before something is changed. Call <see cref="Close"/> afterwards, also when it went wrong.</summary>
    public static string Open(string mod, string name, string what, string on, IEnumerable<string> ticked, string backups)
    {
        var home = HomeOf(mod, backups);
        var time = DateTime.Now;
        var place = Path.Combine(home, time.ToString("yyyy-MM-dd_HH-mm-ss-fff"));
        for (var n = 2; Directory.Exists(place); n++)
            place = Path.Combine(home, $"{time:yyyy-MM-dd_HH-mm-ss-fff}_{n}");
        Directory.CreateDirectory(place);
        foreach (var file in Lists(mod))
            File.Copy(file, Path.Combine(place, Path.GetFileName(file)));
        if (File.Exists(Notes(mod)))
            File.Copy(Notes(mod), Path.Combine(place, NotesCopy));
        var info = new JObject
        {
            ["Mod"] = Path.GetFileName(Path.TrimEndingDirectorySeparator(mod)), ["Name"] = name, ["What"] = what, ["Time"] = time.ToString("O"), ["On"] = on,
            ["Ticked"] = new JArray(ticked), ["Before"] = StateOf(mod), ["After"] = string.Empty,
        };
        File.WriteAllText(Path.Combine(place, Info), info.ToString());
        return place;
    }

    /// <summary>Finishes what <see cref="Open"/> began. If nothing changed, there is nothing to take back either.</summary>
    public static void Close(string mod, string place, string backups)
    {
        if (Read(Path.Combine(place, Info)) is not { } info)
            return;

        var after = StateOf(mod);
        if (after == (string?)info["Before"])
        {
            Directory.Delete(place, true);
            return;
        }

        info["After"] = after;
        File.WriteAllText(Path.Combine(place, Info), info.ToString());
        Tidy(HomeOf(mod, backups));
    }

    /// <summary>Everything that can be taken back, the newest first.</summary>
    public static List<Entry> All(string backups)
    {
        var found = new List<Entry>();
        if (!Directory.Exists(backups))
            return found;

        foreach (var home in Directory.EnumerateDirectories(backups).Select(d => Path.Combine(d, Folder)).Where(Directory.Exists))
            found.AddRange(Entries(home));
        return found.OrderByDescending(e => e.Time).ToList();
    }

    private static List<Entry> Entries(string home)
        => Directory.EnumerateDirectories(home).Where(d => Path.GetFileName(d) != Models).Select(ReadEntry).OfType<Entry>().OrderByDescending(e => e.Time).ToList();

    /// <summary>Reads one save of the list. Null if its folder is not complete.</summary>
    private static Entry? ReadEntry(string place)
    {
        try
        {
            if (Read(Path.Combine(place, Info)) is not { } info || (string?)info["Mod"] is not { Length: > 0 } mod
                || !DateTime.TryParse((string?)info["Time"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var time))
                return null;

            return new Entry(place, mod, (string?)info["Name"] ?? mod, (string?)info["What"] ?? string.Empty, time, (string?)info["On"] ?? ModOptionWriter.Off,
                (info["Ticked"] as JArray)?.Values<string>().OfType<string>().ToHashSet() ?? [], (string?)info["After"] ?? string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Puts the lists of a mod back to how they were before a save, with the models they need.</summary>
    /// <returns>What is wrong, or null if it worked. Then nothing was changed.</returns>
    public static string? Undo(string mod, Entry entry, string backups)
    {
        if (!Directory.Exists(mod))
            return "This mod is not in Penumbra anymore.";

        var lists = Lists(entry.Place);
        if (lists.All(f => !Path.GetFileName(f).Equals("meta.json", StringComparison.OrdinalIgnoreCase)))
            return "The copy of this save is not complete, so it can not be put back.";

        // All models first, so the mod never points to something that is not there.
        var models = Path.Combine(HomeOf(mod, backups), Models);
        var needed = Used(entry.Place);
        foreach (var file in needed.Values)
        {
            var target = OnDisk(mod, file);
            if (SculptLive.AnyCase(target) != null)
                continue;

            var kept = Path.Combine(models, KeyOf(file));
            if (!File.Exists(kept))
                return $"The model {Path.GetFileName(target)} of this save is gone, so it can not be put back.";

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(kept, target + ".tmp", true);
            File.Move(target + ".tmp", target, true);
        }

        var notes = Path.Combine(entry.Place, NotesCopy);
        if (File.Exists(notes))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Notes(mod))!);
            Replace(notes, Notes(mod));
        }

        var back = lists.Select(f => Path.GetFileName(f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in lists)
            Replace(file, Path.Combine(mod, Path.GetFileName(file)));
        foreach (var file in Lists(mod).Where(f => !back.Contains(Path.GetFileName(f))))
            File.Delete(file);
        if (!File.Exists(notes) && File.Exists(Notes(mod)))
            File.Delete(Notes(mod));

        var own = Path.Combine(mod, ModOptionWriter.Folder);
        if (Directory.Exists(own))
        {
            foreach (var file in Directory.EnumerateFiles(own, "*.mdl", SearchOption.AllDirectories).ToList())
            {
                if (!needed.ContainsKey(KeyOf(Path.GetRelativePath(mod, file))))
                    Retire(mod, file, backups);
            }

            foreach (var folder in Directory.EnumerateDirectories(own, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(own).ToList())
            {
                if (!Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
        }

        return null;
    }

    private static void Replace(string from, string to)
    {
        File.Copy(from, to + ".tmp", true);
        File.Move(to + ".tmp", to, true);
    }

    /// <summary>Takes a model of ours that nothing uses anymore out of a mod, and keeps it for when a save is taken back.</summary>
    public static void Retire(string mod, string file, string backups)
    {
        var kept = Path.Combine(HomeOf(mod, backups), Models, KeyOf(Path.GetRelativePath(mod, file)));
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        File.Move(file, kept, true);
    }

    private static string KeyOf(string relative)
        => relative.Replace('\\', '/').ToLowerInvariant().Replace('/', Path.DirectorySeparatorChar);

    private static string OnDisk(string mod, string relative)
        => Path.Combine(mod, relative.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar));

    /// <summary>The models of ours that lists point to, by their name in small letters.</summary>
    private static Dictionary<string, string> Used(string lists)
    {
        var used = new Dictionary<string, string>();
        foreach (var file in Lists(lists))
        {
            JObject? list;
            try
            {
                list = Read(file);
            }
            catch (JsonException)
            {
                // A broken list of the mod itself, which Penumbra leaves out too.
                continue;
            }

            foreach (var entry in list?.Descendants().OfType<JProperty>().Where(p => p.Name == "Files").Select(p => p.Value).OfType<JObject>().SelectMany(f => f.Properties()) ?? [])
            {
                if (entry.Value.Type == JTokenType.String && (string)entry.Value! is var path && ModModels.StaysInside(path)
                    && path.Replace('\\', '/').StartsWith(ModOptionWriter.Folder + "/", StringComparison.OrdinalIgnoreCase))
                    used.TryAdd(KeyOf(path), path);
            }
        }

        // A model with toggles is a copy. The one it was made from is needed too, or the toggles can not be taken out again.
        try
        {
            foreach (var note in Read(Path.Combine(lists, NotesCopy))?.Properties().Select(p => p.Value).OfType<JObject>() ?? [])
            {
                if ((string?)note["From"] is { } from && ModModels.StaysInside(from) && from.Replace('\\', '/').StartsWith(ModOptionWriter.Folder + "/", StringComparison.OrdinalIgnoreCase))
                    used.TryAdd(KeyOf(from), from);
            }
        }
        catch (JsonException)
        {
            // Without these notes, the toggles are left as they are.
        }

        return used;
    }

    /// <summary>Only the newest saves are kept, and only the models those need.</summary>
    private static void Tidy(string home)
    {
        try
        {
            var entries = Entries(home);
            if (entries.Count <= Most)
                return;

            foreach (var old in entries.Skip(Most))
                Directory.Delete(old.Place, true);
            var models = Path.Combine(home, Models);
            if (!Directory.Exists(models))
                return;

            var used = entries.Take(Most).SelectMany(e => Used(e.Place).Keys).ToHashSet();
            foreach (var file in Directory.EnumerateFiles(models, "*", SearchOption.AllDirectories).ToList())
            {
                if (!used.Contains(Path.GetRelativePath(models, file)))
                    File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An old copy that is left behind does no harm.
        }
    }

    private static JObject? Read(string file)
    {
        if (!File.Exists(file))
            return null;

        using var reader = new JsonTextReader(new StringReader(File.ReadAllText(file))) { DateParseHandling = DateParseHandling.None };
        return JObject.Load(reader);
    }
}
