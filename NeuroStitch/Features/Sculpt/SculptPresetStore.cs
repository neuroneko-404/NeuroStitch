using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Newtonsoft.Json;

namespace NeuroBoneEditor.Features.Sculpt;

public sealed class SculptPreset
{
    public int Version { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "My sculpt";

    /// <summary>The moved spots, packed by <see cref="SculptField.Pack"/>.</summary>
    public string Shape
    {
        get
        {
            Task<string>? later;
            lock (_lock)
                later = _later;
            if (later == null)
                return _shape;

            // Being packed in the background after a stroke. That never takes long. Not in the lock, or the next stroke waits too.
            string? done = null;
            try
            {
                done = later.GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // The store tells about it. What was there before is kept.
            }

            lock (_lock)
            {
                if (_later == later)
                    (_shape, _later) = (done ?? _shape, null);
                return done ?? _shape;
            }
        }
        set
        {
            lock (_lock)
                (_shape, _later) = (value, null);
            Revision++;
        }
    }

    private readonly object _lock = new();
    private string _shape = string.Empty;
    private Task<string>? _later;

    /// <summary>Goes up with every new shape. Unlike <see cref="Shape"/> this never waits.</summary>
    [JsonIgnore]
    public int Revision { get; private set; }

    internal void SetLater(Task<string> shape)
    {
        lock (_lock)
            _later = shape;
        Revision++;
    }

    /// <summary>Only in files of version 0.1.1.6. Clothes have their own files now, see <see cref="ClothesStore"/>.</summary>
    public List<SculptItem> Items { get; set; } = new();

    public bool ShouldSerializeItems()
        => Items.Count > 0;
}

/// <summary>What is remembered for the NeuroSculpt tab as a whole.</summary>
public sealed class SculptSettings
{
    /// <summary>The user read the warning and made a backup.</summary>
    public bool WarningAccepted { get; set; }
    public Guid Selected { get; set; }

    /// <summary>The sculpt on the character, or empty.</summary>
    public Guid Shown { get; set; }
    public bool ShowAfterRestart { get; set; }

    /// <summary>The saved clothes that are open in the view.</summary>
    public List<Guid> OpenClothes { get; set; } = new();

    /// <summary>The saved clothes that are on the character. The first one wins if two change the same thing.</summary>
    public List<Guid> ShownClothes { get; set; } = new();

    /// <summary>How far above the skin fitted clothes lie, in mm.</summary>
    public float FitGap { get; set; } = 2f;

    /// <summary>How much loose clothes are pulled in, from 0 to 100.</summary>
    public float FitSnug { get; set; } = 50f;

    /// <summary>How much fitted clothes keep the folds and lines their maker gave them, from 0 to 100.</summary>
    [JsonProperty("FitOriginalLook")]
    public float FitOriginal { get; set; } = 100f;
    public bool ClothesFollow { get; set; } = true;

    /// <summary>Show the tools and settings most people never need.</summary>
    public bool Advanced { get; set; }
    public bool Mirror { get; set; } = true;
    public float BrushSize { get; set; } = 60f;
    public float PullSpeed { get; set; } = 10f;
    public float SmoothStrength { get; set; } = 30f;
    public float Limit { get; set; } = 50f;
}

/// <summary>
/// The sculpt presets: one file each in their own "sculpts" folder. They have nothing to do with templates and profiles.
/// </summary>
public sealed class SculptPresetStore
{
    private readonly Logger _logger;
    private readonly string _folder;
    private readonly string _settingsFile;

    public List<SculptPreset> Presets { get; } = new();
    public SculptSettings Settings { get; private set; } = new();

    public SculptPreset? Selected
    {
        get => Find(Settings.Selected);
        set
        {
            Settings.Selected = value?.Id ?? Guid.Empty;
            SaveSettings();
        }
    }

    public SculptPresetStore(IDalamudPluginInterface pi, Logger logger)
    {
        _logger = logger;
        _folder = Path.Combine(pi.GetPluginConfigDirectory(), "sculpts");
        _settingsFile = Path.Combine(pi.GetPluginConfigDirectory(), "sculpt_settings.json");
        Load();
    }

    public SculptPreset? Find(Guid id)
        => id == Guid.Empty ? null : Presets.FirstOrDefault(p => p.Id == id);

    public SculptPreset Add(string name, string shape = "")
    {
        var free = name;
        for (var i = 2; Presets.Any(p => p.Name == free); i++)
            free = $"{name} {i}";

        var preset = new SculptPreset { Name = free, Shape = shape };
        Presets.Add(preset);
        Save(preset);
        Selected = preset;
        return preset;
    }

    public void Remove(SculptPreset preset)
    {
        var index = Presets.IndexOf(preset);
        if (index < 0)
            return;

        _removed[preset.Id] = true;
        FinishSaving();
        try
        {
            File.Delete(FileOf(preset));
        }
        catch (Exception ex)
        {
            _logger.Error($"Could not delete the sculpt: {ex}");
            _removed.TryRemove(preset.Id, out _);
            return;
        }

        Presets.RemoveAt(index);
        Selected = Presets.Count == 0 ? null : Presets[Math.Min(index, Presets.Count - 1)];
    }

    public bool Save(SculptPreset preset)
        => Write(_logger, FileOf(preset), preset);

    private readonly List<Task> _saving = new();

    /// <summary>Whether the last save in the background did not work. Reading it forgets it.</summary>
    public bool TakeSaveFailed()
        => Interlocked.Exchange(ref _saveFailed, 0) != 0;

    private int _saveFailed;

    /// <summary>Packs and saves a new shape in the background, so the game does not wait for it after every stroke.</summary>
    public void SaveLater(SculptPreset preset, Func<List<SculptPoint>> points)
    {
        var pack = Task.Run(() => SculptField.Pack(points()));
        preset.SetLater(pack);
        _saving.RemoveAll(t => t.IsCompleted);
        _saving.Add(pack.ContinueWith(packed =>
        {
            if (packed.IsFaulted)
                _logger.Error($"Packing the sculpt failed: {packed.Exception}");
            // Deleted meanwhile: do not bring the file back.
            else if (_removed.ContainsKey(preset.Id) || Save(preset))
                return;

            Interlocked.Exchange(ref _saveFailed, 1);
        }, TaskScheduler.Default));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _removed = new();

    /// <summary>Waits for what is still being saved, before the plugin stops.</summary>
    public void FinishSaving()
    {
        try
        {
            Task.WaitAll(_saving.ToArray(), 5000);
        }
        catch (Exception ex)
        {
            _logger.Error($"Saving a sculpt failed: {ex}");
        }
    }

    /// <summary>Keeps the file as it is now next to the new one.</summary>
    public void KeepCopy(SculptPreset preset)
        => File.Copy(FileOf(preset), FileOf(preset) + ".before-clothes", true);

    public void SaveSettings()
        => Write(_logger, _settingsFile, Settings);

    private string FileOf(SculptPreset preset)
        => Path.Combine(_folder, $"{preset.Id}.json");

    private void Load()
    {
        try
        {
            Directory.CreateDirectory(_folder);
            if (File.Exists(_settingsFile))
                Settings = JsonConvert.DeserializeObject<SculptSettings>(File.ReadAllText(_settingsFile)) ?? new SculptSettings();
        }
        catch (Exception ex)
        {
            _logger.Error($"Could not load the sculpt settings: {ex}");
            KeepDamaged(_logger, _settingsFile);
        }

        if (!Directory.Exists(_folder))
            return;

        foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
        {
            try
            {
                if (JsonConvert.DeserializeObject<SculptPreset>(File.ReadAllText(file)) is { } preset)
                    Presets.Add(preset);
            }
            catch (Exception ex)
            {
                // Left where it is, so it can still be rescued by hand.
                _logger.Error($"Could not load the sculpt {Path.GetFileName(file)}: {ex}");
            }
        }

        Presets.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Keeps a copy of a file that can not be read, as the next save writes over it.</summary>
    public static void KeepDamaged(Logger logger, string file)
    {
        try
        {
            if (File.Exists(file))
                File.Copy(file, file + ".damaged", true);
        }
        catch (Exception ex)
        {
            logger.Error($"Could not keep a copy of {Path.GetFileName(file)}: {ex}");
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Writing = new();

    // Through a temporary file, so a crash never leaves half a file behind.
    public static bool Write(Logger logger, string file, object content)
    {
        try
        {
            // One at a time for each file, as a save in the background can meet one that was asked for by hand.
            lock (Writing.GetOrAdd(file, _ => new object()))
            {
                var temporary = file + ".tmp";
                File.WriteAllText(temporary, JsonConvert.SerializeObject(content, Formatting.Indented));
                File.Move(temporary, file, true);
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.Error($"Could not save {Path.GetFileName(file)}: {ex}");
            return false;
        }
    }
}
