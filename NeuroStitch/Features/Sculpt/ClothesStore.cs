using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Newtonsoft.Json;

namespace NeuroStitch.Features.Sculpt;

/// <summary>One mod with the shape and place its clothes were given.</summary>
public sealed class ClothesPreset
{
    public int Version { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "My clothes";
    public SculptItem Item { get; set; } = new();

    /// <summary>The fit in the mod that these clothes are saved to. Null to use <see cref="Name"/>.</summary>
    public string? FitName { get; set; }

    /// <summary>These clothes were saved in the mod since they were opened, so what is in the mod was made here.</summary>
    public bool SavedOnce { get; set; }

    /// <summary>Something was changed after that.</summary>
    public bool ChangedSince { get; set; }

    /// <summary>What was saved in the mod of each model, under the names of <see cref="SculptItem.Shapes"/> and <see cref="SculptItem.Off"/>.
    /// Only the size that is loaded is saved, so the others have to be remembered as not saved.</summary>
    public Dictionary<string, string> Written { get; set; } = new();

    /// <summary>How one model is changed now, to compare with what was saved of it.</summary>
    public string Signature(string key)
        => $"{Item.Shapes.GetValueOrDefault(key)}|{string.Join(',', Item.Off.GetValueOrDefault(key)?.Order() ?? Enumerable.Empty<string>())}";
}

/// <summary>
/// The clothes that are being worked on: one file each in their own "clothes" folder, so they are still there after a restart.
/// They go once they are put away or have nothing unsaved when the window opens again. What is finished is saved in the mod itself.
/// </summary>
public sealed class ClothesStore
{
    private readonly Logger _logger;
    private readonly string _folder;

    public List<ClothesPreset> Presets { get; } = new();

    /// <summary>Loads what was open the last time. If the settings were lost, everything found is offered again.</summary>
    public ClothesStore(IDalamudPluginInterface pi, Logger logger, PluginConfiguration configuration)
    {
        _logger = logger;
        _folder = Path.Combine(pi.GetPluginConfigDirectory(), "clothes");
        TakeFromBoneEditor(pi, configuration);
        Load();
        if (configuration.WasDamaged || configuration.IsNew && Presets.Count > 0)
        {
            // It is not known any more what was open, and nothing may get lost.
            configuration.Editor.OpenClothes = Presets.Select(p => p.Id).ToList();
            configuration.Save();
        }

        Tidy(configuration.Editor);
    }

    /// <summary>Clothes used to be edited in the Neuro Bone Editor. What was still open there is opened here, once. The files there stay.</summary>
    private void TakeFromBoneEditor(IDalamudPluginInterface pi, PluginConfiguration configuration)
    {
        if (configuration.Editor.LookedInBoneEditor || configuration.WasDamaged)
            return;

        try
        {
            var other = Path.Combine(Path.GetDirectoryName(pi.GetPluginConfigDirectory())!, "NeuroBoneEditor");
            var settings = Path.Combine(other, "sculpt_settings.json");
            var saved = Path.Combine(other, "clothes");
            // Newer versions forget what was open. Only open clothes have a file, so then it is all of them.
            var open = (File.Exists(settings) ? Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(settings))["OpenClothes"]?.ToObject<List<Guid>>() : null)
                ?? (Directory.Exists(saved) ? Directory.GetFiles(saved, "*.json").Select(p => Guid.TryParse(Path.GetFileNameWithoutExtension(p), out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList() : []);
            Directory.CreateDirectory(_folder);
            foreach (var id in open)
            {
                var (from, to) = (Path.Combine(saved, $"{id}.json"), Path.Combine(_folder, $"{id}.json"));
                if (!File.Exists(from) || File.Exists(to))
                    continue;

                File.Copy(from, to);
                if (!configuration.Editor.OpenClothes.Contains(id))
                    configuration.Editor.OpenClothes.Add(id);
                _logger.Information("Took over clothes that were open in the Neuro Bone Editor.");
            }

            configuration.Editor.LookedInBoneEditor = true;
            configuration.Save();
        }
        catch (Exception ex)
        {
            // Tried again the next time.
            _logger.Warning($"Could not take over clothes from the Neuro Bone Editor: {ex.Message}");
        }
    }

    public ClothesPreset? Find(Guid id)
        => id == Guid.Empty ? null : Presets.FirstOrDefault(p => p.Id == id);

    public ClothesPreset Add(string name, SculptItem item)
    {
        var free = name;
        for (var i = 2; Presets.Any(p => p.Name == free || p.FitName == free && p.Item.Mod == item.Mod); i++)
            free = $"{name} {i}";

        var preset = new ClothesPreset { Name = free, Item = item };
        Presets.Add(preset);
        Save(preset);
        return preset;
    }

    /// <summary>Deletes the file of these clothes. False if that did not work.</summary>
    public bool Remove(ClothesPreset preset)
    {
        // A save that is still waiting would bring the file back.
        lock (_waiting)
            _waiting.Remove(preset.Id);
        FinishSaving();
        try
        {
            File.Delete(FileOf(preset));
        }
        catch (Exception ex)
        {
            _logger.Problem($"Could not delete the saved clothes: {ex}");
            return false;
        }

        Presets.Remove(preset);
        return true;
    }

    // What is still to be written. Only the last one of each counts.
    private readonly Dictionary<Guid, ClothesPreset> _waiting = new();
    private Task _writing = Task.CompletedTask;
    private bool _isWriting;
    private int _saveFailed;

    /// <summary>
    /// Saves the clothes as they are now. Fitted clothes are files of many megabytes, so they are written in the background.
    /// <see cref="TakeSaveFailed"/> tells if that did not work.
    /// </summary>
    public void Save(ClothesPreset preset)
    {
        // Put away meanwhile.
        if (!Presets.Contains(preset))
            return;

        var copy = new ClothesPreset { Version = preset.Version, Id = preset.Id, Name = preset.Name, Item = preset.Item.Copy(), FitName = preset.FitName, Written = new(preset.Written), SavedOnce = preset.SavedOnce, ChangedSince = preset.ChangedSince };
        lock (_waiting)
        {
            _waiting[preset.Id] = copy;
            if (_isWriting)
                return;

            _isWriting = true;
            _writing = Task.Run(WriteWaiting);
        }
    }

    /// <summary>Writes in the background until nothing is waiting. Only one of these runs at a time.</summary>
    private void WriteWaiting()
    {
        while (true)
        {
            ClothesPreset next;
            lock (_waiting)
            {
                if (_waiting.Count == 0)
                {
                    _isWriting = false;
                    return;
                }

                next = _waiting.Values.First();
                _waiting.Remove(next.Id);
            }

            if (!PluginConfiguration.Write(_logger, FileOf(next), next))
                Interlocked.Exchange(ref _saveFailed, 1);
        }
    }

    /// <summary>Whether a save did not work. Reading it forgets it.</summary>
    public bool TakeSaveFailed()
        => Interlocked.Exchange(ref _saveFailed, 0) != 0;

    /// <summary>Waits for what is still being saved, such as before the plugin stops.</summary>
    public void FinishSaving()
    {
        Task writing;
        lock (_waiting)
            writing = _writing;
        writing.Wait(5000);
    }

    private string FileOf(ClothesPreset preset)
        => Path.Combine(_folder, $"{preset.Id}.json");

    /// <summary>Reads all files. A broken one is skipped, so the others are still there.</summary>
    private void Load()
    {
        try
        {
            Directory.CreateDirectory(_folder);
            foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
            {
                try
                {
                    if (JsonConvert.DeserializeObject<ClothesPreset>(File.ReadAllText(file)) is { Item: not null } preset)
                        Presets.Add(preset);
                }
                catch (Exception ex)
                {
                    // Left where it is, so it can still be rescued by hand.
                    _logger.Problem($"Could not load the clothes {Path.GetFileName(file)}: {ex}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Problem($"Could not load the saved clothes: {ex}");
        }

        Presets.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsUsed(ClothesPreset preset, PluginConfiguration.EditorSettings settings)
        => settings.OpenClothes.Contains(preset.Id) || settings.ShownClothes.Contains(preset.Id) || settings.Unfinished.Contains(preset.Id);

    /// <summary>Nothing is open any more. What has changes that are not in the mod yet is kept, to go on with later.</summary>
    public void PutAside(PluginConfiguration.EditorSettings settings)
    {
        foreach (var preset in settings.OpenClothes.Select(Find).OfType<ClothesPreset>())
        {
            if (preset.Item.IsChanged && (!preset.SavedOnce || preset.ChangedSince || preset.Item.Mod.Length == 0 || settings.ShownClothes.Contains(preset.Id)) && !settings.Unfinished.Contains(preset.Id))
                settings.Unfinished.Add(preset.Id);
        }

        settings.OpenClothes.Clear();
        settings.Unfinished.RemoveAll(id => Find(id) == null);
        Tidy(settings);
    }

    /// <summary>Forgets clothes that are not open and not on the character anymore, except those with changes that are not saved in the mod.</summary>
    public void Tidy(PluginConfiguration.EditorSettings settings)
    {
        foreach (var preset in Presets.Where(p => !IsUsed(p, settings)).ToList())
            Remove(preset);
    }
}
