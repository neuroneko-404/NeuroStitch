using Dalamud.Plugin;
using Newtonsoft.Json;
using NeuroStitch.UI;

namespace NeuroStitch;

/// <summary>Everything the plugin remembers, in one file. The clothes that are open have files of their own.</summary>
public sealed class PluginConfiguration
{
    public sealed class UISettingsEntries
    {
        public bool OpenWindowAtStart { get; set; }

        /// <summary>The menu on the left shows only pictures.</summary>
        public bool SmallMenu { get; set; }

        /// <summary>The version of the patch notes that were shown last.</summary>
        public string ReadNotes { get; set; } = string.Empty;

        /// <summary>The list of idles and dances goes by what a mod plays on, not by its name.</summary>
        public bool EmotesByUse { get; set; }

        /// <summary>And from the end to the start.</summary>
        public bool EmotesTurned { get; set; }

        /// <summary>New functions whose page was opened, so the menu has no dot for them any more.</summary>
        public HashSet<string> SeenNews { get; set; } = new();

        /// <summary>The parts of a page that are folded away.</summary>
        public HashSet<string> FoldedSections { get; set; } = new();

        /// <summary>How the 3D view shows models: 0 is smooth, and every step more has fewer triangles.</summary>
        public int PolygonLook { get; set; }

        // The next two are only for the dev build until about 1.0: see ColorNow.

        /// <summary>The 3D views show the real colors and textures, and not a grey body. Edit clothes always stays grey.</summary>
        public bool LookInColor { get; set; }

        /// <summary>Those use the largest textures there are, which takes a lot of memory.</summary>
        public bool LookInFullDetail { get; set; }

        /// <summary>The 3D view is drawn on the graphics card, and not by the processor. Only in the dev build.</summary>
        public bool DrawOnCard { get; set; }

        /// <summary>The studio box behind the body: 0 the plugin's dark, 1 black, 2 white, 3 blue, 4 pink, 5 grey that gets darker downwards, 6 purple night, 7 pink to blue, 8 warm cream. Only in the dev build.</summary>
        public int Studio { get; set; }

        /// <summary>Delete buttons work on the first click.</summary>
        public bool DeleteWithoutAsking
        {
            get => NeuroStyle.DeleteWithoutAsking;
            set => NeuroStyle.DeleteWithoutAsking = value;
        }
    }

    public sealed class EditorSettings
    {
        public bool ShowAfterRestart { get; set; }

        /// <summary>Clothes that were open in the Neuro Bone Editor were taken over already.</summary>
        public bool LookedInBoneEditor { get; set; }

        /// <summary>The clothes that are open in the view.</summary>
        public List<Guid> OpenClothes { get; set; } = new();

        /// <summary>Clothes with changes that were not saved in the mod when the window opened again. They are not in the view, but kept.</summary>
        public List<Guid> Unfinished { get; set; } = new();

        /// <summary>The clothes that are tried on. The first one wins if two change the same thing.</summary>
        public List<Guid> ShownClothes { get; set; } = new();
        public bool Mirror { get; set; } = true;
        public float BrushSize { get; set; } = 60f;
        public float PullSpeed { get; set; } = 10f;
        public float SmoothStrength { get; set; } = 30f;
        public float Hardness { get; set; }
        public float Limit { get; set; } = 50f;

        /// <summary>The ruler next to the body.</summary>
        public bool ShowRuler { get; set; }

        /// <summary>The ruler counts in feet and inches in place of centimeters.</summary>
        public bool RulerInInches { get; set; }

        /// <summary>The circle and square behind the Vitruvian Man pose.</summary>
        public bool ShowPerfectFrame { get; set; } = true;
    }

    private sealed class Saved
    {
        public UISettingsEntries UI { get; set; } = new();
        public EditorSettings Editor { get; set; } = new();
    }

    private readonly Logger _logger;
    private readonly string _file;
    private readonly Saved _saved = new();

    /// <summary>The settings could not be read, so these are new ones.</summary>
    public bool WasDamaged { get; }

    /// <summary>There were no settings yet, or the file is gone.</summary>
    public bool IsNew { get; }

    /// <summary>Loaded from a folder of your own and not from a repository. What is not ready for everybody only shows there.</summary>
    public bool IsDev { get; }

    /// <summary>Whether the 3D views are in full color now.</summary>
    public bool ColorNow
        => IsDev && UISettings is { LookInColor: true, PolygonLook: 0 };

    /// <summary>The color of the studio box behind the body in the 3D views.</summary>
    public ImSharp.Rgba32 StudioColor
        => (IsDev ? UISettings.Studio : 0) switch
        {
            1 => new ImSharp.Rgba32(0, 0, 0, 255),
            2 => new ImSharp.Rgba32(245, 245, 245, 255),
            3 => new ImSharp.Rgba32(163, 207, 245, 255),
            4 => new ImSharp.Rgba32(245, 184, 217, 255),
            6 => new ImSharp.Rgba32(34, 25, 48, 255),
            7 => new ImSharp.Rgba32(206, 198, 234, 255),
            8 => new ImSharp.Rgba32(218, 202, 188, 255),
            _ => new ImSharp.Rgba32(22, 18, 28, 255),
        };

    /// <summary>Draws the studio box behind the body: one color, or a soft change from the top to the bottom.</summary>
    public void DrawStudio(ImSharp.Im.DrawList dl, System.Numerics.Vector2 min, System.Numerics.Vector2 max, float rounding)
    {
        // Black gets a little lighter downwards, white a little darker, and grey clearly darker.
        (ImSharp.Rgba32 Top, ImSharp.Rgba32 Bottom)? change = (IsDev ? UISettings.Studio : 0) switch
        {
            1 => (new ImSharp.Rgba32(0, 0, 0, 255), new ImSharp.Rgba32(40, 40, 44, 255)),
            2 => (new ImSharp.Rgba32(240, 240, 242, 255), new ImSharp.Rgba32(158, 158, 168, 255)),
            5 => (new ImSharp.Rgba32(176, 176, 184, 255), new ImSharp.Rgba32(48, 46, 56, 255)),
            6 => (new ImSharp.Rgba32(62, 44, 88, 255), new ImSharp.Rgba32(16, 12, 24, 255)),
            7 => (new ImSharp.Rgba32(245, 190, 222, 255), new ImSharp.Rgba32(170, 206, 245, 255)),
            8 => (new ImSharp.Rgba32(246, 238, 228, 255), new ImSharp.Rgba32(190, 166, 148, 255)),
            _ => null,
        };
        if (change is not var (top, bottom))
        {
            dl.Shape.RectangleFilled(min, max, StudioColor, rounding);
            return;
        }

        dl.Shape.RectangleMulticolor(min, max, top, top, bottom, bottom);
    }

    public UISettingsEntries UISettings
        => _saved.UI;

    public EditorSettings Editor
        => _saved.Editor;

    /// <summary>Reads the settings. A damaged file is put aside and the plugin starts with new ones.</summary>
    public PluginConfiguration(IDalamudPluginInterface pi, Logger logger)
    {
        _logger = logger;
        IsDev = pi.IsDev;
        _file = Path.Combine(pi.GetPluginConfigDirectory(), "settings.json");
        try
        {
            IsNew = !File.Exists(_file);
            if (!IsNew)
                _saved = JsonConvert.DeserializeObject<Saved>(File.ReadAllText(_file)) ?? throw new InvalidDataException("The file is empty.");
        }
        catch (Exception ex)
        {
            WasDamaged = true;
            logger.Problem($"Could not load the settings: {ex}");
            // The next save writes over it.
            File.Copy(_file, _file + ".damaged", true);
        }
    }

    public void Save()
        => Write(_logger, _file, _saved);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Writing = new();

    /// <summary>Through a temporary file, so a crash never leaves half a file behind.</summary>
    public static bool Write(Logger logger, string file, object content)
    {
        try
        {
            // One at a time for each file, as a save in the background can meet another one.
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
            logger.Problem($"Could not save {Path.GetFileName(file)}: {ex}");
            return false;
        }
    }
}
