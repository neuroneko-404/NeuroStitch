using Dalamud.Interface.Utility;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>The panel of the Edit clothes tab: open a mod, change its pieces, hide parts, and save it in the mod.</summary>
public sealed partial class ClothesView
{
    // Move, Rotate and Scale work on one part of the piece, such as a bow, and all of it goes along.
    private bool _partMode;

    /// <summary>Whether the brush was used last, so the next piece starts with it too. Else a click picks a whole part.</summary>
    private bool _likesBrush;
    /// <summary>
    /// What is moved together in "Whole part": parts, and for each one loose object of it, such as one of two ears, or -1 for all of it.
    /// Never changed, only replaced, as the picture that is being drawn may still use it.
    /// </summary>
    private (int Part, int Object)[] _moveSet = [];
    private int _litObject = -1;

    /// <summary>Whether the list of mods opened by itself already since nothing is open.</summary>
    private bool _offered;

    private bool _startBlank = true;

    /// <summary>The window opens: with a bare body, whatever was in the view before.</summary>
    public void StartBlank()
        => _startBlank = true;

    /// <summary>Makes the view blank when the window opens. Changes that were not saved can be picked up again.</summary>
    private void PutAside()
    {
        _startBlank = false;
        TakeStored(true);
        Pick(null);
        (_hiding, _choosing, _offered) = (false, false, false);
        _clothes.PutAside(Settings);
        ForgetStitch();
        // The whole body, not where the view was zoomed in the last time.
        (_focus, _frame, _yaw, _pitch) = (Guid.Empty, true, 0f, 0.1f);
        _configuration.Save();
        LoadItems();
    }

    /// <summary>What was changed before and not saved in its mod: one click brings it back.</summary>
    private void DrawUnfinished()
    {
        var unfinished = Settings.Unfinished.Select(_clothes.Find).OfType<ClothesPreset>().ToList();
        if (unfinished.Count == 0)
            return;

        Im.Line.Spacing();
        NeuroStyle.Note("Changed before, not saved yet:");
        using var wait = Im.Disabled(_mesh == null || _sources == null || _loading || _painting);
        foreach (var preset in unfinished)
        {
            if (NeuroStyle.Button($"Go on with {preset.Name}", $"goon{preset.Id}", NeuroStyle.Choice, WideButton(1)))
            {
                (_choosing, _focus) = (false, preset.Id);
                Open(preset, true);
            }
            CtrlHelper.AddHoverText($"{preset.Name}\nOpens it with the changes you made. Do not need them? Open it and press Close this mod.");
        }
    }

    private static void Step(string title)
    {
        NeuroStyle.Section(title, string.Empty, NeuroStyle.Selected);
    }

    private float _saveHeight;

    // What Save said last, shown right below it.
    private string _saveMessage = string.Empty;

    /// <summary>With one mod open, Save stays in view at the bottom while the steps above it scroll.</summary>
    private void DrawEditTools()
    {
        var room = Im.ContentRegion.Available;
        if (OpenClothes is not [{ } preset] || _saveHeight <= 0f || _saveHeight > room.Y * 0.45f)
        {
            DrawSteps(false);
            return;
        }

        var gap = 2f * Im.Style.ItemSpacing.Y;
        using (var steps = Im.Child.Begin("steps"u8, new Vector2(room.X, room.Y - _saveHeight - gap), false))
        {
            if (steps)
                DrawSteps(true);
        }

        // It can be closed by a button in the steps.
        if (OpenClothes.Contains(preset))
        {
            using var wait = Im.Disabled(_painting);
            DrawSave(preset, preset.Item);
        }
    }

    /// <summary>The left side: the steps from picking a mod to saving it.</summary>
    private void DrawSteps(bool saveIsBelow)
    {
        NeuroStyle.Note("Change clothes from your mods by hand, and save them in the mod.");
        Im.Line.Spacing();
        var none = OpenClothes.Count == 0;
        Step(none ? "1. Pick the mod you want to change" : "1. Open a mod");
        using (Im.Disabled(_mesh == null || _sources == null || _loading || _painting))
        {
            // With nothing open there is only a bare body in the view, so the list is there right away. Once closed it stays closed.
            if (!none)
                _offered = false;
            else if (!_offered && !_choosing && _mesh != null && _sources != null && !_loading)
            {
                _offered = true;
                ToggleList();
            }

            if (NeuroStyle.Button(_choosing ? "Close list" : "Load a mod", "loadmod", none && !_choosing ? NeuroStyle.Action : NeuroStyle.Clipboard, WideButton(1)))
                ToggleList();
            CtrlHelper.AddHoverText("Pick a mod from the list. The ones you wear now are at the top, but you do not have to wear it.\nYou see it the way the maker made it.");
        }

        if (_choosing)
        {
            using (Im.Disabled(_painting || _sources == null))
                DrawList();
        }

        DrawUnfinished();

        if (_loadingItems)
            Im.TextWrapped("Loading..."u8);
        else if (_itemMessage.Length > 0 && (OpenClothes.Count != 1 || _itemMessage != _saveMessage))
            Im.TextWrapped($"{_itemMessage}");

        var open = OpenClothes;
        if (open.Count == 0)
        {
            _hiding = false;
            DrawEditedMods();
            return;
        }

        using var wait = Im.Disabled(_painting);
        foreach (var preset in open)
            DrawItem(preset, preset.Item, saveIsBelow);
    }

    /// <summary>Everything of one open mod, that can be folded away.</summary>
    private void DrawItem(ClothesPreset preset, SculptItem item, bool saveIsBelow)
    {
        using var id = Im.Id.Push(preset.Id.ToString());
        if (!NeuroStyle.Fold(_configuration, $"clothes.{preset.Id}", preset.Name, string.Empty, NeuroStyle.Choice))
            return;

        var pieces = _pieces.Where(p => p.Item == item).ToList();
        var inMod = item.Mod.Length > 0 && _sources != null;
        var ready = !_loadingItems && _mesh != null && pieces.Count > 0;
        if (inMod)
            DrawPenumbraOptions(preset, item);
        else if (item.Mod.Length == 0)
            NeuroStyle.Note("This is what you wear in the game. You can try changes on, but not save them. To save, use Load a mod and pick the mod.");

        Im.Line.Spacing();
        Step("2. Change a piece");
        // While a piece is changed only that one is here, so its tools and Save are close together.
        var only = _piece is { } busy && pieces.Contains(busy) && !item.Hidden.Contains(busy.Key) ? busy : null;
        if (only == null)
            NeuroStyle.Note("Pick it here, or click it in the view.");
        using (Im.Disabled(!ready))
        {
            if (only != null && pieces.Count > 1)
            {
                if (NeuroStyle.Button("Back to all pieces", "allpieces", NeuroStyle.View, WideButton(1)))
                    Pick(null);
                CtrlHelper.AddHoverText("Shows the list again, to pick another piece. Your changes stay.");
            }

            foreach (var piece in pieces.Where(p => !item.Hidden.Contains(p.Key) && (only == null || p == only)))
                DrawPiece(preset, item, piece);
        }

        Im.Line.Spacing();
        Step("3. Hide parts, make toggles");
        using (Im.Disabled(!ready))
        {
            if (NeuroStyle.Button(_hiding ? "Click a part to hide it..." : "Hide parts by clicking", "hideparts", _hiding ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
                _hiding = !_hiding;
            CtrlHelper.AddHoverText("Use this to take off a bow, belt or other part you do not like.\n\n1. Press this button.\n2. Click the part in the view.\n3. Press this button again when you are done.\n\nHid the wrong part? Tick it again in Show / hide, at the top right of the view.");
            if (inMod)
                DrawToggleMaker(preset, item, pieces);
        }

        if (!saveIsBelow)
        {
            Im.Line.Spacing();
            DrawSave(preset, item);
        }
    }

    private void DrawSave(ClothesPreset preset, SculptItem item)
    {
        using var id = Im.Id.Push($"save{preset.Id}");
        var top = Im.Cursor.ScreenPosition.Y;
        DrawSaveButtons(preset, item);
        _saveHeight = Im.Cursor.ScreenPosition.Y - top;
    }

    /// <summary>The last step: trying it on, and saving it in the mod.</summary>
    private void DrawSaveButtons(ClothesPreset preset, SculptItem item)
    {
        var pieces = _pieces.Where(p => p.Item == item).ToList();
        var inMod = item.Mod.Length > 0 && _sources != null;
        var ready = !_loadingItems && _mesh != null && pieces.Count > 0;
        Step(inMod ? "4. Save" : "4. Try it on");
        if (inMod)
        {
            // Also after everything was taken back since the last save: saving then takes it out of the mod.
            using (Im.Disabled(!ready || !item.IsChanged && !(preset.SavedOnce && preset.ChangedSince)))
            {
                // A version from before is not in the view, so saving would replace it with only what was changed now.
                var old = SculptLive.OptionName(preset);
                var replaces = !preset.SavedOnce && FitsOf(item)?.Options.Contains(old) == true;
                var sure = _sure.Id == $"save{preset.Id}" && Environment.TickCount64 < _sure.Until;
                if (NeuroStyle.Button(replaces && sure ? "Replace the old one. Sure?" : "Save in the mod", "savemod", NeuroStyle.Action, WideButton(1) with { Y = NeuroStyle.TallButton }))
                {
                    if (!replaces || NeuroStyle.SureToDelete(sure))
                    {
                        _sure = default;
                        AddToMod(preset, pieces);
                        _saveMessage = _itemMessage;
                    }
                    else
                    {
                        _sure = ($"save{preset.Id}", Environment.TickCount64 + 5000);
                        _itemMessage = $"\"{old}\" is in the mod already, and its changes are not in this view. Click again to replace it, or use Save as a new version to keep both.";
                        _saveMessage = _itemMessage;
                    }
                }
            }
            CtrlHelper.AddHoverText($"Saves the clothes the way you see them now as an option of the mod, and turns it on.\nIn Penumbra it is under \"{ModOptionWriter.GroupName}\": pick Off there to get the original back.\n\nIt works without this plugin too, and the maker's own files are never changed.");
            // The steps above can be scrolled away, so what happened is told here too.
            if (_saveMessage.Length > 0 && _saveMessage == _itemMessage)
                Im.TextWrapped(_saveMessage);
            if (ready && !item.IsChanged)
                NeuroStyle.Note("Nothing to save yet: change or hide something first.");
        }

        var shown = Settings.ShownClothes.Contains(preset.Id);
        var outdated = shown && !(_triedOn.TryGetValue(preset.Id, out var tried) && SameChanges(tried, item));
        using (Im.Disabled(!item.IsChanged || shown && !outdated))
        {
            if (NeuroStyle.Button(!shown ? "Try on without saving" : outdated ? "Try on your newest changes" : "You are trying it on now", "tryon", outdated ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
            {
                TakeStored(true);
                _triedOn[preset.Id] = item.Copy();
                _live.ShowClothes(Settings.ShownClothes.Where(c => c != preset.Id).Prepend(preset.Id));
            }
        }
        CtrlHelper.AddHoverText("See how it looks in the game before you save anything.\nWear the item in the game, with its mod turned on in Penumbra.\nChanged more? Press it again.");
        if (shown)
        {
            if (NeuroStyle.Button("Take it off again", "tryoff", NeuroStyle.Choice, WideButton(1)))
            {
                TakeStored(true);
                _triedOn.Remove(preset.Id);
                _live.ShowClothes(Settings.ShownClothes.Where(c => c != preset.Id));
            }
            CtrlHelper.AddHoverText("Goes back to what you wore before. Your changes stay in this window.");
        }

        if (shown && _live.Status.Length > 0)
            NeuroStyle.Note(_live.Status);

        if (inMod)
            DrawInMod(preset, item, pieces, ready);

        using (Im.Disabled(!item.IsChanged))
        {
            if (DeleteButton("Reset the whole mod", $"original{preset.Id}", WideButton(1)))
            {
                TakeStored(true);
                Pick(null);
                item.Shapes.Clear();
                item.Places.Clear();
                item.Off.Clear();
                Save(preset);
                LoadItems();
            }
        }
        CtrlHelper.AddHoverText("Takes back everything you did to this mod: brush changes, moved and hidden parts. Click twice.\nWhat you already saved in the mod stays there.");

        var unsaved = IsUnsaved(preset);
        var asking = _sure.Id == $"away{preset.Id}" && Environment.TickCount64 < _sure.Until;
        if (NeuroStyle.Button(asking ? "Close without saving?" : "Close this mod", "putaway", asking ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
        {
            if (!unsaved || NeuroStyle.SureToDelete(asking))
            {
                _sure = default;
                Pick(null);
                Open(preset, false);
                return;
            }

            _sure = ($"away{preset.Id}", Environment.TickCount64 + 4000);
        }
        CtrlHelper.AddHoverText("Takes this mod out of this window.\nWhat you saved in the mod stays there. Changes that are not saved in the mod are gone.\n\nNext time you open the mod you start from the original again.");
    }

    /// <summary>The changes each piece of clothing had when it was put on to try, to tell when there are newer ones.</summary>
    private readonly Dictionary<Guid, SculptItem> _triedOn = new();

    private static bool SameChanges(SculptItem one, SculptItem other)
        => one.Shapes.Count == other.Shapes.Count && one.Shapes.All(s => other.Shapes.TryGetValue(s.Key, out var shape) && shape == s.Value)
            && one.Places.Count == other.Places.Count && one.Places.All(p => other.Places.TryGetValue(p.Key, out var place) && Equals(place, p.Value))
            && one.Off.Count == other.Off.Count && one.Off.All(o => other.Off.TryGetValue(o.Key, out var off) && off.SetEquals(o.Value));

    /// <summary>The button of a piece, and once it is picked the tools to change it.</summary>
    private void DrawPiece(ClothesPreset preset, SculptItem item, SculptPiece piece)
    {
        var picked = piece == _piece;
        if (NeuroStyle.Button($"{piece.Label}{(item.Changes(piece.Key) ? ", changed" : string.Empty)}", $"piece{piece.Key}", picked ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
        {
            if (picked)
                Pick(null);
            else
                EditPiece(piece);
        }

        CtrlHelper.AddHoverText(picked ? "Click again to stop changing this piece." : "Click to change this piece.");
        if (Im.Item.Hovered())
            _lit = (piece, -1, SculptGroup.None);
        if (piece != _piece)
            return;

        using var indent = Im.Indent();
        var third = WideButton(3);
        if (NeuroStyle.Button("Whole part", "modepart", _partMode ? NeuroStyle.Selected : NeuroStyle.Choice, third))
        {
            (_shaping, _partMode, _moveSet, _spot, _hiding, _likesBrush) = (true, true, [], -1, false, false);
            if (!UsesGizmo)
                _tool = SculptTool.Move;
        }
        CtrlHelper.AddHoverText("Move, turn or size one whole thing, such as a bow, a belt or one ear. The rest stays where it is.");
        Im.Line.Same();
        if (NeuroStyle.Button("Brush", "modebrush", _shaping && !_partMode ? NeuroStyle.Selected : NeuroStyle.Choice, third))
            (_shaping, _partMode, _moveSet, _spot, _likesBrush) = (true, false, [], -1, true);
        CtrlHelper.AddHoverText("Shape it with brushes: pull out, push in, smooth and more.");
        Im.Line.Same();
        if (NeuroStyle.Button("All of it", "modewhole", MovesWhole ? NeuroStyle.Selected : NeuroStyle.Choice, third))
        {
            (_shaping, _partMode, _moveSet, _spot) = (false, false, [], -1);
            if (!UsesGizmo)
                _tool = SculptTool.Move;
        }
        CtrlHelper.AddHoverText("Move, turn or size the whole piece.");

        if (_partMode)
        {
            NeuroStyle.Note("Point at something, such as one ear: it lights up. Click to pick it. Ctrl+click adds more.");
            DrawEarsOrTail(piece);
            // Parts with the same name are layers of the same thing, so they are one line.
            foreach (var layers in piece.Parts.Where(p => !piece.IsOff(p.Id) && !piece.ModTurnsOff(p.Attributes)).GroupBy(p => p.Name).ToList())
            {
                var index = Array.FindIndex(piece.Part.PartNames, p => p.Name == layers.Key);
                var isPicked = _moveSet.Any(m => m.Part == index);
                if (NeuroStyle.Button(ViewerPartsMenu.PartTitle(piece, layers.Key), $"part{layers.First().Id}", isPicked ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)))
                    PickPart(piece, index);
                if (Im.Item.Hovered())
                    (_lit, _litObject) = ((piece, index, SculptGroup.None), -1);
                CtrlHelper.AddHoverText($"Click to pick it, Ctrl+click to add it.\n\nName in the file: {layers.Key}");
                if (isPicked)
                    DrawObjects(piece, index);
            }
        }

        Im.Line.Spacing();
        DrawBrush();
        if (item.Mod.Length == 0)
            DrawWornVersions(piece);
        if (!MovesWhole)
            return;

        using (Im.Disabled(!item.Places.ContainsKey(piece.Key)))
        {
            if (NeuroStyle.Button("Reset this piece", "putback", NeuroStyle.Choice, WideButton(1)))
            {
                Remember(item, piece.Key, item.Places.GetValueOrDefault(piece.Key));
                item.Places.Remove(piece.Key);
                _itemsVersion++;
                Save(preset);
            }
        }
        CtrlHelper.AddHoverText("Puts the whole piece back where the mod had it.\nChanges made with the brushes stay.");
    }

    private readonly Dictionary<string, SculptItem?> _wornMods = new();

    /// <summary>For a piece you wear that has versions saved in its mod: which one to wear, or the original.</summary>
    private void DrawWornVersions(SculptPiece piece)
    {
        if (_sources is not { } sources || SculptLive.ModOf(sources, piece.Source.File) is not { } folder)
            return;

        if (!_wornMods.TryGetValue(folder, out var mod))
        {
            try
            {
                mod = _live.Mods().TryGetValue(folder, out var name) ? new SculptItem { Mod = folder, Name = name } : null;
            }
            catch (Exception ex)
            {
                mod = null;
                _logger.Debug($"Asking Penumbra for the name of {folder} failed: {ex.Message}");
            }

            _wornMods[folder] = mod;
        }

        if (mod == null || FitsOf(mod) is not { Options.Count: > 0 } fits)
            return;

        using var id = Im.Id.Push("wornversions"u8);
        Im.Line.Spacing();
        NeuroStyle.Note("You saved this in the mod before. Pick what to wear:");
        foreach (var option in fits.Options.Prepend(ModOptionWriter.Off))
        {
            var original = option == ModOptionWriter.Off;
            if (NeuroStyle.Button(original ? "The original" : option, $"worn{option}", fits.On == option ? NeuroStyle.Selected : NeuroStyle.Choice, WideButton(1)) && fits.On != option)
                ChangeMod(mod, () => _live.TurnOn(sources, mod, option));
            CtrlHelper.AddHoverText(original
                ? "Goes back to the clothes as the maker made them.\nYour saved version stays in the mod, so you can pick it again."
                : "Wears the version you saved in the mod.");
        }
    }

    /// <summary>Under the picked part: all of it, or only one of the loose objects in it.</summary>
    private void DrawObjects(SculptPiece piece, int part)
    {
        const int inRow = 4;
        var names = piece.ObjectsOf(part).Names;
        // With very many, clicking in the view is the only way that makes sense.
        if (names.Length is < 2 or > 11)
            return;

        using var id = Im.Id.Push("objects"u8);
        using var indent = Im.Indent();
        var width = WideButton(names.Length == 2 ? 3 : inRow);
        for (var i = -1; i < names.Length; i++)
        {
            if (i >= 0 && (i + 1) % inRow != 0)
                Im.Line.Same();
            if (NeuroStyle.Button(i < 0 ? "All" : names[i], $"object{i}", _moveSet.Contains((part, i)) ? NeuroStyle.Selected : NeuroStyle.Choice, width))
                PickPart(piece, part, i);
            CtrlHelper.AddHoverText(i < 0 ? "Move the whole set together, such as both ears." : "Move only this one. It lights up in the view.\nCtrl+click to add it to what you picked already.\nLeft and right are those of your character.");
            if (Im.Item.Hovered())
                (_lit, _litObject) = ((piece, part, SculptGroup.None), i);
        }
    }

    /// <summary>Picks a piece and gets the brushes ready for it.</summary>
    private void EditPiece(SculptPiece piece)
    {
        Pick(piece);
        (_shaping, _hiding, _partMode) = (true, false, !_likesBrush);
        if (_partMode && !UsesGizmo)
            _tool = SculptTool.Move;
    }

    /// <summary>A tail with ears in it is often made of many parts, such as fur, a core and a bow. Here all of the tail, or both ears, are one click.</summary>
    private void DrawEarsOrTail(SculptPiece piece)
    {
        if (piece.Slot is not ("til" or "zer"))
            return;

        var (ears, tail) = PartsOfTail(piece);
        if (!Shows(piece, ears) || !Shows(piece, tail))
            return;

        // As in the list below, the first part with a name stands for all its layers.
        (int Part, int Object)[] Set(List<string> ids)
            => ids.Where(id => !piece.IsOff(id)).Select(id => Array.Find(piece.Part.PartNames, p => p.Id == id).Name).Distinct()
                .Select(n => (Array.FindIndex(piece.Part.PartNames, p => p.Name == n), -1)).ToArray();

        var both = Set(ears);
        var (left, right) = piece.OnSides(both);
        var half = WideButton(2);
        foreach (var (name, set) in new[] { ("Left ear", left), ("Right ear", right), ("Both ears", both), ("Whole tail", Set(tail)) })
        {
            if (left.Length == 0 || right.Length == 0)
            {
                if (name is "Left ear" or "Right ear")
                    continue;
            }

            var isPicked = set.All(s => _moveSet.Contains(s));
            if (name is "Right ear" or "Whole tail")
                Im.Line.Same();
            if (NeuroStyle.Button(name, $"set{name}", isPicked ? NeuroStyle.Selected : NeuroStyle.Choice, half))
            {
                var rest = Im.Io.KeyControl ? _moveSet.Where(m => set.All(s => s.Part != m.Part || s.Object != m.Object && s.Object < -1 && m.Object < -1)).ToArray() : [];
                _moveSet = Im.Io.KeyControl && isPicked ? rest : [.. rest, .. set];
                _spot = _moveSet.Length == 0 ? -1 : Array.IndexOf(piece.SpotsOf(_moveSet), true);
                if (!UsesGizmo)
                    _tool = SculptTool.Move;
            }
            CtrlHelper.AddHoverText(name == "Whole tail" ? "Picks everything of the tail, with its bows and beads. The ears stay where they are."
                : name == "Both ears" ? "Picks both ears. The tail stays where it is."
                : "Picks everything on this ear, with its fur, bows and piercings.\nLeft and right are those of your character.");
        }
    }

    /// <summary>Picks a part to move, turn and size. With Ctrl held it is added to what was picked already, or taken out again.</summary>
    /// <param name="part">Counted as in the part names of the model. The first one with its name stands for all its layers.</param>
    /// <param name="thing">One loose object of it, or -1 for all of them.</param>
    private void PickPart(SculptPiece piece, int part, int thing = -1)
    {
        part = Array.FindIndex(piece.Part.PartNames, p => p.Name == piece.Part.PartNames[part].Name);
        var one = (part, thing);
        if (!Im.Io.KeyControl)
            _moveSet = [one];
        else if (_moveSet.Contains(one))
            _moveSet = _moveSet.Where(m => m != one).ToArray();
        else
            // All of a part and one object of it do not go together.
            _moveSet = _moveSet.Where(m => m.Part != part || thing >= 0 && m.Object >= 0).Append(one).ToArray();
        _spot = _moveSet.Length == 0 ? -1 : Array.IndexOf(piece.SpotsOf(_moveSet), true);
        if (!UsesGizmo)
            _tool = SculptTool.Move;
    }

    private string _editedSearch = string.Empty;
    private bool _lookedForEdits;

    /// <summary>The mods that something was saved in before, to open them again.</summary>
    private void DrawEditedMods()
    {
        if (!_lookedForEdits)
            _lookedForEdits = FindModsWithFits();

        // Nothing to say while it is still looking, or when there are none.
        if (ModsWithFits is not { Count: > 0 } mods)
            return;

        Im.Line.Spacing();
        Step("Mods you changed before");

        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchedited"u8, ref _editedSearch, "Search..."u8, maxLength: 64);
        using var list = Im.Child.Begin("editedMods"u8, new Vector2(0, MathF.Max(120f * ImGuiHelpers.GlobalScale, Im.ContentRegion.Available.Y)), true);
        if (!list)
            return;

        foreach (var (folder, name, fits) in mods.Where(m => m.Name.Contains(_editedSearch.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            using var id = Im.Id.Push(folder);
            using (Im.Disabled(_sources == null || IsBusy))
            {
                if (Im.Selectable($"{name}", false))
                {
                    _choosing = false;
                    AddItem(folder, name);
                }
            }
            CtrlHelper.AddHoverText($"{name}\n\nSaved in it: {string.Join(", ", fits)}\nClick to open it.");
        }
    }
}
