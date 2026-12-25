using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;
using NeuroStitch.Features.Posing;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Files;

namespace NeuroStitch.UI;

/// <summary>The pieces of the open mods: clothes, jewelry, hair, tails and ears on the body, that can be moved, shaped and fitted.</summary>
public sealed partial class ClothesView
{
    private const int MaxFound = 60;

    private sealed record LoadedItems(int Run, List<SculptPiece> Pieces, Dictionary<string, ModModels> Mods, string Message);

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

    // Clicking a part in the view hides it.
    private bool _hiding;

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SculptPiece, List<PartSwitch>> _toggles = new();

    /// <summary>The clothes to look at once they are loaded.</summary>
    private Guid _focus;

    private (Vector3 Seen, SculptPiece? Piece, int Part, int Object) _pointed;

    private bool MovesWhole
        => _piece != null && !_shaping;

    /// <summary>What the brushes work on now.</summary>
    private SculptMesh? Target
        => _piece != null && _shaping ? _piece.Shape : _mesh;

    // What you wear can not be saved in a mod, so it is only for stitching. Changes made to it before stay in reach.
    private List<ClothesPreset> OpenClothes
        => Settings.OpenClothes.Select(_clothes.Find).OfType<ClothesPreset>().Where(c => _stitchPage || c.Item.Mod.Length > 0 || c.Item.IsChanged).ToList();

    /// <summary>Nothing may be opened or deleted while clothes are fitted or painted.</summary>
    public bool IsBusy
        => _painting || _storing != null;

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
            _logger.Problem($"Listing the mods failed: {ex}");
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
                _logger.Problem($"Looking for saved fits failed: {ex}");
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
            FitDeleted(folder, fit);
            _modFits.Remove(folder);
            _modSwitches.Remove(folder);
            return answer;
        }
        catch (Exception ex)
        {
            _logger.Problem($"Deleting the fit {fit} from {folder} failed: {ex}");
            return "That did not work, see the log.";
        }
        finally
        {
            FindModsWithFits();
        }
    }

    /// <summary>Whether something of these clothes is gone when they are put away, as it is not saved in the mod.</summary>
    private bool IsUnsaved(ClothesPreset preset)
    {
        var item = preset.Item;
        var inMod = item.Mod.Length > 0 && _sources != null;
        return item.IsChanged && (!inMod || !preset.SavedOnce || preset.ChangedSince || FitsOf(item)?.Options.Contains(SculptLive.OptionName(preset)) != true);
    }

    /// <summary>Opens or closes a mod in the view, and remembers that for the next start.</summary>
    private void Open(ClothesPreset preset, bool open)
    {
        Settings.OpenClothes.Remove(preset.Id);
        Settings.Unfinished.Remove(preset.Id);
        if (open)
            Settings.OpenClothes.Add(preset.Id);
        else if (Settings.ShownClothes.Contains(preset.Id))
            _live.ShowClothes(Settings.ShownClothes.Where(c => c != preset.Id));
        _configuration.Save();
        LoadItems();

        // Nothing is kept here once it is put away: what is finished is in the mod.
        _clothes.Tidy(Settings);
        if (!open && _configuration.UISettings.FoldedSections.Remove($"clothes.{preset.Id}"))
            _configuration.Save();
    }

    /// <summary>The folders of the mods the character wears something of, for the top of the list.</summary>
    private HashSet<string> _listWorn = [];

    /// <summary>Opens or closes the list of mods. It is asked from Penumbra again every time.</summary>
    private void ToggleList()
    {
        _choosing = !_choosing;
        if (!_choosing)
            return;

        try
        {
            _modList = _live.Mods().Select(m => (m.Key, m.Value)).OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).ToList();
            RefreshWorn();
            _listWorn = _sources is { } sources
                ? sources.Worn.Where(w => ModModels.IsItem(w.GamePath)).Select(w => SculptLive.ModOf(sources, w.Resolved)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
        }
        catch (Exception ex)
        {
            _choosing = false;
            _itemMessage = "Could not ask Penumbra for your mods. Is it loaded?";
            _logger.Problem($"Listing the mods failed: {ex}");
        }
    }

    /// <summary>The list of mods, those you wear first.</summary>
    private void DrawList()
    {
        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchmod"u8, ref _search, "Search your mods..."u8, maxLength: 64);
        // With nothing open there is room for a long list.
        var height = OpenClothes.Count > 0 ? 200f * ImGuiHelpers.GlobalScale : MathF.Max(200f * ImGuiHelpers.GlobalScale, Im.ContentRegion.Available.Y * (_stitchPage ? 0.7f : 0.6f));
        using var list = Im.Child.Begin("modList"u8, new Vector2(0, height), true);
        if (!list)
            return;

        var found = _modList.Where(m => m.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase)).OrderBy(m => !_listWorn.Contains(m.Folder)).Take(MaxFound + 1).ToList();
        var worn = found.Count(m => _listWorn.Contains(m.Folder));
        for (var i = 0; i < Math.Min(found.Count, MaxFound); i++)
        {
            var (folder, name) = found[i];
            if (i == 0 && worn > 0)
                NeuroStyle.Note("You wear these now:");
            else if (i == worn && worn > 0)
                NeuroStyle.Note("All your other mods:");

            using var id = Im.Id.Push(folder);
            var picked = Im.Selectable($"{name}", false);
            CtrlHelper.AddHoverText(name);
            if (!picked)
                continue;

            _choosing = false;
            AddItem(folder, name);
        }

        if (found.Count > MaxFound)
            NeuroStyle.Note("Type to find more.");
        else if (found.Count == 0)
            NeuroStyle.Note("No mod with this name.");
    }

    /// <summary>Opens a mod with the options that are on in Penumbra. One that was open before comes back with its changes.</summary>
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
        _focus = added.Id;
        Open(added, true);
    }

    /// <summary>What was saved in the mod before: its toggles are ticked again, and a fit that was given another name is updated instead of adding one more.</summary>
    private void TakeFromMod(ClothesPreset preset)
    {
        try
        {
            foreach (var (attribute, name) in _live.SwitchesIn(_sources!, preset.Item))
                preset.Item.SwitchParts[attribute] = name.StartsWith("Hide ", StringComparison.Ordinal) ? name["Hide ".Length..] : name;

            // One made for another body has that body behind its name.
            if (_live.FindFits(_sources!, preset.Item).Options is [var only] && !only.StartsWith($"{preset.Name} (", StringComparison.OrdinalIgnoreCase))
                preset.FitName = only;
        }
        catch (Exception ex)
        {
            _logger.Problem($"Reading what is saved in {preset.Item.Mod} failed: {ex}");
        }

        _clothes.Save(preset);
    }

    /// <summary>Opens a mod in the view, as Load a mod does.</summary>
    public void OpenMod(string folder, string name)
    {
        if (_sources == null || IsBusy)
            return;

        _choosing = false;
        AddItem(folder, name);
        _focus = _clothes.Presets.FirstOrDefault(c => c.Item.Mod == folder)?.Id ?? Guid.Empty;
    }

    /// <summary>Parts of open mods as chosen in Penumbra now, so the view shows what is worn. Sizes stay as picked for the body.</summary>
    private void SyncParts()
    {
        if (_sources == null)
            return;

        foreach (var preset in OpenClothes.Where(c => c.Item.Mod.Length > 0))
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

    /// <summary>The options that are on in Penumbra, or null if it does not answer.</summary>
    private Dictionary<string, List<string>>? PenumbraOptions(SculptItem item)
    {
        try
        {
            return _live.ChosenOptions(_sources!.Collection, item.Mod, item.Name);
        }
        catch (Exception ex)
        {
            _logger.Problem($"Asking Penumbra for the options of a mod failed: {ex}");
            return null;
        }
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
                if (CtrlHelper.Checkbox($"{ViewerPartsMenu.PartTitle(piece, name)}###{part}", ref on))
                {
                    piece.Switch(part, on);
                    AfterHiding(preset);
                }
            }

            if (Im.Item.Hovered() && on)
                _lit = (piece, Array.FindIndex(piece.Part.PartNames, p => p.Id == part), SculptGroup.None);

            CtrlHelper.AddHoverText(byMod
                ? "The mod itself hides this part with the options you chose.\nTo see it, pick another one under Options of the mod, at the top right of the view."
                : "Show or hide this part of the clothes.\nIt is also hidden on your character once you save or try on the clothes.\n\nName in the file: " + name);
        }
    }

    /// <summary>Shows everything again that was hidden, of the body and of the clothes.</summary>
    private void ShowAllParts()
    {
        _shown = SculptGroup.All;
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
        var withMod = OpenClothes.Any(c => c.Item.Mod.Length > 0);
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

        var off = PartNames.Count(p => (_shown & p.Group) == 0) + (_mesh?.Pieces.Count(p => _hiddenBits.Contains((p.Group, p.Name))) ?? 0) + _pieces.Sum(p => p.Item.Hidden.Contains(p.Key) ? 1 : p.Parts.Count(n => p.IsOff(n.Id)));
        Im.Item.SetNextWidth(MathF.Min(width, MathF.Max(1f, Im.ContentRegion.Available.X)));
        using var combo = Im.Combo.Begin("##partsMenu"u8, off == 0 ? "Show / hide" : $"Show / hide ({off} off)", ComboFlags.HeightLargest);
        if (!combo)
        {
            CtrlHelper.AddHoverText("Hide ears, horns, clothes and more, here in the view.\nPoint at a name and that part lights up pink.");
            return;
        }

        using (Im.Disabled(_painting || _loadingItems))
        {
            if (NeuroStyle.Button("Show everything", "showall", NeuroStyle.Choice, new Vector2(Im.ContentRegion.Available.X, 0)))
                ShowAllParts();
            CtrlHelper.AddHoverText("Brings back everything you hid.");
            if (_pieces.Count > 0)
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

        if (_pieces.Count > 0)
            NeuroStyle.Note("Clothes");
        using (Im.Disabled(_painting || _loadingItems))
        {
            foreach (var preset in OpenClothes)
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
                    CtrlHelper.AddHoverText($"From: {preset.Name}\n\nTake the tick away to take it off, only here in the view.\nYour character in the game keeps it on.");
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

    private void AfterHiding(ClothesPreset preset)
    {
        _pieceStart = -1;
        _itemsVersion++;
        _pointed = default;
        Save(preset);
    }

    /// <summary>Shows which part is under the mouse, and hides it on a click.</summary>
    /// <returns>Whether there is something to click there.</returns>
    private bool PointAtPart(Vector3? seen, bool clicked)
    {
        if (seen is not { } place || _loadingItems)
        {
            _pointed = default;
            return false;
        }

        if (place != _pointed.Seen)
        {
            _pointed = (place, null, -1, -1);
            var best = 0.004f;
            foreach (var piece in _pieces.Where(p => !p.Item.Hidden.Contains(p.Key) && (!_partMode || _hiding || p == _piece)))
            {
                if (piece.PartAt(place) is { Part: >= 0 } found && found.Distance < best)
                    (best, _pointed) = (found.Distance, (place, piece, found.Part, found.Object));
            }
        }

        if (_pointed.Piece is not { } target || ClothesOf(target.Item) is not { } preset)
            return false;

        var (part, name, _) = target.Part.PartNames[_pointed.Part];
        name = ViewerPartsMenu.PartTitle(target, name);
        var one = _partMode && !_hiding;
        if (one && target.ObjectsOf(_pointed.Part).Names is { Length: > 1 } names)
            name += names.Length == 2 && names[0] == "Left" ? $" ({names[_pointed.Object].ToLowerInvariant()})" : " (this one)";
        if (clicked)
        {
            if (_hiding)
            {
                target.Switch(part, false);
                AfterHiding(preset);
            }
            else if (_partMode)
            {
                PickPart(target, _pointed.Part, target.ObjectsOf(_pointed.Part).Names.Length > 1 ? _pointed.Object : -1);
            }
            else
            {
                EditPiece(target);
            }
        }
        else
        {
            Im.Tooltip.Set(_hiding ? $"Click to hide: {name}" : _partMode ? $"Click to move: {name}\nCtrl+click: add it to what you picked" : $"Click to edit: {target.Label}");
            (_lit, _litObject) = ((target, _hiding || _partMode ? _pointed.Part : -1, SculptGroup.None), one ? _pointed.Object : -1);
        }

        return true;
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
            _logger.Problem($"Looking for the parts of {piece.Key} failed: {ex}");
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

        if (NeuroStyle.Button("Save toggles in mod", "savetoggles", NeuroStyle.Action, WideButton(1)))
        {
            SaveToggles(preset, item, pieces);
        }
        CtrlHelper.AddHoverText($"Puts the ticked toggles in the options of the mod in Penumbra, under \"{ModOptionWriter.SwitchGroup}\".\nOn: that part is hidden. Off: it shows again.\nParts you hid here become toggles by themselves if nothing is ticked.\n\nThey work by themselves: with every size, with or without a Neuro fit, and without this plugin.\nNo ticks here? Then this takes the toggles out again.");
    }

    /// <summary>Whether everything this toggle hides is hidden here already.</summary>
    private static bool IsHiddenHere(SculptPiece piece, PartSwitch toggle)
        => piece.Part.PartNames.Where(p => toggle.Parts.Contains(p.Id)).ToList() is { Count: > 0 } parts && parts.All(p => piece.IsOff(p.Id));

    /// <summary>Makes toggles in the mod for the parts that are hidden now. Hiding is also possible in a save, so it looks first which of the two is there.</summary>
    private void SaveToggles(ClothesPreset preset, SculptItem item, List<SculptPiece> pieces)
    {
        // Only when these clothes were saved in the mod from here: their hidden parts are cut out, and a toggle has to be able to show them.
        // An older version in the mod can have changes that are not in the view, so that one is never written over.
        var hasFit = preset.SavedOnce && FitsOf(item)?.Options.Contains(SculptLive.OptionName(preset)) == true;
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
                _logger.Problem($"Reading the toggles of {item.Mod} failed: {ex}");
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

    /// <summary>The settings of a mod in Penumbra. Remembered for a moment, as this is asked every frame.</summary>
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
    private void DrawPenumbraOptions(ClothesPreset preset, SculptItem item)
    {
        NeuroStyle.Note("Size and options");
        {
            CtrlHelper.AddHoverText("The size of the mod you want to edit. It is set in Penumbra too, so you wear it in the game.\nWhich parts are shown is under Options of the mod, at the top right of the view.");
        }

        if (PenumbraSettings(item) is not { } settings)
        {
            NeuroStyle.Note("Penumbra does not know this mod.");
            return;
        }

        // The view can show other options than the game, such as the size that was picked for the body.
        var view = ViewOptions(item);
        var sizes = settings.Groups.Where(g => SculptSize.IsSizeGroup(g.Name, g.Options, g.OnlyOne)).ToList();
        var apart = view == null ? [] : sizes.Where(g => view.ContainsKey(g.Name) && !Same(view[g.Name], settings.Chosen.GetValueOrDefault(g.Name) ?? [])).Select(g => g.Name).ToList();
        if (apart.Count > 0)
        {
            NeuroStyle.Note($"The view shows {string.Join(", ", apart.SelectMany(g => view![g]))}. You wear another size in the game.");
            var half = WideButton(2);
            if (NeuroStyle.Button("Wear this size", "viewtogame", NeuroStyle.Action, half))
            {
                foreach (var group in apart)
                    ChangePenumbra(item, () => _live.SetOptions(_sources!, item, group, view![group]));
            }
            CtrlHelper.AddHoverText("Chooses this size in Penumbra, so your character wears what you see here.");
            Im.Line.Same();
            if (NeuroStyle.Button("Show what I wear", "gametoview", NeuroStyle.Choice, half))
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
            return;
        }

        foreach (var (name, options, onlyOne) in sizes)
        {
            using var id = Im.Id.Push(name);
            var chosen = settings.Chosen.GetValueOrDefault(name) ?? [];
            // One line for each list of sizes: some mods have dozens of them.
            if (onlyOne)
            {
                NeuroStyle.Note(name);
                Im.Item.SetNextWidthFull();
                using var combo = Im.Combo.Begin("##size"u8, $"{(chosen.Count > 0 ? chosen[0] : "Pick a size")}", ComboFlags.HeightLarge);
                if (!combo)
                    continue;

                for (var o = 0; o < options.Length; o++)
                {
                    var on = chosen.Contains(options[o]);
                    if (Im.Selectable($"{options[o]}###o{o}", on) && !on)
                        ChangePenumbra(item, () => _live.SetOptions(_sources!, item, name, [options[o]]), preset, name, [options[o]]);
                }

                continue;
            }

            using var tree = Im.Tree.Node($"{name}###group", options.Length > 8 ? TreeNodeFlags.None : TreeNodeFlags.DefaultOpen);
            if (!tree)
                continue;

            for (var o = 0; o < options.Length; o++)
            {
                var option = options[o];
                var on = chosen.Contains(option);
                if (CtrlHelper.Checkbox($"{option}###o{o}", ref on))
                {
                    var now = on ? [.. chosen, option] : chosen.Where(c => c != option).ToList();
                    ChangePenumbra(item, () => _live.SetOptions(_sources!, item, name, now), preset, name, now);
                }
            }
        }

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
        item.Options = PenumbraOptions(item) ?? new();
        _clothes.Save(preset);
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
                item.Options[group] = options;
                _clothes.Save(preset);
                LoadItems();
            }
        }
        catch (Exception ex)
        {
            _itemMessage = "Penumbra did not answer, see the log.";
            _logger.Problem($"Changing the options of {item.Mod} in Penumbra failed: {ex}");
        }

        _penumbraSettings.Remove(item.Mod);
        _modFits.Remove(item.Mod);
    }

    /// <summary>The list of what was saved in this mod, to wear, rename or delete it.</summary>
    private void DrawInMod(ClothesPreset preset, SculptItem item, List<SculptPiece> pieces, bool ready)
    {
        var fits = FitsOf(item);
        // Before the first save there is only one way to save, the button above.
        if (fits == null || fits.Options.Count == 0 && SwitchesOf(item).Count == 0)
            return;

        if (!Im.Tree.Header($"Saved in the mod ({fits.Options.Count})###savedfits", TreeNodeFlags.DefaultOpen))
            return;

        if (fits.Options.Count > 0)
            NeuroStyle.Note("Your versions. Tick one to wear it, click a name to change it.");
        if (fits.Options.Count > 0 && !fits.Enabled)
            NeuroStyle.Note("The mod is off in Penumbra.");
        foreach (var name in fits.Options)
        {
            using var id = Im.Id.Push(name);
            if (DeleteButton("Delete", $"fit{preset.Id}{name}", new Vector2(60f * ImGuiHelpers.GlobalScale, 0)))
            {
                ChangeMod(item, () => _live.DeleteFromMod(_sources!, item, name));
                FitDeleted(item.Mod, name);
            }

            CtrlHelper.AddHoverText("Deletes this version from the mod: click twice, or Ctrl+click.\nThe rest of the mod stays.");
            Im.Line.Same();
            var on = fits.On == name;
            if (CtrlHelper.Checkbox("###on", ref on))
                ChangeMod(item, () => _live.TurnOn(_sources!, item, on ? name : ModOptionWriter.Off));
            CtrlHelper.AddHoverText($"{name}\n\nTicked: your character wears this version.\nNot ticked: you see the clothes as the mod came.\nOnly one version can be on at a time.");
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
            Im.Input.Text("##newfit"u8, ref _newFit, "Name of a new version..."u8, maxLength: 64);
            if (NeuroStyle.Button("Save as a new version", "newfit", NeuroStyle.Action, WideButton(1)))
                SaveNewFit(preset, pieces, fits.Options);
        }
        CtrlHelper.AddHoverText("Adds the clothes as you see them now as one more version.\nThe versions that are in the mod already stay as they are.\n\nChange something first: use a brush, move or hide a part, or tick a toggle.");
        if (fits.Options.Contains(SculptLive.OptionName(preset)))
            NeuroStyle.Note($"Save in the mod updates \"{SculptLive.OptionName(preset)}\".");
    }

    /// <summary>A save in a mod was taken back on another page, so what is known of that mod is old.</summary>
    public void ModChanged(string mod)
    {
        _modFits.Remove(mod);
        _mods.Remove(mod);
        _modSwitches.Remove(mod);
        // What is in the view may not be in the mod any more, so it counts as not saved, or closing would throw it away without a word.
        foreach (var preset in _clothes.Presets.Where(c => c.Item.Mod == mod).ToList())
            Save(preset);
        if (OpenClothes.Any(c => c.Item.Mod == mod))
            LoadItems(true);
        FindModsWithFits();
    }

    /// <summary>A version was deleted from a mod. Clothes that were saved in it are not in the mod any more, so they are kept.</summary>
    private void FitDeleted(string mod, string fit)
    {
        foreach (var preset in _clothes.Presets.Where(c => c.Item.Mod == mod && SculptLive.OptionName(c) == fit).ToList())
            Save(preset);
    }

    /// <summary>Does something with the saves in a mod, tells what came of it, and reads them again.</summary>
    private void ChangeMod(SculptItem item, Func<string> change)
    {
        try
        {
            _itemMessage = change();
        }
        catch (Exception ex)
        {
            _itemMessage = "That did not work, see the log.";
            _logger.Problem($"Changing the fits in {item.Mod} failed: {ex}");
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

    private void Pick(SculptPiece? piece)
        => (_piece, _spot, _shaping, _partMode, _moveSet) = (piece, -1, false, false, []);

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
            _logger.Problem($"Packing the shape of {piece.Key} failed: {ex}");
            return;
        }

        if (ClothesOf(piece.Item) is { } clothes)
            Save(clothes);
    }

    /// <summary>The toggles picked in other saves of the same mod. All saves share one group of them in Penumbra.</summary>
    private HashSet<string> OthersToggles(ClothesPreset preset)
        => _clothes.Presets.Where(c => c != preset && c.Item.Mod == preset.Item.Mod).SelectMany(c => c.Item.SwitchParts.Keys).ToHashSet();

    /// <summary>A model of a piece as it is saved: its hidden parts taken out, moved and brushed. Null if that changes nothing.</summary>
    /// <param name="keep">Hidden parts that stay in the model, because a toggle hides them.</param>
    /// <param name="pbd">To make a model of another race fit this one.</param>
    private byte[]? Reshaped(SculptPiece piece, byte[] bytes, SculptLive.Sources sources, PbdFile? pbd, HashSet<string>? keep = null)
    {
        var item = piece.Item;
        var hidden = item.Off.GetValueOrDefault(piece.ShapeKey) is { } off ? ModelMeshLoader.Hide(bytes, off.Where(o => keep?.Contains(o) != true).ToHashSet()) : null;
        var race = ModelMeshLoader.ModelRace(piece.Source.GamePath);
        var steps = race == sources.Race || race == 0 || sources.Race == 0 || pbd == null ? null : ModelMeshLoader.GetDeformers(pbd, sources.Race, race);
        var shape = item.Shapes.GetValueOrDefault(piece.ShapeKey) is { } saved ? new SculptField(SculptField.Unpack(saved), SculptGroup.Body) : null;
        return ModelMeshLoader.Reshape(hidden ?? bytes, null, steps, sources.BoneParents, true, item.Places.GetValueOrDefault(piece.Key), shape) ?? hidden;
    }

    /// <returns>Whether it is in the mod now.</returns>
    private bool AddToMod(ClothesPreset preset, List<SculptPiece> pieces, string before = "")
    {
        TakeStored(true);
        try
        {
            var sources = _sources!;
            var item = preset.Item;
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
                if ((Reshaped(piece, bytes, sources, pbd, byToggle.SelectMany(t => t.Parts).ToHashSet()) ?? (TogglesOf(piece).Any(t => item.SwitchParts.ContainsKey(t.Attribute)) ? bytes : null)) is not { } changed)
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

            // Not those with changes for another size only: these stay in the mod.
            var original = pieces.Where(p => !item.Changes(p.Key) && !ModOptionWriter.IsOurs(p.Source.File)).Select(p => p.Source.GamePath).ToList();
            // With nothing changed anymore, saving still takes what was saved before out of the version.
            var takesOut = preset.SavedOnce && original.Count > 0 && FitsOf(item)?.Options.Contains(SculptLive.OptionName(preset)) == true;
            if (models.Count == 0 && !takesOut)
            {
                _itemMessage = "There is nothing to save into the mod: your changes are for another size or option of it. Pick that size again to save it.";
                return false;
            }

            // Another save of the same mod can still use them.
            dropped.ExceptWith(OthersToggles(preset));
            _itemMessage = before + _live.AddToMod(sources, preset, models, original, switches, dropped, hiddenHere);
            _modFits.Remove(item.Mod);
            _mods.Remove(item.Mod);
            _modSwitches.Remove(item.Mod);
            LoadItems(true);
            FindModsWithFits();
            foreach (var piece in pieces.Where(p => models.ContainsKey(p.Source.GamePath)))
                preset.Written[piece.ShapeKey] = preset.Signature(piece.ShapeKey);
            // Changes of a size that is not picked now are not in the mod yet, so closing still has to ask.
            var waiting = item.Shapes.Keys.Concat(item.Off.Keys).Any(k => preset.Written.GetValueOrDefault(k) != preset.Signature(k));
            (preset.SavedOnce, preset.ChangedSince) = (true, waiting);
            _clothes.Save(preset);
            return true;
        }
        catch (Exception ex)
        {
            _itemMessage = "Saving into the mod failed, see the log. If the option is in the mod already, press Reload Mod in Penumbra.";
            _logger.Problem($"Adding an option to {preset.Item.Mod} failed: {ex}");
            return false;
        }
    }

    /// <summary>The options of the loaded mods, next to the list with parts.</summary>
    private void DrawOptionsMenu(float width)
    {
        Im.Item.SetNextWidth(width);
        using var combo = Im.Combo.Begin("##modOptions"u8, "Options of the mod"u8, ComboFlags.HeightLargest);
        if (!combo)
        {
            CtrlHelper.AddHoverText("Show or hide every part of the mod, here and in the game, the same as in Penumbra." + (_stitchPage ? "\nYou pick the size here too." : "\n\nThe size is on the left."));
            return;
        }

        Im.Dummy(new Vector2(320f * ImGuiHelpers.GlobalScale, 0f));
        NeuroStyle.Note(_stitchPage
            ? "What you pick here also changes in the game, as in Penumbra."
            : "Shows or hides parts here and in the game, as in Penumbra. The size is on the left.");
        using var wait = Im.Disabled(_painting || _loadingItems);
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
                    _logger.Problem($"Opening a mod in Penumbra failed: {ex}");
                }
            }

            if (_mods.TryGetValue(preset.Item.Mod, out var mod) && mod.Groups.Count > 0)
            {
                // The Stitch tab has no size on the left, so it is here.
                if (_stitchPage && _sources != null)
                {
                    DrawPenumbraOptions(preset, preset.Item);
                    Im.Line.Spacing();
                    NeuroStyle.Note("Parts and looks");
                }

                DrawOptions(preset, preset.Item, mod);
            }
            else if (!_loadingItems)
                NeuroStyle.Note("This mod has no options for clothes.");
        }
    }

    /// <summary>The options of the mod, only for this view. Those in Penumbra do not change.</summary>
    private void DrawOptions(ClothesPreset preset, SculptItem item, ModModels mod)
    {
        if (NeuroStyle.Button("Same as in the game", "sync", NeuroStyle.Choice, WideButton(1)))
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
            item.Options[group.Name] = changed;
            _clothes.Save(preset);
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
                            // Hair you wear is part of you, so it is not here a second time. In NeuroStitch things can be sewn onto it.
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
                            models = mod.Find(options, all: modFiles, changes: told);
                            own = new Dictionary<string, string>(modFiles!, StringComparer.OrdinalIgnoreCase);
                            // The files of the mod win over those the character wears now, such as the same item without the mod.
                            foreach (var (gamePath, file) in sources.Files)
                                modFiles!.TryAdd(gamePath, file);
                        }

                        if (models.Count == 0)
                            problems.Add(item.Mod.Length == 0 ? "you wear nothing" : $"{item.Name} has no clothes, hats, jewelry or hair with these options");
                        var loaded = ModelMeshLoader.LoadItem(item, copy.Shapes, models, pbd, sources.Race, sources.BoneParents, m => _live.ReadFile(m.File, m.GamePath), problems);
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
                        _logger.Problem($"Loading the mod {item.Mod} in the sculpt view failed: {ex}");
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add("loading failed, see the log");
                _logger.Problem($"Loading clothes in the sculpt view failed: {ex}");
            }

            // A newer load can be done already. An old one that comes late must not take its place.
            if (run == _itemRun)
                _loadedItems = new LoadedItems(run, pieces, mods, problems.Count == 0 ? message : $"Note: {string.Join(", ", problems.Take(3))}.");
        });
    }

    /// <summary>Takes the pieces that were loaded in the background.</summary>
    private void TakeItems(LoadedItems loaded)
    {
        // The same piece stays picked when only an option changed.
        var (item, key) = (_piece?.Item, _piece?.Key);
        (_pieces, _mods, _itemMessage) = (loaded.Pieces, loaded.Mods, loaded.Message);
        _piece = _pieces.FirstOrDefault(p => p.Item == item && p.Key == key);
        _spot = -1;
        _pointed = default;
        _shaping &= _piece != null;
        _moveSet = [];
        _partMode &= _shaping;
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

                if (to.Length > 0)
                    piece.Item.Shapes[piece.ShapeKey] = to;
                else
                    piece.Item.Shapes.Remove(piece.ShapeKey);
                repaired = true;
            }

            if (repaired)
                _clothes.Save(preset);
        }
    }

    /// <summary>Takes over what was loaded, and what was changed.</summary>
    private void UpdateItems()
    {
        if (_loadedItems is { } loaded && !_moving && !_painting)
        {
            _loadedItems = null;
            if (loaded.Run == _itemRun)
            {
                _loadingItems = false;
                TakeItems(loaded);
            }
        }

        // While painting, only the piece itself changes.
        if (_painting)
        {
            if (_shaping)
                _piece?.Update();
            return;
        }

        foreach (var piece in _pieces)
            piece.Update();
    }

    /// <summary>The part of the bare body the game takes away for a piece, as that brings its own: chest, hips and legs, hands or feet.</summary>
    private static string? ReplacedBy(string key)
        => key.EndsWith("_top", StringComparison.Ordinal) ? "top" : key.EndsWith("_dwn", StringComparison.Ordinal) ? "dwn"
            : key.EndsWith("_sho", StringComparison.Ordinal) ? "sho" : key.EndsWith("_glv", StringComparison.Ordinal) ? "glv" : null;

    /// <summary>
    /// Whether this piece shows its own skin instead of yours, as in the game. A top or legs without any skin leaves yours, so
    /// there is no hole.
    /// </summary>
    private static bool ReplacesSkin(SculptPiece piece)
        => ReplacedBy(piece.Key) is { } slot && !piece.Item.Hidden.Contains(piece.Key) && (slot is "sho" or "glv" || piece.Shape.Parts.Count > 1);

    /// <summary>The pieces whose skin is shown, one for each part of the body, so two tops do not show two chests in one place.</summary>
    private List<SculptPiece> SkinGivers()
        => _pieces.Where(ReplacesSkin).DistinctBy(p => ReplacedBy(p.Key)).ToList();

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

    /// <summary>The mouse was let go after moving a piece: from now on it can be undone and is saved.</summary>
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

    /// <summary>One step of undo or redo for a moved piece. The place it has now goes on the other list.</summary>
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

    /// <summary>For changes to the clothes themselves, which are not in the mod yet.</summary>
    private void Save(ClothesPreset preset)
    {
        preset.ChangedSince = true;
        _clothes.Save(preset);
    }
}
