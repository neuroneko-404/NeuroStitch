using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using NeuroStitch.Features.Merge;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>The page where a mod and its upscales, or any other mods, become one new mod.</summary>
public sealed class MergeView(MergeLive live, Logger logger)
{
    private const int MaxFound = 100;

    private sealed record Look(string Root, List<ModMatcher.Known> Mods, List<(ModMatcher.Known Main, List<ModMatcher.Known> Upscales)> Pairs, string Problem);

    private sealed record Preview(int Number, ModMerger.Plan? Plan, string Problem);

    private sealed record Result(string Folder, string Name, string Problem);

    private string _root = string.Empty;
    private List<(string Folder, string Name)> _list = [];
    private List<ModMatcher.Known> _known = [];
    private List<(ModMatcher.Known Main, List<ModMatcher.Known> Upscales)> _pairs = [];
    private Task<Look>? _looking;
    private bool _looked;

    private (string Folder, string Name)? _main;
    private readonly List<(string Folder, string Name)> _others = [];
    private bool _choosingMain;
    private bool _choosingOther;
    private string _search = string.Empty;
    private string _pairSearch = string.Empty;
    private string _name = string.Empty;

    private Task<Preview>? _previewing;
    private Preview? _preview;
    private int _number;
    private bool _changed;

    private Task<Result>? _merging;
    private string _message = string.Empty;
    private bool _wrong;
    private List<(string Folder, string Name)> _old = [];

    /// <summary>The three steps under each other, and the pairs that were found while no mod is picked.</summary>
    public void Draw()
    {
        TakeResults();
        if (!_looked)
            LookAtMods();

        NeuroStyle.Note("Puts a mod and its versions for other bodies together into one new mod. It also works with other mods, like a top and shoes. Your old mods stay as they are.");
        if (_main == null)
        {
            using (Im.Disabled(_merging != null))
                DrawMain();
            DrawMessage();
            if (_main == null)
                DrawPairs();
            return;
        }

        // What you choose on the left and what you get on the right, or below each other in a narrow window.
        var room = Im.ContentRegion.Available;
        if (room.X < 2f * NeuroStyle.RoomFor(44, 360f))
        {
            DrawChoices();
            DrawOutcome(190f * ImGuiHelpers.GlobalScale);
            return;
        }

        var half = MathF.Floor((room.X - Im.Style.ItemSpacing.X) * 0.5f);
        using (var left = Im.Child.Begin("mergechoices"u8, new Vector2(half, room.Y), true))
        {
            if (left)
                DrawChoices();
        }

        Im.Line.Same();
        using var right = Im.Child.Begin("mergeoutcome"u8, new Vector2(0, room.Y), true);
        if (right)
            DrawOutcome(0f);
    }

    private void DrawChoices()
    {
        using var busy = Im.Disabled(_merging != null);
        DrawMain();
        if (_main != null)
            DrawOthers();
    }

    /// <param name="listHeight">How high the list of options is, or 0 for all the room there is.</param>
    private void DrawOutcome(float listHeight)
    {
        if (_main == null)
            return;

        using (Im.Disabled(_merging != null))
        {
            if (_others.Count == 0)
            {
                NeuroStyle.Section("3. What you get", string.Empty, NeuroStyle.Choice);
                NeuroStyle.Note("Add a mod first. Then you see here which options the new mod will have.");
            }

            DrawPreview(listHeight);
            DrawMerge();
        }

        DrawMessage();
    }

    private static Vector2 Wide
        => new(MathF.Max(Im.ContentRegion.Available.X, 1f), NeuroStyle.TallButton);

    /// <summary>Asks Penumbra for the mods, and looks in the background which belong together.</summary>
    private void LookAtMods()
    {
        _looked = true;
        try
        {
            _root = live.ModRoot;
            var mods = live.Mods();
            _list = mods.Select(m => (m.Key, m.Value)).OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).ToList();
            var root = _root;
            _looking = Task.Run(() =>
            {
                try
                {
                    var known = ModMatcher.LookAll(root, mods);
                    return new Look(root, known, ModMatcher.Pairs(known), string.Empty);
                }
                catch (Exception ex)
                {
                    logger.Problem($"Looking for upscales failed: {ex}");
                    return new Look(root, [], [], "Could not look through your mods.");
                }
            });
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Could not ask Penumbra for your mods. Is it loaded?", true);
            logger.Problem($"Listing the mods failed: {ex}");
        }
    }

    /// <summary>Mods that were installed, renamed or deleted meanwhile show up in the list too.</summary>
    private void LookAgain()
    {
        if (_looking != null)
            return;

        try
        {
            var mods = live.Mods();
            if (mods.Count != _list.Count || _list.Any(m => mods.GetValueOrDefault(m.Folder) != m.Name))
                LookAtMods();
        }
        catch (Exception ex)
        {
            // The list that is there still works.
            logger.Debug($"Asking for new mods failed: {ex.Message}");
        }
    }

    /// <summary>Takes everything that is done in the background: the pairs, the preview and the new mod.</summary>
    private void TakeResults()
    {
        if (_looking is { IsCompleted: true } looking)
        {
            _looking = null;
            (_known, _pairs) = (looking.Result.Mods, looking.Result.Pairs);
            if (looking.Result.Problem.Length > 0)
                (_message, _wrong) = (looking.Result.Problem, true);

            // The mod was chosen before its versions for other bodies were found.
            if (_main is { } chosen && _others.Count == 0 && _awaitsUpscales)
            {
                AddUpscales(chosen);
                if (_others.Count > 0)
                    Changed();
            }

            _awaitsUpscales = false;
        }

        if (_previewing is { IsCompleted: true } previewing)
        {
            _previewing = null;
            if (previewing.Result.Number == _number)
                _preview = previewing.Result;
        }

        if (_changed && _previewing == null && _merging == null)
            StartPreview();

        if (_merging is not { IsCompleted: true } merging)
            return;

        _merging = null;
        TakeMerged(merging.Result);
    }

    private void Changed()
    {
        _number++;
        _preview = null;
        _changed = true;
        _message = string.Empty;
        _old = [];
    }

    private (ModMerger.Source Main, List<ModMerger.Source> Others) Sources()
        => (live.SourceOf(_root, _main!.Value.Folder, _main.Value.Name), _others.Select(o => live.SourceOf(_root, o.Folder, o.Name)).ToList());

    private string AutoName
        => $"{_main?.Name} (merged)";

    /// <summary>Works out what the new mod would look like, without writing anything. The number tells old answers from new ones.</summary>
    private void StartPreview()
    {
        _changed = false;
        if (_main == null || _others.Count == 0)
            return;

        try
        {
            var (main, others) = Sources();
            var number = _number;
            _previewing = Task.Run(() =>
            {
                try
                {
                    return new Preview(number, ModMerger.Make(main, others, main.Name), string.Empty);
                }
                catch (Exception ex)
                {
                    logger.Problem($"Looking at how to merge {main.Name} failed: {ex}");
                    return new Preview(number, null, "One of these mods could not be read, so they can not be merged.");
                }
            });
        }
        catch (Exception ex)
        {
            _preview = new Preview(_number, null, "Could not ask Penumbra about these mods.");
            logger.Problem($"Asking about the mods to merge failed: {ex}");
        }
    }

    /// <summary>Step 1: the mod that the others go into.</summary>
    private void DrawMain()
    {
        NeuroStyle.Section("1. The mod", "The one with the textures, often the original.", NeuroStyle.Choice);
        if (NeuroStyle.Button(_main?.Name ?? "Choose a mod", "mergemain", _main == null ? NeuroStyle.Choice : NeuroStyle.Selected, Wide))
        {
            (_choosingMain, _choosingOther) = (!_choosingMain, false);
            LookAgain();
            _search = string.Empty;
        }
        CtrlHelper.AddHoverText(_main == null ? "Pick the mod that the others go into." : "Click to pick another mod.");
        if (_main != null && NeuroStyle.Back("mergeback"))
        {
            (_main, _choosingMain, _choosingOther, _awaitsUpscales) = (null, true, false, false);
            (_name, _search) = (string.Empty, string.Empty);
            _others.Clear();
            LookAgain();
            Changed();
        }
        if (!_choosingMain || DrawList("main", _ => true) is not { } picked)
            return;

        SetMain(picked);
    }

    private void SetMain((string Folder, string Name) mod)
    {
        _choosingMain = false;
        _main = mod;
        _others.Clear();
        _name = string.Empty;
        _awaitsUpscales = _looking != null;
        AddUpscales(mod);
        Changed();
    }

    private bool _awaitsUpscales;

    /// <summary>What clearly belongs to a mod is there already.</summary>
    private void AddUpscales((string Folder, string Name) mod)
    {
        if (_known.FirstOrDefault(k => Path.GetFileName(k.Folder) == mod.Folder) is { } main)
            _others.AddRange(_known.Where(k => ModMatcher.IsUpscaleOf(k, main)).GroupBy(k => (k.Name, k.Models.Count)).Select(g => (Path.GetFileName(g.First().Folder), g.First().Name)));
    }

    /// <summary>Step 2: the mods that go into it.</summary>
    private void DrawOthers()
    {
        NeuroStyle.Section("2. What goes into it", "Upscales for other bodies, or any other mod.", NeuroStyle.Choice);
        for (var i = 0; i < _others.Count; i++)
        {
            using var id = Im.Id.Push(i);
            if (NeuroStyle.Button("Remove", "mergeremove", NeuroStyle.Clipboard, new Vector2(80f * ImGuiHelpers.GlobalScale, 0)))
            {
                _awaitsUpscales = false;
                _others.RemoveAt(i);
                Changed();
                break;
            }
            CtrlHelper.AddHoverText("Leaves it out of the new mod. The mod itself stays in Penumbra.");
            Im.Line.Same();
            Im.Text(_others[i].Name);
        }

        if (NeuroStyle.Button(_choosingOther ? "Close the list" : "Add a mod", "mergeadd", NeuroStyle.Choice, Wide))
        {
            (_choosingOther, _choosingMain) = (!_choosingOther, false);
            LookAgain();
            _search = string.Empty;
        }
        if (_choosingOther && DrawList("other", m => m.Folder != _main?.Folder && _others.All(o => o.Folder != m.Folder)) is { } picked)
        {
            _choosingOther = false;
            _others.Add(picked);
            Changed();
        }
    }

    /// <summary>A list of mods to pick from. Gives back the one that was clicked, or null.</summary>
    private (string Folder, string Name)? DrawList(string key, Func<(string Folder, string Name), bool> allowed)
    {
        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchmerge"u8, ref _search, "Search your mods..."u8, maxLength: 64);
        using var list = Im.Child.Begin($"mergeList{key}", new Vector2(0, 300f * ImGuiHelpers.GlobalScale), true);
        if (!list)
            return null;

        (string, string)? picked = null;
        var found = _list.Where(m => m.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase) && allowed(m)).Take(MaxFound + 1).ToList();
        foreach (var mod in found.Take(MaxFound))
        {
            using var id = Im.Id.Push(mod.Folder);
            if (Im.Selectable($"{mod.Name}", false))
                picked = mod;
        }

        if (found.Count > MaxFound)
            NeuroStyle.Note("Type to find more.");
        else if (found.Count == 0)
            NeuroStyle.Note("No mod with this name.");
        return picked;
    }

    /// <summary>Step 3: the options the new mod gets.</summary>
    private void DrawPreview(float height)
    {
        if (_others.Count == 0)
            return;

        NeuroStyle.Section("3. What you get", "New options are pink.", NeuroStyle.Choice);
        if (_preview == null)
        {
            NeuroStyle.Note("Looking at the mods...");
            return;
        }

        if (_preview.Plan is not { } plan)
        {
            NeuroStyle.Problem(_preview.Problem);
            return;
        }

        foreach (var note in plan.Notes)
            NeuroStyle.Problem(note);

        if (height <= 0f)
        {
            // Leaves room for the name, the button and what is said after merging.
            var below = Im.Style.FrameHeight + NeuroStyle.TallButton + 4f * Im.Style.ItemSpacing.Y
                + (_message.Length > 0 ? 2f * NeuroStyle.TallButton + 4f * Im.Style.TextHeight + 4f * Im.Style.ItemSpacing.Y : 0f);
            height = MathF.Max(190f * ImGuiHelpers.GlobalScale, Im.ContentRegion.Available.Y - below);
        }

        using (var list = Im.Child.Begin("mergePreview"u8, new Vector2(0, height), true))
        {
            if (list)
            {
                foreach (var (name, options, added, later) in plan.Lists.OrderByDescending(l => l.Added.Count > 0))
                {
                    Im.Text(name);
                    if (later)
                    {
                        Im.Line.Same();
                        NeuroStyle.Note("(only there when you choose the version it belongs to)");
                    }

                    foreach (var option in options)
                    {
                        using var color = Im.Color.Push(ImGuiColor.Text, added.Contains(option) ? NeuroStyle.Selected : new Vector4(0.62f, 0.60f, 0.70f, 1f));
                        Im.TextWrapped($"    {option}");
                    }
                }
            }
        }
    }

    /// <summary>The name of the new mod and the button.</summary>
    private void DrawMerge()
    {
        if (_others.Count == 0)
            return;

        var name = _name.Length > 0 ? _name : AutoName;
        Im.Line.Spacing();
        Im.Item.SetNextWidthFull();
        if (Im.Input.Text("##mergename"u8, ref name, "Name of the new mod"u8, maxLength: 96))
            _name = name.Trim().Length > 0 ? name : string.Empty;
        CtrlHelper.AddHoverText("The name of the new mod in Penumbra.");
        using (Im.Disabled(_preview?.Plan == null || _merging != null))
        {
            if (NeuroStyle.Button(_merging != null ? "Merging..." : "Merge into one new mod", "merge", NeuroStyle.Action, Wide))
                Merge(name.Trim());
        }
        CtrlHelper.AddHoverText("Makes a new mod and puts it in Penumbra, with the options you have chosen now.\nYour old mods are not changed.");
    }

    /// <summary>Makes the new mod in the background. TakeResults takes it when it is done.</summary>
    private void Merge(string name)
    {
        try
        {
            var (main, others) = Sources();
            var root = _root;
            _message = string.Empty;
            _merging = Task.Run(() =>
            {
                try
                {
                    var folder = StitchWriter.FreeFolder(root, name);
                    ModMerger.Write(root, folder, ModMerger.Make(main, others, name));
                    return new Result(folder, name, string.Empty);
                }
                catch (Exception ex)
                {
                    logger.Problem($"Merging {main.Name} failed: {ex}");
                    return new Result(string.Empty, name, ex is IOException ? $"Not merged, nothing was made. {ex.Message}" : "Not merged, nothing was made. One of the mods could not be read.");
                }
            });
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Could not ask Penumbra about these mods. Is it loaded?", true);
            logger.Problem($"Asking about the mods to merge failed: {ex}");
        }
    }

    /// <summary>Gives the new mod to Penumbra, and offers to turn the old ones off.</summary>
    private void TakeMerged(Result result)
    {
        if (result.Problem.Length > 0 || _main is not { } main)
        {
            (_message, _wrong) = (result.Problem, true);
            return;
        }

        try
        {
            var from = _others.Prepend(main).ToList();
            var (on, problem) = live.Add(result.Folder, from.Select(f => f.Folder).ToList());
            _old = from;
            _wrong = problem.Length > 0;
            _message = _wrong ? problem : on
                ? $"Done! \"{result.Name}\" is in Penumbra and turned on. Pick your size there."
                : $"Done! \"{result.Name}\" is in Penumbra. It is off, as the old mods were off too.";
            _list = live.Mods().Select(m => (m.Key, m.Value)).OrderBy(m => m.Value, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("The mod was written, but Penumbra did not answer. Press Rediscover in Penumbra to find it.", true);
            logger.Problem($"Giving {result.Folder} to Penumbra failed: {ex}");
        }
    }

    /// <summary>What happened, and the button to turn the old mods off.</summary>
    private void DrawMessage()
    {
        if (_message.Length == 0)
            return;

        Im.Line.Spacing();
        if (_wrong)
            NeuroStyle.Problem(_message);
        else
            Im.TextWrapped(_message);
        if (_old.Count > 0 && !_wrong)
        {
            if (NeuroStyle.Button($"Turn the {_old.Count} old mods off", "mergeoff", NeuroStyle.View, Wide))
                TurnOldOff();
            CtrlHelper.AddHoverText("The new mod does not need them. They stay in Penumbra, so you can turn them on again.\nHappy with the new mod? Then you can delete them in Penumbra yourself.");
        }

        if (_main != null && !_wrong && NeuroStyle.Button("Merge other mods", "mergenext", NeuroStyle.Choice, Wide))
        {
            _main = null;
            _others.Clear();
            Changed();
            _looked = false;
        }
    }

    /// <summary>Turns the mods off that are in the new one now.</summary>
    private void TurnOldOff()
    {
        try
        {
            var failed = live.TurnOff(_old.Select(o => o.Folder));
            _wrong = failed.Count > 0;
            _message = _wrong ? $"Penumbra did not turn off: {string.Join(", ", _old.Where(o => failed.Contains(o.Folder)).Select(o => o.Name))}." : "The old mods are off. If all looks good, you can delete them in Penumbra.";
            _old = [];
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Penumbra did not answer. Turn the old mods off there.", true);
            logger.Problem($"Turning old mods off failed: {ex}");
        }
    }

    /// <summary>Mods that look like they belong together, by their names and options.</summary>
    private void DrawPairs()
    {
        NeuroStyle.Section("Or pick a pair", "These look like they belong together. A click only shows what you would get.", NeuroStyle.Choice);
        if (_looking != null)
        {
            NeuroStyle.Note("Looking through your mods...");
            return;
        }

        if (_pairs.Count == 0)
        {
            NeuroStyle.Note("Nothing found by name. You can still choose the mods yourself above.");
            return;
        }

        Im.Item.SetNextWidthFull();
        Im.Input.Text("##searchpairs"u8, ref _pairSearch, "Search..."u8, maxLength: 64);
        using var list = Im.Child.Begin("mergePairs"u8, new Vector2(0, 0), true);
        if (!list)
            return;

        var found = _pairs.Where(p => p.Upscales.Select(u => u.Name).Prepend(p.Main.Name).Any(n => n.Contains(_pairSearch.Trim(), StringComparison.OrdinalIgnoreCase))).ToList();
        if (found.Count == 0)
            NeuroStyle.Note("Nothing with this name.");
        foreach (var (main, upscales) in found)
        {
            using var id = Im.Id.Push(main.Folder);
            var picked = Im.Selectable($"{main.Name}  +  {string.Join(", ", upscales.Select(u => ModMatcher.Label(u.Name, main.Name)))}", false);
            CtrlHelper.AddHoverText($"{main.Name}\ntogether with\n{string.Join("\n", upscales.Select(u => u.Name))}");
            if (picked)
                SetMain((Path.GetFileName(main.Folder), main.Name));
        }
    }
}
