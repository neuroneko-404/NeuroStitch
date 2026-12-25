using System.Security.Cryptography;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Interop;

namespace NeuroStitch.Features.Sculpt;

/// <summary>
/// Puts a sculpt on the player's own character. It writes changed copies of the models into a folder of this plugin
/// and asks Penumbra to use those for now. The mods themselves are only ever read.
/// </summary>
public sealed class SculptLive : IDisposable
{
    private const string Tag = "NeuroStitch.TryOn";
    private const int Priority = 1001;

    private readonly IDalamudPluginInterface _pi;
    private readonly IDataManager _data;
    private readonly IObjectTable _objects;
    private readonly IFramework _framework;
    private readonly PluginConfiguration _configuration;
    private readonly ClothesStore _clothes;
    private readonly Logger _logger;

    /// <summary>For when the folder of Penumbra can not be used. Other players do not see what is in here.</summary>
    private readonly string _ownFolder;

    /// <summary>
    /// Where the changed models are, inside the folder of Penumbra: sync plugins only send files from there to other players.
    /// The end of the path tells them apart from the real models.
    /// </summary>
    private static readonly string LiveFolder = Path.Combine(OwnFolderName, "stitch_live");
    private const string OwnFolderName = "NeuroStitch";

    /// <summary>Where the Neuro Bone Editor keeps the sculpted copies of what is worn, in the folder of Penumbra. Those are not mods either.</summary>
    private const string SculptFolder = "NeuroBoneEditor";
    private readonly IDisposable _penumbraStarted;
    private readonly IDisposable _settingChanged;

    private Dictionary<string, string> _paths = new();
    private Guid _collection;
    private string _character = string.Empty;
    private bool _active;
    private int _run;
    private bool _working;
    private bool _again;
    private long _nextLook;
    private int _look;
    private long _refreshAt;
    private bool _startChecked;

    /// <summary>How often the models of the character are asked for again when they are not there yet, such as right after logging in.</summary>
    private const int MaxTries = 15;
    private int _tries;
    private bool _disposed;

    public string Status { get; private set; } = string.Empty;

    public bool IsShown
        => _active;

    /// <summary>Only remembers what it needs. Nothing is put on until it is asked for.</summary>
    public SculptLive(IDalamudPluginInterface pi, IDataManager data, IObjectTable objects, IFramework framework, PluginConfiguration configuration, ClothesStore clothes, Logger logger)
    {
        _pi = pi;
        _data = data;
        _objects = objects;
        _framework = framework;
        _configuration = configuration;
        _clothes = clothes;
        _logger = logger;
        _ownFolder = Path.Combine(pi.GetPluginConfigDirectory(), "try_on");
        Directory.CreateDirectory(_ownFolder);
        CleanFolder(_ownFolder, TimeSpan.Zero);
        TidyLiveFolder();

        _penumbraStarted = Initialized.Subscriber(pi, OnPenumbraStarted);
        _settingChanged = ModSettingChanged.Subscriber(pi, OnSettingChanged);
        _framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        _disposed = true;
        _framework.Update -= OnUpdate;
        _penumbraStarted.Dispose();
        _settingChanged.Dispose();

        // "Shown" stays remembered, so it can come back after a restart.
        if (_active)
            TakeOff(true);
    }

    /// <summary>The model files of the character, as the mods have them, so without the sculpt that may be on it.</summary>
    public sealed record Sources(List<(string Resolved, string GamePath)> Worn, List<(string Resolved, string GamePath)> Body, string Deformer,
        ushort Race, Dictionary<string, string> BoneParents, Guid Collection, string ModFolder,
        Dictionary<string, string> Files);

    /// <summary>Has to run on the main thread of the game.</summary>
    /// <param name="who">Whose models to find. The player's own if not given.</param>
    /// <param name="sculpted">Take the models with the sculpt on them, if there is one.</param>
    public Sources? FindSources(out string problem, Dalamud.Game.ClientState.Objects.Types.IGameObject? who = null, bool sculpted = false)
    {
        problem = string.Empty;
        if ((who ?? _objects.LocalPlayer) is not { } player)
        {
            problem = "Your character is not loaded yet.";
            return null;
        }

        var (valid, _, collection) = new GetCollectionForObject(_pi).Invoke(player.ObjectIndex);
        var found = new GetGameObjectResourcePaths(_pi).Invoke(player.ObjectIndex);
        if (!valid || found.Length == 0 || found[0] is not { } files)
        {
            problem = "Penumbra does not know your character yet. Try again in a moment.";
            return null;
        }

        var gamePaths = files.Values.SelectMany(p => p).Where(p => p.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (gamePaths.Count == 0)
        {
            problem = "Penumbra reported no models for your character.";
            return null;
        }

        // While the sculpt is on, Penumbra answers with the changed copies. Lift it for a moment to see the real files.
        var lift = _active && !sculpted;
        if (lift)
            new RemoveTemporaryMod(_pi).Invoke(Tag, _collection, Priority);
        try
        {
            var resolve = new ResolveGameObjectPath(_pi);
            var race = BoneSkeletonReader.RaceCode(player.Address);
            var worn = gamePaths.Select(p => (Resolved: resolve.Invoke(p, player.ObjectIndex), GamePath: p)).ToList();
            var body = ModelMeshLoader.FindBaseBody(race, p =>
            {
                var file = resolve.Invoke(p, player.ObjectIndex);
                return Path.IsPathRooted(file) ? File.Exists(file) ? file : null : _data.FileExists(file) ? file : null;
            });

            var nodes = new List<BoneNode>();
            BoneSkeletonReader.Read(player.Address, nodes);
            var parents = new Dictionary<string, string>();
            foreach (var node in nodes)
            {
                if (node.Parent >= 0)
                    parents.TryAdd(node.Name, nodes[node.Parent].Name);
            }

            return new Sources(worn, body, resolve.Invoke(ModelMeshLoader.RacialDeformerPath, player.ObjectIndex), race, parents, collection.Id, new GetModDirectory(_pi).Invoke(),
                files.SelectMany(f => f.Value.Select(p => (Path: p, File: f.Key))).GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().File, StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            if (lift)
                new AddTemporaryMod(_pi).Invoke(Tag, _collection, _paths, string.Empty, Priority);
        }
    }

    /// <summary>The folder and name of every mod in Penumbra.</summary>
    public Dictionary<string, string> Mods()
        => new GetModList(_pi).Invoke();

    /// <summary>The options that are chosen for a mod in Penumbra, or null if it was never set up there.</summary>
    public Dictionary<string, List<string>>? ChosenOptions(Guid collection, string mod, string name)
    {
        var (answer, settings) = new GetCurrentModSettings(_pi).Invoke(collection, mod, name);
        return answer == PenumbraApiEc.Success && settings is { } found ? found.Item3.ToDictionary(o => o.Key, o => o.Value.ToList()) : null;
    }

    /// <summary>All option groups of a mod as Penumbra has them, what is chosen in them now, and whether the mod is on.</summary>
    /// <param name="Groups">By name: the options, and whether only one of them can be on.</param>
    public sealed record ModSettings(List<(string Name, string[] Options, bool OnlyOne)> Groups, Dictionary<string, List<string>> Chosen, bool Enabled);

    /// <summary>Asks Penumbra for the options of a mod. Null if it does not know the mod.</summary>
    public ModSettings? SettingsOf(Sources sources, SculptItem item)
    {
        if (new GetAvailableModSettings(_pi).Invoke(item.Mod, item.Name) is not { } groups)
            return null;

        var (answer, settings) = new GetCurrentModSettings(_pi).Invoke(Collection(sources), item.Mod, item.Name);
        var chosen = answer == PenumbraApiEc.Success && settings is { } found ? found.Item3.ToDictionary(o => o.Key, o => o.Value.ToList()) : new Dictionary<string, List<string>>();
        var enabled = answer == PenumbraApiEc.Success && settings is { } on && on.Item1;
        return new ModSettings(groups.Select(g => (g.Key, g.Value.Item1, g.Value.Item2 == GroupType.Single)).ToList(), chosen, enabled);
    }

    /// <summary>Chooses options of a mod in Penumbra, for the character's collection.</summary>
    /// <returns>Empty if it worked, else what to tell the user.</returns>
    public string SetOptions(Sources sources, SculptItem item, string group, IReadOnlyList<string> options)
    {
        var answer = new TrySetModSettings(_pi).Invoke(Collection(sources), item.Mod, group, options, item.Name);
        if (answer is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
        {
            _logger.Problem($"Penumbra did not change {group} of {item.Mod}: {answer}");
            return $"Penumbra did not change it ({answer}).";
        }

        Redraw();
        return string.Empty;
    }

    /// <summary>What the character uses for a path of the game now: the file of a mod, or the path itself.</summary>
    public string Resolve(string gamePath)
        => new ResolvePlayerPath(_pi).Invoke(gamePath);

    /// <summary>The folders of the mods that change any of these paths now. The sculpt on the character does not count.</summary>
    public List<string> ModsOf(Sources sources, IEnumerable<string> gamePaths)
    {
        if (_active)
            new RemoveTemporaryMod(_pi).Invoke(Tag, _collection, Priority);
        try
        {
            return gamePaths.Select(p => ModOf(sources, Resolve(p))).OfType<string>().Distinct().ToList();
        }
        finally
        {
            if (_active)
                new AddTemporaryMod(_pi).Invoke(Tag, _collection, _paths, string.Empty, Priority);
        }
    }

    /// <summary>The folder of the mod a file belongs to. Null for files of the game.</summary>
    public static string? ModOf(Sources sources, string file)
        => Path.IsPathRooted(file) && Path.GetRelativePath(sources.ModFolder, file).Replace('\\', '/').Split('/') is { Length: > 1 } parts && parts[0] != ".." && parts[0] != OwnFolderName && parts[0] != SculptFolder && !Path.IsPathRooted(parts[0]) ? parts[0] : null;

    /// <summary>Adds a mod written into the folder of Penumbra, and turns it on, over the mods it was made from.</summary>
    /// <param name="from">The folders of the mods it was made from.</param>
    /// <returns>What to tell the user if something went wrong, or empty.</returns>
    public string AddNewMod(Sources sources, string folder, IEnumerable<string> from)
    {
        var added = new AddMod(_pi).Invoke(folder);
        if (added != PenumbraApiEc.Success)
        {
            _logger.Problem($"Penumbra did not add {folder}: {added}");
            return $"The mod was written, but Penumbra did not add it ({added}). Press Rediscover in Penumbra to find it.";
        }

        // Above the mods it came from, so its pieces are the ones shown where they change the same files.
        var collection = Collection(sources);
        var priority = 0;
        foreach (var mod in from.Where(m => m.Length > 0).Distinct())
        {
            if (new GetCurrentModSettings(_pi).Invoke(collection, mod).Item2 is { } settings)
                priority = Math.Max(priority, settings.Item2 + 1);
        }

        var enabled = new TrySetMod(_pi).Invoke(collection, folder, true);
        if (priority > 0)
            new TrySetModPriority(_pi).Invoke(collection, folder, priority);
        if (enabled is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
        {
            _logger.Problem($"Penumbra did not turn {folder} on: {enabled}");
            return $"The mod is in Penumbra, but it could not be turned on ({enabled}). Turn it on in Penumbra.";
        }

        Redraw();
        return string.Empty;
    }

    /// <summary>Turns a mod on or off in Penumbra, for the character's collection.</summary>
    public string SetEnabled(Sources sources, SculptItem item, bool enabled)
    {
        var answer = new TrySetMod(_pi).Invoke(Collection(sources), item.Mod, enabled, item.Name);
        if (answer is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
        {
            _logger.Problem($"Penumbra did not turn {item.Mod} {(enabled ? "on" : "off")}: {answer}");
            return $"Penumbra did not do it ({answer}).";
        }

        Redraw();
        return string.Empty;
    }

    /// <summary>The fits that are saved in a mod, which of them is on, and whether the mod itself is on.</summary>
    public sealed record ModFits(List<string> Options, string On, bool Enabled);

    private string Backups
        => Path.Combine(_pi.GetPluginConfigDirectory(), "mod_backups");

    private sealed class Remembered(string mod, string place, string backups, Logger logger) : IDisposable
    {
        /// <summary>Takes off what is being tried on, and stops listening to the game.</summary>
        public void Dispose()
        {
            try
            {
                ModHistory.Close(mod, place, backups);
            }
            catch (Exception ex)
            {
                // The save itself is fine, it only can not be taken back.
                logger.Warning($"Could not finish the undo copy: {ex.Message}");
            }
        }
    }

    /// <summary>Copies the lists of a mod before a save, so the save can be taken back. Finished once the save is done.</summary>
    private Remembered Remember(Sources sources, SculptItem item, string what)
    {
        var mod = Path.Combine(sources.ModFolder, item.Mod);
        return new Remembered(mod, ModHistory.Open(mod, item.Name, what, FindFits(sources, item).On, TickedSwitches(sources, item), Backups), Backups, _logger);
    }

    /// <summary>The saves that can be taken back, the newest first.</summary>
    public List<ModHistory.Entry> Saves()
        => ModHistory.All(Backups);

    /// <summary>Whether a mod is still the way a save left it. If not, taking that save back also takes back what came after it.</summary>
    public static bool IsNewest(Sources sources, ModHistory.Entry entry)
        => Path.Combine(sources.ModFolder, entry.Mod) is var mod && Directory.Exists(mod) && ModHistory.StateOf(mod) == entry.After;

    /// <summary>Puts a mod back to how it was before a save. That can be taken back too.</summary>
    /// <returns>Whether it worked, and what to tell the user.</returns>
    public (bool Done, string Message) UndoSave(Sources sources, ModHistory.Entry entry)
    {
        var item = new SculptItem { Mod = entry.Mod, Name = entry.Name };
        var mod = Path.Combine(sources.ModFolder, entry.Mod);
        if (!Directory.Exists(mod))
            return (false, "This mod is not in Penumbra anymore.");

        using var undo = Remember(sources, item, $"Undo of: {entry.What}");
        if (ModHistory.Undo(mod, entry, Backups) is { } problem)
            return (false, problem);

        var answer = Reload(item);
        if (answer != PenumbraApiEc.Success)
            return (true, $"\"{entry.Name}\" is back to how it was, but Penumbra could not reload it ({answer}). Press Reload Mod there.");

        TickSwitches(sources, item, entry.Ticked);
        var fits = FindFits(sources, item);
        if (fits.Options.Count > 0)
            TurnOn(sources, item, fits.Options.Contains(entry.On) ? entry.On : ModOptionWriter.Off);
        else
            Redraw();
        return (true, $"\"{entry.Name}\" is back to how it was before: {entry.What}.");
    }

    /// <summary>The name an option gets in a mod.</summary>
    public static string OptionName(ClothesPreset clothes)
        => (clothes.FitName ?? clothes.Name).Trim() is { Length: > 0 } name && !name.Equals(ModOptionWriter.Off, StringComparison.OrdinalIgnoreCase) ? name : "My version";

    /// <summary>Asks Penumbra which fits a mod has.</summary>
    public ModFits FindFits(Sources sources, SculptItem item)
    {
        var groups = new GetAvailableModSettings(_pi).Invoke(item.Mod, item.Name);
        var options = groups != null && groups.TryGetValue(ModOptionWriter.GroupName, out var group)
            ? group.Item1.Where(o => o != ModOptionWriter.Off).ToList()
            : [];
        var (answer, settings) = new GetCurrentModSettings(_pi).Invoke(Collection(sources), item.Mod, item.Name);
        if (answer != PenumbraApiEc.Success || settings is not { } found)
            return new ModFits(options, ModOptionWriter.Off, false);

        return new ModFits(options, found.Item3.GetValueOrDefault(ModOptionWriter.GroupName)?.FirstOrDefault() ?? ModOptionWriter.Off, found.Item1);
    }

    /// <summary>Shows a mod in the window of Penumbra.</summary>
    public bool OpenInPenumbra(SculptItem item)
        => new OpenMainWindow(_pi).Invoke(global::Penumbra.Api.Enums.TabType.Mods, item.Mod, item.Name) == PenumbraApiEc.Success;

    /// <summary>Main thread only: the bones of the character as they are now.</summary>
    public bool ReadSkeleton(List<BoneNode> nodes)
        => _objects.LocalPlayer is { } player && BoneSkeletonReader.Read(player.Address, nodes);

    /// <summary>Main thread only: your bone scaling from the Neuro Bone Editor or Customize+.</summary>
    public Dictionary<string, ViewerBoneEdit> ReadShape()
        => _objects.LocalPlayer is { } player ? BodyShape.Read(_pi, player.ObjectIndex) : new Dictionary<string, ViewerBoneEdit>();

    /// <summary>The race code of your character, such as 801.</summary>
    public ushort OwnRace
        => BoneSkeletonReader.RaceCode(_objects.LocalPlayer?.Address ?? 0);

    /// <summary>Main thread only: the movement in an animation file, for the bones of your character.</summary>
    public (PapMotion? Motion, string Problem) ReadMotion(byte[] pap, int index, bool own)
    {
        _pi.ConfigDirectory.Create();
        return PapMotion.Read(_objects.LocalPlayer?.Address ?? 0, pap, index, own, Path.Combine(_pi.ConfigDirectory.FullName, "motion.hkx"));
    }

    /// <summary>Main thread only: remembers which parts of each model the game shows now, so the view hides the same ones.</summary>
    public void ReadShownParts()
    {
        if (_objects.LocalPlayer is not { } player)
            return;

        ModelMeshLoader.Shown = BoneSkeletonReader.ShownParts(player.Address);
    }

    /// <summary>The collection the character uses now, which can be another one than when the models were loaded.</summary>
    private Guid Collection(Sources sources)
    {
        if (_objects.LocalPlayer is not { } player)
            return sources.Collection;

        var (valid, _, collection) = new GetCollectionForObject(_pi).Invoke(player.ObjectIndex);
        return valid ? collection.Id : sources.Collection;
    }

    /// <summary>The toggles this plugin made in a mod.</summary>
    public Dictionary<string, string> SwitchesIn(Sources sources, SculptItem item)
        => ModOptionWriter.SwitchNames(Path.Combine(sources.ModFolder, item.Mod));

    /// <summary>Gives a fit in a mod another name.</summary>
    /// <returns>Whether it has the name now, and what to tell the user.</returns>
    public (bool Done, string Message) RenameFit(Sources sources, SculptItem item, string option, string name)
    {
        var on = FindFits(sources, item).On;
        using var undo = Remember(sources, item, $"Renamed \"{option}\" to \"{name.Trim()}\"");
        if (ModOptionWriter.RenameFit(Path.Combine(sources.ModFolder, item.Mod), option, name, Backups) is { } problem)
            return (false, problem);

        var answer = Reload(item);
        if (answer != PenumbraApiEc.Success)
            return (true, $"It has a new name, but Penumbra could not reload the mod ({answer}). Press Reload Mod there.");
        if (on != ModOptionWriter.Off)
            TurnOn(sources, item, on == option ? name.Trim() : on);
        return (true, $"\"{option}\" is now called \"{name.Trim()}\".");
    }

    /// <summary>Gives a show and hide tick in a mod another name, or with an empty name deletes it.</summary>
    /// <returns>Whether it worked, and what to tell the user.</returns>
    public (bool Done, string Message) ChangeSwitch(Sources sources, SculptItem item, string attribute, string? name)
    {
        var mod = Path.Combine(sources.ModFolder, item.Mod);
        var ticked = TickedSwitches(sources, item);
        using var undo = Remember(sources, item, name == null ? "Deleted a toggle" : $"Renamed a toggle to \"{name.Trim()}\"");
        if (name == null)
            ModOptionWriter.AddSwitches(mod, [], new HashSet<string> { attribute }, Backups);
        else if (ModOptionWriter.RenameSwitch(mod, attribute, name, Backups) is { } problem)
            return (false, problem);

        ModOptionWriter.Listen(mod, Backups);
        var answer = Reload(item);
        if (answer != PenumbraApiEc.Success)
            return (true, $"It is changed, but Penumbra could not reload the mod ({answer}). Press Reload Mod there.");

        // Deleting one moves the others up, so their ticks are put back.
        TickSwitches(sources, item, ticked);
        Redraw();
        return (true, name == null ? "Deleted the toggle." : $"The toggle is now called \"{name.Trim()}\".");
    }

    /// <summary>Saves pieces into their mod as a new option, and turns that option on.</summary>
    /// <param name="original">Game paths of pieces without changes, see <see cref="ModOptionWriter.Add"/>.</param>
    /// <param name="hidden">Toggles that are ticked right away, because their part is hidden here.</param>
    /// <returns>What to tell the user.</returns>
    public string AddToMod(Sources sources, ClothesPreset clothes, Dictionary<string, byte[]> models, IReadOnlyCollection<string> original, IReadOnlyList<PartSwitch> switches, IReadOnlySet<string> dropped, IReadOnlySet<string> hidden)
    {
        var (item, option) = (clothes.Item, OptionName(clothes));
        using var undo = Remember(sources, item, $"Saved \"{option}\"");
        ModOptionWriter.Add(Path.Combine(sources.ModFolder, item.Mod), option, models, Backups, original);
        var ticked = TickedSwitches(sources, item);
        ticked.UnionWith(hidden);
        var left = ModOptionWriter.AddSwitches(Path.Combine(sources.ModFolder, item.Mod), switches, dropped, Backups);
        ModOptionWriter.Listen(Path.Combine(sources.ModFolder, item.Mod), Backups);
        var answer = Reload(item);
        if (answer == PenumbraApiEc.Success)
            TickSwitches(sources, item, ticked);
        return answer == PenumbraApiEc.Success
            ? $"Saved in the mod. {TurnOn(sources, item, option)}{NoRoomFor(left)}"
            : $"It is saved in the mod, but Penumbra could not reload it ({answer}). Press Reload Mod there.";
    }

    /// <summary>Puts toggles in a mod. They work for every size and fit of it, and do not need one of our fits.</summary>
    /// <returns>What to tell the user.</returns>
    public string SaveToggles(Sources sources, SculptItem item, IReadOnlyList<PartSwitch> switches, IReadOnlySet<string> dropped, IReadOnlySet<string> hidden)
    {
        var mod = Path.Combine(sources.ModFolder, item.Mod);
        var ticked = TickedSwitches(sources, item);
        ticked.UnionWith(hidden);
        using var undo = Remember(sources, item, "Saved toggles");
        var left = ModOptionWriter.AddSwitches(mod, switches, dropped, Backups);
        ModOptionWriter.Listen(mod, Backups);
        var answer = Reload(item);
        if (answer != PenumbraApiEc.Success)
            return $"The toggles are in the mod, but Penumbra could not reload it ({answer}). Press Reload Mod there.";

        TickSwitches(sources, item, ticked);
        Redraw();
        return $"The toggles are in the mod, in Penumbra under \"{ModOptionWriter.SwitchGroup}\".{NoRoomFor(left)}";
    }

    private static string NoRoomFor(List<string> left)
        => left.Count == 0 ? string.Empty
            : $"\nBut {left.Count} did not fit, as a mod can have 32 toggles: {string.Join(", ", left.Take(3))}{(left.Count > 3 ? " and more" : string.Empty)}. Untick some others first.";

    /// <summary>What is hidden with the ticks now. Penumbra remembers them by their place, which shifts when one before it goes away.</summary>
    private HashSet<string> TickedSwitches(Sources sources, SculptItem item)
    {
        var names = ModOptionWriter.SwitchNames(Path.Combine(sources.ModFolder, item.Mod));
        if (names.Count == 0 || ChosenOptions(Collection(sources), item.Mod, item.Name)?.GetValueOrDefault(ModOptionWriter.SwitchGroup) is not { } on)
            return [];

        return names.Where(n => on.Contains(n.Value)).Select(n => n.Key).ToHashSet();
    }

    /// <summary>Sets the ticks of the hidden parts in Penumbra, so the character looks like the view.</summary>
    private void TickSwitches(Sources sources, SculptItem item, HashSet<string> ticked)
    {
        // Also when nothing is ticked: a tick that moved up must not take over from the one that went away.
        var names = ModOptionWriter.SwitchNames(Path.Combine(sources.ModFolder, item.Mod));
        if (names.Count == 0)
            return;

        var on = names.Where(n => ticked.Contains(n.Key)).Select(n => n.Value).ToList();
        var answer = new TrySetModSettings(_pi).Invoke(Collection(sources), item.Mod, ModOptionWriter.SwitchGroup, on, item.Name);
        if (answer is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
            _logger.Warning($"Penumbra did not put the ticks of {item.Mod} back: {answer}");
    }

    /// <summary>Lets Penumbra read a mod again. It can stumble over one of its collections after it already did so, which is no reason to stop halfway.</summary>
    private PenumbraApiEc Reload(SculptItem item)
    {
        try
        {
            return new ReloadMod(_pi).Invoke(item.Mod, item.Name);
        }
        catch (Exception ex)
        {
            _logger.Warning($"Penumbra had a problem while reloading {item.Mod}: {ex.InnerException?.Message ?? ex.Message}");

            // If it still answers, it did read the mod again.
            FindAnswer(item);
            return PenumbraApiEc.Success;
        }
    }

    private void FindAnswer(SculptItem item)
        => new GetAvailableModSettings(_pi).Invoke(item.Mod, item.Name);

    /// <summary>Turns on one of the fits saved in a mod, or with <see cref="ModOptionWriter.Off"/> none of them.</summary>
    /// <returns>What to tell the user.</returns>
    public string TurnOn(Sources sources, SculptItem item, string option)
    {
        var answer = new TrySetModSetting(_pi).Invoke(Collection(sources), item.Mod, ModOptionWriter.GroupName, option, item.Name);
        if (answer is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
        {
            _logger.Problem($"Penumbra did not switch {ModOptionWriter.GroupName} of {item.Mod} to {option}: {answer}");
            return $"Penumbra did not switch it ({answer}). Choose \"{option}\" under \"{ModOptionWriter.GroupName}\" there.";
        }

        // The mod has it now. A temporary copy of the same clothes would hide it.
        if (option != ModOptionWriter.Off && _configuration.Editor.ShownClothes.RemoveAll(id => _clothes.Find(id)?.Item.Mod == item.Mod) > 0)
        {
            _configuration.Save();
            Refresh();
        }

        Redraw();
        if (option == ModOptionWriter.Off)
            return "Turned off. The mod is back to its own shape.";
        return FindFits(sources, item).Enabled ? $"\"{option}\" is on." : $"\"{option}\" is chosen, but the mod itself is off. Turn the mod on in Penumbra to see it.";
    }

    /// <summary>Takes the ticks that hide parts out of a mod.</summary>
    /// <returns>What to tell the user.</returns>
    /// <param name="keep">The ones another save of the mod still uses.</param>
    public string RemoveSwitches(Sources sources, SculptItem item, IReadOnlySet<string> keep)
    {
        var ticked = TickedSwitches(sources, item);
        using var undo = Remember(sources, item, "Deleted the toggles");
        if (!ModOptionWriter.RemoveSwitches(Path.Combine(sources.ModFolder, item.Mod), Backups, keep))
            return "There were no show and hide ticks in this mod.";
        ModOptionWriter.Listen(Path.Combine(sources.ModFolder, item.Mod), Backups);

        var answer = Reload(item);
        if (answer == PenumbraApiEc.Success)
            TickSwitches(sources, item, ticked);
        Redraw();
        return answer == PenumbraApiEc.Success ? "The show and hide ticks are gone from the mod." : $"They are gone, but Penumbra could not reload the mod ({answer}). Press Reload Mod there.";
    }

    /// <summary>Deletes a fit from its mod.</summary>
    /// <returns>What to tell the user.</returns>
    public string DeleteFromMod(Sources sources, SculptItem item, string option)
    {
        var on = FindFits(sources, item).On;
        var ticked = TickedSwitches(sources, item);
        using var undo = Remember(sources, item, $"Deleted \"{option}\"");
        var removed = ModOptionWriter.Remove(Path.Combine(sources.ModFolder, item.Mod), option, Backups);
        ModOptionWriter.Listen(Path.Combine(sources.ModFolder, item.Mod), Backups);
        if (!removed)
            return $"\"{option}\" was not in the mod anymore.";

        var answer = Reload(item);
        if (answer != PenumbraApiEc.Success)
            return $"It is deleted from the mod, but Penumbra could not reload it ({answer}). Press Reload Mod there.";

        // The toggles stay, also when the last fit is gone.
        TickSwitches(sources, item, ticked);

        // What was chosen can shift when an option before it goes away.
        if (FindFits(sources, item).Options.Count > 0)
            TurnOn(sources, item, on == option ? ModOptionWriter.Off : on);
        else
            Redraw();
        return $"Deleted \"{option}\" from the mod.";
    }

    private readonly Dictionary<string, List<(string Name, string Id)>> _items = new();

    /// <summary>
    /// The items of the game that use a slot, such as "top" or "ear", by name, for NeuroStitch to put a piece on.
    /// Items that share a model are listed together, because a mod changes all of them.
    /// </summary>
    public List<(string Name, string Id)> ItemsFor(string slot)
    {
        lock (_items)
        {
            if (_items.TryGetValue(slot, out var known))
                return known;

            var found = new List<(string Name, string Id)>();
            try
            {
                var letter = slot is "ear" or "nek" or "wrs" or "rir" or "ril" ? 'a' : 'e';
                foreach (var item in _data.GetExcelSheet<Lumina.Excel.Sheets.Item>())
                {
                    var model = (ushort)item.ModelMain;
                    if (model == 0 || item.EquipSlotCategory.ValueNullable is not { } category)
                        continue;

                    var fits = slot switch
                    {
                        "met" => category.Head > 0, "top" => category.Body > 0, "glv" => category.Gloves > 0, "dwn" => category.Legs > 0, "sho" => category.Feet > 0,
                        "ear" => category.Ears > 0, "nek" => category.Neck > 0, "wrs" => category.Wrists > 0, "rir" or "ril" => category.FingerR > 0 || category.FingerL > 0,
                        _ => false,
                    };
                    var name = item.Name.ExtractText();
                    if (fits && name.Length > 0)
                        found.Add((name, $"{letter}{model:D4}"));
                }
            }
            catch (Exception ex)
            {
                _logger.Warning($"Could not read the items of the game: {ex.Message}");
            }

            List<(string Name, string Id)> Listed()
                => found.GroupBy(f => f.Id).Select(g => (Name: string.Join(", ", g.Select(f => f.Name).Distinct().Order()), Id: g.Key))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            known = Listed();
            // Glasses are not items but have a list of their own.
            if (slot == "gls")
            {
                try
                {
                    foreach (var glasses in _data.GetExcelSheet<Lumina.Excel.Sheets.Glasses>())
                    {
                        var (name, model) = (glasses.Name.ExtractText(), (ushort)glasses.Model);
                        if (model != 0 && name.Length > 0)
                            found.Add((name, $"e{model:D4}"));
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warning($"Could not read the glasses of the game: {ex.Message}");
                }

                known = Listed();
            }

            _items[slot] = known;
            return known;
        }
    }

    private List<Merge.EmoteMover.Place>? _emotes;

    /// <summary>The idles, dances and other emotes of the game.</summary>
    public List<Merge.EmoteMover.Place> Emotes
        => _emotes ??= Merge.EmoteMover.Places(_data.GetExcelSheet<Lumina.Excel.Sheets.Emote>().Select(e =>
        {
            string Key(int index)
                => e.ActionTimeline[index] is { RowId: > 0 } row && row.ValueNullable is { } timeline ? timeline.Key.ExtractText() : string.Empty;
            return (e.Name.ExtractText(), e.TextCommand.ValueNullable?.Command.ExtractText() ?? string.Empty, Key(0), Key(1));
        }));

    /// <summary>The real colors for one 3D view.</summary>
    public BodyColors NewColors()
        => new(_pi, _data, _framework, _logger);

    /// <summary>Where your own character is in the memory of the game, or 0.</summary>
    public nint OwnAddress
        => _objects.LocalPlayer?.Address ?? 0;

    /// <summary>How large the game shows your own character.</summary>
    public float OwnSize
        => CharacterSize.Of(_objects.LocalPlayer?.Address ?? 0);

    public byte[]? ReadFile(string resolved, string gamePath)
        => Path.IsPathRooted(resolved)
            ? AnyCase(resolved) is { } file ? File.ReadAllBytes(file) : null
            : _data.GetFile(_data.FileExists(resolved) ? resolved : gamePath)?.Data;

    /// <summary>Whether the game itself has this file, without reading it.</summary>
    public bool InGame(string gamePath)
        => gamePath.Contains('/') && _data.FileExists(gamePath);

    /// <summary>
    /// The file, even when its name has other capitals than the mod says. Windows does not mind those, so mods are full of them,
    /// but on Linux the file would not be found.
    /// </summary>
    public static string? AnyCase(string path)
    {
        if (File.Exists(path))
            return path;

        try
        {
            var folder = Path.GetDirectoryName(path);
            var names = new List<string> { Path.GetFileName(path) };
            while (folder is { Length: > 0 } && !Directory.Exists(folder))
            {
                names.Insert(0, Path.GetFileName(folder));
                folder = Path.GetDirectoryName(folder);
            }

            if (folder is not { Length: > 0 })
                return null;

            foreach (var name in names)
            {
                var next = Directory.EnumerateFileSystemEntries(folder).FirstOrDefault(e => string.Equals(Path.GetFileName(e), name, StringComparison.OrdinalIgnoreCase));
                if (next == null)
                    return null;

                folder = next;
            }

            return File.Exists(folder) ? folder : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Puts saved clothes on the character, in place of those that are on it now.</summary>
    public void ShowClothes(IEnumerable<Guid> ids)
    {
        _configuration.Editor.ShownClothes = ids.Distinct().ToList();
        _configuration.Save();
        Refresh();
    }

    /// <summary>On the character, or waiting until the clothes it is for are worn.</summary>
    private bool IsWanted
        => _active || _character.Length > 0 && AnythingShown;

    private bool AnythingShown
        => _configuration.Editor.ShownClothes.Any(id => _clothes.Find(id) != null);

    /// <summary>Back to how the mods have it.</summary>
    public void Hide()
    {
        var before = _collection;
        _configuration.Editor.ShownClothes.Clear();
        _configuration.Save();
        _run++;
        _refreshAt = 0;
        _again = false;
        (_tries, _character) = (0, string.Empty);
        TakeOff(false);
        // Also what an earlier start of the plugin may have left behind, which it does not know of any more.
        RemoveLeftovers(before);
        try
        {
            Redraw();
        }
        catch (Exception ex)
        {
            _logger.Debug($"Could not redraw your character: {ex.Message}");
        }

        if (!_working)
            TidyLiveFolder();
        Status = "Your character is back to its normal models.";
    }

    /// <summary>Takes a sculpt off that is still in Penumbra although nothing should be on.</summary>
    /// <returns>Whether there was one.</returns>
    private bool RemoveLeftovers(Guid collection)
    {
        try
        {
            var found = false;
            var current = _objects.LocalPlayer is { } player ? new GetCollectionForObject(_pi).Invoke(player.ObjectIndex).EffectiveCollection.Id : Guid.Empty;
            foreach (var id in new[] { collection, current }.Where(c => c != Guid.Empty).Distinct())
                found |= new RemoveTemporaryMod(_pi).Invoke(Tag, id, Priority) == PenumbraApiEc.Success;
            return found;
        }
        catch (Exception ex)
        {
            _logger.Debug($"Looking for a sculpt that was left behind failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Makes the models on the character again, if there are any.</summary>
    public void Refresh()
    {
        if (_working)
        {
            _again = true;
            return;
        }

        if (!AnythingShown)
        {
            _run++;
            if (_active)
                TakeOff(true);
            Status = "Your character is back to its normal models.";
            return;
        }

        var run = ++_run;
        _working = true;
        Status = "Putting it on your character...";
        _framework.RunOnFrameworkThread(() =>
        {
            Sources? sources;
            try
            {
                // Remembered here already, so it does not go to another character when nothing could be put on yet.
                if (CharacterName() is { Length: > 0 } name)
                    _character = name;
                sources = FindSources(out var problem);
                if (sources == null)
                {
                    TryLater(problem);
                    return;
                }
            }
            catch (Exception ex)
            {
                if (_tries == 0)
                    _logger.Problem($"Could not find the models to sculpt: {ex}");
                TryLater("Could not ask Penumbra for your models. Is it loaded?");
                return;
            }

            _tries = 0;

            var items = _configuration.Editor.ShownClothes.Select(_clothes.Find).OfType<ClothesPreset>().Select(c => c.Item.Copy()).Where(i => i.IsChanged).ToList();

            // With an older fit turned on in the mod, the changes have to start from the model as the mod came.
            foreach (var item in items.Where(i => i.Mod.Length > 0))
            {
                try
                {
                    if (ChosenOptions(sources.Collection, item.Mod, item.Name) is { } chosen)
                        item.Options = chosen;
                }
                catch (Exception ex)
                {
                    _logger.Debug($"Asking Penumbra for the options of {item.Mod} failed: {ex.Message}");
                }
            }

            Task.Run(() =>
            {
                try
                {
                    var paths = WriteModels(sources, items, out var problems);
                    _framework.RunOnFrameworkThread(() => PutOn(run, sources, paths, problems));
                }
                catch (Exception ex)
                {
                    _logger.Problem($"Writing the sculpted models failed: {ex}");
                    _framework.RunOnFrameworkThread(() => Finish("Could not write the sculpted models, see the log."));
                }
            });
        });
    }

    /// <summary>The character or Penumbra is not ready yet, so ask again in a moment. Not forever.</summary>
    private void TryLater(string problem)
    {
        var again = _tries < MaxTries && AnythingShown && !_disposed;
        _tries = again ? _tries + 1 : 0;
        if (again)
            _refreshAt = Environment.TickCount64 + 2000;
        Finish(again ? "Waiting for your character to be ready..." : problem);
    }

    private void Finish(string status)
    {
        _working = false;
        Status = status;
        if (!_again || _disposed)
            return;

        _again = false;
        Refresh();
    }

    /// <summary>Writes the changed models into the folder of the plugin, in the background. Gives back the file for each game path.</summary>
    private Dictionary<string, string> WriteModels(Sources sources, List<SculptItem> items, out List<string> problems)
    {
        problems = new List<string>();
        var paths = new Dictionary<string, string>();
        if (items.Count == 0)
            return paths;

        PbdFile? pbd = null;
        if (sources.Race != 0 && ReadFile(sources.Deformer, ModelMeshLoader.RacialDeformerPath) is { Length: > 0 } pbdBytes)
            pbd = new PbdFile(pbdBytes);

        var folder = FolderIn(sources.ModFolder);
        var body = sources.Body.Select(b => b.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (worn, gamePath) in sources.Worn.Where(w => !body.Contains(w.GamePath)))
        {
            var resolved = worn;
            var item = FindItem(items, sources.ModFolder, resolved, gamePath);
            // Sculpted by the Neuro Bone Editor: then the changes start from the model of the mod itself.
            if (item == null && resolved.Replace('\\', '/').Contains($"/{SculptFolder}/", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var other in items.Where(i => i.Mod.Length > 0 && ModModels.IsItem(gamePath) && i.Changes(ModModels.KeyOf(gamePath))))
                {
                    if (Original(sources.ModFolder, other, gamePath) is not { } below || !Fits(other, below, gamePath))
                        continue;

                    (item, resolved) = (other, below);
                    break;
                }
            }

            if (item != null && ModOptionWriter.IsOurs(resolved))
            {
                // Changes to what you wear are on top of what was saved in the mod. Those to an open mod start from the mod itself.
                var from = ModOptionWriter.Untouched(resolved);
                if ((item.Mod.Length == 0 ? from : Original(sources.ModFolder, item, gamePath) ?? (ModOptionWriter.IsOurs(from) ? null : from)) is { } original && Fits(item, original, gamePath))
                    resolved = original;
                else
                    item = null;
            }

            if (item == null)
                continue;

            var name = Path.GetFileName(gamePath);
            try
            {
                if (ReadFile(resolved, gamePath) is not { Length: > 0 } bytes)
                {
                    problems.Add($"{name} could not be read");
                    continue;
                }

                var key = ModModels.KeyOf(gamePath);
                SculptField? own = null;
                if (item.Shapes.GetValueOrDefault(SculptItem.ShapeKey(key, ModelMeshLoader.ContentHash(bytes))) is { } saved)
                    own = new SculptField(SculptField.Unpack(saved), SculptGroup.Body);
                else if (item.Shapes.Keys.Any(s => s.StartsWith(key + "@", StringComparison.Ordinal)))
                    problems.Add($"{item.Name}: your shape is for another size or option of this mod than the one you wear");

                List<global::Penumbra.GameData.Data.RacialDeformer>? deformers = null;
                var race = ModelMeshLoader.ModelRace(gamePath);
                if (sources.Race != 0 && race != 0 && race != sources.Race)
                {
                    deformers = pbd == null ? null : ModelMeshLoader.GetDeformers(pbd, sources.Race, race);
                    if (deformers == null)
                    {
                        problems.Add($"{name} could not be fitted to your race");
                        continue;
                    }
                }

                var hidden = item.Off.GetValueOrDefault(SculptItem.ShapeKey(key, ModelMeshLoader.ContentHash(bytes))) is { } off ? ModelMeshLoader.Hide(bytes, off) : null;
                var changed = ModelMeshLoader.Reshape(hidden ?? bytes, null, deformers, sources.BoneParents, true, item.Places.GetValueOrDefault(key), own) ?? hidden;
                if (changed == null)
                    continue;

                // Named after what is in it: the game keeps files it knows by name, so a new shape needs a new name.
                var file = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(changed).AsSpan(0, 12)) + ".mdl");
                if (!File.Exists(file))
                {
                    File.WriteAllBytes(file + ".tmp", changed);
                    File.Move(file + ".tmp", file, true);
                }

                paths[gamePath] = file;
            }
            catch (Exception ex)
            {
                problems.Add($"{name}: {ex.GetType().Name}");
                _logger.Problem($"Sculpting {gamePath} failed: {ex}");
            }
        }

        return paths;
    }

    /// <summary>The folder for the changed models. In the folder of Penumbra if that is possible, so sync plugins can find the files.</summary>
    private string FolderIn(string mods)
    {
        try
        {
            if (mods.Length > 0 && Directory.Exists(mods))
            {
                var folder = Path.Combine(mods, LiveFolder);
                Directory.CreateDirectory(folder);
                Introduce(Path.Combine(mods, OwnFolderName));
                return folder;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning($"The folder of Penumbra can not be used for the sculpt, so other players will not see it: {ex.Message}");
        }

        return _ownFolder;
    }

    /// <summary>Penumbra calls every folder without a meta.json a broken mod, so this one gets a name and says what it is.</summary>
    private void Introduce(string folder)
    {
        var file = Path.Combine(folder, "meta.json");
        if (File.Exists(file))
            return;

        try
        {
            File.WriteAllText(file, new Newtonsoft.Json.Linq.JObject
            {
                ["FileVersion"] = 3,
                ["Name"] = "Neuro Stitch (clothes you try on now)",
                ["Author"] = "Neuro Stitch",
                ["Description"] = "Not a mod to turn on. Neuro Stitch keeps the clothes you try on here, so sync plugins can show it to others. It goes away by itself.",
                ["Version"] = "1.0",
                ["Website"] = string.Empty,
                ["ModTags"] = new Newtonsoft.Json.Linq.JArray(),
            }.ToString());
        }
        catch (Exception ex)
        {
            _logger.Debug($"Could not describe the sculpt folder: {ex.Message}");
        }
    }

    /// <summary>Takes our folder out of the folder of Penumbra when no sculpt needs it. Files a sync plugin can still be reading stay for now.</summary>
    private void TidyLiveFolder()
    {
        try
        {
            var mods = new GetModDirectory(_pi).Invoke();
            if (mods.Length == 0)
                return;

            var folder = Path.Combine(mods, OwnFolderName);
            var live = Path.Combine(mods, LiveFolder);
            if (!Directory.Exists(folder))
                return;

            CleanFolder(live, TimeSpan.FromMinutes(10));
            if (Directory.Exists(live) && !Directory.EnumerateFileSystemEntries(live).Any())
                Directory.Delete(live);

            // Only when nothing but our own description is left in it.
            if (!Directory.Exists(live) && Directory.EnumerateFileSystemEntries(folder).All(f => Path.GetFileName(f) is "meta.json" or "default_mod.json"))
                Directory.Delete(folder, true);
            else
                Introduce(folder);
        }
        catch (Exception ex)
        {
            _logger.Debug($"Could not tidy the sculpt folder: {ex.Message}");
        }
    }

    /// <summary>The saved clothes for a worn piece. They only count for the mod they were made for, as another mod can use the same item for something else.</summary>
    private static SculptItem? FindItem(List<SculptItem> items, string modFolder, string resolved, string gamePath)
    {
        if (!ModModels.IsItem(gamePath))
            return null;

        var key = ModModels.KeyOf(gamePath);
        var file = resolved.Replace('\\', '/');
        var root = modFolder.Replace('\\', '/').TrimEnd('/');
        return items.OrderBy(i => i.Mod.Length == 0)
            .Where(i => i.Changes(key))
            .FirstOrDefault(i => i.Mod.Length == 0 || file.StartsWith($"{root}/{i.Mod}/", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether the saved changes are for this very model, and not for another size of it.</summary>
    private bool Fits(SculptItem item, string file, string gamePath)
    {
        var key = ModModels.KeyOf(gamePath);
        return item.Places.ContainsKey(key) || ReadFile(file, gamePath) is { Length: > 0 } bytes && SculptItem.ShapeKey(key, ModelMeshLoader.ContentHash(bytes)) is var name
            && (item.Shapes.ContainsKey(name) || item.Off.ContainsKey(name));
    }

    /// <summary>The model as the mod came, without the fits that were saved into it.</summary>
    private static string? Original(string modFolder, SculptItem item, string gamePath)
    {
        if (item.Mod.Length == 0)
            return null;

        var mod = new ModModels(Path.Combine(modFolder, item.Mod));
        var options = mod.Defaults();
        foreach (var (group, chosen) in item.Options)
            options[group] = chosen;
        return mod.Find(options).Where(m => m.GamePath.Equals(gamePath, StringComparison.OrdinalIgnoreCase)).Select(m => m.File).FirstOrDefault();
    }

    /// <summary>Asks Penumbra to use the written files, on the main thread. Does nothing if something newer was started in the meantime.</summary>
    private void PutOn(int run, Sources sources, Dictionary<string, string> paths, List<string> problems)
    {
        // Switched off, or the plugin closed, while the files were being written.
        if (run != _run || _disposed)
        {
            Finish(Status);
            return;
        }

        try
        {
            var note = problems.Count > 0 ? $" {problems.Count} model(s) left out (first: {problems[0]})." : string.Empty;
            var same = _active && sources.Collection == _collection && paths.Count == _paths.Count
                && paths.All(p => _paths.TryGetValue(p.Key, out var old) && old == p.Value);
            if (!same)
            {
                var wasActive = _active;
                if (_active)
                    TakeOff(false);

                if (paths.Count > 0)
                {
                    var answer = new AddTemporaryMod(_pi).Invoke(Tag, sources.Collection, paths, string.Empty, Priority);
                    if (answer != PenumbraApiEc.Success)
                    {
                        Finish($"Penumbra did not accept the sculpt: {answer}");
                        if (wasActive)
                            Redraw();
                        return;
                    }

                    (_active, _paths, _collection, _character) = (true, paths, sources.Collection, CharacterName());
                    CleanFolder(Path.Combine(sources.ModFolder, LiveFolder), TimeSpan.FromMinutes(10));
                }

                if (_active || wasActive)
                    Redraw();
            }

            _look = Look();
            Finish(paths.Count == 0 ? "Nothing you wear is changed by this. For clothes: wear them, with their mod turned on." + note : $"It is on your character ({paths.Count} models)." + note);
        }
        catch (Exception ex)
        {
            _logger.Problem($"Putting the sculpt on failed: {ex}");
            Finish("Could not put the sculpt on. Is Penumbra loaded?");
        }
    }

    /// <summary>Asks Penumbra to stop using the files, so the character looks like before.</summary>
    private void TakeOff(bool redraw)
    {
        _active = false;
        _paths = new Dictionary<string, string>();
        try
        {
            new RemoveTemporaryMod(_pi).Invoke(Tag, _collection, Priority);
            if (redraw)
                Redraw();
        }
        catch (Exception ex)
        {
            // Happens when Penumbra was closed first, which takes the sculpt off as well.
            _logger.Debug($"Could not take the sculpt off: {ex.Message}");
        }

        // Not while new files are being written into it.
        if (redraw && !_working)
            TidyLiveFolder();
    }

    /// <summary>Lets the game load the character of the player again, which is when it takes other files.</summary>
    private void Redraw()
    {
        // The plugin can be closed on another thread, where the game may not be touched.
        if (!_framework.IsInFrameworkUpdateThread)
        {
            _framework.RunOnFrameworkThread(Redraw);
            return;
        }

        if (_objects.LocalPlayer is { } player)
            new RedrawObject(_pi).Invoke(player.ObjectIndex);
    }

    private string CharacterName()
        => _objects.LocalPlayer is { } player ? $"{player.Name.TextValue}@{player.HomeWorld.RowId}" : string.Empty;

    private void OnPenumbraStarted()
    {
        _active = false;
        _paths = new Dictionary<string, string>();
        if (AnythingShown && _startChecked)
            _refreshAt = Environment.TickCount64 + 2000;
    }

    private void OnSettingChanged(ModSettingChange change, Guid collection, string mod, bool inherited)
    {
        // Other plugins add temporary mods to everyone around, and the sculpt is one itself.
        if (change == ModSettingChange.TemporaryMod)
            return;

        _settings++;
        if (IsWanted)
            _refreshAt = Environment.TickCount64 + 1000;
    }

    /// <summary>Once a second: did the character change clothes, mods or body? Then the sculpt has to be made for the new models.</summary>
    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < _nextLook)
            return;

        _nextLook = now + 1000;
        try
        {
            if (_objects.LocalPlayer == null)
                return;

            if (!_startChecked)
            {
                _startChecked = true;
                if (RemoveLeftovers(Guid.Empty))
                    Redraw();
                if (AnythingShown)
                {
                    if (_configuration.Editor.ShowAfterRestart)
                    {
                        _refreshAt = now + 3000;
                    }
                    else
                    {
                                    _configuration.Editor.ShownClothes.Clear();
                        _configuration.Save();
                    }
                }
            }

            var wanted = IsWanted;
            if (wanted && CharacterName() != _character)
            {
                Hide();
                Status = "Taken off, as you switched to another character.";
                return;
            }

            if (wanted && !_working && Look() is var look && look != 0 && look != _look)
            {
                _look = look;
                _refreshAt = now + 900;
            }

            if (_refreshAt != 0 && now >= _refreshAt)
            {
                _refreshAt = 0;
                Refresh();
            }
        }
        catch (Exception ex)
        {
            _logger.Debug($"Looking for changed models failed: {ex.Message}");
        }
    }

    private int _settings;

    /// <summary>
    /// Main thread only: a number that changes when the character may have other models than before, for the views. 0 while it can not be seen.
    /// The sculpt itself does not count, as the views show the models without it.
    /// </summary>
    public int ModelsKey()
    {
        if (_objects.LocalPlayer is not { } player || BoneSkeletonReader.ModelsKey(player.Address, false, "/stitch_live/") is not (not 0 and var models))
            return 0;

        var key = HashCode.Combine(models, _settings, new GetCollectionForObject(_pi).Invoke(player.ObjectIndex).EffectiveCollection.Id);
        return key == 0 ? 1 : key;
    }

    /// <summary>A number that changes when the character wears other models. 0 while it cannot be seen.</summary>
    private int Look()
    {
        if (_objects.LocalPlayer is not { } player)
            return 0;

        var model = ((Actor)player.Address).Model;
        if (!model.IsHuman)
            return 0;

        var hash = new HashCode();
        foreach (var slot in (ReadOnlySpan<HumanSlot>)[HumanSlot.Body, HumanSlot.Hands, HumanSlot.Legs, HumanSlot.Feet, HumanSlot.Face, HumanSlot.Ear,
                     HumanSlot.Head, HumanSlot.Hair, HumanSlot.Ears, HumanSlot.Neck, HumanSlot.Wrists, HumanSlot.RFinger, HumanSlot.LFinger])
            hash.Add(model.GetModelId(slot).Id);
        hash.Add(BoneSkeletonReader.RaceCode(player.Address));
        hash.Add(new GetCollectionForObject(_pi).Invoke(player.ObjectIndex).EffectiveCollection.Id);
        var result = hash.ToHashCode();
        return result == 0 ? 1 : result;
    }

    /// <summary>Deletes copies that are not on the character any more. They are made again when needed.</summary>
    /// <param name="age">Only those older than this: the game or a sync plugin can still be reading a new one.</param>
    private void CleanFolder(string folder, TimeSpan age)
    {
        if (!Directory.Exists(folder))
            return;

        var used = _paths.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*.mdl*").Where(f => !used.Contains(f)))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) >= age)
                    File.Delete(file);
            }
            catch (Exception ex)
            {
                _logger.Debug($"Could not delete an old sculpted model: {ex.Message}");
            }
        }
    }
}
