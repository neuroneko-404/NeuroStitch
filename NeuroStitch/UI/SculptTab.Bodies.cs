using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroBoneEditor.Core.Helpers;
using NeuroBoneEditor.Features;
using NeuroBoneEditor.Features.Sculpt;
using NeuroBoneEditor.UI.Windows.Controls;

namespace NeuroBoneEditor.UI.Windows.MainWindow.Tabs;

/// <summary>Fitting clothes to another body than the character's: any body mod in Penumbra, in any of its sizes.</summary>
public sealed partial class SculptTab
{
    private List<(string Folder, string Name)>? _bodyMods;
    private bool _findingBodies;
    private readonly ConcurrentDictionary<string, List<ModOptionGroup>?> _bodySizes = new();
    private readonly ConcurrentDictionary<string, SculptMesh?> _otherBodies = new();
    private readonly Dictionary<SculptMesh, int> _otherHidden = new();
    private Guid _bodyChanged;

    // Making many sizes at once: what is ticked per body mod and group, and what is still to do.
    private readonly Dictionary<string, HashSet<string>> _tickedSizes = new();
    private readonly Queue<(ClothesPreset From, FitBody Body)> _sizesToMake = new();
    private int _sizesTotal;
    private Guid _saveNext;

    /// <summary>The body the clothes in the view are fitted to. Null for the character's own.</summary>
    private FitBody? WantedBody
        => _fitPage ? OpenClothes.Select(c => c.Body).FirstOrDefault(b => b != null) : null;

    /// <summary>The body to fit to and to show: the character's own, or another one once it is loaded.</summary>
    private SculptMesh? BodyMesh
    {
        get
        {
            if (WantedBody is not { } wanted)
                return _mesh;
            if (!_otherBodies.TryGetValue(wanted.Key, out var mesh))
            {
                LoadOtherBody(wanted);
                return null;
            }

            if (mesh != null)
            {
                var hidden = _hiddenBits.Aggregate(_hiddenBits.Count, (sum, bit) => sum ^ bit.GetHashCode());
                if (!_otherHidden.TryGetValue(mesh, out var known) || known != hidden)
                {
                    mesh.Hide(_hiddenBits);
                    _otherHidden[mesh] = hidden;
                }
            }

            return mesh;
        }
    }

    private void LoadOtherBody(FitBody body)
    {
        // Marked while loading. A failure stays null, and the message says so.
        if (_sources is not { } sources || !_otherBodies.TryAdd(body.Key + "|loading", null))
            return;

        // Many sizes in a row would fill the memory with bodies, so only the last few are kept.
        var old = _otherBodies.Where(b => b.Value != null).ToList();
        foreach (var (key, unused) in old.Count > 4 ? old : [])
        {
            _otherHidden.Remove(unused!);
            _otherBodies.TryRemove(key, out _);
            _otherBodies.TryRemove(key + "|loading", out _);
        }

        Task.Run(() =>
        {
            SculptMesh? mesh = null;
            try
            {
                var mod = new ModModels(Path.Combine(sources.ModFolder, body.Mod));
                var files = SculptBodies.BodyFiles(mod, body.Options, sources.Body);
                var (parts, _) = ModelMeshLoader.Load(sources.Worn, files, _live.ReadFile, sources.Deformer, sources.Race, sources.BoneParents, sources.Files);
                mesh = new SculptMesh(parts);
                if (mesh.Base.Length == 0)
                    mesh = null;
            }
            catch (Exception ex)
            {
                _logger.Error($"Loading the body {body.Label} failed: {ex}");
            }

            if (mesh == null)
                _itemMessage = $"Could not load {body.Label}. Is the mod still there?";
            _otherBodies[body.Key] = mesh;
        });
    }

    private bool BodyFailed(FitBody body)
        => _otherBodies.TryGetValue(body.Key, out var mesh) && mesh == null;

    private bool BodyLoading(FitBody body)
        => _otherBodies.ContainsKey(body.Key + "|loading") && !_otherBodies.ContainsKey(body.Key);

    private void FindBodyMods()
    {
        if (_findingBodies || _sources is not { } sources)
            return;

        Dictionary<string, string> mods;
        try
        {
            mods = _live.Mods();
        }
        catch (Exception ex)
        {
            _logger.Error($"Listing the mods failed: {ex}");
            return;
        }

        _findingBodies = true;
        Task.Run(() =>
        {
            try
            {
                _bodyMods = SculptBodies.FindBodyMods(sources.ModFolder, mods);
            }
            catch (Exception ex)
            {
                _logger.Error($"Looking for body mods failed: {ex}");
                _bodyMods = [];
            }
            finally
            {
                _findingBodies = false;
            }
        });
    }

    private List<ModOptionGroup>? SizesOf(string folder)
    {
        if (_bodySizes.TryGetValue(folder, out var known))
            return known;
        if (_sources is not { } sources || !_bodySizes.TryAdd(folder, null))
            return null;

        Task.Run(() =>
        {
            try
            {
                _bodySizes[folder] = SculptBodies.SizeGroups(new ModModels(Path.Combine(sources.ModFolder, folder)));
            }
            catch (Exception ex)
            {
                _logger.Error($"Reading the sizes of {folder} failed: {ex}");
                _bodySizes[folder] = [];
            }
        });
        return null;
    }

    /// <summary>A step title in pink, so the order is clear at a glance.</summary>
    private static void Step(string title)
    {
        using var color = Im.Color.Push(ImGuiColor.Text, NeuroStyle.Selected);
        Im.TextWrapped(title);
    }

    /// <summary>The name without the body it was for, such as "SOLNA" for "SOLNA (Bibo+ Large)".</summary>
    private static string BaseName(ClothesPreset preset)
        => preset.Body is { Label.Length: > 0 } body && preset.Name.EndsWith($" ({body.Label})") ? preset.Name[..^(body.Label.Length + 3)] : preset.Name;

    /// <summary>Which body to fit to: the character's own, or a body mod in one of its sizes.</summary>
    private void DrawFitTo(ClothesPreset preset)
    {
        var body = preset.Body;
        Step("1. Body to fit to");
        CtrlHelper.AddHoverText("Fit these clothes to your own body, or to any body mod you have in Penumbra, in any of its sizes.\nThe body mods hold the same shapes as the devkits of their makers, so no Blender is needed.");
        Im.Item.SetNextWidthFull();
        using (var combo = Im.Combo.Begin("##fitto"u8, body?.Name is { Length: > 0 } name ? name : "My body", ComboFlags.HeightLarge))
        {
            if (!combo)
            {
                CtrlHelper.AddHoverText("Fit to your own body, or to another body and size.\nTo make clothes for many bodies: pick one, press Fit all + save in mod, then the next.");
            }
            else
            {
                // Every time it opens, as a body can be installed meanwhile.
                if (Im.Window.Appearing)
                    FindBodyMods();
                if (Im.Selectable("My body"u8, body == null))
                    SetBody(preset, null);
                if (_bodyMods == null)
                    NeuroStyle.Note("Looking for body mods...");
                else if (_bodyMods.Count == 0)
                    NeuroStyle.Note("No body mods found in Penumbra.");
                else
                    foreach (var (folder, modName) in _bodyMods)
                    {
                        if (Im.Selectable($"{modName}##{folder}", body?.Mod == folder) && body?.Mod != folder)
                            SetBody(preset, new FitBody { Mod = folder, Name = modName, Label = SculptBodies.LabelOf(modName, new Dictionary<string, List<string>>()) });
                    }
            }
        }

        if (body == null)
        {
            NeuroStyle.Note("Click to pick another body and size instead, such as Bibo+ or Rue+.");
            return;
        }

        if (BodyLoading(body))
            NeuroStyle.Note($"Loading {body.Label}...");
        var sizes = SizesOf(body.Mod);
        if (sizes == null)
        {
            NeuroStyle.Note("Reading the sizes...");
            return;
        }

        if (sizes.Count == 0)
            NeuroStyle.Note("This body has only 1 size.");
        else if (preset.Item.Mod.Length > 0)
            DrawManySizes(preset, body, sizes);
        foreach (var group in sizes)
        {
            using var id = Im.Id.Push(group.Name);
            var chosen = body.Options.GetValueOrDefault(group.Name);
            Im.TextWrapped($"{group.Name}");
            Im.Item.SetNextWidthFull();
            using var combo = Im.Combo.Begin("##size"u8, chosen is { Count: > 0 } ? string.Join(", ", chosen) : "As the mod starts");
            if (!combo)
                continue;

            for (var o = 0; o < group.Options.Length; o++)
            {
                var option = group.Options[o];
                var on = chosen?.Contains(option) == true;
                if (!Im.Selectable($"{option}##o{o}", on) || on)
                    continue;

                var options = new Dictionary<string, List<string>>(body.Options) { [group.Name] = [option] };
                SetBody(preset, new FitBody { Mod = body.Mod, Name = body.Name, Options = options, Label = SculptBodies.LabelOf(body.Name, options) });
            }
        }
    }

    /// <summary>Fits the clothes to another body. What was saved in the mod for the old body stays there, as this one gets its own name.</summary>
    private void SetBody(ClothesPreset preset, FitBody? body)
    {
        if (_fitting || _loadingItems)
            return;

        TakeStored(true);
        var baseName = BaseName(preset);
        preset.Name = body == null ? baseName : $"{baseName} ({body.Label})";
        preset.FitName = null;

        // One that could not be loaded before gets another chance.
        if (body != null && BodyFailed(body))
        {
            _otherBodies.TryRemove(body.Key, out _);
            _otherBodies.TryRemove(body.Key + "|loading", out _);
        }

        preset.Body = body;
        preset.Item.Shapes.Clear();
        preset.Item.Fitted.Clear();
        preset.Item.FitMarks.Clear();
        _clothes.Save(preset);
        LoadItems(true);
        _bodyChanged = preset.Id;
    }

    /// <summary>Tick sizes, such as Small, Medium and Large, and get a refit for each of them with one click.</summary>
    private void DrawManySizes(ClothesPreset preset, FitBody body, List<ModOptionGroup> sizes)
    {
        if (_sizesToMake.Count > 0 || _sizesTotal > 0)
        {
            var done = _sizesTotal - _sizesToMake.Count;
            NeuroStyle.Note($"Making sizes: {done} of {_sizesTotal} done...");
            if (Im.Button("Stop making sizes##stopsizes"u8, WideButton(1)))
            {
                _sizesToMake.Clear();
                _sizesTotal = 0;
            }
            CtrlHelper.AddHoverText("Stops after the size that is being fitted now. What is made stays.");
            return;
        }

        if (!Im.Tree.Header("Make many sizes at once###manysizes"u8))
        {
            CtrlHelper.AddHoverText("Tick the sizes you want, such as Small, Medium and Large, and get a refit for each of them with one click.\nFrom clothes of a mod, each one is saved into the mod as its own option, so people pick their size in Penumbra.");
            return;
        }

        var combos = 1;
        foreach (var group in sizes)
        {
            using var id = Im.Id.Push(group.Name);
            var key = $"{body.Mod}|{group.Name}";
            if (!_tickedSizes.TryGetValue(key, out var ticked))
                _tickedSizes[key] = ticked = [];

            Im.TextWrapped($"{group.Name}");
            var half = WideButton(2);
            if (Im.Button("All##all"u8, half))
                ticked.UnionWith(group.Options);
            Im.Line.Same();
            if (Im.Button("None##none"u8, half))
                ticked.Clear();

            var rows = Math.Min(group.Options.Length, 6);
            using (var list = Im.Child.Begin("##sizes"u8, new Vector2(0, rows * Im.Style.FrameHeightWithSpacing + Im.Style.WindowPadding.Y), true))
            {
                if (list)
                {
                    for (var o = 0; o < group.Options.Length; o++)
                    {
                        var option = group.Options[o];
                        var on = ticked.Contains(option);
                        if (CtrlHelper.Checkbox($"{option}###t{o}", ref on))
                        {
                            if (on)
                                ticked.Add(option);
                            else
                                ticked.Remove(option);
                        }
                    }
                }
            }

            combos *= Math.Max(1, ticked.Count);
        }

        NeuroStyle.Note("Nothing ticked in a group: the size picked above is used.");
        const int most = 60;
        using (Im.Disabled(combos > most || _fitting || _loadingItems || sizes.All(g => _tickedSizes[$"{body.Mod}|{g.Name}"].Count == 0)))
        {
            if (NeuroStyle.Button($"Refit to {combos} size{(combos == 1 ? string.Empty : "s")}", "makesizes", NeuroStyle.Selected, WideButton(1) with { Y = NeuroStyle.TallButton }))
                StartSizes(preset, body, sizes);
        }
        CtrlHelper.AddHoverText($"Makes a refit of these clothes for every ticked size, one after another, each named after its size.\nEach one is saved into the mod.\nAt most {most} at once.");
        if (combos > most)
            NeuroStyle.Note($"That is {combos} sizes. Tick fewer, at most {most}.");
    }

    private void StartSizes(ClothesPreset preset, FitBody body, List<ModOptionGroup> sizes)
    {
        // Every ticked chest size with every ticked legs size.
        var all = new List<Dictionary<string, List<string>>> { new(body.Options) };
        foreach (var group in sizes)
        {
            var ticked = group.Options.Where(_tickedSizes[$"{body.Mod}|{group.Name}"].Contains).ToList();
            if (ticked.Count == 0)
                continue;

            all = all.SelectMany(options => ticked.Select(t => new Dictionary<string, List<string>>(options) { [group.Name] = [t] })).ToList();
        }

        foreach (var options in all)
            _sizesToMake.Enqueue((preset, new FitBody { Mod = body.Mod, Name = body.Name, Options = options, Label = SculptBodies.LabelOf(body.Name, options) }));
        _sizesTotal = _sizesToMake.Count;
    }

    /// <summary>Starts the next size once the one before is fitted and saved.</summary>
    private void NextSize()
    {
        if (_sizesToMake.Count == 0)
        {
            if (_sizesTotal > 0 && _bodyChanged == Guid.Empty && _fitAfterLoad == null && !_fitting && !_loadingItems)
            {
                _itemMessage = $"Made {_sizesTotal} sizes. They are saved in the mod.";
                _sizesTotal = 0;
            }

            return;
        }

        if (_bodyChanged != Guid.Empty || _fitAfterLoad != null || _fitting || _loadingItems || _loading)
            return;

        TakeStored(true);
        var (from, body) = _sizesToMake.Dequeue();
        var name = $"{BaseName(from)} ({body.Label})";
        var made = _clothes.Presets.FirstOrDefault(p => p.Name == name && p.Item.Mod == from.Item.Mod)
            ?? _clothes.Add(name, from.Item.Copy());
        (made.Body, made.FitName) = (body, null);
        made.Item.Shapes.Clear();
        made.Item.Fitted.Clear();
        made.Item.FitMarks.Clear();
        _clothes.Save(made);
        OpenOnly(made);
        _bodyChanged = made.Id;
        _saveNext = made.Id;
    }

    /// <summary>Once the other body is there: the closest size of the clothes, then the fit.</summary>
    private void FitToChangedBody()
    {
        if (_bodyChanged == Guid.Empty || _loadingItems || _fitting || _loading)
            return;

        if (BodyMesh == null)
        {
            // Waiting for a body that can not be loaded would never end.
            if (WantedBody is { } wanted && BodyFailed(wanted))
            {
                (_bodyChanged, _saveNext, _sizesTotal) = (Guid.Empty, Guid.Empty, 0);
                _sizesToMake.Clear();
            }

            return;
        }

        var preset = OpenClothes.FirstOrDefault(c => c.Id == _bodyChanged);
        _bodyChanged = Guid.Empty;
        if (preset == null)
            return;

        if (preset.Item.Mod.Length > 0)
            _findSize = preset.Id;
        _fitAfterLoad = preset;
        LoadItems(true);
    }
}
