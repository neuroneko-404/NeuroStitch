using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;
using NeuroStitch.Features.Merge;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>The page where the animations of a mod get a list in Penumbra to pick the idle or dance they play on.</summary>
public sealed class EmoteView(MergeLive live, SculptLive game, MotionView motion, PluginConfiguration configuration, Logger logger)
{
    private sealed record Result(string Folder, string Name, string Problem, List<string> Notes);

    private static readonly (EmoteMover.Kind Kind, string Name)[] Kinds =
    [
        (EmoteMover.Kind.Standing, "Standing idles"), (EmoteMover.Kind.Battle, "Battle idles"), (EmoteMover.Kind.GroundSit, "Sitting on the ground"), (EmoteMover.Kind.ChairSit, "Sitting on a chair"),
        (EmoteMover.Kind.Doze, "Lying down"), (EmoteMover.Kind.Dance, "Dances"), (EmoteMover.Kind.Other, "Other emotes that keep going"),
    ];

    private static readonly Vector4 Soft = new(0.62f, 0.60f, 0.70f, 1f);

    // Every mod, also those where nothing was found. They can be picked too, for when the search missed something.
    private List<(string Folder, string Name)> _list = [];
    private List<EmoteMover.Found> _everything = [];
    private bool _every;

    private Task<List<EmoteMover.Found>>? _finding;
    private List<EmoteMover.Found> _found = [];
    private bool _searched;
    private EmoteMover.Kind? _kind;
    private long _drawn = long.MinValue / 2;
    private string _search = string.Empty;
    private (string Folder, string Name)? _mod;
    private Task<List<EmoteMover.Animation>>? _reading;
    private List<EmoteMover.Animation> _animations = [];
    private int _from;
    private EmoteMover.Kind _to;

    /// <summary>What every animation has to play on, by its number. At first that is what it is on now.</summary>
    private readonly Dictionary<int, HashSet<EmoteMover.Place>> _onto = [];
    private string _name = string.Empty;
    private Task<Result>? _making;
    private string _message = string.Empty;
    private bool _wrong;
    private bool _canTurnOff;

    private static Vector2 Wide
        => new(MathF.Max(Im.ContentRegion.Available.X, 1f), NeuroStyle.TallButton);

    /// <summary>First takes what is done in the background. Then the list of mods, or the mod that is picked.</summary>
    public void Draw()
    {
        TakeAnimations();
        TakeResult();
        TakeFound();
        // Every time the page opens, as mods and their options can have changed. It takes less than a second.
        var now = Environment.TickCount64;
        if (now - _drawn > 1000)
            FindMods();
        _drawn = now;
        NeuroStyle.Note("Puts the idle or dance of a mod on another one, or on more of them.");
        using var page = Im.Child.Begin("emotepage"u8, new Vector2(0, 0), false);
        if (!page)
            return;

        using (Im.Disabled(_making != null))
        {
            // One thing at a time: first the list, and then only the mod that was picked.
            if (_mod is not { } mod)
            {
                DrawMessage();
                DrawList();
                return;
            }

            DrawMod(mod);
            if (_reading != null)
                NeuroStyle.Note("Looking at the mod...");
            else if (_animations.Count > 0)
            {
                DrawFromTo();
                DrawMake();
            }
        }

        DrawMessage();
    }

    /// <summary>The mods with animations, and how to sort and filter them.</summary>
    private void DrawList()
    {
        NeuroStyle.Section("Click a mod", "Behind it you see what it plays on.", NeuroStyle.Choice);
        if (NeuroNews.IsNew(NeuroNews.Battle))
        {
            Im.Text("NEW"u8, NeuroStyle.Peach);
            Im.Line.Same();
            NeuroStyle.Note("Battle idles, for when your weapon is drawn. And click Mod name or Idle or dance to sort.");
        }

        DrawKinds();
        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchemote"u8, ref _search, "Search a mod, idle or dance..."u8, maxLength: 64);
        DrawSort();
        using var list = Im.Child.Begin("emotelist"u8, new Vector2(0, MathF.Max(200f * ImGuiHelpers.GlobalScale, Im.ContentRegion.Available.Y)), true);
        if (list)
            DrawFound();
    }

    /// <summary>The picked mod: its animations on the left, where they go next to it, and the 3D view.</summary>
    private void DrawMod((string Folder, string Name) mod)
    {
        if (NeuroStyle.Back("emoteback"))
        {
            (_mod, _animations, _message, _canTurnOff) = (null, [], string.Empty, false);
            motion.Clear();
            FindMods();
            return;
        }

        Im.Line.Same();
        if (NeuroStyle.Button(motion.On ? "Hide 3D" : "Show in 3D", "emote3d", motion.On ? NeuroStyle.Selected : NeuroStyle.Choice, new Vector2(140f * ImGuiHelpers.GlobalScale, NeuroStyle.TallButton)))
            motion.Toggle();
        CtrlHelper.AddHoverText(motion.On ? "Takes the 3D view away." : "Shows your character doing the animation. Your character in the game does not move.");
        if (NeuroNews.IsNew(NeuroNews.Motion))
        {
            Im.Line.Same();
            Im.Text("NEW"u8, NeuroStyle.Peach);
        }

        NeuroStyle.Section(mod.Name, string.Empty, NeuroStyle.Selected);
    }

    /// <summary>On the left what the mod has, on the right where that has to play.</summary>
    private void DrawFromTo()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var below = NeuroStyle.TallButton + 5f * Im.Style.FrameHeight + (_message.Length > 0 ? 6f * Im.Style.FrameHeight : 0);
        var height = MathF.Max(240f * scale, Im.ContentRegion.Available.Y - below);
        var wide = MathF.Floor(Im.ContentRegion.Available.X * (motion.On ? 0.24f : 0.36f));
        using (var from = Im.Child.Begin("emotefrom"u8, new Vector2(wide, height), true))
        {
            if (from)
            {
                NeuroStyle.Section("From", _animations.Count > 1 ? "Click the one you want to move." : string.Empty, NeuroStyle.Choice);
                foreach (var animation in _animations)
                    DrawFrom(animation);
            }
        }

        Im.Line.Same();
        var chosen = _animations[Math.Clamp(_from, 0, _animations.Count - 1)];
        using (var to = Im.Child.Begin("emoteto"u8, new Vector2(motion.On ? MathF.Floor(Im.ContentRegion.Available.X * 0.55f) : 0, height), true))
        {
            if (to)
                DrawTo(chosen);
        }

        if (!motion.On)
            return;

        Im.Line.Same();
        using var shown = Im.Child.Begin("emotemotion"u8, new Vector2(0, height), true);
        if (shown)
            motion.Draw(chosen, _mod?.Folder ?? string.Empty, key => EmoteMover.NameOf(key, path => game.InGame(path) ? game.ReadFile(path, path) : null));
    }

    private void DrawFrom(EmoteMover.Animation animation)
    {
        using var id = Im.Id.Push(animation.Number);
        var title = animation.Name == animation.On.Name ? animation.Name : $"{animation.Name}  ({animation.On.Name})";
        if (NeuroStyle.Button(title, "from", _from == animation.Number ? NeuroStyle.Selected : NeuroStyle.Choice, new Vector2(MathF.Max(1f, Im.ContentRegion.Available.X), 0)))
            (_from, _to) = (animation.Number, TabOf(animation.On));
        CtrlHelper.AddHoverText($"{animation.Name}\nPlays now on: {animation.On.Name}");
        if (IsChanged(animation))
            NeuroStyle.Note($"> {Names(Targets(animation))}");
    }

    /// <summary>The idles, dances and emotes an animation can be put on, a tab for each kind.</summary>
    private void DrawTo(EmoteMover.Animation animation)
    {
        var onto = _onto[animation.Number];
        NeuroStyle.Section($"{animation.On.Name} to", "Click where it has to play. You can pick more than one. Pink is on.", NeuroStyle.Choice);
        var kinds = Kinds.Where(k => game.Emotes.Any(p => p.Loops && p.Kind == k.Kind)).ToList();
        var perRow = Im.ContentRegion.Available.X > 900f * ImGuiHelpers.GlobalScale ? kinds.Count : 3;
        var tab = Part(perRow);
        for (var i = 0; i < kinds.Count; i++)
        {
            var (kind, name) = kinds[i];
            var count = onto.Count(p => p.Kind == kind);
            if (i % perRow > 0)
                Im.Line.Same();
            if (NeuroStyle.Button($"{(kind == EmoteMover.Kind.Other ? "Other emotes" : name)}{(count > 0 ? $" ({count})" : string.Empty)}###tab{i}", $"tab{i}", _to == kind ? NeuroStyle.Selected : NeuroStyle.Choice, tab))
                _to = kind;
        }

        Im.Line.Spacing();
        // What it is on now comes first, whatever is shown below.
        var places = game.Emotes.Where(p => p.Loops && p.Kind == _to && p != animation.On).Prepend(animation.On).ToList();
        var columns = Math.Max(2, (int)(Im.ContentRegion.Available.X / (190f * ImGuiHelpers.GlobalScale)));
        var size = Part(columns);
        for (var i = 0; i < places.Count; i++)
        {
            var place = places[i];
            var on = onto.Contains(place);
            if (i % columns > 0)
                Im.Line.Same();
            if (NeuroStyle.Button($"{place.Name}{(i == 0 ? " (now)" : string.Empty)}###{place.Key}", place.Key, on ? NeuroStyle.Selected : NeuroStyle.Choice, size))
            {
                _message = string.Empty;
                if (on)
                    onto.Remove(place);
                else if (onto.Count < EmoteMover.MostPlaces)
                    onto.Add(place);
                else
                    (_message, _wrong) = ($"One animation can play on at most {EmoteMover.MostPlaces}.", true);
            }

            var other = Changed.FirstOrDefault(a => a != animation && _onto[a.Number].Contains(place));
            CtrlHelper.AddHoverText((i == 0 ? on ? "It stays here too. Click to take it off here." : "It is taken off here. Click to keep it here too." : on ? "Click to take it off here." : "Click to let it play here.")
                + (place.Hint.Length > 0 ? $"\n{place.Hint}" : string.Empty)
                + (other != null ? $"\n\n{other.Name} is on this too. Only one of them can play." : string.Empty));
        }
    }

    private static Vector2 Part(int perRow)
        => new(MathF.Max(1f, MathF.Floor((Im.ContentRegion.Available.X - (perRow - 1) * Im.Style.ItemSpacing.X) / perRow)), 0);

    // What is on an emote that plays once goes to one that keeps going, and those are mostly dances.
    private static EmoteMover.Kind TabOf(EmoteMover.Place on)
        => on.Kind == EmoteMover.Kind.Other ? EmoteMover.Kind.Dance : on.Kind;

    private bool IsChanged(EmoteMover.Animation animation)
        => _onto[animation.Number] is { Count: > 0 } onto && (onto.Count > 1 || !onto.Contains(animation.On));

    private IEnumerable<EmoteMover.Animation> Changed
        => _animations.Where(IsChanged);

    private IEnumerable<EmoteMover.Place> Targets(EmoteMover.Animation animation)
        => _onto[animation.Number].OrderBy(p => p != animation.On).ThenBy(p => p.Kind).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase);

    /// <summary>What to show: everything, or only mods with dances and so on.</summary>
    private void DrawKinds()
    {
        var kinds = Kinds.Select(k => ((EmoteMover.Kind?)k.Kind, k.Kind == EmoteMover.Kind.Other ? "Other emotes" : k.Name)).Prepend((null, "All idles & dances")).Append((null, "Every mod")).ToList();
        var perRow = Im.ContentRegion.Available.X > 1200f * ImGuiHelpers.GlobalScale ? kinds.Count : 4;
        var size = new Vector2(MathF.Max(1f, (Im.ContentRegion.Available.X - (perRow - 1) * Im.Style.ItemSpacing.X) / perRow), 0);
        for (var i = 0; i < kinds.Count; i++)
        {
            var (kind, name) = kinds[i];
            var every = i == kinds.Count - 1;
            if (i % perRow > 0)
                Im.Line.Same();
            if (NeuroStyle.Button(name, $"kind{i}", _every == every && _kind == kind ? NeuroStyle.Selected : NeuroStyle.Choice, size))
                (_kind, _every) = (kind, every);
            CtrlHelper.AddHoverText(every ? $"All your {_list.Count} mods, also those where no idle or dance was found." : kind == null ? $"{_found.Count} mods" : $"{name}: {_found.Count(f => f.Uses.Any(p => p.Kind == kind))} mods");
        }
    }

    /// <summary>The rows of the list, or a note why there are none.</summary>
    private void DrawFound()
    {
        var shown = Shown();
        if (shown.Count == 0)
        {
            NeuroStyle.Note(_finding != null && !_searched ? "Looking through your mods..." : "Nothing found. Try another word, or press Every mod.");
            return;
        }

        if (_every)
        {
            foreach (var mod in shown)
                DrawRow(mod);
            return;
        }

        var on = shown.Where(f => f.On).ToList();
        if (on.Count > 0)
        {
            NeuroStyle.Section("On now", "What they play on with the options you picked.", NeuroStyle.Selected);
            foreach (var mod in on)
                DrawRow(mod);
        }

        if (on.Count == shown.Count)
            return;

        NeuroStyle.Section("Your other mods", "Everything they have something for.", NeuroStyle.Choice);
        foreach (var mod in shown.Where(f => !f.On))
            DrawRow(mod);
    }

    private List<EmoteMover.Found> _sorted = [];
    private object? _sortedFor;

    /// <summary>What fits the filter and the search, in the order that was picked. Only made again when one of those changed.</summary>
    private List<EmoteMover.Found> Shown()
    {
        var (from, search, ui) = (_every ? _everything : _found, _search.Trim(), configuration.UISettings);
        var asked = (from, search, _kind, ui.EmotesByUse, ui.EmotesTurned);
        if (asked.Equals(_sortedFor))
            return _sorted;

        _sortedFor = asked;
        var fits = from.Where(f => (_kind == null || f.Uses.Any(p => p.Kind == _kind))
            && (f.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || f.Uses.Any(p => p.Name.Contains(search, StringComparison.OrdinalIgnoreCase))));
        return _sorted = Sort(fits, _kind, ui.EmotesByUse, ui.EmotesTurned);
    }

    /// <param name="kind">Only these count for the order, or null for all.</param>
    /// <param name="byUse">By the first thing a mod plays on, and those without anything at the end. If not, by name.</param>
    public static List<EmoteMover.Found> Sort(IEnumerable<EmoteMover.Found> mods, EmoteMover.Kind? kind, bool byUse, bool turned)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        if (!byUse)
            return (turned ? mods.OrderByDescending(f => f.Name, names) : mods.OrderBy(f => f.Name, names)).ThenBy(f => f.Folder, names).ToList();

        // The same ones as behind its name on the screen: what is picked now, and else everything.
        var keyed = mods.Select(f => (Mod: f, Use: (f.On ? f.Now : f.Uses).Where(p => kind == null || p.Kind == kind).OrderBy(p => p.Kind).ThenBy(p => p.Name, names).FirstOrDefault())).ToList();
        var used = keyed.Where(k => k.Use != null);
        return (turned ? used.OrderByDescending(k => k.Use!.Kind).ThenByDescending(k => k.Use!.Name, names) : used.OrderBy(k => k.Use!.Kind).ThenBy(k => k.Use!.Name, names))
            .ThenBy(k => k.Mod.Name, names).Concat(keyed.Where(k => k.Use == null).OrderBy(k => k.Mod.Name, names)).Select(k => k.Mod).ToList();
    }

    /// <summary>The names of the two columns. A click sorts by that one, and another click turns it around.</summary>
    private void DrawSort()
    {
        var ui = configuration.UISettings;
        var size = new Vector2(MathF.Max(1f, MathF.Floor((Im.ContentRegion.Available.X - Im.Style.ItemSpacing.X) * 0.45f)), 0);
        Column("Mod name", "sortname", false, size);
        Im.Line.Same();
        Column("Idle or dance", "sortuse", true, new Vector2(MathF.Max(1f, Im.ContentRegion.Available.X), 0));

        void Column(string name, string id, bool byUse, Vector2 wide)
        {
            var picked = ui.EmotesByUse == byUse;
            if (NeuroStyle.Button(picked ? $"{name}  ({(ui.EmotesTurned ? "Z-A" : "A-Z")})" : name, id, picked ? NeuroStyle.Selected : NeuroStyle.Choice, wide))
            {
                (ui.EmotesByUse, ui.EmotesTurned) = (byUse, picked && !ui.EmotesTurned);
                configuration.Save();
            }
            CtrlHelper.AddHoverText(picked ? "The list is sorted by this. Click to turn it around." : byUse ? "Click to sort by what the mods play on." : "Click to sort by the names of the mods.");
        }
    }

    /// <summary>The name of a mod, and behind it what it plays on.</summary>
    private void DrawRow(EmoteMover.Found mod)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var start = Im.Cursor.ScreenPosition;
        var size = new Vector2(MathF.Max(1f, Im.ContentRegion.Available.X), Im.Style.FrameHeight);
        if (Im.InvisibleButton($"###mod{mod.Folder}", size))
            SetMod((mod.Folder, mod.Name));
        if (!Im.Item.Visible)
            return;

        // An option can be off, and then nothing of the mod plays.
        var uses = mod.On ? mod.Now : mod.Uses;
        // What the list is about now comes first, or it looks as if the order is wrong.
        if (_kind != null)
            uses = uses.OrderBy(p => p.Kind != _kind).ToList();
        if (Im.Item.Hovered())
            CtrlHelper.AddHoverText(mod.Uses.Count == 0 ? $"{mod.Name}\n\nNo idle, dance or emote was found in it. You can still pick it." : $"{mod.Name}\n\n{(mod.On ? $"Plays now on: {(mod.Now.Count > 0 ? Names(mod.Now) : "nothing, with these options")}\n\n" : string.Empty)}Made for: {Names(mod.Uses)}");

        var dl = Im.Window.DrawList;
        static Rgba32 Paint(Vector4 c, float alpha)
            => new((byte)(c.X * 255), (byte)(c.Y * 255), (byte)(c.Z * 255), (byte)(alpha * Im.Style.Alpha * 255));
        if (Im.Item.Hovered() || _mod?.Folder == mod.Folder)
            dl.Shape.RectangleFilled(start, start + size, Paint(Vector4.One, 0.07f), 5f * scale);
        var y = MathF.Round((size.Y - Im.Style.TextHeight) * 0.5f);
        var middle = MathF.Round(size.X * 0.45f);
        using (dl.PushClipRect(new global::ImSharp.Rectangle(start, start + new Vector2(middle - 8f * scale, size.Y)), true))
            dl.Text(start + new Vector2(8f * scale, y), Paint(NeuroStyle.Bright, 1f), mod.Name);
        dl.Text(start + new Vector2(middle, y), Paint(mod.On && uses.Count > 0 ? NeuroStyle.Selected : Soft, 1f),
            mod.Uses.Count == 0 ? "-" : uses.Count == 0 ? "nothing, with these options" : Fitting(uses, size.X - middle - 8f * scale));
    }

    private static string Names(IEnumerable<EmoteMover.Place> places)
        => string.Join(", ", places.Select(p => p.Name));

    /// <summary>As many names as there is room for, and how many more there are.</summary>
    private static string Fitting(IReadOnlyList<EmoteMover.Place> places, float room)
    {
        var text = places[0].Name;
        for (var i = 1; i < places.Count; i++)
        {
            var longer = $"{text}, {places[i].Name}";
            var left = places.Count - i - 1;
            if (Im.Font.CalculateSize(left > 0 ? $"{longer} +{left} more" : longer).X > room)
                return $"{text} +{left + 1} more";

            text = longer;
        }

        return text;
    }

    /// <summary>Looks through all mods for idles, dances and emotes, in the background.</summary>
    private void FindMods()
    {
        if (_finding != null)
            return;

        try
        {
            var (root, mods, on, places) = (live.ModRoot, live.Mods(), live.TurnedOn(), game.Emotes);
            _list = mods.Select(m => (m.Key, m.Value)).OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).ToList();
            _finding = Task.Run(() => EmoteMover.Find(root, mods, on, places, (folder, ex) => logger.Debug($"The animations of {folder} could not be read: {ex.Message}")));
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Could not ask Penumbra for your mods. Is it loaded?", true);
            logger.Problem($"Looking for mods with animations failed: {ex}");
        }
    }

    /// <summary>Takes the list of mods with animations when it is done.</summary>
    private void TakeFound()
    {
        if (_finding is not { IsCompleted: true } finding)
            return;

        (_finding, _searched) = (null, true);
        if (finding.Exception is { } ex)
            logger.Problem($"Looking for mods with animations failed: {ex}");
        else
            _found = finding.Result;
        var known = _found.ToDictionary(f => f.Folder);
        _everything = _list.Select(m => known.TryGetValue(m.Folder, out var found) ? found : new EmoteMover.Found(m.Folder, m.Name, false, [], [])).ToList();
    }

    /// <summary>Picks a mod, and reads its animations in the background.</summary>
    private void SetMod((string Folder, string Name) mod)
    {
        (_mod, _animations, _name, _message, _canTurnOff) = (mod, [], string.Empty, string.Empty, false);
        _onto.Clear();
        try
        {
            var (folder, places) = (Path.Combine(live.ModRoot, mod.Folder), game.Emotes);
            _reading = Task.Run(() => EmoteMover.AnimationsOf(folder, places));
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("This mod could not be read.", true);
            logger.Problem($"Reading the animations of {mod.Folder} failed: {ex}");
        }
    }

    /// <summary>Takes the animations when they are read. Each starts on the emote it is on now.</summary>
    private void TakeAnimations()
    {
        if (_reading is not { IsCompleted: true } reading)
            return;

        _reading = null;
        if (_mod == null)
            return;

        if (reading.Exception is { } ex)
        {
            (_message, _wrong) = ("This mod could not be read.", true);
            logger.Problem($"Reading the animations of {_mod?.Folder} failed: {ex}");
            return;
        }

        _animations = reading.Result;
        if (_animations.Count == 0)
        {
            _mod = null;
            (_message, _wrong) = ("There is nothing in this mod that can play on another idle or dance. Pick another one.", true);
            return;
        }

        foreach (var animation in _animations)
            _onto[animation.Number] = [animation.On];
        (_from, _to) = (0, TabOf(_animations[0].On));
    }

    private string AutoName
        => $"{_mod?.Name} (moved)";

    /// <summary>What will change, the name, and the button.</summary>
    private void DrawMake()
    {
        var changed = Changed.ToList();
        if (changed.Count > 0)
        {
            Im.TextWrapped(changed.Count == 1 ? $"{changed[0].On.Name}  >  {Names(Targets(changed[0]))}" : $"{changed.Count} animations get another place. You see them on the left.");
            var name = _name.Length > 0 ? _name : AutoName;
            Im.Item.SetNextWidthFull();
            if (Im.Input.Text("##emotename"u8, ref name, "Name of the new mod"u8, maxLength: 96))
                _name = name.Trim().Length > 0 ? name : string.Empty;
            CtrlHelper.AddHoverText("The name of the new mod in Penumbra.");
        }

        var size = changed.Sum(a => a.Bytes * _onto[a.Number].Count) / 1048576d;
        using (Im.Disabled(changed.Count == 0))
        {
            if (NeuroStyle.Button(_making != null ? "Making it..." : changed.Count == 0 ? "Click on the right where it has to play" : "Make the new mod", "makeemote", NeuroStyle.Action, Wide))
                Make((_name.Length > 0 ? _name : AutoName).Trim());
        }
        CtrlHelper.AddHoverText($"Makes a new mod and puts it in Penumbra. Your old mod is not changed.\nIt takes about {Math.Max(1, size):0} MB more than the old one.");
    }

    /// <summary>Makes the new mod in the background. TakeResult gives it to Penumbra when it is done.</summary>
    private void Make(string name)
    {
        if (_mod is not { } mod)
            return;

        try
        {
            var root = live.ModRoot;
            var source = live.SourceOf(root, mod.Folder, mod.Name);
            var places = game.Emotes;
            var onto = Changed.ToDictionary(a => a.Number, a => (IReadOnlyCollection<EmoteMover.Place>)places.Where(_onto[a.Number].Contains).ToList());
            (_message, _canTurnOff) = (string.Empty, false);
            _making = Task.Run(() =>
            {
                try
                {
                    var plan = EmoteMover.Make(source, name, onto, places, new ModMover.Game(path => game.InGame(path) ? game.ReadFile(path, path) : null, game.InGame, null, new Dictionary<string, string>()));
                    var folder = StitchWriter.FreeFolder(root, name);
                    ModMover.Write(root, folder, plan);
                    return new Result(folder, name, string.Empty, plan.Notes);
                }
                catch (Exception ex)
                {
                    logger.Problem($"Putting the animations of {mod.Name} on other emotes failed: {ex}");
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
            _message = (_wrong ? problem : $"Done! \"{result.Name}\" is in Penumbra{(on ? " and turned on" : ". It is off, like the old one")}.\nIt plays on everything you picked. In its settings there you can turn each one off and on.")
                + (result.Notes.Count > 0 ? "\n\nGood to know:\n" + string.Join("\n", result.Notes) : string.Empty);
            _canTurnOff = on;
            FindMods();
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
        if (!_canTurnOff || _mod is not { } mod || !NeuroStyle.Button("Turn the old mod off", "emoteoff", NeuroStyle.View, Wide))
            return;

        _canTurnOff = false;
        try
        {
            _wrong = live.TurnOff([mod.Folder]).Count > 0;
            FindMods();
            _message = _wrong ? "Penumbra did not turn it off. Do it there." : "The old mod is off. The new one does everything it did.";
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Penumbra did not answer. Turn the old mod off there.", true);
            logger.Problem($"Turning {mod.Folder} off failed: {ex}");
        }
    }
}
