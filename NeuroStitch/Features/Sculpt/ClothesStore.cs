using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Newtonsoft.Json;
using NeuroBoneEditor.Profiles;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>One mod with the shape and place its clothes were given.</summary>
public sealed class ClothesPreset
{
    public int Version { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "My clothes";
    public SculptItem Item { get; set; } = new();

    /// <summary>The body these clothes are fitted to. Null for the body of the character.</summary>
    public FitBody? Body { get; set; }

    /// <summary>The fit in the mod that these clothes are saved to. Null to use <see cref="Name"/>.</summary>
    public string? FitName { get; set; }
}

/// <summary>
/// The clothes that are being worked on: one file each in their own "clothes" folder, so they are still there after a restart.
/// They go once they are put away. What is finished is saved in the mod itself.
/// </summary>
public sealed class ClothesStore
{
    private readonly Logger _logger;
    private readonly string _folder;

    public List<ClothesPreset> Presets { get; } = new();

    public ClothesStore(IDalamudPluginInterface pi, Logger logger, SculptPresetStore sculpts)
    {
        _logger = logger;
        _folder = Path.Combine(pi.GetPluginConfigDirectory(), "clothes");
        Load();
        TakeFromSculpts(sculpts);
        SetAside(sculpts);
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
            _logger.Error($"Could not delete the saved clothes: {ex}");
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

        var copy = new ClothesPreset { Version = preset.Version, Id = preset.Id, Name = preset.Name, Item = preset.Item.Copy(), Body = preset.Body, FitName = preset.FitName };
        lock (_waiting)
        {
            _waiting[preset.Id] = copy;
            if (_isWriting)
                return;

            _isWriting = true;
            _writing = Task.Run(WriteWaiting);
        }
    }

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

            if (!SculptPresetStore.Write(_logger, FileOf(next), next))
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
                    _logger.Error($"Could not load the clothes {Path.GetFileName(file)}: {ex}");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Could not load the saved clothes: {ex}");
        }

        Presets.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>In version 0.1.1.6 moved clothes were part of the sculpt of the skin. Those get files of their own.</summary>
    private void TakeFromSculpts(SculptPresetStore sculpts)
    {
        var settings = sculpts.Settings;
        foreach (var sculpt in sculpts.Presets.Where(s => s.Items.Count > 0).ToList())
        {
            try
            {
                sculpts.KeepCopy(sculpt);
                var taken = sculpt.Items.Where(i => i.Places.Count > 0).Select(i => Add($"{i.Name} ({sculpt.Name})", i.Copy()).Id).ToList();
                FinishSaving();
                if (taken.Any(id => !File.Exists(FileOf(Find(id)!))))
                    continue;

                sculpt.Items.Clear();
                sculpts.Save(sculpt);
                if (settings.Selected == sculpt.Id)
                    settings.OpenClothes.AddRange(taken);
                if (settings.Shown == sculpt.Id)
                    settings.ShownClothes.AddRange(taken);
            }
            catch (Exception ex)
            {
                _logger.Error($"Could not give the clothes of {sculpt.Name} their own files: {ex}");
            }
        }

        sculpts.SaveSettings();
    }

    /// <summary>Before 0.2.1.0 there was a list of saved refits. Those that are not in use move to a folder next to it, so nothing is lost.</summary>
    private void SetAside(SculptPresetStore sculpts)
    {
        FinishSaving();
        var folder = Path.Combine(Path.GetDirectoryName(_folder)!, "clothes_old");
        foreach (var preset in Presets.Where(p => !IsUsed(p, sculpts.Settings)).ToList())
        {
            try
            {
                Directory.CreateDirectory(folder);
                File.Move(FileOf(preset), Path.Combine(folder, $"{preset.Id}.json"), true);
                Presets.Remove(preset);
            }
            catch (Exception ex)
            {
                _logger.Error($"Could not move the clothes {preset.Name}: {ex}");
            }
        }
    }

    private static bool IsUsed(ClothesPreset preset, SculptSettings settings)
        => settings.OpenClothes.Contains(preset.Id) || settings.ShownClothes.Contains(preset.Id);

    /// <summary>Forgets clothes that are not open and not on the character anymore.</summary>
    public void Tidy(SculptSettings settings)
    {
        foreach (var preset in Presets.Where(p => !IsUsed(p, settings)).ToList())
            Remove(preset);
    }
}
