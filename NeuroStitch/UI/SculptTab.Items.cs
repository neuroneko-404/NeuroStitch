using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroBoneEditor.Core.Helpers;
using NeuroBoneEditor.Features;
using NeuroBoneEditor.Features.Posing;
using NeuroBoneEditor.Features.Sculpt;
using NeuroBoneEditor.UI.Windows.Controls;
using Penumbra.GameData.Files;

namespace NeuroBoneEditor.UI.Windows.MainWindow.Tabs;

/// <summary>The optional part of the NeuroSculpt tab: clothes and hats next to the body, that can be moved, shaped and fitted.</summary>
public sealed partial class SculptTab
{
    private const int MaxFound = 60;

    private sealed record LoadedItems(int Run, List<SculptPiece> Pieces, Dictionary<string, ModModels> Mods, string Message, (Guid Preset, SizePick? Pick)? Size = null);

    private SculptLive.Sources? _sources;
    private List<SculptPiece> _pieces = new();
    private List<int[]> _pieceIndices = new();
    private int _pieceStart = -1;
    private Dictionary<string, ModModels> _mods = new();
    private volatile LoadedItems? _loadedItems;
    private int _itemRun;
    private bool _loadingItems;
    private string _itemMessage = string.Empty;
    private int _itemsVersion;
    private (SculptMesh?, int, bool, List<SculptPiece>?, int) _followed;

    // The clothes are being laid on the sculpted skin in the background.
    private Task<Vector3[]?[]>? _following;
    private List<SculptPiece> _followingPieces = [];

    private SculptPiece? _piece;
    private bool _moving;
    private SculptPlace? _moveStart;
    private readonly List<(SculptItem Item, string Key, SculptPlace? Place)> _moves = new();
    private readonly List<(SculptItem Item, string Key, SculptPlace? Place)> _undoneMoves = new();

    private bool _choosing;
    private string _search = string.Empty;
    private List<(string Folder, string Name)> _modList = new();

    // With a piece picked, the tools either move it as a whole or shape it like the skin.
    private bool _shaping;
    private bool _fitting;

    // Clicking a part in the view hides it.
    private bool _hiding;
    private bool _hidingSeen;

    /// <summary>How long the mouse has to stand still on clothes before something is told about them, in ms.</summary>
    private const int TellAfter = 400;
    private (Vector2 Mouse, long Since, bool Looked, SculptPiece? Piece) _rest;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SculptPiece, List<PartSwitch>> _toggles = new();

    /// <summary>The clothes to look at once they are loaded.</summary>
    private Guid _focus;
    private volatile bool _checking;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SculptPiece, Tuple<(SculptMesh, int, int, bool), SculptCheck?>> _checks = new();
    private (Vector3 Seen, SculptPiece? Piece, int Part) _pointed;
    private volatile List<(SculptPiece Piece, SculptFitResult Result, bool Fresh)>? _fitted;

    // Saved into its mod as soon as the fit is done.
    private ClothesPreset? _saveAfterFit;

    // Something new is fitted as soon as it is loaded.
    private ClothesPreset? _fitAfterLoad;

    // For these clothes the size closest to the body is looked up while loading. The names of found sizes are kept to show them.
    private Guid _findSize;
    private readonly Dictionary<Guid, string> _foundSizes = new();

    private bool MovesWhole
        => _piece != null && !_shaping;

    /// <summary>What the brushes work on now.</summary>
    private SculptMesh? Target
        => _piece != null && _shaping ? _piece.Shape : WantedBody != null ? null : _mesh;

    private List<ClothesPreset> OpenClothes
        => Settings.OpenClothes.Select(_clothes.Find).OfType<ClothesPreset>().ToList();

    private void DrawItems()
    {
        var half = WideButton(2);
        using (Im.Disabled(_mesh == null || _sources == null || _loading || _painting || _fitting))
        {
            if (NeuroStyle.Button(_choosing ? "Close list" : "Load a mod", "loadmod", NeuroStyle.Clipboard, half))
                ToggleList();
            CtrlHelper.AddHoverText("Start here to make clothes from a mod fit your body.\n\n1. Pick a mod from the list. You do not have to wear it.\n2. You see it as the maker made it.\n3. Press Fit all + save in mod to fit it to your body.\n\nThe size closest to your body is picked for you. You can change it under Mod options.\nIt is not magic: the bigger the difference, the more the clothes stretch.\n\nNothing in the mod changes before step 3.");
            Im.Line.Same();
            if (NeuroStyle.Button("Me in game", "loadworn", NeuroStyle.Clipboard, half))
                AddItem(string.Empty, "What I wear");
            CtrlHelper.AddHoverText("Shows you the way you are in the game right now: your body and the clothes you have on.\nChanged something in the game? Press it again.\n\nUse Load a mod instead if you want to save the result into a mod.");
        }

        if (_choosing)
        {
            using (Im.Disabled(_fitting || _painting || _sources == null))
                DrawList();
        }

        if (_fitting)
            Im.TextWrapped("Fitting..."u8);
        else if (_loadingItems)
            Im.TextWrapped("Loading..."u8);
        else if (_itemMessage.Length > 0)
            Im.TextWrapped($"{_itemMessage}");

        using (Im.Disabled(_painting || _fitting))
        {
            foreach (var preset in OpenClothes)
                DrawItem(preset, preset.Item);
        }
    }

    /// <summary>Nothing may be opened or deleted while clothes are fitted or painted.</summary>
    public bool IsBusy
        => _painting || _fitting || _storing != null;

    private void OpenOnly(ClothesPreset preset)
    {
        Unfold();
        if (_configuration.UISettings.FoldedSections.Remove($"clothes.{preset.Id}"))
            _configuration.Save();
        if (preset.Item.Hidden.Count > 0)
        {
            preset.Item.Hidden.Clear();
            _clothes.Save(preset);
        }

        // Only this one, so it is clear what it is about.
        Settings.OpenClothes.Clear();
        _focus = preset.Id;
        Open(preset, true);
    }

    /// <summary>In the bottom right corner of the view: what was changed.</summary>
    private void DrawGearInfo(Vector2 corner)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var lines = new List<(string Text, Rgba32 Color)>();
        var (title, text) = (new Rgba32(245, 184, 217, 255), new Rgba32(225, 222, 235, 255));
        foreach (var preset in OpenClothes.Take(3))
        {
            var edited = _pieces.Where(p => p.Item == preset.Item && preset.Item.Changes(p.Key)).Select(p => ModModels.SlotName(p.Key)).Distinct().ToList();
            lines.Add((Short(preset.Name), title));
            lines.Add((Short(edited.Count == 0 ? "Not edited yet" : $"Edited: {string.Join(", ", edited)}"), text));
            var fitted = _pieces.Where(p => p.Item == preset.Item && preset.Item.Fitted.Contains(p.Key)).ToList();
            if (fitted.Count > 0)
            {
                var scores = fitted.Select(p => (Name: ModModels.SlotName(p.Key), Score: SureScore(p))).Where(s => s.Score != null).OrderBy(s => s.Score).ToList();
                if (scores.Count > 0 || fitted.Any(p => SureText(p).Length > 0))
                    lines.Add((scores.Count == 0 ? "How sure it fits: checking..." : Short($"How sure it fits: {string.Join(", ", scores.Select(s => $"{s.Name} {s.Score:F0}%"))}"), text));
            }
        }

        if (lines.Count == 0)
            return;

        var sizes = lines.Select(l => Im.Font.CalculateSize(l.Text)).ToList();
        var height = sizes[0].Y + 3f * scale;
        var pad = 8f * scale;
        var end = corner - new Vector2(10f * scale);
        var start = end - new Vector2(sizes.Max(s => s.X) + 2f * pad, lines.Count * height + 2f * pad);
        var dl = Im.Window.DrawList;
        dl.Shape.RectangleFilled(start, end, new Rgba32(20, 17, 30, 200), 6f * scale);
        for (var i = 0; i < lines.Count; i++)
            dl.Text(new Vector2(end.X - pad - sizes[i].X, start.Y + pad + i * height), lines[i].Color, $"{lines[i].Text}");

        static string Short(string line)
            => line.Length > 48 ? line[..47] + "..." : line;
    }

    private void Unfold()
    {
        if (_configuration.UISettings.FoldedSections.Remove("sculpt.clothes"))
            _configuration.Save();
    }

    /// <summary>Opens the list of mods.</summary>
    public void ChooseMod()
    {
        Unfold();
        if (!_choosing)
            ToggleList();
    }

    /// <summary>The mods that have fits saved by this plugin, by folder, with their name and the fits. Null while looking.</summary>
    public List<(string Folder, string Name, List<string> Fits)>? ModsWithFits { get; private set; }

    private volatile bool _findingFits;
    private volatile bool _findFitsAgain;

    /// <summary>Looks through all mods for saved fits. Only reads the mods.</summary>
    /// <returns>False if it could not start yet, such as before the character is loaded.</returns>
    public bool FindModsWithFits()
    {
        if (_findingFits)
        {
            // Something was saved or deleted meanwhile, so this list is old already.
            _findFitsAgain = true;
            return true;
        }

        if (_sources is not { } sources)
            return false;

        Dictionary<string, string> mods;
        try
        {
            mods = _live.Mods();
        }
        catch (Exception ex)
        {
            _logger.Error($"Listing the mods failed: {ex}");
            return false;
        }

        _findingFits = true;
        Task.Run(() =>
        {
            try
            {
                do
                {
                    _findFitsAgain = false;
                    ModsWithFits = mods.Select(m => (Folder: m.Key, Name: m.Value, Fits: ModOptionWriter.FitOptions(Path.Combine(sources.ModFolder, m.Key))))
                        .Where(m => m.Fits.Count > 0).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
                }
                while (_findFitsAgain);
            }
            catch (Exception ex)
            {
                _logger.Error($"Looking for saved fits failed: {ex}");
            }
            finally
            {
                _findingFits = false;
            }
        });
        return true;
    }

    /// <summary>Deletes a saved fit from a mod. The rest of the mod stays.</summary>
    public string DeleteFitFromMod(string folder, string name, string fit)
    {
        if (_sources is not { } sources)
            return "Your character is not loaded yet.";

        try
        {
            var item = new SculptItem { Mod = folder, Name = name };
            var answer = _live.DeleteFromMod(sources, item, fit);
            _modFits.Remove(folder);
            _modSwitches.Remove(folder);
            return answer;
        }
        catch (Exception ex)
        {
            _logger.Error($"Deleting the fit {fit} from {folder} failed: {ex}");
            return "That did not work, see the log.";
        }
        finally
        {
            FindModsWithFits();
        }
    }

    private void Open(ClothesPreset preset, bool open)
    {
        Settings.OpenClothes.Remove(preset.Id);
        if (open)
            Settings.OpenClothes.Add(preset.Id);
        else if (Settings.ShownClothes.Contains(preset.Id))
            _live.ShowClothes(Settings.ShownClothes.Where(c => c != preset.Id));
        _store.SaveSettings();
        LoadItems();

        // Nothing is kept here once it is put away: what is finished is in the mod.
        _clothes.Tidy(Settings);
        if (!open && _configuration.UISettings.FoldedSections.Remove($"clothes.{preset.Id}"))
            _configuration.Save();
    }

    private void ToggleList()
    {
        _choosing = !_choosing;
        if (!_choosing)
            return;

        try
        {
            _modList = _live.Mods().Select(m => (m.Key, m.Value)).OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            _choosing = false;
            _itemMessage = "Could not ask Penumbra for your mods. Is it loaded?";
            _logger.Error($"Listing the mods failed: {ex}");
        }
    }

    private void DrawList()
    {
        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchmod"u8, ref _search, "Search your mods..."u8, maxLength: 64);
        using var list = Im.Child.Begin("modList"u8, new Vector2(0, 170f * ImGuiHelpers.GlobalScale), true);
        if (!list)
            return;

        var found = _modList.Where(m => m.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase)).Take(MaxFound + 1).ToList();
        foreach (var (folder, name) in found.Take(MaxFound))
        {
            using var id = Im.Id.Push(folder);
            if (!Im.Selectable($"{name}", false))
                continue;

            _choosing = false;
            AddItem(folder, name);
        }

        if (found.Count > MaxFound)
            NeuroStyle.Note("Type to find more.");
        else if (found.Count == 0)
            NeuroStyle.Note("No mod with this name.");
    }

    private void AddItem(string folder, string name)
    {
        // Also looks whether the body in the view is still the one you have now.
        _watch.Reset();

        // Open already.
        if (_clothes.Presets.FirstOrDefault(c => c.Item.Mod == folder) is { } saved)
        {
            Open(saved, true);
            return;
        }

        var item = new SculptItem { Mod = folder, Name = name };
        if (folder.Length > 0)
            item.Options = PenumbraOptions(item) ?? new();
        var added = _clothes.Add(name, item);
        if (folder.Length > 0)
            TakeFromMod(added);
        _fitAfterLoad = folder.Length > 0 ? added : null;
        _findSize = folder.Length > 0 ? added.Id : Guid.Empty;
        Open(added, true);
    }

    /// <summary>What was saved in the mod before: its toggles are ticked again, and a fit that was given another name is updated instead of adding one more.</summary>
    private void TakeFromMod(ClothesPreset preset)
    {
        try
        {
            foreach (var (attribute, name) in _live.SwitchesIn(_sources!, preset.Item))
                preset.Item.SwitchParts[attribute] = name.StartsWith("Hide ", StringComparison.Ordinal) ? name["Hide ".Length..] : name;

            // One for another body has that body behind its name.
            if (_live.FindFits(_sources!, preset.Item).Options is [var only] && !only.StartsWith($"{preset.Name} (", StringComparison.OrdinalIgnoreCase))
                preset.FitName = only;
        }
        catch (Exception ex)
        {
            _logger.Error($"Reading what is saved in {preset.Item.Mod} failed: {ex}");
        }

        _clothes.Save(preset);
    }

    /// <summary>Opens a mod in the view, as Load a mod does.</summary>
    public void OpenMod(string folder, string name)
    {
        if (_sources == null || IsBusy)
            return;

        Unfold();
        _choosing = false;
        AddItem(folder, name);
        _focus = _clothes.Presets.FirstOrDefault(c => c.Item.Mod == folder)?.Id ?? Guid.Empty;
    }

    /// <summary>Parts of open mods as chosen in Penumbra now, so the view shows what is worn. Sizes stay as picked for the body.</summary>
    private void SyncParts()
    {
        if (_sources == null)
            return;

        foreach (var preset in OpenClothes.Where(c => c.Item.Mod.Length > 0 && c.Body == null))
        {
            if (!_mods.TryGetValue(preset.Item.Mod, out var mod) || PenumbraOptions(preset.Item) is not { } game)
                continue;

            var changed = false;
            foreach (var group in mod.Groups.Where(g => !SculptSize.IsSizeGroup(g.Name, g.Options, g.OnlyOne)))
            {
                if (!game.TryGetValue(group.Name, out var chosen) || preset.Item.Options.TryGetValue(group.Name, out var now) && now.Count == chosen.Count && now.All(chosen.Contains))
                    continue;

                preset.Item.Options[group.Name] = chosen;
                changed = true;
            }

            if (changed)
                _clothes.Save(preset);
        }
    }

    /// <summary>Asks the game again what the character wears now, so What I wear never shows old clothes.</summary>
    private void RefreshWorn()
    {
        if (_sources == null || _loading)
            return;

        try
        {
            if (_live.FindSources(out _) is { } fresh)
                _sources = fresh;
        }
        catch (Exception ex)
        {
            _logger.Debug($"Asking what the character wears failed: {ex.Message}");
        }
    }

    private Dictionary<string, List<string>>? PenumbraOptions(SculptItem item)
    {
        try
        {
            return _live.ChosenOptions(_sources!.Collection, item.Mod, item.Name);
        }
        catch (Exception ex)
        {
            _logger.Error($"Asking Penumbra for the options of a mod failed: {ex}");
            return null;
        }
    }

    private void DrawItem(ClothesPreset preset, SculptItem item)
    {
        using var id = Im.Id.Push(preset.Id.ToString());
        if (!NeuroStyle.Fold(_configuration, $"clothes.{preset.Id}", preset.Name, string.Empty, NeuroStyle.Choice))
            return;

        // What nearly everyone needs comes first. The rest is folded below it, each with a name that says what is in it.
        var pieces = _pieces.Where(p => p.Item == item).ToList();
        var fittable = pieces.Where(p => p.CanFit).ToList();
        var inMod = item.Mod.Length > 0 && _sources != null;
        // Three steps, top to bottom: which body, which size, then fit.
        DrawFitTo(preset);
        if (inMod)
        {
            Im.Line.Spacing();
            // The closest size is said once: above, when it differs from what you wear, or here.
            if (!DrawPenumbraOptions(preset, item) && fittable.Count > 0 && _foundSizes.TryGetValue(preset.Id, out var found))
                NeuroStyle.Note(found);
        }

        Im.Line.Spacing();
        Step(inMod ? "3. Fit" : "2. Fit");
        var ready = !_loadingItems && BodyMesh != null;
        var half = WideButton(2);
        var tall = WideButton(1) with { Y = NeuroStyle.TallButton };
        if (fittable.Count > 0)
            DrawOriginalLook();
        using (Im.Disabled(fittable.Count == 0 || !ready))
        {
            if (NeuroStyle.Button(inMod ? "Fit all + save in mod" : preset.Body is { } fitFor ? $"Fit to {fitFor.Label}" : "Fit to my body", "fitmain", NeuroStyle.Selected, tall))
                Fit(fittable, inMod ? preset : null);
        }
        CtrlHelper.AddHoverText(inMod
            ? "Does everything in one click:\n1. Fits all clothes of this mod to your body.\n2. Saves them into the mod as a new option, and turns it on.\n\n"
              + "The original clothes stay in the mod. You can switch back below, or in Penumbra.\nRings stay round: they only move or grow a little if your finger needs it.\nHats, earrings and hair are left alone, because they sit on your head.\n\n"
              + "Want other parts of the mod? Choose them under Parts of the mod first, at the top right of the view."
            : "Makes the clothes you wear follow the shape of your body.\nThis is not saved into a mod. If you want that, use Load a mod instead.");

        if (inMod && Settings.Advanced)
        {
            using (Im.Disabled(fittable.Count == 0 || !ready))
            {
                if (NeuroStyle.Button("Only fit", "fit", NeuroStyle.Choice, half))
                    Fit(fittable);
            }
            CtrlHelper.AddHoverText("Fits the clothes to your body, but does not save them into the mod yet.\nUse this if you still want to change something by hand. Press Only save when you are done.");
            Im.Line.Same();
            using (Im.Disabled(!item.IsChanged || !ready || pieces.Count == 0))
            {
                if (NeuroStyle.Button("Only save", "export", NeuroStyle.Choice, half))
                    AddToMod(preset, pieces);
            }
            CtrlHelper.AddHoverText("Saves the clothes into the mod exactly as you see them now.\nUse this after changing something by hand, as it does not fit them again.");
        }

        var shown = Settings.ShownClothes.Contains(preset.Id);
        if (Settings.Advanced || !inMod || shown)
        {
            using (Im.Disabled(!item.IsChanged && !shown))
            {
                if (CtrlHelper.Checkbox("Try on without saving", ref shown))
                {
                    TakeStored(true);
                    _live.ShowClothes(shown ? Settings.ShownClothes.Where(c => c != preset.Id).Prepend(preset.Id) : Settings.ShownClothes.Where(c => c != preset.Id));
                }
            }
            CtrlHelper.AddHoverText("See how it looks in the game before you save anything.\nWear the item in the game, with its mod turned on in Penumbra.\nUntick it to go back.");
        }

        if (inMod)
        {
            using (Im.Disabled(!ready || pieces.Count == 0))
                DrawToggleMaker(preset, item, pieces);
            DrawInMod(preset, item, pieces, ready);
        }

        var unsaved = item.IsChanged && (!inMod || FitsOf(item)?.Options.Contains(SculptLive.OptionName(preset)) != true);
        var askingAway = _sure.Id == $"away{preset.Id}" && Environment.TickCount64 < _sure.Until;
        if (NeuroStyle.Button($"{(askingAway ? "Not saved in the mod. Sure?" : "Done, put away")}", "putaway", askingAway ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
        {
            if (!unsaved || NeuroStyle.SureToDelete(askingAway))
            {
                _sure = default;
                Open(preset, false);
                return;
            }

            _sure = ($"away{preset.Id}", Environment.TickCount64 + 4000);
        }
        CtrlHelper.AddHoverText("Clears these clothes from this window.\nWhat you saved in the mod stays there. Changes that are not saved in the mod are gone.");

        if (pieces.Count > 0)
            DrawHiding(inMod);

        if (pieces.Count > 0 && Im.Tree.Header($"Refit only one piece ({pieces.Count})###pieces"))
        {
            foreach (var piece in pieces)
                DrawPiece(preset, item, piece);
        }

        if (Settings.Advanced && Im.Tree.Header("Fit settings"u8))
        {
            DrawFitSettings();
            var match = item.MatchBones;
            if (CtrlHelper.Checkbox("Use the bones of my body", ref match))
            {
                item.MatchBones = match;
                Save(preset);
            }
            CtrlHelper.AddHoverText("On: fitted clothes move together with your body when you walk, sit and dance.\nOff: they move the way the maker of the mod set it up, and skin can poke through while moving.\nMost people want this on. It uses the body you wear right now.");
            using (Im.Disabled(!item.IsChanged))
            {
                if (Im.Button("Undo all changes##original"u8, WideButton(1)))
                {
                    TakeStored(true);
                    item.Shapes.Clear();
                    item.Places.Clear();
                    item.Fitted.Clear();
                    item.Off.Clear();
                    Save(preset);
                    LoadItems();
                }
            }
            CtrlHelper.AddHoverText("Puts these clothes back to how the mod has them.\nThis removes your fit, brush changes, moved pieces and hidden parts.\nFits you already saved into the mod stay there.");
        }
    }

    /// <summary>Hiding parts by clicking them. The list to bring them back is in <see cref="DrawPartsMenu"/>.</summary>
    private void DrawHiding(bool inMod)
    {
        _hidingSeen = true;
        if (NeuroStyle.Button(_hiding ? "Click a part to hide it..." : "Hide parts by clicking", "hideparts", _hiding ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
            _hiding = !_hiding;
        CtrlHelper.AddHoverText("Use this to take off a bow, belt or other part you do not like.\n\n1. Press this button.\n2. Click the part in the view.\n3. Press this button again when you are done.\n\nHid the wrong part? Tick it again in the Show / hide list, top right of the view."
            + (inMod ? "\nTo keep it in the mod, press Fit all + save in mod afterwards." : string.Empty));
    }

    /// <summary>A box for every part of a piece. The part under the mouse lights up in the view.</summary>
    private void DrawPartToggles(ClothesPreset preset, SculptPiece piece)
    {
        foreach (var (part, name, attributes) in piece.Parts)
        {
            var byMod = piece.ModTurnsOff(attributes);
            var on = !byMod && !piece.IsOff(part);
            using (Im.Disabled(byMod))
            {
                if (CtrlHelper.Checkbox($"{name}###{part}", ref on))
                {
                    piece.Switch(part, on);
                    AfterHiding(preset);
                }
            }

            if (Im.Item.Hovered() && on)
                _lit = (piece, Array.FindIndex(piece.Part.PartNames, p => p.Id == part), SculptGroup.None);

            CtrlHelper.AddHoverText(byMod
                ? "The mod itself hides this part with the options you chose.\nTo see it, pick another option under Parts of the mod, at the top right of the view."
                : "Show or hide this part of the clothes.\nIt is also hidden on your character once you save or try on the clothes.");
        }
    }

    private void ShowAllParts()
    {
        _shown = ShownAtStart;
        _hiddenBits.Clear();
        _mesh?.Hide(_hiddenBits);
        foreach (var preset in OpenClothes)
        {
            var pieces = _pieces.Where(p => p.Item == preset.Item).ToList();
            if (preset.Item.Hidden.Count == 0 && !pieces.Any(p => p.Parts.Any(n => p.IsOff(n.Id))))
                continue;

            foreach (var piece in pieces)
            {
                foreach (var (part, _, _) in piece.Part.PartNames)
                    piece.Switch(part, true);
            }

            preset.Item.Hidden.Clear();
            AfterHiding(preset);
        }
    }

    /// <summary>The list in the top right corner, to show and hide parts without looking for them on the left.</summary>
    private void DrawPartsMenu()
    {
        // The same right end as the other 3D views: the look slider, then the lists.
        var (width, slider) = (170f * ImGuiHelpers.GlobalScale, 130f * ImGuiHelpers.GlobalScale);
        var withMod = _fitPage && OpenClothes.Any(c => c.Item.Mod.Length > 0);
        var both = slider + width + Im.Style.ItemSpacing.X + (withMod ? width + Im.Style.ItemSpacing.X : 0f);
        Im.Line.Same();
        var room = Im.ContentRegion.Available.X;
        if (room > both)
            Im.Cursor.X += room - both;
        else
            Im.Line.New();

        ViewerPartsMenu.DrawPolygonSlider(_configuration, slider);
        Im.Line.Same();

        if (withMod)
        {
            DrawOptionsMenu(width);
            Im.Line.Same();
        }

        // Hair waits in Sculpt until it is ticked: that is not hidden by you, so it is not counted.
        var off = PartNames.Count(p => (ShownAtStart & p.Group) != 0 && (_shown & p.Group) == 0) + (_mesh?.Pieces.Count(p => _hiddenBits.Contains((p.Group, p.Name))) ?? 0) + (_fitPage ? _pieces : []).Sum(p => p.Item.Hidden.Contains(p.Key) ? 1 : p.Parts.Count(n => p.IsOff(n.Id)));
        Im.Item.SetNextWidth(MathF.Min(width, MathF.Max(1f, Im.ContentRegion.Available.X)));
        using var combo = Im.Combo.Begin("##partsMenu"u8, off == 0 ? "Show / hide" : $"Show / hide ({off} off)", ComboFlags.HeightLargest);
        if (!combo)
        {
            CtrlHelper.AddHoverText("Hide ears, horns, clothes and more, here in the view.\nPoint at a name and that part lights up pink.");
            return;
        }

        using (Im.Disabled(_fitting || _painting || _loadingItems))
        {
            if (NeuroStyle.Button("Show everything", "showall", NeuroStyle.Choice, new Vector2(Im.ContentRegion.Available.X, 0)))
                ShowAllParts();
            CtrlHelper.AddHoverText("Brings back everything you hid.");
            if (_fitPage && _pieces.Count > 0)
            {
                if (NeuroStyle.Button("Hide all clothes", "hideclothes", NeuroStyle.Choice, new Vector2(Im.ContentRegion.Available.X, 0)))
                    HideAllClothes();
                CtrlHelper.AddHoverText("Takes all clothes off, only here in the view.\nYour character in the game keeps them on.");
            }
        }

        NeuroStyle.Note("You: body, face, ears and horns");
        for (var i = 0; i < PartNames.Length; i++)
        {
            DrawBodyToggle(i);
            DrawBits(PartNames[i].Group);
        }

        if (_fitPage && _pieces.Count > 0)
            NeuroStyle.Note("Clothes");
        using (Im.Disabled(_fitting || _painting || _loadingItems))
        {
            foreach (var preset in _fitPage ? OpenClothes : [])
            {
                using var presetId = Im.Id.Push($"{preset.Id}");
                foreach (var piece in _pieces.Where(p => p.Item == preset.Item))
                {
                    using var id = Im.Id.Push(piece.Key);
                    var shown = !piece.Item.Hidden.Contains(piece.Key);
                    if (CtrlHelper.Checkbox($"{piece.Label}###whole", ref shown))
                    {
                        if (!piece.Item.Hidden.Remove(piece.Key))
                            piece.Item.Hidden.Add(piece.Key);
                        _itemsVersion++;
                        _clothes.Save(preset);
                    }

                    if (Im.Item.Hovered() && shown)
                        _lit = (piece, -1, SculptGroup.None);
                    CtrlHelper.AddHoverText($"From: {preset.Name}\n\nTake the tick away to take it off, only here in the view.\nYour character in the game keeps it on.{SureText(piece)}");
                    if (!shown || piece.Parts.Count() < 2)
                        continue;

                    using var tree = Im.Tree.Node(piece.Slot == "til" ? "Ears, tail and other parts###small" : "Bows, belts and other small parts###small");
                    if (tree)
                        DrawPartToggles(preset, piece);
                }
            }
        }

    }

    private void HideAllClothes()
    {
        foreach (var preset in OpenClothes)
        {
            foreach (var piece in _pieces.Where(p => p.Item == preset.Item))
                preset.Item.Hidden.Add(piece.Key);
            _clothes.Save(preset);
        }

        _itemsVersion++;
    }

    /// <summary>How sure the fit is of itself, from 0 to 99, or null while that is not known.</summary>
    private float? SureScore(SculptPiece piece)
        => SureText(piece).Length > 0 && _checks.TryGetValue(piece, out var known) && known.Item2 is { } check && known.Item1.Item1 == BodyMesh && known.Item1.Item3 == piece.Shape.Version
            ? MathF.Min(99f, check.Score) : null;

    /// <summary>How sure the fit is of itself, for in a tooltip. It is worked out in the background the first time it is asked for.</summary>
    private string SureText(SculptPiece piece)
    {
        if (!piece.Item.Fitted.Contains(piece.Key) || BodyMesh is not { } body)
            return string.Empty;

        var key = (body, body.Version, piece.Shape.Version, Settings.ClothesFollow);
        if (_checks.TryGetValue(piece, out var known) && known.Item1 == key)
        {
            if (known.Item2 is not { } check)
                return string.Empty;

            var words = check.Score >= 95f ? "very sure" : check.Score >= 88f ? "quite sure" : "not so sure, have a look at it";
            return $"\n\nHow sure am I this fits well? {MathF.Min(99f, check.Score):F0}%, {words}.\nHow close to the original mod? {MathF.Min(99f, check.LikeOriginal):F0}%\n\nSkin that pokes through: {check.ExtraSkin:F1}%\nStretched to fit you: {check.Stretch:F1}%"
                + (check.ExtraSkin > 0.3f && piece.Key.EndsWith("_top", StringComparison.Ordinal) ? "\n\nSome skin shows. With very big boobs, like RUEXB+, the nipples stay exposed. That is normal." : string.Empty)
                + (check.Stretch > 10f ? "\n\nThat is a lot of stretch. The mod was made for a body that differs a lot from yours,\nso patterns and details can look wider. A size closer to your body looks better, if the mod has one." : string.Empty);
        }

        if (!_checking && !_fitting && !_painting)
        {
            _checking = true;
            var sculpted = !(Settings.ClothesFollow && piece.FollowsSkin && body.IsChanged);
            var skin = sculpted ? body.Current.ToArray() : body.Base;
            var places = piece.Part.Positions.Select((p, v) => p + piece.Shape.Offsets[piece.Spots[v]]).ToArray();
            var own = piece.Shape.Current.ToArray();
            _ = piece.Shown;
            Task.Run(() =>
            {
                SculptCheck? check = null;
                try
                {
                    check = SculptCheck.Of(piece, places, skin, SculptCheck.Below(piece, body), own);
                }
                catch (Exception ex)
                {
                    _logger.Error($"Checking a fit failed: {ex}");
                }

                _checks.AddOrUpdate(piece, Tuple.Create(key, check));
                _checking = false;
            });
        }

        return "\n\nHow sure am I this fits well? Checking...";
    }

    private void AfterHiding(ClothesPreset preset)
    {
        _pieceStart = -1;
        _itemsVersion++;
        _pointed = default;
        Save(preset);
    }

    /// <summary>When the mouse rests on clothes in the view, tells how sure the fit is and how close it is to the original.</summary>
    private void TellAbout(Vector3? seen, Vector2 mouse)
    {
        var now = Environment.TickCount64;
        if (seen is not { } place || mouse != _rest.Mouse || _fitting || _loadingItems)
        {
            _rest = (mouse, now, false, null);
            return;
        }

        if (now - _rest.Since < TellAfter)
            return;

        // Looking for the piece takes a moment, so only once for every time the mouse stands still.
        if (!_rest.Looked)
        {
            var (piece, best) = ((SculptPiece?)null, 0.004f);
            foreach (var other in _pieces.Where(p => !p.Item.Hidden.Contains(p.Key)))
            {
                if (other.PartAt(place) is { Part: >= 0 } found && found.Distance < best)
                    (piece, best) = (other, found.Distance);
            }

            _rest = _rest with { Looked = true, Piece = piece };
        }

        if (_rest.Piece is not { } target)
            return;

        var sure = SureText(target);
        Im.Tooltip.Set($"{ModModels.SlotName(target.Key)}{(sure.Length > 0 ? sure : "\n\nNot fitted yet, so this is how the mod made it.")}");
    }

    /// <summary>Shows which part is under the mouse, and hides it on a click.</summary>
    private void PointAtPart(Vector3? seen, bool pressed)
    {
        if (seen is not { } place || _fitting || _loadingItems)
            return;

        if (place != _pointed.Seen)
        {
            _pointed = (place, null, -1);
            var best = 0.004f;
            foreach (var piece in _pieces.Where(p => !p.Item.Hidden.Contains(p.Key)))
            {
                if (piece.PartAt(place) is { Part: >= 0 } found && found.Distance < best)
                    (best, _pointed) = (found.Distance, (place, piece, found.Part));
            }
        }

        if (_pointed.Piece is not { } target || ClothesOf(target.Item) is not { } preset)
            return;

        var (part, name, _) = target.Part.PartNames[_pointed.Part];
        if (pressed)
        {
            target.Switch(part, false);
            AfterHiding(preset);
        }
        else
        {
            Im.Tooltip.Set($"Click to hide: {name}");
            _lit = (target, _pointed.Part, SculptGroup.None);
        }
    }

    private readonly Dictionary<string, (long Until, SculptLive.ModFits Fits)> _modFits = new();
    private (string Id, long Until) _sure;

    /// <summary>A delete button that asks once more, unless Ctrl is held. The second click has to come within a few seconds.</summary>
    private bool DeleteButton(string label, string id, Vector2 size)
    {
        var now = Environment.TickCount64;
        var asking = _sure.Id == id && now < _sure.Until;
        if (!Im.Button($"{(asking ? "Sure?" : label)}###{id}", size))
            return false;

        // Ctrl+click deletes at once, a plain click asks once more.
        var sure = NeuroStyle.SureToDelete(asking);
        _sure = sure ? (string.Empty, 0) : (id, now + 4000);
        return sure;
    }

    /// <summary>What Penumbra says about the fits in a mod, asked again every second.</summary>
    private SculptLive.ModFits? FitsOf(SculptItem item)
    {
        var now = Environment.TickCount64;
        if (_modFits.TryGetValue(item.Mod, out var known) && now < known.Until)
            return known.Fits;

        try
        {
            var fits = _live.FindFits(_sources!, item);
            _modFits[item.Mod] = (now + 1000, fits);
            return fits;
        }
        catch (Exception ex)
        {
            _logger.Debug($"Asking Penumbra for the fits of {item.Mod} failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>The parts of a piece that can get a toggle in the mod.</summary>
    private List<PartSwitch> TogglesOf(SculptPiece piece)
    {
        if (_toggles.TryGetValue(piece, out var known))
            return known;

        var found = new List<PartSwitch>();
        try
        {
            if (_live.ReadFile(piece.Source.File, piece.Source.GamePath) is { Length: > 0 } bytes)
                found = ModelMeshLoader.AddSwitches(bytes, piece.Source.GamePath).Switches;
        }
        catch (Exception ex)
        {
            _logger.Error($"Looking for the parts of {piece.Key} failed: {ex}");
        }

        // Picks from before parts had a code of their own.
        for (var n = 1; n < found.Count; n++)
        {
            if (piece.Item.SwitchParts.Remove(ModelMeshLoader.SwitchAttribute(piece.Key, $"{n}"), out var name))
                piece.Item.SwitchParts.TryAdd(found[n].Attribute, name);
        }

        _toggles.AddOrUpdate(piece, found);
        return found;
    }

    /// <summary>Pick parts of the clothes that get a toggle of their own in the options of the mod.</summary>
    private void DrawToggleMaker(ClothesPreset preset, SculptItem item, List<SculptPiece> pieces)
    {
        if (!Im.Tree.Header($"Make toggles for this mod ({item.SwitchParts.Count})###toggles"))
            return;

        NeuroStyle.Note(pieces.Any(p => TogglesOf(p).Count > 0) ? "Tick the parts you want to be able to hide in Penumbra." : "Nothing in this mod can get a toggle.");
        foreach (var piece in pieces)
        {
            foreach (var toggle in TogglesOf(piece))
            {
                var on = item.SwitchParts.ContainsKey(toggle.Attribute);
                if (CtrlHelper.Checkbox($"{toggle.Name["Hide ".Length..]}###{toggle.Attribute}", ref on))
                {
                    if (!item.SwitchParts.Remove(toggle.Attribute))
                        item.SwitchParts[toggle.Attribute] = toggle.Name["Hide ".Length..];
                    _clothes.Save(preset);
                }

                if (Im.Item.Hovered())
                    _lit = (piece, toggle.Attribute.EndsWith("_all", StringComparison.Ordinal) ? -1 : Array.FindIndex(piece.Part.PartNames, p => toggle.Parts.Contains(p.Id)), SculptGroup.None);
                CtrlHelper.AddHoverText("The part lights up pink in the view.\nTick it to make a toggle for it, then press Save toggles in mod.");
                if (!item.SwitchParts.TryGetValue(toggle.Attribute, out var given))
                    continue;

                using var id = Im.Id.Push(toggle.Attribute);
                Im.Text("   Hide"u8);
                Im.Line.Same();
                Im.Item.SetNextWidthFull();
                if (Im.Input.Text("##toggleName"u8, ref given, "Name it, like Bow"u8, maxLength: 48))
                    item.SwitchParts[toggle.Attribute] = given;
                if (Im.Item.DeactivatedAfterEdit)
                    _clothes.Save(preset);
                CtrlHelper.AddHoverText("Type your own name. Bow becomes Hide Bow in Penumbra.");
            }
        }

        if (NeuroStyle.Button("Save toggles in mod", "savetoggles", NeuroStyle.Selected, WideButton(1)))
        {
            SaveToggles(preset, item, pieces);
        }
        CtrlHelper.AddHoverText($"Puts the ticked toggles in the options of the mod in Penumbra, under \"{ModOptionWriter.SwitchGroup}\".\nOn: that part is hidden. Off: it shows again.\nParts you hid here become toggles by themselves if nothing is ticked.\n\nThey work by themselves: with every size, with or without a Neuro fit, and without this plugin.\nNo ticks here? Then this takes the toggles out again.");
    }

    /// <summary>Whether everything this toggle hides is hidden here already.</summary>
    private static bool IsHiddenHere(SculptPiece piece, PartSwitch toggle)
        => piece.Part.PartNames.Where(p => toggle.Parts.Contains(p.Id)).ToList() is { Count: > 0 } parts && parts.All(p => piece.IsOff(p.Id));

    private void SaveToggles(ClothesPreset preset, SculptItem item, List<SculptPiece> pieces)
    {
        // Only when these clothes have a fit in the mod: its hidden parts are cut out, and a toggle has to be able to show them.
        var hasFit = FitsOf(item)?.Options.Contains(SculptLive.OptionName(preset)) == true;
        if (item.SwitchParts.Count == 0)
        {
            var hides = pieces.Any(p => p.Parts.Any(n => p.IsOff(n.Id)));
            bool there;
            try
            {
                there = _live.SwitchesIn(_sources!, item).Keys.Except(OthersToggles(preset)).Any();
            }
            catch (Exception ex)
            {
                _itemMessage = "The options of this mod can not be read, see the log.";
                _logger.Error($"Reading the toggles of {item.Mod} failed: {ex}");
                return;
            }

            // Everything was unticked: the toggles go. Parts that are hidden here have to stay hidden without them.
            if (there)
            {
                if (hides && hasFit)
                    AddToMod(preset, pieces);
                else
                    ChangeMod(item, () => _live.RemoveSwitches(_sources!, item, OthersToggles(preset)));
                return;
            }

            // Nothing ticked, but some parts were hidden by clicking them: those are the ones to make toggles for.
            foreach (var piece in pieces)
            {
                var toggles = TogglesOf(piece);
                foreach (var toggle in toggles.Skip(toggles.Count > 1 ? 1 : 0).Where(t => IsHiddenHere(piece, t)))
                    item.SwitchParts[toggle.Attribute] = toggle.Name["Hide ".Length..];
            }

            if (item.SwitchParts.Count == 0)
            {
                _itemMessage = "Tick a part under Make toggles first, then press Save toggles in mod.";
                return;
            }

            _clothes.Save(preset);
        }

        if (hasFit && pieces.Any(p => TogglesOf(p).Any(t => item.SwitchParts.ContainsKey(t.Attribute) && IsHiddenHere(p, t))))
        {
            AddToMod(preset, pieces);
            return;
        }

        var switches = new List<PartSwitch>();
        var (dropped, hidden) = (new HashSet<string>(), new HashSet<string>());
        foreach (var piece in pieces)
        {
            foreach (var toggle in TogglesOf(piece))
            {
                if (!item.SwitchParts.TryGetValue(toggle.Attribute, out var name))
                {
                    dropped.Add(toggle.Attribute);
                    continue;
                }

                switches.Add(name.Trim() is { Length: > 0 } given ? toggle with { Name = $"Hide {given}" } : toggle);
                if (IsHiddenHere(piece, toggle))
                    hidden.Add(toggle.Attribute);
            }

            // Toggles had numbers instead of the code of their part before, and those can mean another part now.
            dropped.UnionWith(Enumerable.Range(1, 32).Select(n => ModelMeshLoader.SwitchAttribute(piece.Key, $"{n}")).Where(a => !item.SwitchParts.ContainsKey(a)));
        }

        // Another save of the same mod can still use them.
        dropped.ExceptWith(OthersToggles(preset));
        ChangeMod(item, () => _live.SaveToggles(_sources!, item, switches.DistinctBy(s => s.Attribute).ToList(), dropped, hidden));
        _mods.Remove(item.Mod);
        LoadItems(true);
    }

    /// <summary>The fits saved in the mod, to turn on, off or delete.</summary>
    private readonly Dictionary<string, (long Until, SculptLive.ModSettings? Settings)> _penumbraSettings = new();

    private SculptLive.ModSettings? PenumbraSettings(SculptItem item)
    {
        var now = Environment.TickCount64;
        if (_penumbraSettings.TryGetValue(item.Mod, out var known) && now < known.Until)
            return known.Settings;

        SculptLive.ModSettings? settings = null;
        try
        {
            settings = _live.SettingsOf(_sources!, item);
        }
        catch (Exception ex)
        {
            _logger.Debug($"Asking Penumbra for the options of {item.Mod} failed: {ex.Message}");
        }

        _penumbraSettings[item.Mod] = (now + 1000, settings);
        return settings;
    }

    /// <summary>The options of the mod in Penumbra itself, to switch them from here. Like the list in Penumbra.</summary>
    /// <returns>Whether it said which size is closest to your body.</returns>
    private bool DrawPenumbraOptions(ClothesPreset preset, SculptItem item)
    {
        Step("2. Size of the clothes");
        {
            CtrlHelper.AddHoverText("Two places, two jobs:\n1. Size, here: the size of the mod. It is set in Penumbra too, so you wear it in the game.\n2. Parts of the mod, at the top right of the view: which parts are shown, only in the view.\n\nChanging the size also changes the view, and the clothes are shown as that size.");
        }

        if (PenumbraSettings(item) is not { } settings)
        {
            NeuroStyle.Note("Penumbra does not know this mod.");
            return false;
        }

        // The view can show other options than the game, such as the size that was picked for the body.
        var view = ViewOptions(item);
        var sizes = settings.Groups.Where(g => SculptSize.IsSizeGroup(g.Name, g.Options, g.OnlyOne)).ToList();
        var apart = view == null ? [] : sizes.Where(g => view.ContainsKey(g.Name) && !Same(view[g.Name], settings.Chosen.GetValueOrDefault(g.Name) ?? [])).Select(g => g.Name).ToList();
        var told = apart.Count > 0;
        if (apart.Count > 0)
        {
            NeuroStyle.Note($"Closest to your body: {string.Join(", ", apart.SelectMany(g => view![g]))}. You wear another size in the game.");
            var half = WideButton(2);
            if (NeuroStyle.Button("Wear this size", "viewtogame", NeuroStyle.Selected, half))
            {
                foreach (var group in apart)
                    ChangePenumbra(item, () => _live.SetOptions(_sources!, item, group, view![group]));
            }
            CtrlHelper.AddHoverText("Chooses this size in Penumbra, so your character wears what you see here.");
            Im.Line.Same();
            if (NeuroStyle.Button("Keep the game's", "gametoview", NeuroStyle.Choice, half))
                UseGameOptions(preset, item);
            CtrlHelper.AddHoverText("Shows the size and options your character wears in the game here in the view.");
        }

        var enabled = settings.Enabled;
        if (CtrlHelper.Checkbox("The mod is on###modon", ref enabled))
            ChangePenumbra(item, () => _live.SetEnabled(_sources!, item, enabled));
        CtrlHelper.AddHoverText("The same as the tick of this mod in Penumbra, for the collection your character uses.");
        if (sizes.Count == 0)
        {
            NeuroStyle.Note("This mod has only 1 size.");
            NeuroStyle.Note("Parts: Parts of the mod, top right of the view.");
            return told;
        }

        if (NeuroStyle.Button("Find my size", "size", NeuroStyle.Selected, WideButton(1)))
        {
            _findSize = preset.Id;
            _fitAfterLoad = preset;
            LoadItems();
        }
        CtrlHelper.AddHoverText("Compares all sizes of this mod with your body and shows the closest one. It does not fit it.\nThis also happens by itself when you load a mod for the first time.\nThen press Wear this size to wear it in the game too.");
        NeuroStyle.Note("Sizes are set in Penumbra too. Parts: Parts of the mod, top right of the view.");
        if (_mods.TryGetValue(item.Mod, out var made) && sizes.Any(g => (settings.Chosen.GetValueOrDefault(g.Name) ?? []).Concat(view?.GetValueOrDefault(g.Name) ?? []).Any(o => made.IsRetargeted(g.Name, o))))
        {
            using (Im.Color.Push(ImGuiColor.Text, NeuroStyle.Wrong))
                Im.TextWrapped("This size was made by Proteus and has wrinkles in it. Pick a size of the maker below, or press Find my size, and fit again."u8);
        }

        foreach (var (name, options, onlyOne) in sizes)
        {
            using var id = Im.Id.Push(name);
            using var tree = Im.Tree.Node($"{name}###group", TreeNodeFlags.DefaultOpen);
            if (!tree)
                continue;

            var chosen = settings.Chosen.GetValueOrDefault(name) ?? [];
            for (var o = 0; o < options.Length; o++)
            {
                var option = options[o];
                var on = chosen.Contains(option);
                if (onlyOne)
                {
                    if (Im.RadioButton($"{option}###o{o}", on) && !on)
                        ChangePenumbra(item, () => _live.SetOptions(_sources!, item, name, [option]), preset, name, [option]);
                }
                else if (CtrlHelper.Checkbox($"{option}###o{o}", ref on))
                {
                    var now = on ? [.. chosen, option] : chosen.Where(c => c != option).ToList();
                    ChangePenumbra(item, () => _live.SetOptions(_sources!, item, name, now), preset, name, now);
                }
            }
        }

        return told;
    }

    /// <summary>What the view uses in every group that changes the clothes: chosen here, or else what the mod starts with.</summary>
    private Dictionary<string, List<string>>? ViewOptions(SculptItem item)
    {
        if (!_mods.TryGetValue(item.Mod, out var mod))
            return null;

        var defaults = mod.Defaults();
        return mod.Groups.ToDictionary(g => g.Name, g => item.Options.GetValueOrDefault(g.Name) ?? defaults.GetValueOrDefault(g.Name) ?? []);
    }

    private static bool Same(List<string> a, List<string> b)
        => a.Count == b.Count && a.All(b.Contains);

    private void UseGameOptions(ClothesPreset preset, SculptItem item)
    {
        _foundSizes.Remove(preset.Id);
        item.Options = PenumbraOptions(item) ?? new();
        Save(preset);
        _fitAfterLoad = preset;
        LoadItems();
    }

    /// <param name="preset">With a group: the view takes the same choice.</param>
    private void ChangePenumbra(SculptItem item, Func<string> change, ClothesPreset? preset = null, string? group = null, List<string>? options = null)
    {
        try
        {
            var problem = change();
            if (problem.Length > 0)
                _itemMessage = problem;
            else if (preset != null && group != null && options != null && _mods.TryGetValue(item.Mod, out var mod) && mod.Groups.Any(g => g.Name == group))
            {
                _foundSizes.Remove(preset.Id);
                item.Options[group] = options;
                Save(preset);
                _fitAfterLoad = preset;
                LoadItems();
            }
        }
        catch (Exception ex)
        {
            _itemMessage = "Penumbra did not answer, see the log.";
            _logger.Error($"Changing the options of {item.Mod} in Penumbra failed: {ex}");
        }

        _penumbraSettings.Remove(item.Mod);
        _modFits.Remove(item.Mod);
    }

    private void DrawInMod(ClothesPreset preset, SculptItem item, List<SculptPiece> pieces, bool ready)
    {
        var fits = FitsOf(item);
        if (fits == null || !Im.Tree.Header($"Saved in the mod ({fits.Options.Count})###savedfits", TreeNodeFlags.DefaultOpen))
            return;

        if (fits.Options.Count > 0)
            NeuroStyle.Note("Neuro fits. Tick one to wear it, click a name to change it.");
        if (fits.Options.Count > 0 && !fits.Enabled)
            NeuroStyle.Note("The mod is off in Penumbra.");
        foreach (var name in fits.Options)
        {
            using var id = Im.Id.Push(name);
            if (DeleteButton("X", $"fit{preset.Id}{name}", new Vector2(60f * ImGuiHelpers.GlobalScale, 0)))
                ChangeMod(item, () => _live.DeleteFromMod(_sources!, item, name));
            CtrlHelper.AddHoverText("Deletes this saved fit from the mod: click twice, or Ctrl+click.\nThe rest of the mod stays.");
            Im.Line.Same();
            var on = fits.On == name;
            if (CtrlHelper.Checkbox("###on", ref on))
                ChangeMod(item, () => _live.TurnOn(_sources!, item, on ? name : ModOptionWriter.Off));
            CtrlHelper.AddHoverText($"{name}\n\nTicked: your character wears this fit.\nNot ticked: you see the clothes as the mod came.\nOnly one fit can be on at a time.");
            Im.Line.Same();
            if (DrawName($"fit{item.Mod}{name}", name) is { } renamed)
                RenameFit(item, name, renamed);
            CtrlHelper.AddHoverText("Click to type another name. It changes in Penumbra too.");
        }

        DrawTogglesInMod(item);
        Im.Line.Spacing();
        using (Im.Disabled(!ready || pieces.Count == 0 || !item.IsChanged && item.SwitchParts.Count == 0))
        {
            Im.Item.SetNextWidthFull();
            Im.Input.Text("##newfit"u8, ref _newFit, "Name of a new fit..."u8, maxLength: 64);
            if (NeuroStyle.Button("Save as a new fit", "newfit", NeuroStyle.Selected, WideButton(1)))
                SaveNewFit(preset, pieces, fits.Options);
        }
        CtrlHelper.AddHoverText("Adds the clothes as you see them now as one more Neuro fit.\nThe fits that are in the mod already stay as they are.\n\nChange something first: fit the clothes, use a brush, hide a part or tick a toggle.");
        if (fits.Options.Contains(SculptLive.OptionName(preset)))
            NeuroStyle.Note($"The other save buttons update \"{SculptLive.OptionName(preset)}\".");
    }

    private void ChangeMod(SculptItem item, Func<string> change)
    {
        try
        {
            _itemMessage = change();
        }
        catch (Exception ex)
        {
            _itemMessage = "That did not work, see the log.";
            _logger.Error($"Changing the fits in {item.Mod} failed: {ex}");
        }

        _modFits.Remove(item.Mod);
        _modSwitches.Remove(item.Mod);
        FindModsWithFits();
    }

    private readonly Dictionary<string, Dictionary<string, string>> _modSwitches = new();
    private (string Id, string Text) _typing;
    private string _newFit = string.Empty;

    /// <summary>The toggles in a mod by attribute. Read again after every change made here.</summary>
    private Dictionary<string, string> SwitchesOf(SculptItem item)
    {
        if (_modSwitches.TryGetValue(item.Mod, out var known))
            return known;

        try
        {
            known = _live.SwitchesIn(_sources!, item);
        }
        catch (Exception ex)
        {
            known = [];
            _logger.Debug($"Reading the toggles of {item.Mod} failed: {ex.Message}");
        }

        return _modSwitches[item.Mod] = known;
    }

    /// <summary>A field with a name in it. Only counts as changed when the user is done typing.</summary>
    /// <returns>The new name, or null as long as there is none.</returns>
    private string? DrawName(string id, string name)
    {
        var text = _typing.Id == id ? _typing.Text : name;
        Im.Item.SetNextWidthFull();
        if (Im.Input.Text($"##{id}", ref text, "Name..."u8, maxLength: 64))
            _typing = (id, text);
        if (!Im.Item.DeactivatedAfterEdit)
            return null;

        _typing = default;
        return text.Trim() is { Length: > 0 } given && given != name ? given : null;
    }

    /// <summary>Gives a fit in a mod another name. Saves that go to this fit follow along.</summary>
    public string RenameFit(SculptItem item, string fit, string name)
    {
        if (_sources is not { } sources)
            return "Your character is not loaded yet.";

        var saves = _clothes.Presets.Where(c => c.Item.Mod == item.Mod && SculptLive.OptionName(c) == fit).ToList();
        if (_clothes.Presets.Any(c => c.Item.Mod == item.Mod && !saves.Contains(c) && SculptLive.OptionName(c).Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
            return _itemMessage = $"Another save of this mod is called \"{name.Trim()}\" already. Pick another name.";
        var message = string.Empty;
        ChangeMod(item, () =>
        {
            (var done, message) = _live.RenameFit(sources, item, fit, name);
            foreach (var save in done ? saves : [])
            {
                save.FitName = name.Trim();
                _clothes.Save(save);
            }

            return message;
        });
        return message.Length > 0 ? message : _itemMessage;
    }

    /// <summary>Saves the clothes as they are in the view next to the fits that are in the mod already.</summary>
    private void SaveNewFit(ClothesPreset preset, List<SculptPiece> pieces, List<string> there)
    {
        var wanted = _newFit.Trim() is { Length: > 0 } typed && !typed.Equals(ModOptionWriter.Off, StringComparison.OrdinalIgnoreCase) ? typed : preset.Name.Trim();
        // Another save can be about to use a name too.
        var taken = there.Concat(_clothes.Presets.Where(c => c != preset && c.Item.Mod == preset.Item.Mod).Select(SculptLive.OptionName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = wanted;
        for (var n = 2; taken.Contains(name); n++)
            name = $"{wanted} {n}";

        var before = preset.FitName;
        preset.FitName = name;
        if (AddToMod(preset, pieces))
        {
            _newFit = string.Empty;
            _clothes.Save(preset);
        }
        else
        {
            preset.FitName = before;
        }
    }

    /// <summary>The toggles that are in the mod, to rename or delete.</summary>
    private void DrawTogglesInMod(SculptItem item)
    {
        var toggles = SwitchesOf(item);
        if (toggles.Count == 0)
            return;

        NeuroStyle.Note("Toggles. Click a name to change it.");
        foreach (var (attribute, name) in toggles)
        {
            using var id = Im.Id.Push(attribute);
            var delete = DeleteButton("X", $"toggle{item.Mod}{attribute}", new Vector2(60f * ImGuiHelpers.GlobalScale, 0));
            CtrlHelper.AddHoverText("Deletes this toggle from the mod: click twice, or Ctrl+click.\nThe part itself stays, and shows again in the game.");
            Im.Line.Same();
            Im.Text("Hide"u8);
            Im.Line.Same();
            var renamed = DrawName($"toggle{item.Mod}{attribute}", name.StartsWith("Hide ", StringComparison.Ordinal) ? name["Hide ".Length..] : name);
            CtrlHelper.AddHoverText("Type your own name. Bow becomes Hide Bow in Penumbra.");
            if (!delete && renamed == null)
                continue;

            ChangeMod(item, () =>
            {
                var (done, message) = _live.ChangeSwitch(_sources!, item, attribute, delete ? null : $"Hide {renamed}");
                foreach (var save in done ? _clothes.Presets.Where(c => c.Item.Mod == item.Mod && c.Item.SwitchParts.ContainsKey(attribute)).ToList() : [])
                {
                    if (delete)
                        save.Item.SwitchParts.Remove(attribute);
                    else
                        save.Item.SwitchParts[attribute] = renamed!;
                    _clothes.Save(save);
                }

                return message;
            });
            return;
        }
    }

    private void DrawPiece(ClothesPreset preset, SculptItem item, SculptPiece piece)
    {
        var fitted = item.Fitted.Contains(piece.Key) ? SureScore(piece) is { } sure ? $", fitted {sure:F0}%" : ", fitted" : string.Empty;
        if (NeuroStyle.Button($"{piece.Label}{fitted}", $"piece{piece.Key}", piece == _piece ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
        {
            // Only picked here. Shaping it by hand is in the Brush tab, where the brushes can be seen.
            Pick(piece == _piece ? null : piece);
        }

        CtrlHelper.AddHoverText("Click this piece, then press Refit this below it.\nTo shape it by hand, use the Brush tab at the top." + SureText(piece));
        if (Im.Item.Hovered() && !item.Hidden.Contains(piece.Key))
            _lit = (piece, -1, SculptGroup.None);
        if (piece != _piece)
            return;

        var inMod = item.Mod.Length > 0 && _sources != null;
        using (Im.Disabled(!piece.CanFit || _fitting || _painting || _loadingItems || _mesh == null))
        {
            if (NeuroStyle.Button("Refit this", $"refit{piece.Key}", NeuroStyle.Selected, WideButton(1) with { Y = NeuroStyle.TallButton }))
                Fit([piece], inMod ? preset : null);
        }
        CtrlHelper.AddHoverText(!piece.CanFit ? piece.FollowsHead ? "Hair, hats and earrings are not fitted like clothes.\nThey follow the sculpt of your head by themselves, here and in the game. Shape your head in the NeuroSculpt tab." : "This sits on your head, so there is nothing to fit."
            : inMod ? "One click and it is done: fits only this piece to your body and saves it into the mod.\nThe original stays in the mod, so you can always go back."
            : "One click and it is done: fits only this piece to your body.");
        if (!Settings.Advanced)
            return;

        var half = WideButton(2);
        if (NeuroStyle.Button("Move whole", $"whole{piece.Key}", _shaping ? NeuroStyle.Choice : NeuroStyle.Selected, half))
        {
            (_shaping, _spot) = (false, -1);
            if (!UsesGizmo)
                _tool = SculptTool.Move;
        }
        CtrlHelper.AddHoverText("Moves the whole piece without changing its shape.\nPick Move, Rotate or Scale under Brush, then drag the arrows or rings in the corner of the view.");
        Im.Line.Same();
        if (NeuroStyle.Button("Shape it", $"shape{piece.Key}", _shaping ? NeuroStyle.Selected : NeuroStyle.Choice, half))
            (_shaping, _spot, _brushTab) = (true, -1, true);
        CtrlHelper.AddHoverText("Opens the Brush tab, to change the shape of this piece with the brushes, the same way as on the skin.\nGood for fixing a small spot where skin pokes through.");

        using (Im.Disabled(!item.Places.ContainsKey(piece.Key)))
        {
            if (Im.Button("Put back##putback"u8, WideButton(1)))
            {
                Remember(item, piece.Key, item.Places.GetValueOrDefault(piece.Key));
                item.Places.Remove(piece.Key);
                _itemsVersion++;
                Save(preset);
            }
        }
        CtrlHelper.AddHoverText("Undoes moving, turning and scaling of this piece.\nChanges made with the brushes and the fit stay.");
    }

    private void Pick(SculptPiece? piece)
        => (_piece, _spot, _shaping) = (piece, -1, false);

    private void DrawOriginalLook()
        => Settings.FitOriginal = DrawSlider("Original look", "##fitoriginal", Settings.FitOriginal, $"{Settings.FitOriginal:F0} of 100", 0f, 100f,
            "How much the clothes keep the look their maker gave them.\n\n"
          + "High: folds and lines stay as they were. The clothes can lie a tiny bit further from your skin.\n"
          + "Low: the clothes follow every little bump of your body, so they look painted on.\n\n"
          + "Not sure? Leave it at 100, that is closest to the original.\nIt does nothing until you fit the clothes again.");

    private void DrawFitSettings()
    {
        Settings.FitGap = DrawSlider("Gap", "##fitgap", Settings.FitGap, $"{Settings.FitGap:F1} mm", 0.5f, 10f,
            "The smallest space between your skin and the clothes.\n\n"
          + "Higher: use this if your skin pokes through while you move.\nLower: closer to your skin.\n\nNot sure? Leave it at 2 mm. Then fit the clothes again.");
        Settings.FitSnug = DrawSlider("Snug", "##fitsnug", Settings.FitSnug, $"{Settings.FitSnug:F0} of 100", 0f, 100f,
            "How much loose clothes are pulled towards your skin.\n\n"
          + "0 to 50: they hang as loose as the maker made them, if the mod shows what body they were made for.\nAbove 50: tighter than the maker made them.\n\n"
          + "For the original look, stay at 50 or lower. Then fit the clothes again.");
    }

    /// <summary>Fits pieces to the body in the view, starting from the shape they have now.</summary>
    /// <param name="save">Save these clothes into their mod afterwards.</param>
    private void Fit(List<SculptPiece> pieces, ClothesPreset? save = null)
    {
        TakeStored(true);
        _fitting = true;
        _saveAfterFit = save;
        _itemMessage = string.Empty;

        // Clothes that follow the sculpt do so on top of the fit, so they are fitted to the body without it.
        // Jewelry does not follow it, so that is fitted to the sculpted body.
        // All clothes in the view are fitted to the same body. Clothes saved for another body wait until they are opened alone.
        var owners = pieces.Select(p => OpenClothes.FirstOrDefault(c => c.Item == p.Item)?.Body?.Key).Distinct().ToList();
        if (BodyMesh is not { } fitBody || owners.Any(o => o != WantedBody?.Key))
        {
            _fitting = false;
            _saveAfterFit = null;
            _itemMessage = "These clothes are for another body than the ones in the view. Put the others away first to fit them.";
            return;
        }

        var (body, follow, gap, snug, original) = (fitBody, Settings.ClothesFollow, Settings.FitGap * 0.001f, Settings.FitSnug * 0.01f, Settings.FitOriginal * 0.01f);

        // Fitting a fit again would pile up, and other settings would hardly show. What was made with the brushes is kept.
        // From how the mod came, unless it was changed by hand since the last fit. Fitting fitted clothes again makes them wrinkly.
        var fresh = pieces.Where(p => !p.Shape.IsChanged || p.Item.FitMarks.ContainsKey(p.ShapeKey)).ToHashSet();
        Task.Run(() =>
        {
            var results = new List<(SculptPiece, SculptFitResult, bool)>();
            try
            {
                foreach (var group in pieces.GroupBy(p => !(follow && p.FollowsSkin && body.IsChanged)))
                {
                    var fit = new SculptFit(body, group.Key);
                    if (!fit.IsEmpty)
                        results.AddRange(group.Select(p => (p, SculptBestFit.Fit(fit, p, body, group.Key, gap, snug, original, fresh.Contains(p)), fresh.Contains(p))));
                }
            }
            catch (Exception ex)
            {
                results.Clear();
                _logger.Error($"Fitting clothes failed: {ex}");
            }

            _fitted = results;
        });
    }

    private void TakeFit(List<(SculptPiece Piece, SculptFitResult Result, bool Fresh)> results)
    {
        var failed = results.Count == 0;
        results = results.Where(r => _pieces.Contains(r.Piece)).ToList();
        if (results.Count == 0)
        {
            (_fitting, _saveAfterFit) = (false, null);
            _itemMessage = failed ? "Fitting failed, see the log." : "The clothes were loaded again while fitting. Please click it once more.";
            return;
        }

        // Still counts as fitting until the shapes are packed.
        foreach (var (piece, result, _) in results)
            piece.Shape.Apply(result.Offsets);
        _itemsVersion++;
        _packing = (results, Task.WhenAll(results.Select(r => PackLater(r.Piece))));
    }

    private (List<(SculptPiece Piece, SculptFitResult Result, bool Fresh)> Results, Task<string[]> Packs)? _packing;

    private void FinishFit()
    {
        if (_packing is not { Packs.IsCompleted: true } packed || _moving || _painting)
            return;

        _packing = null;
        _fitting = false;
        var save = _saveAfterFit;
        _saveAfterFit = null;
        if (packed.Packs.IsFaulted)
        {
            _itemMessage = "Fitting failed, see the log.";
            _logger.Error($"Packing fitted clothes failed: {packed.Packs.Exception}");
            LoadItems(true);
            return;
        }

        var (results, packs) = (packed.Results, packed.Packs.Result);
        var (before, after) = (0, 0);
        for (var i = 0; i < results.Count; i++)
        {
            var (piece, result, fresh) = results[i];
            piece.Item.Fitted.Add(piece.Key);
            StoreShape(piece, packs[i]);

            // Only if it started from how the mod came, or brush work from before would be lost the next time.
            if (fresh)
                piece.Item.MarkFit(piece.ShapeKey);
            else
                piece.Item.FitMarks.Remove(piece.ShapeKey);
            (before, after) = (before + result.InsideBefore, after + result.InsideAfter);
        }

        foreach (var preset in OpenClothes.Where(c => results.Any(r => r.Piece.Item == c.Item)))
            Save(preset);
        _itemsVersion++;
        _itemMessage = before == 0 ? "Fitted. Nothing was inside your body." : $"Fitted. Spots inside your body: {before} before, {after} now.";
        if (save == null || !OpenClothes.Contains(save))
            return;

        AddToMod(save, _pieces.Where(p => p.Item == save.Item).ToList(), _itemMessage + " ");
    }

    // A shape made with the brushes that is being packed in the background, to be saved after that.
    private (SculptPiece Piece, Task<string> Pack)? _storing;

    /// <summary>Packs the shape of a piece as it is now, in the background. Empty if it is the original.</summary>
    private static Task<string> PackLater(SculptPiece piece)
    {
        var later = piece.Shape.ToPointsLater();
        return Task.Run(() => later() is { Count: > 0 } points ? SculptField.Pack(points) : string.Empty);
    }

    private static void StoreShape(SculptPiece piece, string pack)
    {
        if (pack.Length > 0)
            piece.Item.Shapes[piece.ShapeKey] = pack;
        else
            piece.Item.Shapes.Remove(piece.ShapeKey);
    }

    private void StoreLater(SculptPiece piece)
    {
        // Of strokes on the same piece only the last one counts.
        if (_storing is { } other && other.Piece != piece)
            TakeStored(true);
        _storing = (piece, PackLater(piece));
    }

    /// <summary>Saves what was made with the brushes once it is packed.</summary>
    /// <param name="wait">Do not go on without it. For everything that reads or changes the saved shapes.</param>
    private void TakeStored(bool wait = false)
    {
        if (_storing is not var (piece, pack) || !wait && !pack.IsCompleted)
            return;

        _storing = null;
        try
        {
            StoreShape(piece, pack.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            _itemMessage = "Saving the clothes failed, see the log.";
            _logger.Error($"Packing the shape of {piece.Key} failed: {ex}");
            return;
        }

        // Changed by hand: the next fit keeps this work. Undone back to how a fit made it: it is that fit again,
        // so the next fit starts over from how the mod came.
        var (item, key) = (piece.Item, piece.ShapeKey);
        if (item.FitMarks.TryGetValue(key, out var mark))
            _fitMarksBefore[(item, key)] = mark;
        item.FitMarks.Remove(key);
        if (_fitMarksBefore.TryGetValue((item, key), out var before))
        {
            item.FitMarks[key] = before;
            if (!item.IsJustFitted(key))
                item.FitMarks.Remove(key);
        }

        // Without any shape left, such as after undoing the fit, it is the original again.
        if (!item.Shapes.ContainsKey(key))
            item.Fitted.Remove(piece.Key);
        if (ClothesOf(item) is { } clothes)
            Save(clothes);
    }

    /// <summary>The toggles picked in other saves of the same mod. All saves share one group of them in Penumbra.</summary>
    private HashSet<string> OthersToggles(ClothesPreset preset)
        => _clothes.Presets.Where(c => c != preset && c.Item.Mod == preset.Item.Mod).SelectMany(c => c.Item.SwitchParts.Keys).ToHashSet();

    /// <summary>A model of a piece as it is saved: its hidden parts taken out, moved, fitted and brushed. Null if that changes nothing.</summary>
    /// <param name="bones">The body, to hang fitted pieces on the same bones. Null to leave the bones as the mod made them.</param>
    /// <param name="keep">Hidden parts that stay in the model, because a toggle hides them.</param>
    /// <param name="pbd">To make a model of another race fit this one.</param>
    private byte[]? Reshaped(SculptPiece piece, byte[] bytes, SculptLive.Sources sources, SculptFit? bones, PbdFile? pbd, HashSet<string>? keep = null)
    {
        var item = piece.Item;
        var hidden = item.Off.GetValueOrDefault(piece.ShapeKey) is { } off ? ModelMeshLoader.Hide(bytes, off.Where(o => keep?.Contains(o) != true).ToHashSet()) : null;
        var race = ModelMeshLoader.ModelRace(piece.Source.GamePath);
        var steps = race == sources.Race || race == 0 || sources.Race == 0 || pbd == null ? null : ModelMeshLoader.GetDeformers(pbd, sources.Race, race);
        var shape = item.Shapes.GetValueOrDefault(piece.ShapeKey) is { } saved ? new SculptField(SculptField.Unpack(saved), SculptGroup.Body) : null;
        var body = shape != null && item.Fitted.Contains(piece.Key) ? bones : null;
        var changed = ModelMeshLoader.Reshape(hidden ?? bytes, null, steps, sources.BoneParents, true, item.Places.GetValueOrDefault(piece.Key), shape, body) ?? hidden;
        return changed == null || body == null || item.Places.ContainsKey(piece.Key) ? changed : _live.WithRealSkin(changed, piece.Source.GamePath, sources, pbd);
    }

    /// <returns>Whether it is in the mod now.</returns>
    private bool AddToMod(ClothesPreset preset, List<SculptPiece> pieces, string before = "")
    {
        TakeStored(true);
        try
        {
            var sources = _sources!;
            var item = preset.Item;
            var bones = item.MatchBones && item.Fitted.Count > 0 ? new SculptFit(_live.LoadBody(sources), false) : null;
            PbdFile? pbd = null;
            if (sources.Race != 0 && _live.ReadFile(sources.Deformer, ModelMeshLoader.RacialDeformerPath) is { Length: > 0 } deformer)
                pbd = new PbdFile(deformer);

            var models = new Dictionary<string, byte[]>();
            var switches = new List<PartSwitch>();
            var hiddenHere = new HashSet<string>();
            var dropped = new HashSet<string>();
            foreach (var piece in pieces)
            {
                // Toggles had numbers instead of the code of their part before, and those can mean another part now.
                dropped.UnionWith(TogglesOf(piece).Select(t => t.Attribute).Concat(Enumerable.Range(1, 32).Select(n => ModelMeshLoader.SwitchAttribute(piece.Key, $"{n}")))
                    .Where(a => !item.SwitchParts.ContainsKey(a)));
            }

            foreach (var piece in pieces.Where(p => item.Changes(p.Key) || TogglesOf(p).Any(t => item.SwitchParts.ContainsKey(t.Attribute))))
            {
                if (ModOptionWriter.IsOurs(piece.Source.File) || _live.ReadFile(piece.Source.File, piece.Source.GamePath) is not { Length: > 0 } bytes)
                    continue;

                // A hidden part with a toggle stays in the model and gets its toggle ticked, or the toggle could never bring it back.
                var byToggle = TogglesOf(piece).Where(t => item.SwitchParts.ContainsKey(t.Attribute) && IsHiddenHere(piece, t)).ToList();
                hiddenHere.UnionWith(byToggle.Select(t => t.Attribute));
                if ((Reshaped(piece, bytes, sources, bones, pbd, byToggle.SelectMany(t => t.Parts).ToHashSet()) ?? (TogglesOf(piece).Any(t => item.SwitchParts.ContainsKey(t.Attribute)) ? bytes : null)) is not { } changed)
                    continue;

                var (listening, parts) = ModelMeshLoader.AddSwitches(changed, piece.Source.GamePath);
                var picked = parts.Where(t => item.SwitchParts.ContainsKey(t.Attribute))
                    .Select(t => item.SwitchParts[t.Attribute].Trim() is { Length: > 0 } given ? t with { Name = $"Hide {given}" } : t).ToList();
                switches.AddRange(picked);
                dropped.UnionWith(parts.Select(t => t.Attribute).Except(picked.Select(t => t.Attribute)));
                if (picked.Count > 0)
                    changed = listening;

                models[piece.Source.GamePath] = changed;
            }

            if (models.Count == 0)
            {
                _itemMessage = "There is nothing to save into the mod: your changes are for another size or option of it. Press Only fit and then Only save for this one.";
                return false;
            }

            // Another save of the same mod can still use them.
            dropped.ExceptWith(OthersToggles(preset));
            _itemMessage = before + _live.AddToMod(sources, preset, models, switches, dropped, hiddenHere);
            _modFits.Remove(item.Mod);
            _mods.Remove(item.Mod);
            _modSwitches.Remove(item.Mod);
            LoadItems(true);
            FindModsWithFits();
            return true;
        }
        catch (Exception ex)
        {
            _itemMessage = "Saving into the mod failed, see the log. If the option is in the mod already, press Reload Mod in Penumbra.";
            _logger.Error($"Adding an option to {preset.Item.Mod} failed: {ex}");
            return false;
        }
    }

    /// <summary>The options of the loaded mods, next to the list with parts.</summary>
    private void DrawOptionsMenu(float width)
    {
        Im.Item.SetNextWidth(width);
        using var combo = Im.Combo.Begin("##modOptions"u8, "Parts of the mod"u8, ComboFlags.HeightLargest);
        if (!combo)
        {
            CtrlHelper.AddHoverText("Show or hide every part of the mod, here and in the game, the same as in Penumbra.\n\nThe size is under Size, on the left.");
            return;
        }

        Im.Dummy(new Vector2(320f * ImGuiHelpers.GlobalScale, 0f));
        NeuroStyle.Note("Shows or hides parts here and in the game, as in Penumbra. The size is under Size, on the left.");
        using var wait = Im.Disabled(_fitting || _painting || _loadingItems);
        foreach (var preset in OpenClothes.Where(c => c.Item.Mod.Length > 0))
        {
            using var id = Im.Id.Push($"{preset.Id}");
            NeuroStyle.Note(preset.Name);
            if (NeuroStyle.Button("Open this mod in Penumbra", "penumbra", NeuroStyle.Choice, new Vector2(Im.ContentRegion.Available.X, 0)))
            {
                try
                {
                    if (!_live.OpenInPenumbra(preset.Item))
                        _itemMessage = "Penumbra could not open this mod.";
                }
                catch (Exception ex)
                {
                    _itemMessage = "Could not open Penumbra. Is it loaded?";
                    _logger.Error($"Opening a mod in Penumbra failed: {ex}");
                }
            }

            if (_mods.TryGetValue(preset.Item.Mod, out var mod) && mod.Groups.Count > 0)
                DrawOptions(preset, preset.Item, mod);
            else if (!_loadingItems)
                NeuroStyle.Note("This mod has no options for clothes.");
        }
    }

    private void DrawOptions(ClothesPreset preset, SculptItem item, ModModels mod)
    {
        if (Im.Button("Same as in the game##sync"u8, WideButton(1)))
            UseGameOptions(preset, item);
        CtrlHelper.AddHoverText("Shows the parts your character wears in the game, as chosen in Penumbra.\nParts you change below are changed in Penumbra too.");

        var defaults = mod.Defaults();
        for (var g = 0; g < mod.Groups.Count; g++)
        {
            using var id = Im.Id.Push($"group{g}");
            var group = mod.Groups[g];
            if (SculptSize.IsSizeGroup(group.Name, group.Options, group.OnlyOne))
                continue;
            var chosen = item.Options.GetValueOrDefault(group.Name) ?? defaults.GetValueOrDefault(group.Name) ?? [];
            List<string>? changed = null;
            Im.TextWrapped($"{group.Name}");
            if (group.OnlyOne)
            {
                Im.Item.SetNextWidthFull();
                using var combo = Im.Combo.Begin("##option"u8, $"{chosen.FirstOrDefault() ?? "(none)"}");
                if (!combo)
                    continue;

                for (var o = 0; o < group.Options.Length; o++)
                {
                    using var own = Im.Id.Push($"o{o}");
                    if (Im.Selectable($"{group.Options[o]}", chosen.Contains(group.Options[o])))
                        changed = [group.Options[o]];
                }
            }
            else
            {
                for (var o = 0; o < group.Options.Length; o++)
                {
                    var name = group.Options[o];
                    var on = chosen.Contains(name);
                    if (CtrlHelper.Checkbox($"{name}###o{o}", ref on))
                        changed = on ? [.. chosen, name] : chosen.Where(c => c != name).ToList();
                }
            }

            if (changed == null)
                continue;

            // The same in the game, so the view, Penumbra and what you wear always agree.
            var groupName = group.Name;
            var now = changed;
            ChangePenumbra(item, () => _live.SetOptions(_sources!, item, groupName, now));
            _foundSizes.Remove(preset.Id);
            item.Options[group.Name] = changed;
            Save(preset);
            _fitAfterLoad = preset;
            LoadItems();
        }
    }

    /// <summary>Loads all open clothes again.</summary>
    private void LoadItems(bool keepMessage = false)
    {
        TakeStored(true);
        var run = ++_itemRun;
        var message = keepMessage ? _itemMessage : string.Empty;
        RefreshWorn();
        SyncParts();
        var items = OpenClothes.Select(c => (c.Item, Copy: c.Item.Copy())).ToList();
        var (wanted, mesh, sculpted) = (OpenClothes.FirstOrDefault(c => c.Id == _findSize && c.Item.Mod.Length > 0), BodyMesh, !Settings.ClothesFollow);
        if (items.Count == 0 || _sources is not { } sources)
        {
            _loadingItems = false;
            TakeItems(new LoadedItems(run, [], new(), string.Empty));
            return;
        }

        _loadingItems = true;
        var (known, withHair) = (_mods, _stitchPage);
        Task.Run(() =>
        {
            var pieces = new List<SculptPiece>();
            var mods = new Dictionary<string, ModModels>();
            var problems = new List<string>();
            (Guid, SizePick?)? size = null;
            try
            {
                PbdFile? pbd = null;
                if (sources.Race != 0 && _live.ReadFile(sources.Deformer, ModelMeshLoader.RacialDeformerPath) is { Length: > 0 } bytes)
                    pbd = new PbdFile(bytes);

                var body = sources.Body.Select(b => b.GamePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var (item, copy) in items)
                {
                    try
                    {
                        List<ModModels.Model> models;
                        var modFiles = item.Mod.Length == 0 ? null : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        // Only the files of the mod itself, before those the character wears are added, for NeuroStitch.
                        IReadOnlyDictionary<string, string> own = sources.Files;
                        var told = new List<Newtonsoft.Json.Linq.JObject>();
                        if (item.Mod.Length == 0)
                        {
                            // Hair you wear is part of you, the same as in Sculpt, so it is not here a second time. In NeuroStitch things can be sewn onto it.
                            models = sources.Worn.Where(w => ModModels.IsItem(w.GamePath) && !body.Contains(w.GamePath) && (withHair || !w.GamePath.Contains("/obj/hair/", StringComparison.OrdinalIgnoreCase)))
                                .Select(w => new ModModels.Model(w.GamePath, ModOptionWriter.Untouched(w.Resolved), null)).ToList();
                        }
                        else
                        {
                            var mod = known.GetValueOrDefault(item.Mod) ?? new ModModels(Path.Combine(sources.ModFolder, item.Mod));
                            mods[item.Mod] = mod;
                            var options = mod.Defaults();
                            foreach (var (group, chosen) in copy.Options)
                                options[group] = chosen;
                            if (mesh != null && wanted?.Item == item)
                            {
                                var pick = FindSize(mod, options, mesh, sculpted, found => ModelMeshLoader.LoadItem(new SculptItem { Mod = item.Mod }, new Dictionary<string, string>(), found, pbd, sources.Race, sources.BoneParents, m => _live.ReadFile(m.File, m.GamePath), []));
                                size = (wanted.Id, pick);
                                options = pick?.Options ?? options;
                            }
                            models = mod.Find(options, all: modFiles, changes: told);
                            own = new Dictionary<string, string>(modFiles!, StringComparer.OrdinalIgnoreCase);
                            // The files of the mod win over those the character wears now, such as the same item without the mod.
                            foreach (var (gamePath, file) in sources.Files)
                                modFiles!.TryAdd(gamePath, file);
                        }

                        if (models.Count == 0)
                            problems.Add(item.Mod.Length == 0 ? "you wear nothing" : $"{item.Name} has no clothes, hats, jewelry or hair with these options");
                        var loaded = ModelMeshLoader.LoadItem(item, copy.Shapes, models, pbd, sources.Race, sources.BoneParents, m => _live.ReadFile(m.File, m.GamePath), problems, mods.GetValueOrDefault(item.Mod) is { } from ? from.WithSkin : null);
                        // The files of the mod first, then those the character uses.
                        var files = modFiles ?? sources.Files;
                        foreach (var piece in loaded)
                        {
                            (piece.Files, piece.Changes) = (own, told);
                            if (piece.Shape.IsChanged && copy.Shapes.GetValueOrDefault(piece.ShapeKey) is { } shape)
                                piece.Repacked = (shape, piece.Shape.ToPoints() is { Count: > 0 } points ? SculptField.Pack(points) : string.Empty);
                            piece.Update();
                            if (modFiles != null)
                                modFiles[piece.Source.GamePath.ToLowerInvariant()] = piece.Source.File;

                            // Hair is made of see-through cards, drawn solid they would make it look puffy. The same as in Sculpt.
                            if (piece.Part.Kind is "Hair" or "Face" or "Ear" or "Tail")
                            {
                                SeeThrough.Apply(piece.Part, piece.Source.GamePath, files, _live.ReadFile);
                                piece.Part.PrepareShades();
                            }
                        }

                        pieces.AddRange(loaded);
                    }
                    catch (Exception ex)
                    {
                        problems.Add($"{item.Name} could not be loaded");
                        _logger.Error($"Loading the mod {item.Mod} in the sculpt view failed: {ex}");
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add("loading failed, see the log");
                _logger.Error($"Loading clothes in the sculpt view failed: {ex}");
            }

            _loadedItems = new LoadedItems(run, pieces, mods, problems.Count == 0 ? message : $"Note: {string.Join(", ", problems.Take(3))}.", size);
        });
    }

    /// <summary>Not finding a size is no reason to not load the clothes.</summary>
    private SizePick? FindSize(ModModels mod, Dictionary<string, List<string>> options, SculptMesh mesh, bool sculpted, Func<List<ModModels.Model>, List<SculptPiece>> load)
    {
        try
        {
            return SculptSize.Closest(mod, options, mesh, sculpted, load);
        }
        catch (Exception ex)
        {
            _logger.Error($"Finding the closest size failed: {ex}");
            return null;
        }
    }

    private void TakeItems(LoadedItems loaded)
    {
        if (loaded.Size is var (sizeOf, size))
        {
            _findSize = Guid.Empty;
            if (size != null && _clothes.Find(sizeOf) is { } sized)
            {
                sized.Item.Options = size.Options;
                _foundSizes[sizeOf] = $"Size closest to your body: {string.Join(" + ", size.Names)}";
                Save(sized);
            }
        }

        // The same piece stays picked when only an option changed.
        var (item, key) = (_piece?.Item, _piece?.Key);
        (_pieces, _mods, _itemMessage) = (loaded.Pieces, loaded.Mods, loaded.Message);
        _piece = _pieces.FirstOrDefault(p => p.Item == item && p.Key == key);
        _spot = -1;
        _pointed = default;
        _shaping &= _piece != null;
        _pieceStart = -1;
        _itemsVersion++;
        var open = OpenClothes.Select(c => c.Item).ToHashSet();
        _moves.RemoveAll(m => !open.Contains(m.Item));
        _undoneMoves.RemoveAll(m => !open.Contains(m.Item));
        RepairShapes();
        _frame |= _focus != Guid.Empty && _pieces.Count > 0;
    }

    /// <summary>Version 0.1.1.7 saved wrong directions for thin fabric, which gave black marks. Storing a shape again makes them right.</summary>
    private void RepairShapes()
    {
        foreach (var preset in OpenClothes)
        {
            var repaired = false;
            foreach (var piece in _pieces.Where(p => p.Item == preset.Item))
            {
                var old = piece.Item.Shapes.GetValueOrDefault(piece.ShapeKey);
                if (old == null || piece.Repacked is not var (from, to) || from != old || to == old)
                    continue;

                // A fit that was not touched by hand stays marked as one, or the next fit would start from the fitted clothes and fit them twice.
                var justFitted = piece.Item.IsJustFitted(piece.ShapeKey);
                if (to.Length > 0)
                    piece.Item.Shapes[piece.ShapeKey] = to;
                else
                    piece.Item.Shapes.Remove(piece.ShapeKey);
                if (justFitted)
                    piece.Item.MarkFit(piece.ShapeKey);
                repaired = true;
            }

            if (repaired)
                _clothes.Save(preset);
        }
    }

    /// <summary>Takes over what was loaded, and lays clothes on the sculpted skin.</summary>
    private void UpdateItems(SculptMesh mesh)
    {
        TakeFollowed();
        if (_loadedItems is { } loaded && !_moving && !_painting)
        {
            _loadedItems = null;
            if (loaded.Run == _itemRun)
            {
                _loadingItems = false;
                TakeItems(loaded);
            }
        }

        FitToChangedBody();
        if (_fitAfterLoad is { } fresh && !_loadingItems && !_fitting && !_loading && BodyMesh != null)
        {
            _fitAfterLoad = null;
            // In NeuroStitch clothes stay as they are. Fitting is done in NeuroFit.
            if (_stitchPage)
                return;

            // Clothes are only fitted when Fit is pressed. The one exception is making many sizes, which was asked for with one click:
            // each of them is fitted and saved into the mod right after it is loaded.
            if (fresh.Id != _saveNext)
                return;

            var saveIt = fresh.Item.Mod.Length > 0 ? fresh : null;
            _saveNext = Guid.Empty;
            if (_pieces.Where(p => p.Item == fresh.Item && p.CanFit && !p.Shape.IsChanged).ToList() is { Count: > 0 } ready)
                Fit(ready, saveIt);
        }

        NextSize();

        if (_fitted is { } fitted && !_moving && !_painting)
        {
            _fitted = null;
            TakeFit(fitted);
        }

        FinishFit();

        if (_pieces.Count == 0)
            return;

        // While painting, only the piece itself changes. The rest waits for the end of the stroke.
        if (_painting)
        {
            if (_shaping)
                _piece?.Update();
            return;
        }

        // NeuroSculpt only shows the body, so clothes can wait until they are looked at.
        if (!_fitPage)
            return;

        var state = (mesh, mesh.Version, Settings.ClothesFollow, _pieces, _pieces.Sum(p => p.Shape.Version));
        if (_following == null && state != _followed)
        {
            _followed = state;
            if (Settings.ClothesFollow && mesh.IsChanged)
            {
                var (sculpt, pieces) = (mesh.ToPointsLater(), _pieces.Select(p => (Piece: p, Current: p.Shape.Current.ToArray())).ToList());
                _followingPieces = _pieces;
                _following = Task.Run(() =>
                {
                    var points = sculpt();
                    var (skin, head) = (new SculptField(points, SculptGroup.Body), new SculptField(points, SculptGroup.Face | SculptGroup.Ear | SculptGroup.Hair));
                    return pieces.Select(p => p.Piece.FindFollow(skin, head, p.Current)).ToArray();
                });
            }
            else
            {
                foreach (var piece in _pieces)
                    piece.TakeFollow(null);
                _itemsVersion++;
            }
        }

        // Not in parallel: while clothes are fitted, that would wait for its turn behind the fitting.
        foreach (var piece in _pieces)
            piece.Update();
    }

    /// <summary>Moves the clothes along with the skin once that was worked out in the background.</summary>
    private void TakeFollowed()
    {
        if (_following is not { IsCompleted: true } done)
            return;

        _following = null;
        // Other clothes were loaded meanwhile, so it is done again for those.
        if (_followingPieces != _pieces)
        {
            _followed = default;
            return;
        }

        if (done.IsFaulted)
        {
            _logger.Error($"Laying the clothes on the sculpt failed: {done.Exception}");
            return;
        }

        var follow = done.Result;
        for (var i = 0; i < _pieces.Count; i++)
            _pieces[i].TakeFollow(follow[i]);
        _itemsVersion++;
    }

    /// <summary>The game takes the bare feet away when shoes are worn, and the bare hands with gloves.</summary>
    private static bool ReplacesSkin(SculptPiece piece)
        => SculptCheck.Replaces(piece.Key) != null && !piece.Item.Hidden.Contains(piece.Key);

    private void StartMove(SculptPiece piece)
    {
        _moving = true;
        _moveStart = piece.Item.Places.GetValueOrDefault(piece.Key);
    }

    private void MovePiece(SculptPiece piece, Vector2 delta)
    {
        var place = piece.Place;
        var to = _gizmo.Drag(new BonePose(place.Move, place.Turn, place.Scale), delta, _scale);
        var move = to.Position.Length() > 2f ? Vector3.Normalize(to.Position) * 2f : to.Position;
        piece.Item.Places[piece.Key] = place with { Move = move, Turn = to.Rotation, Scale = to.Scale };
        _itemsVersion++;
    }

    private void FinishMove()
    {
        if (!_moving)
            return;

        _moving = false;
        _gizmo.Release();
        if (_piece == null || ClothesOf(_piece.Item) is not { } preset || _piece.Item.Places.GetValueOrDefault(_piece.Key) == _moveStart)
            return;

        Remember(_piece.Item, _piece.Key, _moveStart);
        Save(preset);
    }

    private void Remember(SculptItem item, string key, SculptPlace? before)
    {
        _moves.Add((item, key, before));
        _undoneMoves.Clear();
    }

    private void StepMove(List<(SculptItem Item, string Key, SculptPlace? Place)> from, List<(SculptItem Item, string Key, SculptPlace? Place)> to)
    {
        if (from.Count == 0)
            return;

        var (item, key, place) = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add((item, key, item.Places.GetValueOrDefault(key)));
        if (place == null)
            item.Places.Remove(key);
        else
            item.Places[key] = place;
        _itemsVersion++;
        if (ClothesOf(item) is { } preset)
            Save(preset);
    }

    private ClothesPreset? ClothesOf(SculptItem item)
        => _clothes.Presets.FirstOrDefault(c => c.Item == item);

    private void Save(ClothesPreset preset)
    {
        _clothes.Save(preset);
    }
}
