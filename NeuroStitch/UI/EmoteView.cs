using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;
using NeuroStitch.Features.Merge;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>The page where the animations of a mod get a list in Penumbra to pick the idle or dance they play on.</summary>
public sealed class EmoteView(MergeLive live, SculptLive game, Logger logger)
{
    private sealed record Result(string Folder, string Name, string Problem, List<string> Notes);

    private static readonly (EmoteMover.Kind Kind, string Name)[] Kinds =
    [
        (EmoteMover.Kind.Standing, "Standing idles"), (EmoteMover.Kind.GroundSit, "Sitting on the ground"), (EmoteMover.Kind.ChairSit, "Sitting on a chair"),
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
    private bool _choosing = true;
    private string _search = string.Empty;
    private (string Folder, string Name)? _mod;
    private Task<List<EmoteMover.Animation>>? _reading;
    private List<EmoteMover.Animation> _animations = [];
    private readonly HashSet<int> _picked = [];
    private readonly HashSet<EmoteMover.Place> _onto = [];
    private readonly HashSet<EmoteMover.Kind> _open = [];
    private string _name = string.Empty;
    private Task<Result>? _making;
    private string _message = string.Empty;
    private bool _wrong;
    private bool _canTurnOff;

    private static Vector2 Wide
        => new(MathF.Max(Im.ContentRegion.Available.X, 1f), NeuroStyle.TallButton);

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
        NeuroStyle.Note("Makes a copy of an animation mod where you pick in Penumbra which idle or dance it plays on. Your old mod stays as it is.");
        using var page = Im.Child.Begin("emotepage"u8, new Vector2(0, 0), false);
        if (!page)
            return;

        using (Im.Disabled(_making != null))
        {
            DrawMod();
            if (_reading != null)
                NeuroStyle.Note("Looking at the mod...");
            if (_mod != null && _animations.Count > 0)
            {
                DrawAnimations();
                DrawPlaces();
                DrawMake();
            }
        }

        DrawMessage();
    }

    private void DrawMod()
    {
        NeuroStyle.Section("1. The mod", string.Empty, NeuroStyle.Choice);
        if (_mod is { } mod)
        {
            if (NeuroStyle.Button(mod.Name, "emotemod", NeuroStyle.Selected, Wide))
            {
                (_choosing, _search) = (!_choosing, string.Empty);
                if (_choosing)
                    FindMods();
            }

            CtrlHelper.AddHoverText(_choosing ? "Click to keep this mod." : "Click to choose another mod.");
            if (_found.FirstOrDefault(f => f.Folder == mod.Folder) is { } known)
                NeuroStyle.Note(known is { On: true, Now.Count: > 0 } ? $"Plays now on: {Names(known.Now)}." : $"Made for: {Names(known.Uses)}.");
        }

        if (!_choosing)
            return;

        DrawKinds();
        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchemote"u8, ref _search, "Search a mod, idle or dance..."u8, maxLength: 64);
        var height = _mod == null ? MathF.Max(200f * ImGuiHelpers.GlobalScale, Im.ContentRegion.Available.Y - Im.Style.ItemSpacing.Y - (_message.Length > 0 ? 4f * Im.Style.FrameHeight : 0)) : 300f * ImGuiHelpers.GlobalScale;
        using var list = Im.Child.Begin("emotelist"u8, new Vector2(0, height), true);
        if (list)
            DrawFound();
    }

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

    private void DrawFound()
    {
        var search = _search.Trim();
        var shown = (_every ? _everything : _found).Where(f => (_kind == null || f.Uses.Any(p => p.Kind == _kind))
            && (f.Name.Contains(search, StringComparison.OrdinalIgnoreCase) || f.Uses.Any(p => p.Name.Contains(search, StringComparison.OrdinalIgnoreCase)))).ToList();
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

    private void SetMod((string Folder, string Name) mod)
    {
        (_choosing, _mod, _animations, _name, _message, _canTurnOff) = (false, mod, [], string.Empty, string.Empty, false);
        _picked.Clear();
        _onto.Clear();
        _open.Clear();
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

    private void TakeAnimations()
    {
        if (_reading is not { IsCompleted: true } reading)
            return;

        _reading = null;
        if (reading.Exception is { } ex)
        {
            (_message, _wrong) = ("This mod could not be read.", true);
            logger.Problem($"Reading the animations of {_mod?.Folder} failed: {ex}");
            return;
        }

        _animations = reading.Result;
        if (_animations.Count == 0)
        {
            (_choosing, _mod) = (true, null);
            (_message, _wrong) = ("There is nothing in this mod that can play on another idle or dance. Pick another one.", true);
            return;
        }

        _picked.UnionWith(_animations.Select(a => a.Number));
        // What is on a dance or another emote is most likely a dance.
        _open.UnionWith(_animations.Select(a => a.On.Kind is EmoteMover.Kind.Other ? EmoteMover.Kind.Dance : a.On.Kind));
        _onto.UnionWith(game.Emotes.Where(p => p.Loops && _open.Contains(p.Kind)));
    }

    private void DrawAnimations()
    {
        if (_animations.Count == 1)
            return;

        NeuroStyle.Section("Which animations", "Each one gets its own list in Penumbra.", NeuroStyle.Choice);
        DrawAll("animations", _animations.Select(a => a.Number).ToList(), _picked);
        DrawColumns(_animations, animation =>
        {
            Tick($"{animation.Name}###animation{animation.Number}", animation.Number, _picked);
            CtrlHelper.AddHoverText($"Now on {animation.On.Name}.");
        });
    }

    private void DrawPlaces()
    {
        NeuroStyle.Section("2. Where they can play", "Everything you tick here is in the list in Penumbra. What the mod is on now is always in it.", NeuroStyle.Choice);
        foreach (var (kind, name) in Kinds)
        {
            var places = game.Emotes.Where(p => p.Loops && p.Kind == kind).ToList();
            if (places.Count == 0)
                continue;

            using var id = Im.Id.Push(name);
            var ticked = places.Count(_onto.Contains);
            if (NeuroStyle.Button($"{name}: {ticked} of {places.Count}###kind", "kind", ticked > 0 ? NeuroStyle.Selected : NeuroStyle.Choice, Wide) && !_open.Remove(kind))
                _open.Add(kind);
            CtrlHelper.AddHoverText(_open.Contains(kind) ? "Click to close this list." : "Click to see them all.");
            if (!_open.Contains(kind))
                continue;

            DrawAll("places", places, _onto);
            DrawColumns(places, place =>
            {
                Tick($"{place.Name}###{place.Key}", place, _onto);
                if (place.Hint.Length > 0)
                    CtrlHelper.AddHoverText(place.Hint);
            });
        }
    }

    private void DrawAll<T>(string id, IReadOnlyList<T> all, HashSet<T> ticked)
    {
        var half = new Vector2(MathF.Max(1f, (Im.ContentRegion.Available.X - Im.Style.ItemSpacing.X) * 0.5f), 0);
        if (NeuroStyle.Button("Tick all", $"all{id}", NeuroStyle.Choice, half))
        {
            ticked.UnionWith(all);
            _message = string.Empty;
        }

        Im.Line.Same();
        if (NeuroStyle.Button("Tick none", $"none{id}", NeuroStyle.Choice, half))
        {
            ticked.ExceptWith(all);
            _message = string.Empty;
        }
    }

    private static void DrawColumns<T>(IReadOnlyList<T> all, Action<T> draw)
    {
        var rows = (all.Count + 1) / 2;
        var column = MathF.Max(1f, Im.ContentRegion.Available.X * 0.5f);
        for (var i = 0; i < rows; i++)
        {
            draw(all[i]);
            if (i + rows >= all.Count)
                continue;

            Im.Line.Same(column);
            draw(all[i + rows]);
        }
    }

    private void Tick<T>(string label, T what, HashSet<T> ticked)
    {
        var on = ticked.Contains(what);
        if (!CtrlHelper.Checkbox(label, ref on))
            return;

        if (on)
            ticked.Add(what);
        else
            ticked.Remove(what);
        _message = string.Empty;
    }

    private string AutoName
        => $"{_mod?.Name} (pick where)";

    private void DrawMake()
    {
        NeuroStyle.Section("3. Make it", string.Empty, NeuroStyle.Choice);
        var ready = _picked.Count > 0 && _onto.Count > 0;
        if (ready)
        {
            var name = _name.Length > 0 ? _name : AutoName;
            Im.Item.SetNextWidthFull();
            if (Im.Input.Text("##emotename"u8, ref name, "Name of the new mod"u8, maxLength: 96))
                _name = name.Trim().Length > 0 ? name : string.Empty;
            CtrlHelper.AddHoverText("The name of the new mod in Penumbra.");
            var size = _animations.Where(a => _picked.Contains(a.Number)).Sum(a => a.Bytes * (1 + _onto.Count(p => p != a.On))) / 1048576d;
            NeuroStyle.Note($"The new mod takes about {Math.Max(1, size):0} MB. {(size > 300 ? "Tick less to make it smaller." : string.Empty)}");
        }

        using (Im.Disabled(!ready))
        {
            if (NeuroStyle.Button(_making != null ? "Making it..." : ready ? "Make the new mod" : _picked.Count == 0 ? "Tick an animation first" : "Tick an idle or dance first", "makeemote", NeuroStyle.Action, Wide))
                Make((_name.Length > 0 ? _name : AutoName).Trim());
        }
        CtrlHelper.AddHoverText("Makes a new mod and puts it in Penumbra.\nYour old mod is not changed.");
    }

    private void Make(string name)
    {
        if (_mod is not { } mod)
            return;

        try
        {
            var root = live.ModRoot;
            var source = live.SourceOf(root, mod.Folder, mod.Name);
            var (places, picked) = (game.Emotes, _picked.ToList());
            var onto = places.Where(_onto.Contains).ToList();
            (_message, _canTurnOff) = (string.Empty, false);
            _making = Task.Run(() =>
            {
                try
                {
                    var plan = EmoteMover.Make(source, name, picked, onto, places, new ModMover.Game(path => game.InGame(path) ? game.ReadFile(path, path) : null, game.InGame, null, new Dictionary<string, string>()));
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
            _message = (_wrong ? problem : $"Done! \"{result.Name}\" is in Penumbra{(on ? " and turned on" : ". It is off, like the old one")}.\nOpen its settings there: every animation has a list to pick what it plays on.")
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
