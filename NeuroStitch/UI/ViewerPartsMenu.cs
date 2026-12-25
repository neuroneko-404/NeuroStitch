using System.Runtime.CompilerServices;
using Dalamud.Interface.Utility;
using NeuroStitch.Features;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>
/// The Show / hide list of a 3D view of the character. It only changes that view, never the game.
/// What is hidden is remembered by name, so it stays hidden when the models are loaded again.
/// </summary>
public sealed class ViewerPartsMenu
{
    private const string Clothes = "Gear";

    private static readonly (string Group, string Name)[] Groups =
    [
        ("Body", "Body"), ("Face", "Face"), ("Hair", "Hair"), ("Ear", "Ears"), ("Tail", "Tail"), ("Other", "Other")
    ];

    private static readonly Vector3 LitColor = new(0.95f, 0.60f, 0.80f);
    private static readonly Vector3 Dimmed = new(0.55f);

    /// <summary>A model, or with a piece one part of it. Without a model it is the whole group.</summary>
    internal readonly record struct Spot(string Group, string? Model = null, string? Piece = null);

    // Only the bare character is shown at first.
    private readonly HashSet<string> _groupsOff = [Clothes];
    private readonly HashSet<Spot> _off = [];
    private Spot? _lit;
    private int _version;

    /// <summary>Changes whenever the picture has to be drawn again.</summary>
    public int Key
        => HashCode.Combine(_version, _lit);

    public bool HairShown
    {
        get => !_groupsOff.Contains("Hair");
        set => SetGroup("Hair", value);
    }

    public bool ClothesShown
    {
        get => !_groupsOff.Contains(Clothes);
        set => SetGroup(Clothes, value);
    }

    public bool IsShown(ViewerModelPart part, IReadOnlyList<ViewerModelPart> parts)
    {
        if (!IsOn(part))
            return false;

        // Clothing brings its own skin. Leave out the bare body underneath, or it would poke through.
        return part.Group != "Body" || !parts.Any(p => p.Group == Clothes && p.Slot == part.Slot && IsOn(p));
    }

    private bool IsOn(ViewerModelPart part)
        => !_groupsOff.Contains(part.Group) && !_off.Contains(new Spot(part.Group, part.Label));

    private Choice? _choice;

    /// <summary>What is hidden and lit up now, to draw a picture with. It stays as it is when something is ticked afterwards.</summary>
    public Choice Now()
        => _choice is { } known && known.Version == _version && known.Lit == _lit ? known
            : _choice = new Choice(_version, _off.ToHashSet(), _lit, _choice?.Version == _version ? _choice : null);

    public sealed class Choice
    {
        internal readonly int Version;
        private readonly HashSet<Spot> _off;
        internal readonly Spot? Lit;
        private readonly ConditionalWeakTable<ViewerModelPart, int[]> _triangles;
        private readonly ConditionalWeakTable<ViewerModelPart, Tuple<int[], int[]>> _picked = new();

        /// <param name="before">With the same things hidden, so what was found for it still counts.</param>
        internal Choice(int version, HashSet<Spot> off, Spot? lit, Choice? before)
        {
            (Version, _off, Lit) = (version, off, lit);
            _triangles = before?._triangles ?? new ConditionalWeakTable<ViewerModelPart, int[]>();
        }

        /// <summary>Adds what can be seen of a model to the lists for <see cref="MeshRasterizer.Render"/>.</summary>
        public void AddTo(ViewerModelPart part, List<(Vector3[], int[])> drawn, List<ViewerModelPart> looks, List<Vector3> tints, int polygons)
        {
            var shown = _triangles.GetValue(part, ShownTriangles);
            if (Lit is not { } lit)
            {
                Add(shown, default);
                return;
            }

            if (lit.Group != part.Group || lit.Model != null && lit.Model != part.Label)
            {
                Add(shown, Dimmed);
            }
            else if (lit.Piece == null)
            {
                Add(shown, LitColor);
            }
            else
            {
                var (on, rest) = _picked.GetValue(part, p => Tuple.Create(Pick(p, t => !IsHidden(p, t) && PieceOf(p, t) == lit.Piece), Pick(p, t => !IsHidden(p, t) && PieceOf(p, t) != lit.Piece)));
                Add(on, LitColor);
                Add(rest, Dimmed);
            }

            void Add(int[] indices, Vector3 tint)
            {
                drawn.Add((part.Screen, PolygonLook.Simplify(indices, v => part.Positions[v], polygons, part.Group == "Face")));
                looks.Add(part);
                tints.Add(tint);
            }
        }

        private int[] ShownTriangles(ViewerModelPart part)
            => _off.Any(o => o.Piece != null && o.Group == part.Group && o.Model == part.Label) ? Pick(part, t => !IsHidden(part, t)) : part.Indices;

        private bool IsHidden(ViewerModelPart part, int triangle)
            => _off.Contains(new Spot(part.Group, part.Label, PieceOf(part, triangle)));

        private static int[] Pick(ViewerModelPart part, Func<int, bool> which)
            => Enumerable.Range(0, part.Indices.Length / 3).Where(which)
                .SelectMany(t => new[] { part.Indices[t * 3], part.Indices[t * 3 + 1], part.Indices[t * 3 + 2] }).ToArray();
    }

    private static string PieceOf(ViewerModelPart part, int triangle)
        => triangle < part.TriangleParts.Length ? part.PartNames[part.TriangleParts[triangle]].Name : string.Empty;

    private static readonly ConditionalWeakTable<ViewerModelPart, string[]> KnownPieces = new();

    /// <summary>The names of the parts of a model that have something to show.</summary>
    private static string[] PiecesOf(ViewerModelPart part)
        => KnownPieces.GetValue(part, p => Enumerable.Range(0, p.Indices.Length / 3).Where(t => p.Indices[t * 3] != p.Indices[t * 3 + 1])
            .Select(t => PieceOf(p, t)).Distinct().ToArray());

    private void Changed()
        => _version++;

    private void SetGroup(string group, bool shown)
    {
        if (shown ? _groupsOff.Remove(group) : _groupsOff.Add(group))
            Changed();
    }

    /// <summary>How many of the things in the list are hidden. The clothes as a whole do not count, as they are off at first.</summary>
    private int CountOff(IReadOnlyList<ViewerModelPart> parts)
        => parts.Where(p => p.Group != Clothes && _groupsOff.Contains(p.Group)).Select(p => p.Group).Distinct().Count()
            + parts.Where(p => !_groupsOff.Contains(p.Group)).DistinctBy(p => (p.Group, p.Label))
                .Sum(p => _off.Contains(new Spot(p.Group, p.Label)) ? 1 : PiecesOf(p).Count(n => _off.Contains(new Spot(p.Group, p.Label, n))));

    /// <summary>Draws the list. Afterwards the part under the mouse is known, so the view can light it up.</summary>
    public void Draw(PluginConfiguration configuration, IReadOnlyList<ViewerModelPart> parts, float width)
    {
        _lit = null;
        var off = CountOff(parts);
        Im.Item.SetNextWidth(width);
        using var combo = Im.Combo.Begin("##viewerParts"u8, off == 0 ? "Show / hide" : $"Show / hide ({off} off)", ComboFlags.HeightLargest);
        if (!combo)
        {
            CtrlHelper.AddHoverText("Hide ears, horns, hair and more, or show your clothes, here in the view.\nPoint at a name and that part lights up pink.\nNothing changes in the game.");
            return;
        }

        if (parts.Count == 0)
        {
            Im.Text("Your character is not loaded yet."u8);
            return;
        }

        if (NeuroStyle.Button("Show everything", "showall", NeuroStyle.Choice, new Vector2(MathF.Max(width, Im.ContentRegion.Available.X), 0)))
        {
            _off.Clear();
            _groupsOff.RemoveWhere(g => g != Clothes);
            Changed();
        }
        CtrlHelper.AddHoverText("Brings back everything you hid.\nClothes keep their own box below.");

        NeuroStyle.Note("You: body, face, ears and horns");
        foreach (var (group, name) in Groups)
        {
            var models = parts.Where(p => p.Group == group).DistinctBy(p => p.Label).ToList();
            if (models.Count == 0)
                continue;

            // Many Miqo'te mods keep the ears in the tail file, so this box then controls both.
            var withEars = group == "Tail" && models.Any(p => p.BoneNames.Any(b => b.StartsWith("j_mimi", StringComparison.Ordinal)));
            DrawGroup(group, withEars ? "Tail + ears" : name, "Shows or hides this here in the view. Nothing changes in the game.");
            if (_groupsOff.Contains(group))
                continue;

            using var indent = Im.Indent();
            if (group is "Body" or "Other")
                DrawModels(models, false);
            else
                DrawPieces(models);
        }

        var clothes = parts.Where(p => p.Group == Clothes).DistinctBy(p => p.Label).ToList();
        if (clothes.Count == 0)
            return;

        NeuroStyle.Note("Clothes");
        DrawGroup(Clothes, "Show my clothes", "Shows the clothes your character wears. Leave this off to see the bare body.\nNothing changes in the game.");
        if (_groupsOff.Contains(Clothes))
            return;

        using var inside = Im.Indent();
        DrawModels(clothes, true);
    }

    /// <summary>The look slider and the Show / hide list, at the right end of the current row, the same in every 3D view.</summary>
    /// <param name="after">Width of what comes after them on the row, such as a reload button.</param>
    public void DrawRightEnd(PluginConfiguration configuration, IReadOnlyList<ViewerModelPart> parts, float after = 0f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var (slider, menu) = (130f * scale, 170f * scale);
        var width = slider + menu + Im.Style.ItemSpacing.X + (after > 0f ? after + Im.Style.ItemSpacing.X : 0f);
        Im.Line.Same();
        if (Im.ContentRegion.Available.X is var room && room < width)
            Im.Line.New();
        else
            Im.Cursor.X += room - width;
        DrawPolygonSlider(configuration, slider);
        Im.Line.Same();
        Draw(configuration, parts, menu);
        if (after > 0f)
            Im.Line.Same();
    }

    /// <summary>From very few triangles on the left to smooth on the right. All 3D views share it.</summary>
    public static void DrawPolygonSlider(PluginConfiguration configuration, float width)
    {
        var most = PolygonLook.Names.Length - 1;
        var step = Math.Clamp(configuration.UISettings.PolygonLook, 0, most);
        var smooth = most - step;
        Im.Item.SetNextWidth(width);
        if (Im.Slider("##polygonLook"u8, ref smooth, $"{PolygonLook.Names[step]}", 0, most) && Math.Clamp(most - smooth, 0, most) is var chosen && chosen != step)
        {
            configuration.UISettings.PolygonLook = chosen;
            configuration.Save();
        }
        CtrlHelper.AddHoverText("How the models look here.\nAll the way right: smooth. One step left: every triangle with its edges. Further left: fewer and larger triangles.\n\nOnly the view changes. You always edit the real model, with all its detail.");
    }

    private void DrawGroup(string group, string name, string help)
    {
        var shown = !_groupsOff.Contains(group);
        if (CtrlHelper.Checkbox($"{name}##group{group}", ref shown))
            SetGroup(group, shown);
        if (Im.Item.Hovered() && shown)
            _lit = new Spot(group);
        CtrlHelper.AddHoverText(help);
    }

    /// <summary>The ticks of one group, such as everything of the face, with the parts inside a model below it.</summary>
    private void DrawModels(List<ViewerModelPart> models, bool withPieces)
    {
        if (models.Count < 2 && !withPieces)
            return;

        var used = new Dictionary<string, int>();
        foreach (var model in models)
        {
            using var id = Im.Id.Push(model.Label);
            DrawSpot(new Spot(model.Group, model.Label), Numbered(used, ModelName(model)), model.Label);
            if (!withPieces || _off.Contains(new Spot(model.Group, model.Label)) || PiecesOf(model).Length < 2)
                continue;

            using var tree = Im.Tree.Node("Bows, belts and other small parts###small"u8);
            if (tree)
                DrawPieces([model]);
        }
    }

    private void DrawPieces(List<ViewerModelPart> models)
    {
        var pieces = models.SelectMany(m => PiecesOf(m).Select(p => new Spot(m.Group, m.Label, p))).ToList();
        if (pieces.Count < 2)
            return;

        var used = new Dictionary<string, int>();
        foreach (var piece in pieces)
            DrawSpot(piece, Numbered(used, PieceName(piece.Piece!)), piece.Piece!);
    }

    /// <summary>One tick, for a whole model or a part of it.</summary>
    private void DrawSpot(Spot spot, string name, string file)
    {
        var shown = !_off.Contains(spot);
        if (CtrlHelper.Checkbox($"{name}##{spot.Model}/{spot.Piece}", ref shown))
        {
            if (!_off.Remove(spot))
                _off.Add(spot);
            Changed();
        }

        if (Im.Item.Hovered() && shown)
            _lit = spot;
        CtrlHelper.AddHoverText($"Show or hide this piece here in the view.\nNothing changes in the game.\n\nNot sure which one it is? Point at it and look for the pink piece.\nName in the file: {file}");
    }

    private static string Numbered(Dictionary<string, int> used, string name)
    {
        var number = used[name] = used.GetValueOrDefault(name) + 1;
        return number > 1 ? $"{name} {number}" : name;
    }

    private static string ModelName(ViewerModelPart model)
        => (model.Group, model.Slot) switch
        {
            ("Body", "top") => "Chest and arms",
            ("Body", "glv") => "Hands",
            ("Body", "dwn") => "Hips and legs",
            ("Body", "sho") => "Feet",
            (_, "met") => "Hat",
            (_, "top") => "Top",
            (_, "glv") => "Gloves",
            (_, "dwn") => "Legs",
            (_, "sho") => "Shoes",
            (_, "ear") => "Earrings",
            (_, "nek") => "Necklace",
            (_, "wrs") => "Bracelets",
            (_, "rir") => "Right ring",
            (_, "ril") => "Left ring",
            _ when model.Label.StartsWith('w') => "Weapon",
            _ => "Part"
        };

    private static readonly ConditionalWeakTable<object, Dictionary<string, string>> Titles = new();
    private static readonly HashSet<string> Codes = ["mt", "mtrl", "model", "met", "top", "glv", "dwn", "sho", "ear", "nek", "wrs", "rir", "ril", "gls", "til", "zer", "hir", "fac"];

    /// <summary>The name of a part of a piece of clothes to show, such as "Collar" for "mt c0201a0147 nek collar". Parts without a real name are counted.</summary>
    internal static string PartTitle(SculptPiece piece, string name)
        => Titles.GetValue(piece.Part.PartNames, _ =>
        {
            var used = new Dictionary<string, int>();
            return piece.Part.PartNames.Select(p => p.Name).Distinct().ToDictionary(n => n, n => Numbered(used, Readable(n, piece.Slot)));
        }).GetValueOrDefault(name, name);

    /// <summary>Makes a name that people understand of a name in a model.</summary>
    private static string Readable(string name, string slot)
    {
        // Ears and tails have codes of their own.
        if (slot is "til" or "zer" && PieceName(name) is var known and not ("Part" or "Extra"))
            return known;

        var words = name.Split([' ', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => w.Equals("bibo", StringComparison.OrdinalIgnoreCase) || w.EndsWith("b0001", StringComparison.OrdinalIgnoreCase)))
            return "Skin";

        // Leaves out what only says which file it is, such as c0201a0147, and single letters.
        var said = words.Where(w => w.Length > 2 && !Codes.Contains(w.ToLowerInvariant()) && !System.Text.RegularExpressions.Regex.IsMatch(w, @"^([a-z]\d{4})+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).ToList();
        if (said.Count == 0)
            return "Part";

        var text = string.Join(" ", said);
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>The names in the files are short codes, so say what they mean where that is known.</summary>
    internal static string PieceName(string name)
    {
        var words = name.ToLowerInvariant().Split(' ');
        bool Has(params string[] any) => words.Any(any.Contains);
        return name.EndsWith("(part of the tail)", StringComparison.Ordinal) ? "Tail"
            : Has("hrn") ? "Horns"
            : Has("mim") || words.Any(w => w.StartsWith("ears") || w.EndsWith("ears") || w is "ear" or "ear2") ? "Ears"
            : Has("iri") ? "Eyes"
            : Has("teeth") ? "Teeth"
            : Has("kao") && !Has("fv") || Has("fac") && Has("a") ? "Face"
            : Has("etc") ? "Lashes and brows"
            : Has("fv") ? "Extra"
            : words.Any(w => w.Contains("tail")) ? "Tail"
            : "Part";
    }
}
