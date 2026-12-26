using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;
using NeuroStitch.Features.Merge;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Files;

namespace NeuroStitch.UI;

/// <summary>The page where a copy of a whole mod is put on another item of the game, or made to work for more races.</summary>
public sealed class ChangeView(MergeLive live, SculptLive game, ItemUse use, Logger logger)
{
    private const int MaxFound = 200;

    private static readonly (string Slot, string Name)[] WearSlots =
    [
        ("met", "Hat"), ("gls", "Glasses"), ("top", "Top"), ("glv", "Gloves"), ("dwn", "Legs"), ("sho", "Shoes"),
        ("ear", "Earrings"), ("nek", "Necklace"), ("wrs", "Bracelets"), ("rir", "Right ring"), ("ril", "Left ring"), ("both", "Both rings"), ("choice", "Left / right switch"),
    ];

    // How many of them are in each row.
    private static readonly int[] WearRows = [6, 3, 4];

    private sealed record Result(string Folder, string Name, string Problem, List<string> Notes, long Bytes = 0);

    private List<(string Folder, string Name)> _list = [];
    private long _drawn = long.MinValue / 2;
    private string _search = string.Empty;
    private (string Folder, string Name)? _mod;
    private List<ModMover.Piece> _pieces = [];
    private readonly Dictionary<string, (string Id, string Name)> _moves = [];
    private readonly HashSet<ushort> _races = [];

    // Only rings that change hands are in here.
    private readonly Dictionary<string, ModMover.Hands> _hands = [];

    // The new slot of pieces that get another one, also while the item still has to be picked. A ring that only changes hands is not in here.
    private readonly Dictionary<string, string> _slots = [];

    // Rings that are the same on both hands are one line on the page. Only the right one is in the pieces then, and its key is in here.
    // With it: whether the mod has something to switch between the hands already.
    private readonly Dictionary<string, bool> _pairs = [];
    private string _open = string.Empty;

    // Only items of this slot are in the list, "ring" for all rings. Empty for everything.
    private string _filter = string.Empty;

    // How a piece is worn once it goes on a ring, by its key.
    private readonly Dictionary<string, string> _ringAs = [];
    private List<(string Slot, string Name, string Id)> _found = [];
    private string _foundFor = string.Empty;
    private long _foundAt = long.MinValue / 2;
    private string _itemSearch = string.Empty;
    private string _name = string.Empty;
    private Task<Result>? _making;

    // How big the mod is. Looked up in the background when a mod is picked, null until then.
    private Task<ModMover.Weight>? _weight;
    private string _message = string.Empty;
    private bool _wrong;
    private bool _canTurnOff;

    private static Vector2 Wide
        => new(MathF.Max(Im.ContentRegion.Available.X, 1f), NeuroStyle.TallButton);

    /// <summary>First the list of mods, and once one is picked the other steps.</summary>
    public void Draw()
    {
        TakeResult();
        NeuroStyle.Note("Makes a copy of a mod, with all its sizes and options, on another item or for more races. Your old mod stays as it is.");
        using var page = Im.Child.Begin("changepage"u8, new Vector2(0, 0), false);
        if (!page)
            return;

        using (Im.Disabled(_making != null))
        {
            if (_mod is not { } mod)
            {
                var now = Environment.TickCount64;
                if (now - _drawn > 1000)
                    ListMods();
                _drawn = now;
                DrawMessage();
                DrawList();
                return;
            }

            DrawMod(mod);
            if (_pieces.Count > 0)
            {
                DrawItems();
                DrawRaces();
                DrawMake();
            }
        }

        DrawMessage();
    }

    private void DrawMod((string Folder, string Name) mod)
    {
        if (NeuroStyle.Back("changeback"))
        {
            (_mod, _pieces, _message, _canTurnOff) = (null, [], string.Empty, false);
            return;
        }

        NeuroStyle.Section($"1. Which mod: {mod.Name}", string.Empty, NeuroStyle.Selected);
    }

    /// <summary>Step 1: the mods to pick from, with a search.</summary>
    private void DrawList()
    {
        NeuroStyle.Section("1. Which mod", "Click the mod you want to change.", NeuroStyle.Choice);
        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchchange"u8, ref _search, "Search your mods..."u8, maxLength: 64);
        using var list = Im.Child.Begin("changelist"u8, new Vector2(0, MathF.Max(200f * ImGuiHelpers.GlobalScale, Im.ContentRegion.Available.Y)), true);
        if (!list)
            return;

        var found = _list.Where(m => m.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase)).Take(MaxFound + 1).ToList();
        foreach (var mod in found.Take(MaxFound))
        {
            using var id = Im.Id.Push(mod.Folder);
            if (Im.Selectable($"{mod.Name}", false))
                SetMod(mod);
        }

        if (found.Count == 0)
            NeuroStyle.Note("No mod with this name.");
        else if (found.Count > MaxFound)
            NeuroStyle.Note("Type to find more.");
    }

    /// <summary>Asks Penumbra which mods there are.</summary>
    private void ListMods()
    {
        try
        {
            _list = live.Mods().Select(m => (m.Key, m.Value)).OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).ToList();
            use.Look();
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Could not ask Penumbra for your mods. Is it loaded?", true);
            logger.Problem($"Listing the mods failed: {ex}");
        }
    }

    /// <summary>Picks a mod: reads its pieces, and in the background how big it is.</summary>
    private void SetMod((string Folder, string Name) mod)
    {
        (_mod, _pieces, _open, _name, _message, _canTurnOff) = (mod, [], string.Empty, string.Empty, string.Empty, false);
        _moves.Clear();
        _hands.Clear();
        _slots.Clear();
        _pairs.Clear();
        _ringAs.Clear();
        _filter = string.Empty;
        _races.Clear();
        try
        {
            _pieces = ModMover.PiecesOf(Path.Combine(live.ModRoot, mod.Folder));
            var folder = Path.Combine(live.ModRoot, mod.Folder);
            foreach (var (item, toggle) in ModMover.SameOnBothHands(folder))
            {
                _pairs[$"{item}_rir"] = toggle;
                _pieces.RemoveAll(p => p.Key == $"{item}_ril");
            }

            // With only one piece there is nothing to choose between, so its buttons are there at once.
            if (_pieces.Count == 1)
                _open = _pieces[0].Key;
            _weight = _pieces.Count == 0 ? null : Task.Run(() => ModMover.WeightOf(folder));
            if (_pieces.Count == 0)
                (_message, _wrong) = ("This mod has no models of clothes or jewelry, so there is nothing to move. Mods that only change colors, hair, tails or bodies do not work here.", true);
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("This mod could not be read.", true);
            logger.Problem($"Reading {mod.Folder} to change it failed: {ex}");
        }
    }

    private static string SlotOf(ModMover.Piece piece)
        => ModModels.IsGlasses(piece.Key) ? "gls" : piece.Slot;

    private string ItemName(string slot, string id)
        => game.ItemsFor(slot).FirstOrDefault(i => i.Id == id).Name is { Length: > 0 } name ? name.Split(", ") is var names && names.Length > 1 ? $"{names[0]} +{names.Length - 1} more" : name : id;

    /// <summary>Step 2: a button for each piece, that opens the list of items below it.</summary>
    private void DrawItems()
    {
        NeuroStyle.Section("2. Onto what", _pieces.Count > 1 ? "Click a piece, then the item to put it on. Skip this if you only want more races."
            : "Click the item to put it on. Skip this if you only want more races.", NeuroStyle.Choice);
        foreach (var piece in _pieces)
        {
            using var id = Im.Id.Push(piece.Key);
            var slot = SlotOf(piece);
            var moved = _moves.TryGetValue(piece.Key, out var to);
            var pick = !moved && _slots.ContainsKey(piece.Key);
            if (NeuroStyle.Button($"{PieceName(piece)}: {(moved ? to.Name : pick ? "pick an item below" : $"stays on {ItemName(slot, piece.Id)}")}", "piece", moved ? NeuroStyle.Selected : NeuroStyle.Choice, Wide with { Y = 0 }))
                (_open, _itemSearch, _filter) = (_open == piece.Key ? string.Empty : piece.Key, string.Empty, string.Empty);
            if (_open != piece.Key)
                continue;

            DrawWearAs(piece);
            DrawPicker(piece);
        }
    }

    /// <summary>The name of the slot, and if that changes the new one.</summary>
    private string PieceName(ModMover.Piece piece)
        => WornAs(piece) is var now && now == OwnSlot(piece) ? NameOf(now) : $"{NameOf(OwnSlot(piece))}, worn as {NameOf(now).ToLowerInvariant()}";

    private static string NameOf(string slot)
        => WearSlots.First(s => s.Slot == slot).Name;

    /// <summary>The slot a piece gets, as in <see cref="WearSlots"/>.</summary>
    private string WornAs(ModMover.Piece piece)
        => _hands.GetValueOrDefault(piece.Key) is var hands && hands is ModMover.Hands.Both or ModMover.Hands.Choice ? hands == ModMover.Hands.Both ? "both" : "choice" : _slots.TryGetValue(piece.Key, out var slot) ? slot
            : _hands.TryGetValue(piece.Key, out var hand) ? hand == ModMover.Hands.Left ? "ril" : "rir" : OwnSlot(piece);

    /// <summary>The slot a piece has in the mod itself, as in <see cref="WearSlots"/>.</summary>
    private string OwnSlot(ModMover.Piece piece)
        => _pairs.TryGetValue(piece.Key, out var toggle) ? toggle ? "choice" : "both" : SlotOf(piece);

    /// <summary>What you can wear a piece as: any slot, and a ring on both hands.</summary>
    private void DrawWearAs(ModMover.Piece piece)
    {
        if (NeuroNews.IsNew(NeuroNews.Slots))
        {
            Im.Text("NEW"u8, NeuroStyle.Peach);
            Im.Line.Same();
        }

        NeuroStyle.Note("The list below has everything. Click one of these to see only that kind:");
        var now = RingAs(piece);
        var first = 0;
        foreach (var columns in WearRows)
        {
            var size = new Vector2(MathF.Max(1f, (Im.ContentRegion.Available.X - (columns - 1) * Im.Style.ItemSpacing.X) / columns), 0f);
            for (var i = first; i < first + columns; i++)
            {
                if (i > first)
                    Im.Line.Same();
                var (slot, name) = WearSlots[i];
                var ring = IsRing(slot);
                var on = ring ? _filter.Length == 0 && IsRing(WornAs(piece)) && slot == now || _filter == "ring" && slot == now : _filter == slot;
                if (NeuroStyle.Button(name, $"wear{slot}", on ? NeuroStyle.Selected : NeuroStyle.Choice, size))
                    PressSlot(piece, slot);
                if (!ring)
                    CtrlHelper.AddHoverText("Shows only these items in the list. Click it again to see everything.");
                if (slot == "choice")
                    CtrlHelper.AddHoverText("The new mod gets a switch \"Ring hand\" in Penumbra: right ring or left ring.\nWith Both rings it always works on both hands, without a switch.");
            }

            first += columns;
        }

        var bare = _filter.Length > 0 ? _filter : WornAs(piece);
        if (bare is "top" or "glv" or "dwn" or "sho" && bare != SlotOf(piece))
            NeuroStyle.Note("The game takes that part of your body from the clothes in this slot. If this mod has no skin there, you will see a gap. The other slots do not have that.");
    }

    private static bool IsRing(string slot)
        => slot is "rir" or "ril" or "both" or "choice";

    /// <summary>How a piece is worn when it goes on a ring: what was clicked last, else as it is in the mod.</summary>
    private string RingAs(ModMover.Piece piece)
        => _ringAs.GetValueOrDefault(piece.Key) ?? (IsRing(WornAs(piece)) ? WornAs(piece) : piece.IsRing ? OwnSlot(piece) : "both");

    /// <summary>A click on one of the buttons. The kinds only filter the list. The rings also say on which hand, which counts at once for something that is a ring already.</summary>
    private void PressSlot(ModMover.Piece piece, string slot)
    {
        if (!IsRing(slot))
        {
            _filter = _filter == slot ? string.Empty : slot;
            return;
        }

        var same = RingAs(piece) == slot;
        _filter = same && _filter == "ring" ? string.Empty : "ring";
        _ringAs[piece.Key] = slot;
        if (IsRing(WornAs(piece)))
            WearAs(piece, slot);
    }

    /// <summary>Puts a piece on an item of the list, in the slot of that item.</summary>
    private void PutOn(ModMover.Piece piece, (string Slot, string Name, string Id) item, string name)
    {
        var slot = item.Slot == "rir" ? RingAs(piece) : item.Slot;
        if (slot != WornAs(piece))
            WearAs(piece, slot);
        Move(piece, (item.Id, name));
    }

    /// <summary>Back to how it is in the mod.</summary>
    private void Stay(ModMover.Piece piece)
    {
        if (_slots.Remove(piece.Key))
            _hands.Remove(piece.Key);
        Move(piece, null);
    }

    /// <summary>
    /// The items for the list: of all slots, or only those of the button that is on. Looked up twice a second at most, as there are thousands.
    /// </summary>
    private List<(string Slot, string Name, string Id)> FoundFor(ModMover.Piece piece)
    {
        var search = _itemSearch.Trim();
        var asked = $"{piece.Key}|{_filter}|{RingAs(piece)}|{use.OnlyFree}|{search}";
        var now = Environment.TickCount64;
        if (asked == _foundFor && now - _foundAt < 500)
            return _found;

        (_foundFor, _foundAt) = (asked, now);
        var own = SlotOf(piece) == "ril" ? "rir" : SlotOf(piece);
        // Rings are one kind of item, whatever hand they are on.
        _found = WearSlots.Select(s => s.Slot).Where(s => s is not ("ril" or "both" or "choice") && (_filter.Length == 0 || s == (_filter == "ring" ? "rir" : _filter)))
            .SelectMany(s => game.ItemsFor(s).Where(i => (i.Id != piece.Id || s != own)
                && (search.Length == 0 || i.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || i.Id.Contains(search, StringComparison.OrdinalIgnoreCase))).Select(i => (Slot: s, i.Name, i.Id)))
            .Where(i => !use.OnlyFree || UsedBy(piece, i.Slot, i.Id).Count == 0).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Take(MaxFound + 1).ToList();
        return _found;
    }

    /// <summary>Gives a piece another slot. Its item is forgotten if that is not one of the new slot, and the list opens to pick one.</summary>
    private void WearAs(ModMover.Piece piece, string slot)
    {
        var hands = slot switch { "rir" => ModMover.Hands.Right, "ril" => ModMover.Hands.Left, "both" => ModMover.Hands.Both, "choice" => ModMover.Hands.Choice, _ => (ModMover.Hands)0 };
        var wasRing = WornAs(piece) is "rir" or "ril" or "both" or "choice";
        if (hands == 0 || !wasRing)
            _moves.Remove(piece.Key);
        _hands.Remove(piece.Key);
        _slots.Remove(piece.Key);
        _message = string.Empty;
        if (piece.IsRing && hands != 0)
        {
            // A ring that stays a ring only changes hands, and can keep its item.
            // A pair can also be made again as it is, so that every tick works on both hands.
            if (slot != OwnSlot(piece) || _pairs.ContainsKey(piece.Key))
                _hands[piece.Key] = hands;
            return;
        }

        if (slot == SlotOf(piece))
            return;

        _slots[piece.Key] = slot is "both" or "choice" ? "rir" : slot;
        if (slot is "both" or "choice")
            _hands[piece.Key] = hands;
        if (!_moves.ContainsKey(piece.Key))
            (_open, _itemSearch) = (piece.Key, string.Empty);
    }

    /// <summary>The mods that change an item already, on any hand this piece will be on.</summary>
    private List<string> UsedBy(ModMover.Piece piece, string slot, string id)
        => slot is "rir" ? (RingAs(piece) is var hand && hand is "both" or "choice" ? (string[])["rir", "ril"] : [hand]).SelectMany(s => use.By(id, s)).Distinct().ToList() : use.By(id, slot).ToList();

    /// <summary>The items of the game a piece can go to.</summary>
    private void DrawPicker(ModMover.Piece piece)
    {
        Im.Item.SetNextWidthFull();
        Im.Input.Text("##itemsearch"u8, ref _itemSearch, "Search everything: hats, glasses, clothes, jewelry..."u8, maxLength: 64);
        use.DrawTick();
        if (use.OnlyFree && !use.Known)
        {
            NeuroStyle.Note("Looking which items are free...");
            return;
        }

        using var list = Im.Child.Begin("itemlist"u8, new Vector2(0, 260f * ImGuiHelpers.GlobalScale), true);
        if (!list)
            return;

        if (Im.Selectable($"Stays on its own item ({piece.Id})", !_moves.ContainsKey(piece.Key)))
            Stay(piece);
        var search = _itemSearch.Trim();
        var found = FoundFor(piece);
        var worn = WornAs(piece) is var w && IsRing(w) ? "rir" : w;
        foreach (var (slot, name, id) in found.Take(MaxFound))
        {
            using var item = Im.Id.Push($"{slot}{id}");
            var kind = slot == "rir" ? "Ring" : NameOf(slot);
            var names = name.Split(", ");
            var first = search.Length == 0 ? names[0] : names.FirstOrDefault(n => n.Contains(search, StringComparison.OrdinalIgnoreCase)) ?? names[0];
            var by = UsedBy(piece, slot, id);
            if (Im.Selectable($"{kind}: {first}{(names.Length > 1 ? $" +{names.Length - 1} more" : string.Empty)} ({id}){(by.Count > 0 ? "  - in use" : string.Empty)}", slot == worn && _moves.GetValueOrDefault(piece.Key).Id == id))
                PutOn(piece, (slot, name, id), first);
            var tip = (names.Length > 1 ? $"These items look the same, so the piece shows on all of them:\n{string.Join("\n", names.Take(15))}{(names.Length > 15 ? $"\nand {names.Length - 15} more" : string.Empty)}\n" : string.Empty)
                + (by.Count > 0 ? $"Changed already by:\n{string.Join("\n", by.Take(8))}{(by.Count > 8 ? $"\nand {by.Count - 8} more" : string.Empty)}" : string.Empty);
            if (tip.Length > 0)
                CtrlHelper.AddHoverText(tip.Trim());
        }

        if (found.Count == 0)
            NeuroStyle.Note(use.OnlyFree ? "No free item with this name. Take the tick away to see all items." : "No item with this name.");
        else if (found.Count > MaxFound)
            NeuroStyle.Note("Type to find more.");
    }

    /// <summary>Remembers the new item of a piece, or forgets it.</summary>
    private void Move(ModMover.Piece piece, (string Id, string Name)? to)
    {
        // A ring is one item with a model for each hand, so both go along. Not if one of them is worn as something else.
        var together = piece.IsRing && !_slots.ContainsKey(piece.Key) ? _pieces.Where(p => p.Id == piece.Id && p.IsRing && !_slots.ContainsKey(p.Key)) : [piece];
        foreach (var one in together)
        {
            if (to is { } item)
                _moves[one.Key] = item;
            else
                _moves.Remove(one.Key);
        }

        _open = string.Empty;
        _message = string.Empty;
    }

    /// <summary>Step 3: female on the left, male on the right. Only one line if the mod works for all of them.</summary>
    private void DrawRaces()
    {
        if (ModMover.AllRaces.All(r => _pieces.All(p => ModMover.Fits(p, r.Race))))
        {
            NeuroStyle.Section("3. Which races", "It works for every race already, so there is nothing to do here.", NeuroStyle.Choice);
            return;
        }

        NeuroStyle.Section("3. Which races", "Tick the ones it has to work for too. Skip this if it is fine already.", NeuroStyle.Choice);
        var half = ModMover.AllRaces.Length / 2;
        var column = MathF.Max(1f, Im.ContentRegion.Available.X * 0.5f);
        for (var i = 0; i < half; i++)
        {
            DrawRace(ModMover.AllRaces[i]);
            Im.Line.Same(column);
            DrawRace(ModMover.AllRaces[i + half]);
        }

        NeuroStyle.Note("This changes the clothes to the height and build of a race. It does not fit them to another body mod.");
    }

    /// <summary>The tick of one race. It can not be changed if the mod works for that race already.</summary>
    private void DrawRace((ushort Race, string Name) race)
    {
        var already = _pieces.All(p => ModMover.Fits(p, race.Race));
        var on = already || _races.Contains(race.Race);
        using (Im.Disabled(already))
        {
            if (CtrlHelper.Checkbox($"{race.Name}{(already ? " (works already)" : string.Empty)}###race{race.Race}", ref on) && !already)
            {
                if (on)
                    _races.Add(race.Race);
                else
                    _races.Remove(race.Race);
                _message = string.Empty;
            }
        }
    }

    private string AutoName
        => $"{_mod?.Name} ({string.Join(", ", _moves.Values.Select(m => m.Name).Distinct().Take(1).Concat(HandsName).Concat(_races.Count switch { 0 => [], 1 => [ModMover.AllRaces.First(r => _races.Contains(r.Race)).Name.Split(',')[0]], _ => ["more races"] }))})";

    /// <summary>What changed about the hands, for the name of the new mod.</summary>
    private IEnumerable<string> HandsName
        => _hands.Values.Distinct().Take(1).Select(h => h switch { ModMover.Hands.Right => "right ring", ModMover.Hands.Left => "left ring", _ => "both rings" });

    /// <summary>Step 4: the name, how big it becomes, and the button.</summary>
    private void DrawMake()
    {
        NeuroStyle.Section("4. Make it", string.Empty, NeuroStyle.Choice);
        var clash = ModMover.Clash(_pieces, _moves.ToDictionary(m => m.Key, m => m.Value.Id), _hands, _slots);
        if (clash.Length > 0)
            NeuroStyle.Problem(clash);
        var pick = _slots.Keys.Any(s => !_moves.ContainsKey(s));
        var ready = clash.Length == 0 && !pick && (_moves.Count > 0 || _races.Count > 0 || _hands.Count > 0);
        if (ready)
        {
            var name = _name.Length > 0 ? _name : AutoName;
            Im.Item.SetNextWidthFull();
            if (Im.Input.Text("##changename"u8, ref name, "Name of the new mod"u8, maxLength: 96))
                _name = name.Trim().Length > 0 ? name : string.Empty;
            CtrlHelper.AddHoverText("The name of the new mod in Penumbra.");
            if (_weight is { IsCompletedSuccessfully: true, Result: var weight })
                NeuroStyle.Note($"The new mod will be about {Size(weight.With(_pieces, _races))}. The old one is {Size(weight.Files)}.");
        }

        using (Im.Disabled(!ready))
        {
            if (NeuroStyle.Button(_making != null ? "Making it..." : ready ? "Make the new mod" : clash.Length > 0 ? "Pick another item first" : pick ? "Pick an item for the new slot first" : ModMover.AllRaces.All(r => _pieces.All(p => ModMover.Fits(p, r.Race))) ? "Pick onto what first (step 2)" : "Pick onto what (step 2) or a race (step 3) first", "makechange", NeuroStyle.Action, Wide))
                Make((_name.Length > 0 ? _name : AutoName).Trim());
        }
        CtrlHelper.AddHoverText("Makes a new mod and puts it in Penumbra, with the options you have chosen now.\nYour old mod is not changed.");
    }

    /// <summary>A number of bytes the way people say it, such as 727 MB or 2.1 GB.</summary>
    private static string Size(long bytes)
        => bytes >= 1_000_000_000 ? $"{bytes / 1e9:0.0} GB" : $"{Math.Max(1, bytes / 1e6):0} MB";

    private static string LeftOf(string pair)
        => pair.Replace("_rir", "_ril");

    /// <summary>Makes the new mod in the background. <see cref="TakeResult"/> gives it to Penumbra when it is done.</summary>
    private void Make(string name)
    {
        if (_mod is not { } mod)
            return;

        try
        {
            if (game.FindSources(out var problem) is not { } sources)
            {
                (_message, _wrong) = (problem, true);
                return;
            }

            var root = live.ModRoot;
            var source = live.SourceOf(root, mod.Folder, mod.Name);
            var moves = _moves.ToDictionary(m => m.Key, m => m.Value.Id);
            // Two rings that are the same are both made from the right one, so a tick always works on both hands.
            var hands = _hands.ToDictionary();
            foreach (var (pair, toggle) in _pairs.Where(p => !_slots.ContainsKey(p.Key)))
                hands.TryAdd(pair, toggle ? ModMover.Hands.Choice : ModMover.Hands.Both);
            var wish = new ModMover.Wish(moves, _races.ToList(), hands, _slots.ToDictionary(), _pairs.Keys.Select(LeftOf).ToList());
            (_message, _canTurnOff) = (string.Empty, false);
            _making = Task.Run(() =>
            {
                try
                {
                    PbdFile? shapes = null;
                    if (wish.Races.Count > 0 && game.ReadFile(sources.Deformer, ModelMeshLoader.RacialDeformerPath) is { Length: > 0 } deformer)
                        shapes = new PbdFile(deformer);
                    var plan = ModMover.Make(source, name, wish, new ModMover.Game(path => game.InGame(path) ? game.ReadFile(path, path) : null, game.InGame, shapes, sources.BoneParents));
                    var folder = StitchWriter.FreeFolder(root, name);
                    ModMover.Write(root, folder, plan);
                    var bytes = new DirectoryInfo(Path.Combine(root, folder)).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                    return new Result(folder, name, string.Empty, plan.Notes, bytes);
                }
                catch (Exception ex)
                {
                    logger.Problem($"Changing the item or race of {mod.Name} failed: {ex}");
                    return new Result(string.Empty, name, ex is IOException ? $"Nothing was made. {ex.Message}" : "Nothing was made. The mod could not be read.", []);
                }
            });
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Could not ask Penumbra about this mod. Is it loaded?", true);
            logger.Problem($"Asking about {mod.Name} failed: {ex}");
        }
    }

    /// <summary>Takes the new mod when it is done, and gives it to Penumbra. On the main thread, as Penumbra needs that.</summary>
    private void TakeResult()
    {
        if (_making is not { IsCompleted: true } making)
            return;

        _making = null;
        var result = making.Result;
        if (result.Problem.Length > 0 || _mod is not { } mod)
        {
            (_message, _wrong) = (result.Problem, true);
            return;
        }

        try
        {
            var (on, problem) = live.Add(result.Folder, [mod.Folder]);
            _wrong = problem.Length > 0;
            var wear = _moves.Count > 0 ? $"\nWear {string.Join(" and ", _moves.Values.Select(m => m.Name).Distinct())} to see it." : string.Empty;
            _message = (_wrong ? problem : on ? $"Done! \"{result.Name}\" is in Penumbra and turned on.{wear}" : $"Done! \"{result.Name}\" is in Penumbra. It is off, as the old mod is off too. Turn it on there.{wear}")
                + (_wrong ? string.Empty : $"\nIt is {Size(result.Bytes)}.")
                + (result.Notes.Count > 0 ? "\n\nGood to know:\n" + string.Join("\n", result.Notes) : string.Empty);
            // On the same item only one of the two is needed.
            _canTurnOff = on && _pieces.All(p => !_moves.ContainsKey(p.Key));
            use.Look();
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("The mod was written, but Penumbra did not answer. Press Rediscover in Penumbra to find it.", true);
            logger.Problem($"Giving {result.Folder} to Penumbra failed: {ex}");
        }
    }

    /// <summary>What happened, and the button to turn the old mod off.</summary>
    private void DrawMessage()
    {
        if (_message.Length == 0)
            return;

        Im.Line.Spacing();
        if (_wrong)
            NeuroStyle.Problem(_message);
        else
            Im.TextWrapped(_message);
        if (!_canTurnOff || _mod is not { } mod || !NeuroStyle.Button("Turn the old mod off", "changeoff", NeuroStyle.View, Wide))
            return;

        _canTurnOff = false;
        try
        {
            _wrong = live.TurnOff([mod.Folder]).Count > 0;
            _message = _wrong ? "Penumbra did not turn it off. Do it there." : "The old mod is off. The new one does everything it did.";
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Penumbra did not answer. Turn the old mod off there.", true);
            logger.Problem($"Turning {mod.Folder} off failed: {ex}");
        }
    }
}
