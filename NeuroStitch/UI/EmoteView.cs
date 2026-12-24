using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;
using NeuroStitch.Features.Merge;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>The page where the animations of a mod get a list in Penumbra to pick the idle or dance they play on.</summary>
public sealed class EmoteView(MergeLive live, SculptLive game, Logger logger)
{
    private const int MaxFound = 200;

    private sealed record Result(string Folder, string Name, string Problem, List<string> Notes);

    private static readonly (EmoteMover.Kind Kind, string Name)[] Kinds =
    [
        (EmoteMover.Kind.Standing, "Standing idles"), (EmoteMover.Kind.GroundSit, "Sitting on the ground"), (EmoteMover.Kind.ChairSit, "Sitting on a chair"),
        (EmoteMover.Kind.Doze, "Lying down"), (EmoteMover.Kind.Dance, "Dances"), (EmoteMover.Kind.Other, "Other emotes that keep going"),
    ];

    private List<(string Folder, string Name)> _list = [];
    private bool _choosing;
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
        if (NeuroStyle.Button(_mod?.Name ?? "Choose a mod with idles or dances", "emotemod", _mod == null ? NeuroStyle.Choice : NeuroStyle.Selected, Wide))
        {
            (_choosing, _search) = (!_choosing, string.Empty);
            if (_choosing)
                ListMods();
        }

        if (!_choosing)
            return;

        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchemote"u8, ref _search, "Search your mods..."u8, maxLength: 64);
        using var list = Im.Child.Begin("emotelist"u8, new Vector2(0, 300f * ImGuiHelpers.GlobalScale), true);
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

    private void ListMods()
    {
        try
        {
            _list = live.Mods().Select(m => (m.Key, m.Value)).OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            _choosing = false;
            (_message, _wrong) = ("Could not ask Penumbra for your mods. Is it loaded?", true);
            logger.Problem($"Listing the mods failed: {ex}");
        }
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
            (_message, _wrong) = ("This mod has no idles, dances or other emotes that can be put somewhere else.", true);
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
            _message = _wrong ? "Penumbra did not turn it off. Do it there." : "The old mod is off. The new one does everything it did.";
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Penumbra did not answer. Turn the old mod off there.", true);
            logger.Problem($"Turning {mod.Folder} off failed: {ex}");
        }
    }
}
