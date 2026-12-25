using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using NeuroStitch.Features;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;

namespace NeuroStitch.UI;

/// <summary>NeuroStitch: pieces of the open mods, put together into one new mod.</summary>
public sealed partial class ClothesView
{
    // Pieces the user took out of the stitch. All others that are shown go in.
    private readonly HashSet<(SculptItem Item, string Key)> _stitchOut = new();
    // Empty until the user types a name of their own. Until then the name is made from the pieces.
    private string _stitchName = string.Empty;
    private string _stitchMessage = string.Empty;
    // Where a piece lands in the new mod, when not on its own item: the id, such as e6178 or t0001, and a name for it.
    private readonly Dictionary<(SculptItem Item, string Key), (string Id, string Name, string Slot)> _stitchOnto = new();
    private string _ontoSearch = string.Empty;
    private string _ontoSlot = "met";

    private static readonly (string Slot, string Name)[] OntoSlots =
    [
        ("met", "Hat"), ("gls", "Glasses"), ("top", "Top"), ("glv", "Gloves"), ("dwn", "Legs"), ("sho", "Shoes"),
        ("ear", "Earrings"), ("nek", "Necklace"), ("wrs", "Bracelets"), ("rir", "Right ring"), ("ril", "Left ring"),
    ];
    private SculptPiece? _ontoPiece;
    // The list is opened outside the row of the piece, so it has the same name where it is opened and drawn.
    private bool _openOnto;

    /// <summary>The pieces that go into the new mod: those shown in the view and not taken out here.</summary>
    private List<SculptPiece> StitchPieces()
        => _pieces.Where(p => !p.Item.Hidden.Contains(p.Key) && !_stitchOut.Contains((p.Item, p.Key))).ToList();

    /// <summary>A name made from the pieces, such as "Cement top + Heatwave legs".</summary>
    private static string AutoName(List<SculptPiece> pieces)
    {
        if (pieces.Count == 0)
            return "My stitch";

        var mods = pieces.GroupBy(p => ShortName(p.Item.Name)).ToList();
        var name = string.Join(" + ", mods.Select(g => $"{g.Key} {string.Join(" + ", g.Select(p => ModModels.SlotName(p.Key).ToLowerInvariant()).Distinct())}".Trim()));
        return name.Length <= 60 ? name : mods.Count == 1 ? $"{mods[0].Key} stitch" : $"Stitch of {mods.Count} mods";
    }

    /// <summary>The name of a mod without the maker and the body, such as "Cement" for "[alee] Cement - Rue+".</summary>
    private static string ShortName(string mod)
    {
        var name = System.Text.RegularExpressions.Regex.Replace(mod, @"\[[^\]]*\]|\([^)]*\)", " ");
        name = name.Split(" - ")[0].Trim(' ', '_', '-', '.', '\u2661', '\u2665');
        return name.Length > 0 ? name : mod.Length > 0 ? mod : "What I wear";
    }

    private bool _stitchPage;

    /// <summary>For a blank start: not the name and choices of the last stitch.</summary>
    private void ForgetStitch()
    {
        (_stitchName, _stitchMessage, _stitchBroken) = (string.Empty, string.Empty, false);
        (_newFit, _search) = (string.Empty, string.Empty);
        _stitchOut.Clear();
        _stitchOnto.Clear();
        _stitchInto.Clear();
        _stitchSeen.Clear();
        _stitchLands.Clear();
    }

    /// <summary>The Stitch tab: the same view, with only what is needed to put pieces together.</summary>
    public void DrawStitchPage()
        => DrawPage(true);

    /// <summary>The Edit clothes tab.</summary>
    public void DrawEditPage()
        => DrawPage(false);

    /// <summary>The whole panel on the left of NeuroStitch.</summary>
    private void DrawStitchTools()
    {
        // No brushes here.
        (_shaping, _hiding, _partMode) = (false, false, false);
        if (!UsesGizmo)
            _tool = SculptTool.Move;

        NeuroStyle.Note("Take pieces from your mods and make one new mod of them. Your own mods are never changed.");
        if (NeuroStyle.Fold(_configuration, "stitch.help", "How does this work?", string.Empty, NeuroStyle.Choice))
            DrawStitchHelp();

        Im.Line.Spacing();
        Step("1. Open the mods");
        DrawStitchMods();

        // The next steps come once there is something to do in them.
        if (_pieces.Count == 0 && _stitchMessage.Length == 0)
            return;

        Im.Line.Spacing();
        Step("2. Pick the pieces");
        NeuroStyle.Note("Ticked pieces go into the new mod.");
        DrawStitchPieces();

        Im.Line.Spacing();
        Step("3. Make the new mod");
        DrawStitchSave();
    }

    /// <summary>A few examples of what this page is for.</summary>
    private static void DrawStitchHelp()
    {
        NeuroStyle.Note("Mix clothes: open two mods, tick the top of one and the legs of the other, then stitch.");
        Im.Line.Spacing();
        NeuroStyle.Note("Ears of one mod, tail of another: open both. Take the tick at Tail away for the first, and the tick at Ears for the second. They become one. You can only use 1 tail and 1 pair of ears.");
        Im.Line.Spacing();
        NeuroStyle.Note("Wear a hat and a top as one item: press Change at the hat, then Sew onto, and pick the top. Now the hat comes with the top, and your hat slot is free.");
        Im.Line.Spacing();
        NeuroStyle.Note("Add something to your hair: press What I wear, press Change at the piece, then Sew onto, and pick your hair.");
        Im.Line.Spacing();
        NeuroStyle.Note("Put it on another item: press Change, then Lands on, and pick an item of the game. You can also pick another slot, such as a ring that becomes glasses. Wear that item to see it.");
        Im.Line.Spacing();
        NeuroStyle.Note("Leave out a bow or belt: use Show / hide, at the top right of the view.");
        Im.Line.Spacing();
        NeuroStyle.Note("Want to change the shape of something first? Do that in the Edit clothes tab, then come back here.");
        Im.Line.Spacing();
        NeuroStyle.Note("Good to know: the new mod looks the way you see it here. Options of the old mods do not come along yet. It is made for the body type and race of your character.");
        Im.Line.Spacing();
    }

    /// <summary>The buttons to open mods to take pieces from.</summary>
    private void DrawStitchMods()
    {
        var half = WideButton(2);
        using (Im.Disabled(_mesh == null || _sources == null || _loading || _painting))
        {
            if (NeuroStyle.Button(_choosing ? "Close list" : OpenClothes.Count > 0 ? "Load another" : "Load a mod", "stitchload", OpenClothes.Count == 0 && !_choosing ? NeuroStyle.Action : NeuroStyle.Clipboard, half))
                ToggleList();
            CtrlHelper.AddHoverText("Pick a mod to take pieces from. You do not have to wear it.\nOpen as many as you need.");
            Im.Line.Same();
            if (NeuroStyle.Button("What I wear", "stitchworn", NeuroStyle.Clipboard, half))
                AddItem(string.Empty, "What I wear");
            CtrlHelper.AddHoverText("Shows you the way you are in the game right now, so you can use the clothes, tail and ears you have on.\nChanged something in the game? Press it again.");
        }

        if (_choosing)
        {
            using (Im.Disabled(_sources == null))
                DrawList();
        }

        if (_loadingItems)
            Im.TextWrapped("Loading..."u8);
        else if (_itemMessage.Length > 0)
            Im.TextWrapped($"{_itemMessage}");

        using var busy = Im.Disabled(_loadingItems || _moving);
        foreach (var preset in OpenClothes)
        {
            using var id = Im.Id.Push(preset.Id.ToString());
            var asking = _sure.Id == $"x{preset.Id}" && Environment.TickCount64 < _sure.Until;
            if (NeuroStyle.Button(asking ? "Sure?" : "X", "away", asking ? NeuroStyle.Selected : NeuroStyle.Choice, new Vector2((asking ? 56f : 26f) * Im.Style.GlobalScale, 0)))
            {
                if (!IsUnsaved(preset) || NeuroStyle.SureToDelete(asking))
                {
                    _sure = default;
                    Pick(null);
                    Open(preset, false);
                    // The list just changed.
                    break;
                }

                _sure = ($"x{preset.Id}", Environment.TickCount64 + 4000);
            }
            CtrlHelper.AddHoverText("Puts this mod away. What you saved in the mod stays there.\nWith changes that are not saved in the mod, it asks first: those are gone then.");
            Im.Line.Same();
            Im.Cursor.FrameAlign();
            Im.Text(preset.Name);
        }
    }

    /// <summary>All pieces of the open mods, with a tick for those that go into the new mod.</summary>
    private void DrawStitchPieces()
    {
        var shown = _pieces.Where(p => !p.Item.Hidden.Contains(p.Key)).ToList();
        // The hair you wear only comes along when you ask for it, such as by sewing something onto it.
        foreach (var hair in shown.Where(p => p.IsHair && p.Item.Mod.Length == 0 && _stitchSeen.Add((p.Item, p.Key))))
            _stitchOut.Add((hair.Item, hair.Key));
        foreach (var piece in shown.Where(p => !_loadingItems && (p.Slot is "til" or "zer") && (p.Item.Mod.Length > 0 || shown.Any(o => o.Slot == p.Slot && o.Item.Mod.Length > 0))
            && _stitchSeen.Add((p.Item, p.Key))))
        {
            // Your own tail steps aside for one of a mod, which goes on the tail you have, or you would not see it.
            if (piece.Item.Mod.Length == 0)
            {
                _stitchOut.Add((piece.Item, piece.Key));
            }
            else if (WornSpot(piece) is { } worn && worn != StitchWriter.IdOf(piece.Source.GamePath))
            {
                _stitchOnto[(piece.Item, piece.Key)] = (worn, $"{(worn[0] == 't' ? "tail" : "ears")} {int.Parse(worn[1..])}, the one you have", piece.Slot);
            }
        }
        if (shown.Count == 0)
        {
            NeuroStyle.Note("Nothing here yet: open a mod first.");
            return;
        }

        var change = 70f * Im.Style.GlobalScale;
        foreach (var piece in shown)
        {
            using var id = Im.Id.Push($"{piece.Item.GetHashCode()}{piece.Key}");
            var inside = !_stitchOut.Contains((piece.Item, piece.Key));
            var open = piece == _piece;
            using (Im.Disabled(!inside || _loadingItems))
            {
                if (NeuroStyle.Button(open ? "Close" : "Change", "change", open ? NeuroStyle.Selected : NeuroStyle.Choice, new Vector2(change, 0)))
                    Pick(open ? null : piece);
            }
            CtrlHelper.AddHoverText("Move this piece, put it on another item, or sew it onto another piece.");
            Im.Line.Same();
            if (Im.Checkbox($"{piece.Label}", ref inside))
            {
                if (inside)
                    _stitchOut.Remove((piece.Item, piece.Key));
                else
                {
                    _stitchOut.Add((piece.Item, piece.Key));
                    if (open)
                        Pick(null);
                }
            }
            if (Im.Item.Hovered())
                _lit = (piece, -1, SculptGroup.None);
            CtrlHelper.AddHoverText($"From: {piece.Item.Name}\n\nTicked: this piece goes into the new mod.");
            if (!inside)
                continue;

            using var indent = Im.Indent();
            // With one mod open, that is where everything comes from.
            if (OpenClothes.Count > 1)
                NeuroStyle.Note(piece.Item.Name);
            DrawEarsAndTail(piece);
            var host = HostOf(piece);
            if (host != null)
                NeuroStyle.Note($"Sewn onto: {host.Label}");
            else if (Together(piece) is { Count: > 1 } together)
                DrawRoom(together);
            if (host == null && _stitchOnto.GetValueOrDefault((piece.Item, piece.Key)).Name is { Length: > 0 } onto)
                NeuroStyle.Note($"Lands on: {onto}");
            if (piece == _piece)
                DrawStitchChange(piece);
        }

        DrawLandsOnMenu();
        DrawSewOntoMenu();
    }

    /// <summary>What can be changed about the picked piece.</summary>
    private void DrawStitchChange(SculptPiece piece)
    {
        using var busy = Im.Disabled(_loadingItems);
        if (piece.IsHair)
        {
            NeuroStyle.Note("Hair stays your hair. To add something to it, press Change at that piece, then Sew onto, and pick your hair.");
        }
        else
        {
            if (HostOf(piece) == null)
                DrawLandsOn(piece);
            DrawSewOnto(piece);
        }

        // The view has the arrows, with Position, Rotation and Scale below them.
        NeuroStyle.Note("Drag the arrows at the top right of the view to move, rotate or scale it.");

        using (Im.Disabled(!piece.Item.Places.ContainsKey(piece.Key) || _moving))
        {
            if (NeuroStyle.Button("Reset this piece", "stitchback", NeuroStyle.Choice, WideButton(1)) && ClothesOf(piece.Item) is { } preset)
            {
                Remember(piece.Item, piece.Key, piece.Item.Places.GetValueOrDefault(piece.Key));
                piece.Item.Places.Remove(piece.Key);
                _itemsVersion++;
                Save(preset);
            }
        }
        CtrlHelper.AddHoverText("Puts the piece back where the mod had it.");
        Im.Line.Spacing();
    }

    /// <summary>The name of the new mod and the button to make it.</summary>
    private void DrawStitchSave()
    {
        var pieces = StitchPieces();
        var name = _stitchName.Length > 0 ? _stitchName : AutoName(pieces);
        Im.Item.SetNextWidthFull();
        if (Im.Input.Text("##stitchname"u8, ref name, "Name of the new mod"u8, maxLength: 64))
            _stitchName = name.Trim().Length > 0 ? name : string.Empty;
        CtrlHelper.AddHoverText($"The name of the new mod in Penumbra. It is made from the pieces until you type your own.\nEmpty it to get the made name back.");
        using (Im.Disabled(pieces.Count == 0 || _loadingItems || IsBusy || _moving || _sources == null))
        {
            if (NeuroStyle.Button(pieces.Count == 0 ? "Tick a piece first" : pieces.Count == 1 ? "Stitch 1 piece into a new mod" : $"Stitch {pieces.Count} pieces into a new mod", "stitch", NeuroStyle.Action,
                    WideButton(1) with { Y = NeuroStyle.TallButton }))
                Stitch(pieces);
        }
        CtrlHelper.AddHoverText("Makes a new mod in Penumbra with these pieces, the way you see them here, and turns it on.\nTheir materials and textures are copied along.");
        if (_stitchMessage.Length > 0)
        {
            if (_stitchMessage.StartsWith("Not stitched", StringComparison.Ordinal) || _stitchMessage.StartsWith("Stitching did not work", StringComparison.Ordinal))
                NeuroStyle.Problem(_stitchMessage);
            else
                Im.TextWrapped(_stitchMessage);
        }

        // Gone as soon as the character has that tail or those ears.
        foreach (var (slot, lands) in _stitchLands)
        {
            if (WornSpot(slot) is not { } mine || mine == lands)
                continue;

            Im.TextWrapped($"To see it, the mod has to be on in Penumbra, and your character needs {(slot == "til" ? "tail" : "ears")} {int.Parse(lands[1..])}.");
        }

        if (!_stitchBroken)
            return;

        using (Im.Disabled(pieces.Count == 0 || _loadingItems || IsBusy || _moving || _sources == null))
        {
            if (NeuroStyle.Button("Make it anyway", "stitchanyway", NeuroStyle.Choice, WideButton(1)))
                Stitch(pieces, true);
        }
        CtrlHelper.AddHoverText("Makes the new mod without the missing file. That part will likely not show in the game, the rest does.");
    }

    // Pieces that are sewn onto another one, and that other one.
    private readonly Dictionary<(SculptItem Item, string Key), (SculptItem Item, string Key)> _stitchInto = new();
    private bool _openInto;
    private readonly HashSet<(SculptItem Item, string Key)> _stitchSeen = new();
    private bool _stitchBroken;

    // Where the tail and ears of the last new mod are, by slot, to tell when the character has another one.
    private readonly Dictionary<string, string> _stitchLands = new();

    /// <summary>The piece this one is sewn onto, or null if it is on its own. Also null while that other one is not in the new mod.</summary>
    private SculptPiece? HostOf(SculptPiece piece)
        => _stitchInto.TryGetValue((piece.Item, piece.Key), out var host) ? StitchPieces().FirstOrDefault(p => (p.Item, p.Key) == host) : null;

    /// <summary>Any piece can hold other pieces, also a tail or hair, and also one that is not ticked yet. A piece that is sewn onto another one itself can not.</summary>
    private List<SculptPiece> HostsFor(SculptPiece piece)
        => _pieces.Where(p => p != piece && !p.Item.Hidden.Contains(p.Key) && StitchWriter.IdOf(p.Source.GamePath) != null && HostOf(p) == null).ToList();

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<int[], HashSet<string>> _materialsOf = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<int[], HashSet<string>> _materialsSewn = new();

    /// <summary>The materials of a piece as it is shown now. Hiding a part gives another list of triangles, so then they are counted again.</summary>
    private HashSet<string> MaterialsOf(SculptPiece piece, bool sewn)
        => (sewn ? _materialsSewn : _materialsOf).GetValue(piece.Shown, _ =>
        {
            try
            {
                return _live.ReadFile(piece.Source.File, piece.Source.GamePath) is { Length: > 0 } model ? StitchWriter.MaterialsOf(piece, model, sewn) : [];
            }
            catch (Exception ex)
            {
                _logger.Problem($"Counting the materials of {piece.Key} failed: {ex}");
                return [];
            }
        });

    /// <summary>Everything that becomes one item with this piece, with the piece itself first.</summary>
    private List<SculptPiece> Together(SculptPiece host)
        => StitchPieces().Where(p => p != host && HostOf(p) == host).Concat(host.Slot is "til" or "zer" ? OtherTails(host) : []).Prepend(host).Distinct().ToList();

    /// <param name="pieces">The one that holds the others goes first.</param>
    private int MaterialCount(IEnumerable<SculptPiece> pieces)
        => pieces.SelectMany((p, i) => MaterialsOf(p, i > 0 && p.Slot is not ("til" or "zer"))).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    /// <summary>How many of the materials the game can show in one item are used, and what to do when it is too many.</summary>
    private void DrawRoom(List<SculptPiece> together)
    {
        var count = MaterialCount(together);
        if (count > ModelJoiner.MaxMaterials)
            NeuroStyle.Problem($"Probably too much for one item: about {count} materials, and the game can show {ModelJoiner.MaxMaterials}. Sew a piece onto another item, or hide parts with Show / hide.");
        else
            NeuroStyle.Note($"Materials: {count} of {ModelJoiner.MaxMaterials}");
        CtrlHelper.AddHoverText("A material is one kind of fabric. The game can show 10 in one item.\nPieces of one mod share the materials that are the same.\n\n"
            + string.Join("\n", together.Select((p, i) => $"{p.Label}: {MaterialsOf(p, i > 0 && p.Slot is not ("til" or "zer")).Count}")));
    }

    /// <summary>The button to make a piece part of another one.</summary>
    private void DrawSewOnto(SculptPiece piece)
    {
        if (StitchPieces().Any(p => HostOf(p) == piece))
        {
            NeuroStyle.Note("Another piece is sewn onto this one.");
            return;
        }

        if (NeuroStyle.Button(HostOf(piece) is { } host ? $"Sew onto: {host.Label}" : "Sew onto: nothing", "sewonto", NeuroStyle.Choice, WideButton(1)))
            _openInto = true;
        CtrlHelper.AddHoverText("Makes this piece part of another one, so you wear both with one item.\nFor example a hat that comes with a top: then your hat slot is free. Or a clip that is part of your hair.\n\nThe game can show 10 materials in one item. The list shows how many it would be.");
    }

    /// <summary>The pieces this one can be sewn onto.</summary>
    private void DrawSewOntoMenu()
    {
        // Opened here, outside the row of the piece, so it has the same name where it is opened and drawn.
        if (_openInto)
        {
            _openInto = false;
            Im.Popup.Open("##sewonto"u8);
        }

        using var menu = Im.Popup.Begin("##sewonto"u8);
        if (!menu || _piece is not { } piece)
            return;

        var key = (piece.Item, piece.Key);
        if (Im.Selectable("Nothing: keep it as its own piece"u8, HostOf(piece) == null))
            _stitchInto.Remove(key);
        var hosts = HostsFor(piece);
        foreach (var host in hosts)
        {
            using var id = Im.Id.Push($"{host.Item.GetHashCode()}{host.Key}");
            // Told before it is picked, so there is no surprise after pressing Stitch.
            var count = MaterialCount(Together(host).Append(piece));
            var full = count > ModelJoiner.MaxMaterials;
            using var red = Im.Color.Push(ImGuiColor.Text, NeuroStyle.Wrong, full);
            if (Im.Selectable($"{host.Label}: {host.Item.Name} ({(full ? $"probably too much, {count} of {ModelJoiner.MaxMaterials}" : $"{count} of {ModelJoiner.MaxMaterials}")} materials)###host", HostOf(piece) == host))
            {
                _stitchInto[key] = (host.Item, host.Key);
                _stitchOut.Remove((host.Item, host.Key));
                _stitchInto.Remove((host.Item, host.Key));
            }
        }

        if (hosts.Count == 0)
            NeuroStyle.TipNote("Load another mod or press What I wear first.");
        Im.Separator();
        NeuroStyle.TipNote("These are the pieces you have open. To put it on something you do not have open, such as glasses, use Lands on.");
    }

    /// <summary>
    /// Ticks for the ears and the tail of a model that has both, as mods for Miqo'te do. That way the ears of one mod
    /// go with the tail of another.
    /// </summary>
    private void DrawEarsAndTail(SculptPiece piece)
    {
        if (piece.Slot is not ("til" or "zer") || OpenClothes.FirstOrDefault(p => p.Item == piece.Item) is not { } preset)
            return;

        var both = PartsOfTail(piece);
        if (NoRoom(piece) is { Length: > 0 } why)
            NeuroStyle.Problem(why);
        // Also for a mod with only a tail or only ears: then the tick of the piece itself is the one to take away.
        if (Double(piece) is { Length: > 0 } twice)
            NeuroStyle.Problem($"Two {twice}! Your character can only have 1 tail and 1 pair of ears. Take the tick away at the ones you do not want.");
        if (both.Ears.Count == 0 || both.Tail.Count == 0)
            return;

        using var disabled = Im.Disabled(_painting || _loadingItems);
        foreach (var head in (ReadOnlySpan<bool>)[true, false])
        {
            if (!head)
                Im.Line.Same();
            var these = head ? both.Ears : both.Tail;
            var on = Shows(piece, these);
            if (Im.Checkbox(head ? "Ears" : "Tail", ref on))
            {
                foreach (var part in these)
                    piece.Switch(part, on);
                AfterHiding(preset);
            }
            CtrlHelper.AddHoverText(head
                ? "This tail mod has ears in it. Take the tick away to snip the ears off."
                : "Take the tick away to snip the tail off and keep only the ears.\nThen open another tail mod too: both are stitched into one.");
        }
    }

    /// <summary>Why a tail or ears can not be worn by this race, or empty if they can.</summary>
    private string NoRoom(SculptPiece piece)
        => piece.Slot is "til" or "zer" && _sources is { Race: not 0 } && HostOf(piece) == null && StitchWriter.IdOf(piece.Source.GamePath) is { } own
            && (!_stitchOnto.TryGetValue((piece.Item, piece.Key), out var onto) || onto.Id[0] == own[0]) && Spots(piece, own).Count == 0
                ? piece.Slot == "til" ? "Your race has no tail in the game, so you would not see this one." : "Your race has no ears of this kind in the game, so you would not see these."
                : string.Empty;

    /// <summary>The parts of a tail model that are ears, and those that are the tail. Parts the mod itself hides do not count.</summary>
    private (List<string> Ears, List<string> Tail) PartsOfTail(SculptPiece piece)
    {
        var onHead = _onHead.GetValue(piece.Part, part => ModelMeshLoader.PartsOnHead(part));
        var parts = piece.Part.PartNames.Select((p, i) => (p.Id, Head: onHead[i], ByMod: piece.ModTurnsOff(p.Attributes))).Where(p => !p.ByMod).ToList();
        return (parts.Where(p => p.Head).Select(p => p.Id).ToList(), parts.Where(p => !p.Head).Select(p => p.Id).ToList());
    }

    private static bool Shows(SculptPiece piece, List<string> parts)
        => parts.Any(p => !piece.IsOff(p));

    /// <summary>The other tails that go into the same spot as this one, so they become one with it.</summary>
    private List<SculptPiece> OtherTails(SculptPiece piece)
    {
        string? Spot(SculptPiece p)
            => _stitchOnto.TryGetValue((p.Item, p.Key), out var onto) ? onto.Id : StitchWriter.IdOf(p.Source.GamePath);
        return StitchPieces().Where(p => p != piece && p.Slot == piece.Slot && HostOf(p) == null && Spot(p) == Spot(piece)).ToList();
    }

    /// <summary>What this tail and another one in the same spot both have: "tails", "pairs of ears" or both. Empty if there is one of each.</summary>
    private string Double(SculptPiece piece)
    {
        var mine = PartsOfTail(piece);
        var others = OtherTails(piece).Select(p => (Piece: p, Parts: PartsOfTail(p))).ToList();
        var found = new List<string>();
        if (Shows(piece, mine.Tail) && others.Any(o => Shows(o.Piece, o.Parts.Tail)))
            found.Add("tails");
        if (Shows(piece, mine.Ears) && others.Any(o => Shows(o.Piece, o.Parts.Ears)))
            found.Add("pairs of ears");
        return string.Join(" and two ", found);
    }

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ViewerModelPart, bool[]> _onHead = new();

    /// <summary>The button under a piece that says where it lands, and opens the list to change that.</summary>
    private void DrawLandsOn(SculptPiece piece)
    {
        if (StitchWriter.IdOf(piece.Source.GamePath) is not { } own)
            return;

        var onto = _stitchOnto.GetValueOrDefault((piece.Item, piece.Key));
        var text = onto.Id is { Length: > 0 } ? $"Lands on: {onto.Name}" : $"Lands on: its own {ModModels.SlotName(piece.Key).ToLowerInvariant()} ({own})";
        if (NeuroStyle.Button(text, "landson", NeuroStyle.Choice, new Vector2(Im.ContentRegion.Available.X, 0)))
        {
            _ontoPiece = piece;
            _ontoSearch = string.Empty;
            _ontoSlot = _stitchOnto.TryGetValue((piece.Item, piece.Key), out var picked) && picked.Id[0] is 'e' or 'a'
                ? ModModels.IsGlasses($"{picked.Id}_{picked.Slot}") ? "gls" : picked.Slot
                : own[0] is 'e' or 'a' ? OwnSlot(piece) : "gls";
            _openOnto = true;
        }
        CtrlHelper.AddHoverText(own[0] is 't' or 'z'
            ? "Which tail or ears the game puts it on: the one your character has picked in the character creator."
            : "Which item of the game it shows up on. Wear that item, glamour or not, to see it.\n"
            + "Handy when two pieces would take the same spot.\nAll colors of that item show this piece. Best is an item that looks a bit alike, such as a top without sleeves for a top without sleeves.");
    }

    /// <summary>The tail or ears the character has now, such as t0003, for a piece of the same kind.</summary>
    private string? WornSpot(SculptPiece piece)
        => WornSpot(piece.Slot);

    private string? WornSpot(string slot)
        => _sources?.Worn.Concat(_sources.Body).Select(w => w.GamePath).FirstOrDefault(p => p.EndsWith($"_{slot}.mdl", StringComparison.OrdinalIgnoreCase)) is { } path ? StitchWriter.IdOf(path) : null;

    /// <summary>The tails or ears the game has for the race of the character. Au Ra also have some from 101.</summary>
    private List<string> Spots(SculptPiece piece, string own)
    {
        var race = StitchWriter.RaceFor(piece.Source.GamePath, _sources?.Race ?? 0);
        if (_spots.TryGetValue((race, own[0]), out var known))
            return known;

        return _spots[(race, own[0])] = Enumerable.Range(1, 20).Concat(Enumerable.Range(101, 20)).Select(n => $"{own[0]}{n:D4}")
            .Where(id => StitchWriter.ForRace(StitchWriter.MoveTo(piece.Source.GamePath, own, id), race) is var path && _live.ReadFile(path, path) is { Length: > 0 }).ToList();
    }

    private readonly Dictionary<(ushort Race, char Kind), List<string>> _spots = new();

    private static string OwnSlot(SculptPiece piece)
        => ModModels.IsGlasses(piece.Key) ? "gls" : piece.Slot;

    /// <summary>The items of the game a piece can go to in the new mod.</summary>
    private void DrawLandsOnMenu()
    {
        if (_openOnto)
        {
            _openOnto = false;
            _use.Look();
            Im.Popup.Open("##landson"u8);
        }

        using var menu = Im.Popup.Begin("##landson"u8);
        if (!menu || _ontoPiece is not { } piece || StitchWriter.IdOf(piece.Source.GamePath) is not { } own)
            return;

        var key = (piece.Item, piece.Key);
        void Pick(string id, string name)
        {
            if (id == own && (own[0] is 't' or 'z' || name == own || _ontoSlot == OwnSlot(piece)))
                _stitchOnto.Remove(key);
            else if (own[0] is 't' or 'z' && id[0] == own[0])
                _stitchOnto[key] = (id, name, piece.Slot);
            else
                _stitchOnto[key] = (id, $"{OntoSlots.First(s => s.Slot == _ontoSlot).Name}: {name}", _ontoSlot == "gls" ? "met" : _ontoSlot);
            Im.Popup.CloseCurrent();
        }

        var current = _stitchOnto.GetValueOrDefault(key).Id ?? own;
        if (own[0] is 't' or 'z')
        {
            var kind = own[0] == 't' ? "Tail" : "Ears";
            var worn = WornSpot(piece);
            foreach (var id in Spots(piece, own))
            {
                var shape = int.Parse(id[1..]);
                if (Im.Selectable($"{kind} {shape}{(id == worn ? " (you have this one)" : id == own ? " (its own)" : string.Empty)}", id == current))
                    Pick(id, $"{kind.ToLowerInvariant()} {shape} ({id})");
            }

            Im.Separator();
            NeuroStyle.TipNote("Or wear it as an item:");
        }

        // Any slot will do, such as a ring that goes on glasses.
        Im.Item.SetNextWidth(360f * Im.Style.GlobalScale);
        using (var slots = Im.Combo.Begin("##ontoslot"u8, $"Slot: {OntoSlots.First(s => s.Slot == _ontoSlot).Name}", ComboFlags.HeightLargest))
        {
            if (slots)
            {
                foreach (var (slot, name) in OntoSlots)
                {
                    if (Im.Selectable(name, slot == _ontoSlot))
                        (_ontoSlot, _ontoSearch) = (slot, string.Empty);
                }
            }
        }
        CtrlHelper.AddHoverText("Which slot the piece goes in. Pick another one to wear, for example, a ring as glasses.");

        if (Im.Selectable($"Its own {ModModels.SlotName(piece.Key).ToLowerInvariant()} ({own})", current == own))
            Pick(own, own);
        Im.Item.SetNextWidth(360f * Im.Style.GlobalScale);
        if (Im.Window.Appearing)
            Im.Keyboard.SetFocusHere();
        Im.Input.Text("##ontosearch"u8, ref _ontoSearch, "Search items of the game..."u8, maxLength: 64);
        _use.DrawTick();
        using var list = Im.Child.Begin("ontolist"u8, new Vector2(360f * Im.Style.GlobalScale, 260f * Im.Style.GlobalScale), true);
        if (!list)
            return;

        var items = _live.ItemsFor(_ontoSlot);
        var free = _use.OnlyFree;
        if (items.Count == 0)
            NeuroStyle.Note("No items found for this slot.");
        var search = _ontoSearch.Trim();
        var found = items.Where(i => search.Length == 0 || i.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || i.Id.Contains(search, StringComparison.OrdinalIgnoreCase)).Where(i => !free || i.Id == current || _use.By(i.Id, _ontoSlot).Count == 0).ToList();
        if (free && !_use.Known)
            NeuroStyle.TipNote("Looking which items are free...");
        if (found.Count > 300)
            NeuroStyle.TipNote("There are more: type a part of the name to find it.");
        foreach (var (name, id) in found.Take(300))
        {
            using var itemId = Im.Id.Push(id);
            // Many items share one look. Show the one that was searched for, and the rest at the mouse.
            var names = name.Split(", ");
            var first = search.Length == 0 ? names[0] : names.FirstOrDefault(n => n.Contains(search, StringComparison.OrdinalIgnoreCase)) ?? names[0];
            if (Im.Selectable(names.Length == 1 ? $"{first} ({id})" : $"{first} +{names.Length - 1} more ({id})", id == current))
                Pick(id, first);
            if (names.Length > 1)
                CtrlHelper.AddHoverText($"These items look the same, so the piece shows on all of them:\n{string.Join("\n", names.Take(20))}{(names.Length > 20 ? $"\nand {names.Length - 20} more" : string.Empty)}");
        }
    }

    /// <summary>
    /// The files of the mod of a piece, and what it tells the game. For what you wear, that mod is looked up with the options it has now.
    /// </summary>
    private (IReadOnlyDictionary<string, string> Files, IReadOnlyList<Newtonsoft.Json.Linq.JObject> Said) FromMod(SculptPiece piece, SculptLive.Sources sources)
    {
        if (piece.Item.Mod.Length > 0 || SculptLive.ModOf(sources, piece.Source.File) is not { } folder)
            return (piece.Files, piece.Changes);

        try
        {
            var mod = new ModModels(Path.Combine(sources.ModFolder, folder));
            var options = mod.Defaults();
            foreach (var (group, chosen) in _live.ChosenOptions(sources.Collection, folder, string.Empty) ?? new())
                options[group] = chosen;
            var (files, said) = (new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), new List<Newtonsoft.Json.Linq.JObject>());
            mod.Find(options, true, files, said);
            // What the character uses now comes first.
            foreach (var (path, file) in piece.Files)
                files[path] = file;
            return (files, said);
        }
        catch (Exception ex)
        {
            _logger.Debug($"NeuroStitch could not read the mod {folder}: {ex.Message}");
            return (piece.Files, piece.Changes);
        }
    }

    /// <summary>
    /// The bone something small has to hang on after it was dragged to another place of the body, such as a ring on the face:
    /// it would follow the finger else. Null if it can keep its own.
    /// </summary>
    private string? NewBone(SculptPiece piece, string target, SculptLive.Sources sources)
    {
        if (piece.Slot is not ("met" or "ear" or "nek" or "wrs" or "rir" or "ril") || piece.Item.Places.GetValueOrDefault(piece.Key) is not { } place || _mesh is not { } body)
            return null;

        string? BoneAt(Vector3 spot)
        {
            var (nearest, bone) = (float.MaxValue, (string?)null);
            foreach (var part in body.Models)
            {
                for (var v = 0; v < part.Positions.Length && v + 1 < part.InfluenceStart.Length; v++)
                {
                    var away = Vector3.DistanceSquared(part.Positions[v], spot);
                    var (from, to) = (part.InfluenceStart[v], part.InfluenceStart[v + 1]);
                    if (away >= nearest || from == to)
                        continue;

                    nearest = away;
                    var most = Enumerable.Range(from, to - from).MaxBy(i => part.InfluenceWeights[i]);
                    bone = part.BoneNames[part.InfluenceBones[most]];
                }
            }

            // Everything on the head follows the head, not one lip or ear.
            for (var up = bone; up != null; up = sources.BoneParents.GetValueOrDefault(up))
            {
                if (up == "j_kao")
                    return up;
            }

            return bone;
        }

        var (before, after) = (BoneAt(place.Pivot), BoneAt(place.Pivot + place.Move));
        if (after == null || before == after)
            return null;

        // On hair, ears, hats and glasses it always follows the head.
        return StitchWriter.IdOf(target) is ['h' or 'z', ..] || ModModels.KeyOf(target).EndsWith("_met", StringComparison.Ordinal) ? "j_kao" : after;
    }

    /// <summary>A file a mod lacks: from a mod that is on now, or from another copy of the same mod, such as "Tail (2)".</summary>
    private string FindElsewhere(string gamePath, List<SculptPiece> pieces, string folder, Dictionary<string, List<Dictionary<string, string>>> known)
    {
        var now = _live.Resolve(gamePath);
        if (StitchWriter.IsChanged(gamePath, now))
            return now;

        static string Plain(string mod)
            => System.Text.RegularExpressions.Regex.Replace(mod, @"( \(\d+\))+$", string.Empty);
        if (!known.TryGetValue(folder, out var copies))
        {
            known[folder] = copies = [];
            var names = pieces.Select(p => p.Item.Mod).Where(m => m.Length > 0).Select(Plain).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var copy in Directory.EnumerateDirectories(folder).Where(d => names.Contains(Plain(Path.GetFileName(d)))))
            {
                try
                {
                    var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var mod = new ModModels(copy);
                    mod.Find(mod.Defaults(), all: files);
                    copies.Add(files);
                }
                catch (Exception ex)
                {
                    _logger.Debug($"NeuroStitch could not look in {copy}: {ex.Message}");
                }
            }
        }

        foreach (var files in copies)
        {
            if (files.TryGetValue(gamePath, out var file) && StitchWriter.IsChanged(gamePath, file) && _live.ReadFile(file, gamePath) is { Length: > 0 })
                return file;
        }

        return now;
    }

    /// <param name="anyway">Also when a mod is not complete, so some part of it will not show.</param>
    private void Stitch(List<SculptPiece> pieces, bool anyway = false)
    {
        TakeStored(true);
        if (_sources is not { } sources)
            return;

        _stitchBroken = false;
        _stitchLands.Clear();
        try
        {
            PbdFile? pbd = null;
            if (sources.Race != 0 && _live.ReadFile(sources.Deformer, ModelMeshLoader.RacialDeformerPath) is { Length: > 0 } deformer)
                pbd = new PbdFile(deformer);

            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var owner = new Dictionary<string, string>(StringComparer.Ordinal);
            var problems = new List<string>();
            var changes = new List<Newtonsoft.Json.Linq.JObject>();
            var targets = new Dictionary<SculptPiece, string>();
            var (number, failed) = (0, string.Empty);
            var known = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
            string Elsewhere(string path)
                => FindElsewhere(path, pieces, sources.ModFolder, known);
            // Some mods only bring another size of a piece: then its materials are in the mod it was made for.
            byte[]? Read(string file, string path)
                => _live.ReadFile(file, path) ?? (Path.IsPathRooted(file) || !path.EndsWith(".mtrl", StringComparison.OrdinalIgnoreCase) || Elsewhere(path) is not { } other || !StitchWriter.IsChanged(path, other) ? null : _live.ReadFile(other, path));
            List<global::Penumbra.GameData.Data.RacialDeformer>? Steps(ushort race)
                => race == sources.Race || race == 0 || sources.Race == 0 || pbd == null ? null : ModelMeshLoader.GetDeformers(pbd, sources.Race, race);
            var hosts = pieces.ToDictionary(p => p, HostOf);

            // The character has room for one of each. Said before anything else, as it is easy to fix.
            if (pieces.Where(p => p.Slot is "til" or "zer" && HostOf(p) == null).Select(Double).FirstOrDefault(d => d.Length > 0) is { } twice)
            {
                _stitchMessage = $"Not stitched, nothing was made. You can only use 1 tail and 1 pair of ears, and now there are two {twice}. Take the tick away at the ones you do not want.";
                return;
            }

            if (pieces.Select(NoRoom).FirstOrDefault(r => r.Length > 0) is { } noRoom)
            {
                _stitchMessage = $"Not stitched, nothing was made. {noRoom} Take its tick away.";
                return;
            }

            // Pieces that hold others go first, so there is something to sew onto.
            foreach (var piece in pieces.OrderBy(p => hosts[p] == null ? 0 : 1))
            {
                var name = $"{piece.Label} of {piece.Item.Name}";
                if (StitchWriter.IdOf(piece.Source.GamePath) is not { } own)
                {
                    problems.Add($"{name} can not be stitched");
                    continue;
                }

                if (_live.ReadFile(piece.Source.File, piece.Source.GamePath) is not { Length: > 0 } bytes)
                {
                    failed = $"{name} could not be read.";
                    break;
                }

                // Made for a race this one does not borrow from: changed first, then all that was done to it here comes on top.
                var (race, borrowed) = (ModelMeshLoader.ModelRace(piece.Source.GamePath), true);
                if (StitchWriter.RaceFor(piece.Source.GamePath, sources.Race) != race && Steps(race) == null)
                {
                    if (pbd == null || ModelMeshLoader.BetweenRaces(bytes, pbd, race, sources.Race, sources.BoneParents) is not { } changed)
                    {
                        failed = $"{name} is made for another race, and could not be changed to yours.";
                        break;
                    }

                    (bytes, borrowed) = (changed, false);
                }

                var model = Reshaped(piece, bytes, sources, pbd) ?? bytes;

                // Parts the mod itself hides with these options stay hidden. On another piece the game does not switch any, so what is not seen now goes too.
                var host = hosts[piece];
                var seen = host == null ? null : piece.Part.TriangleParts.ToHashSet();
                var gone = piece.Part.PartNames.Where((p, i) => piece.ModTurnsOff(p.Attributes) || seen?.Contains(i) == false).Select(p => p.Id).ToHashSet();
                model = ModelMeshLoader.Hide(model, gone) ?? model;

                if (host != null)
                {
                    if (!targets.TryGetValue(host, out var onto))
                    {
                        failed = $"{name} could not be sewn onto {host.Label}.";
                        break;
                    }

                    var (from, to) = (borrowed ? race : sources.Race, ModelMeshLoader.ModelRace(onto));
                    if (from != to)
                    {
                        if (pbd == null)
                        {
                            failed = $"{name} and {host.Label} are made for other races, and the file to change that could not be read.";
                            break;
                        }
                    }

                    var spotBone = StitchWriter.SameSlot(piece.Source.GamePath, onto) ? null : NewBone(piece, onto, sources);
                    if (spotBone != null)
                        model = ModelJoiner.HangOn(ModelMeshLoader.ToRace(model, Steps(from), null, sources.BoneParents), spotBone);
                    if (spotBone != null || from != to)
                        model = ModelMeshLoader.ToRace(model, spotBone != null ? null : Steps(from), Steps(to), sources.BoneParents);
                    failed = StitchWriter.Join(piece.Source.GamePath, onto, model, ++number, true, piece.Files, Read, files, owner, name, problems);
                    if (failed.Length > 0)
                        break;
                    continue;
                }

                var target = _stitchOnto.TryGetValue((piece.Item, piece.Key), out var spot)
                    ? StitchWriter.TargetPath(piece.Source.GamePath, spot.Id, spot.Slot) : piece.Source.GamePath.Replace('\\', '/').ToLowerInvariant();
                // Made for another race: the game would not look for it on this character, so it is reshaped, the same as it is shown here.
                var (made, wanted) = (ModelMeshLoader.ModelRace(target), StitchWriter.RaceFor(target, sources.Race));
                if (made != wanted)
                {
                    if (borrowed)
                        model = ModelMeshLoader.ToRace(model, Steps(made), Steps(wanted), sources.BoneParents);
                    target = StitchWriter.ForRace(target, wanted);
                }

                var sameSlot = StitchWriter.SameSlot(piece.Source.GamePath, target);
                if (!sameSlot)
                {
                    // The game does not switch parts there, so what is not seen now goes too.
                    var visible = piece.Part.TriangleParts.ToHashSet();
                    model = ModelMeshLoader.Hide(model, piece.Part.PartNames.Where((_, i) => !visible.Contains(i)).Select(p => p.Id).ToHashSet()) ?? model;
                    if (NewBone(piece, target, sources) is { } bone)
                    {
                        var steps = Steps(ModelMeshLoader.ModelRace(target));
                        model = ModelMeshLoader.ToRace(ModelJoiner.HangOn(ModelMeshLoader.ToRace(model, steps, null, sources.BoneParents), bone), null, steps, sources.BoneParents);
                    }
                }

                targets[piece] = target;
                // Two tails, or two pairs of ears, become one: such as the ears of one mod and the tail of another.
                if (StitchWriter.NeedsJoin(target, model, files))
                {
                    failed = StitchWriter.Join(piece.Source.GamePath, target, model, ++number, false, piece.Files, Read, files, owner, name, problems);
                    if (failed.Length > 0)
                        break;
                    continue;
                }

                if (files.ContainsKey(target))
                {
                    failed = piece.IsHair ? $"{owner[target]} and {name} are the same hairstyle. Take the tick away at one of them."
                        : $"{owner[target]} and {name} are on the same item. Press Change at one of them, and pick another item with Lands on.";
                    break;
                }

                var (own2, saidByMod) = FromMod(piece, sources);
                var told = StitchWriter.Carry(piece.Source.GamePath, target, saidByMod);
                changes.AddRange(told);
                // Put on another item, tail or ears, the way the item swap of Penumbra does it.
                if (!target.Equals(piece.Source.GamePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
                {
                    if (StitchWriter.Move(piece.Source.GamePath, model, target, ++number, piece.Files, Read, files, owner, name, problems) == null)
                    {
                        failed = $"{name} could not be put on {spot.Name ?? "your race"}.";
                        break;
                    }

                    changes.AddRange(StitchWriter.Versions(target, sameSlot ? piece.Source.Attributes : null, _live.ReadFile));
                    changes.AddRange(StitchWriter.Races(target, sources.Race));
                    continue;
                }

                if (piece.Source.Attributes is { } parts && !told.Any(c => (string?)c["Type"] == "Imc"))
                    changes.AddRange(StitchWriter.Versions(target, parts, _live.ReadFile, true));
                // The game has to look for the model of this race, also when the mod it came from is off.
                if (Path.IsPathRooted(piece.Source.File) && !told.Any(c => (string?)c["Type"] == "Eqdp"))
                    changes.AddRange(StitchWriter.Races(target, sources.Race));
                StitchWriter.Put(target, model, files, owner, name, problems);
                StitchWriter.AddNeeded(piece.Source.GamePath, ++number, piece.Part, own2, Read, files, owner, name, problems);
            }

            // Two pieces of one mod can share a material. Other clashes would give one of them the wrong colors, so then nothing is made.
            if (failed.Length == 0 && problems.FirstOrDefault(p => p.Contains(" both change ", StringComparison.Ordinal)) is { } clash)
                failed = clash;
            if (failed.Length == 0 && StitchWriter.Missing(files, owner, _live.ReadFile, _live.InGame, Elsewhere) is { Count: > 0 } lost && !anyway)
            {
                failed = $"The mod of {lost[0].Piece} is not complete: its file {lost[0].File} could not be found, so the game would not show that part. If it is an extra size for another mod, turn that other mod on too. Else install it again, or use another copy of it.";
                _stitchBroken = true;
            }

            if (failed.Length > 0 || files.Count == 0)
            {
                _stitchMessage = failed.Length > 0 ? $"Not stitched, nothing was made. {failed}" : "Nothing to stitch: " + string.Join("; ", problems.Distinct());
                Problems.Remember(_stitchMessage);
                return;
            }

            var title = _stitchName.Trim().Length > 0 ? _stitchName.Trim() : AutoName(pieces);
            var folder = StitchWriter.FreeFolder(sources.ModFolder, title);
            StitchWriter.Write(sources.ModFolder, folder, title, files, pieces.Select(p => p.Item.Name).Where(n => n.Length > 0), changes);
            // Whatever changes the same files now has to go below the new mod, also an older one made here, or it would not be seen.
            // The same item made for another race counts too: such a mod can tell the game to use that one.
            var races = sources.Race == 0 ? [] : ((GenderRace)sources.Race).Dependencies().Select(r => $"/c{(ushort)r:D4}").ToList();
            var below = _live.ModsOf(sources, files.Keys.Concat(targets.Values.Where(t => !t.Contains("/human/")).SelectMany(t => races.Select(r => t.Replace($"/c{ModelMeshLoader.ModelRace(t):D4}", r)))));
            var answer = _live.AddNewMod(sources, folder, pieces.Select(p => p.Item.Mod).Concat(below));
            if (_live.IsShown)
                _live.Refresh();
            foreach (var place in targets.Values)
            {
                var kind = Path.GetFileNameWithoutExtension(place).Split('_')[^1];
                if (kind is "til" or "zer" && StitchWriter.IdOf(place) is { } lands)
                    _stitchLands[kind] = lands;
            }

            var others = problems.Distinct().ToList();
            _stitchMessage = (answer.Length > 0 ? answer : $"Stitched {pieces.Count} piece{(pieces.Count == 1 ? string.Empty : "s")} into the new mod \"{title}\". It is on in Penumbra.")
                + (others.Count > 0 ? "\nBut: " + string.Join("; ", others) : string.Empty);
        }
        catch (InvalidOperationException ex)
        {
            _stitchMessage = $"Not stitched, nothing was made: {ex.Message}.";
            Problems.Remember(_stitchMessage);
        }
        catch (Exception ex)
        {
            _logger.Problem($"NeuroStitch failed: {ex}");
            _stitchMessage = $"Stitching did not work: {ex.Message}";
        }
    }
}
