using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>Where a piece of clothing is put. It turns and grows around its own middle.</summary>
public sealed record SculptPlace(Vector3 Pivot, Vector3 Move, Quaternion Turn, Vector3 Scale)
{
    public static SculptPlace At(Vector3 pivot)
        => new(pivot, Vector3.Zero, Quaternion.Identity, Vector3.One);

    public Vector3 Apply(Vector3 place)
        => Pivot + Move + Vector3.Transform((place - Pivot) * Scale, Turn);

    /// <summary>Turns a way in the view into the way it was before everything was turned and scaled.</summary>
    public Vector3 Back(Vector3 way)
        => Vector3.Transform(way, Quaternion.Conjugate(Turn)) / Vector3.Max(Vector3.Abs(Scale), new Vector3(0.01f));

    /// <summary>Where a direction points afterwards, just as long as before.</summary>
    /// <param name="normal">Directions straight out of the surface. They lean the other way when something is stretched.</param>
    public Vector3 Point(Vector3 direction, bool normal)
    {
        var turned = Vector3.Transform(normal ? direction / Scale : direction * Scale, Turn);
        return turned.LengthSquared() > 1e-12f ? Vector3.Normalize(turned) * direction.Length() : direction;
    }
}

/// <summary>A mod loaded next to the body, or with an empty folder the things the character wears.</summary>
public sealed class SculptItem
{
    public string Mod { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public Dictionary<string, List<string>> Options { get; set; } = new();
    public Dictionary<string, SculptPlace> Places { get; set; } = new();
    public HashSet<string> Hidden { get; set; } = new();

    /// <summary>
    /// The shape given to each model, packed by <see cref="SculptField.Pack"/>. The name is <see cref="ShapeKey"/>, as every size
    /// a mod comes in needs a shape of its own.
    /// </summary>
    public Dictionary<string, string> Shapes { get; set; } = new();

    /// <summary>Parts that are hidden, for each model under the same name as in <see cref="Shapes"/>.</summary>
    public Dictionary<string, HashSet<string>> Off { get; set; } = new();

    /// <summary>The pieces that were fitted to the body.</summary>
    public HashSet<string> Fitted { get; set; } = new();

    /// <summary>The shapes as the last fit made them, shortened. While they are still the same, a new fit can start over from how the mod came.</summary>
    public Dictionary<string, string> FitMarks { get; set; } = new();

    private static string Mark(string shape)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(shape)).AsSpan(0, 12));

    public void MarkFit(string shapeKey)
    {
        if (Shapes.TryGetValue(shapeKey, out var shape))
            FitMarks[shapeKey] = Mark(shape);
        else
            FitMarks.Remove(shapeKey);
    }

    /// <summary>Whether nothing was changed by hand since the last fit.</summary>
    public bool IsJustFitted(string shapeKey)
        => Shapes.TryGetValue(shapeKey, out var shape) && FitMarks.TryGetValue(shapeKey, out var mark) && mark == Mark(shape);

    /// <summary>Fitted pieces hang on the same bones as the body, such as those of YAS and IVCS.</summary>
    public bool MatchBones { get; set; } = true;

    /// <summary>The parts that get a toggle in Penumbra to hide them, by <see cref="PartSwitch.Attribute"/>, and the name the user gave each.</summary>
    public Dictionary<string, string> SwitchParts { get; set; } = new();

    [Newtonsoft.Json.JsonIgnore]
    public bool IsChanged
        => Places.Count > 0 || Shapes.Count > 0 || Off.Count > 0 || MatchBones && Fitted.Count > 0;

    /// <param name="content">From <see cref="ModelMeshLoader.ContentHash"/>.</param>
    public static string ShapeKey(string key, string content)
        => $"{key}@{content}";

    public bool Changes(string key)
        => Places.ContainsKey(key) || Fitted.Contains(key) || Shapes.Keys.Concat(Off.Keys).Any(s => s.StartsWith(key + "@", StringComparison.Ordinal));

    public SculptItem Copy()
        => new()
        {
            Mod = Mod, Name = Name, Options = Options.ToDictionary(o => o.Key, o => o.Value.ToList()),
            Places = new Dictionary<string, SculptPlace>(Places), Hidden = new HashSet<string>(Hidden),
            Shapes = new Dictionary<string, string>(Shapes), Fitted = new HashSet<string>(Fitted), MatchBones = MatchBones, SwitchParts = new Dictionary<string, string>(SwitchParts),
            FitMarks = new Dictionary<string, string>(FitMarks),
            Off = Off.ToDictionary(o => o.Key, o => o.Value.ToHashSet())
        };
}

/// <summary>One model of an item, as drawn in the NeuroSculpt tab.</summary>
public sealed class SculptPiece
{
    public readonly SculptItem Item;
    public readonly string Key;
    public readonly ViewerModelPart Part;

    /// <summary>The file it came from.</summary>
    public readonly ModModels.Model Source;

    /// <summary>The files of the mod it came from, by game path, with the options that were picked. For NeuroStitch.</summary>
    public IReadOnlyDictionary<string, string> Files { get; set; } = new Dictionary<string, string>();

    /// <summary>What the mod tells the game about its items, with the options that were picked. For NeuroStitch.</summary>
    public IReadOnlyList<Newtonsoft.Json.Linq.JObject> Changes { get; set; } = [];

    public readonly string ShapeKey;

    /// <summary>The same clothes to use brushes on, together with the skin they bring along.</summary>
    public readonly SculptMesh Shape;

    /// <summary>Which spots of <see cref="Shape"/> are skin.</summary>
    public readonly bool[] Skin;

    /// <summary>Which spot of <see cref="Shape"/> each place is.</summary>
    public readonly int[] Spots;

    private Vector3[] _follow;
    private bool _follows;
    private SculptPlace? _placed;
    private int _shaped = -1;

    public readonly Vector3[] Places;
    public readonly Vector3[] Normals;

    /// <summary>Goes up every time <see cref="Places"/> changes.</summary>
    public int Revision { get; private set; }

    /// <param name="skin">The skin of the model, or null if it has none or is nothing but skin.</param>
    public SculptPiece(SculptItem item, string key, ViewerModelPart part, ViewerModelPart? skin, ModModels.Model source, string content, string shape)
    {
        (Item, Key, Part, Source) = (item, key, part, source);
        ShapeKey = SculptItem.ShapeKey(key, content);

        // Brushes work on everything of this group.
        part.MakeBrushable();
        skin?.MakeBrushable();
        Shape = new SculptMesh(skin == null ? [part] : [part, skin]);
        Spots = Shape.Joined[0];
        Skin = new bool[Shape.Base.Length];
        if (skin != null)
        {
            foreach (var spot in Shape.Joined[1])
                Skin[spot] = true;
        }

        for (var v = 0; v < Spots.Length; v++)
            Skin[Spots[v]] = part.IsSkin[v];
        if (shape.Length > 0)
            Shape.Load(SculptField.Unpack(shape));

        _follow = new Vector3[part.Positions.Length];
        Places = (Vector3[])part.Positions.Clone();
        Normals = new Vector3[Places.Length];
        var (low, high) = (part.Positions.Aggregate(Vector3.Min), part.Positions.Aggregate(Vector3.Max));
        Middle = (low + high) * 0.5f;
        Size = (high - low).Length();
    }

    public Vector3 Middle { get; }
    public float Size { get; }

    public string Label
        => $"{ModModels.SlotName(Key)} ({Key.Split('_')[0]})";

    public SculptPlace Place
        => Item.Places.GetValueOrDefault(Key) ?? SculptPlace.At(Middle);

    /// <summary>Whether it lies on the body. Mods also use the slots of rings, earrings and hats for garters, piercings and chains, so for those it depends on the model.</summary>
    public bool CanFit
        => _canFit ??= Slot is "top" or "glv" or "dwn" or "sho" or "nek" or "wrs" || IsLoose && SculptFit.LiesOnBody(Shape) || SculptRing.IsRing(this);

    private bool? _canFit;

    /// <summary>The skin of the body these were made for, taken from another model of the mod. For jewelry, which has no skin itself.</summary>
    public ViewerModelPart? MadeFor { get; set; }

    public bool NeedsSkin
        => (IsLoose || IsBulky || Slot is "wrs") && !Skin.Any(s => s);

    /// <summary>The slot in the name of the model, such as "top", "til" for a tail or "zer" for ears.</summary>
    public string Slot
        => Key.Split('_')[^1];

    public bool IsHair
        => Slot == "hir";

    /// <summary>A tail, or ears such as those of Viera: the view then shows these instead of the character's own.</summary>
    public SculptGroup Replaces
        => Slot switch { "hir" => SculptGroup.Hair, "til" => SculptGroup.Tail, "zer" => SculptGroup.Ear, _ => SculptGroup.None };

    /// <summary>Slots that can hold anything: on the head, on a finger, or somewhere on the body.</summary>
    public bool IsLoose
        => Slot is "met" or "ear" or "rir" or "ril";

    /// <summary>Wings and plushes are often put in the slot of a necklace.</summary>
    public bool IsBulky
        => Slot is "nek";

    /// <summary>Clothes can follow the sculpted skin. Jewelry never does.</summary>
    public bool FollowsSkin
        => Slot is "top" or "glv" or "dwn" or "sho";

    /// <summary>Hair, hats and earrings: never fitted, they only follow the sculpt of the head.</summary>
    public bool FollowsHead
        => Slot is "hir" or "met" or "ear";

    /// <summary>Lets clothes lie on the sculpted skin, the same way as on the character.</summary>
    /// <param name="head">The sculpt of the face and ears, for hair, hats and earrings.</param>
    public void Follow(SculptField? skin, SculptField? head = null)
        => TakeFollow(FindFollow(skin, head, Shape.Current.ToArray()));

    /// <summary>The slow half of <see cref="Follow"/>: how far each place moves with the skin, or null if nothing does. Changes nothing, so it can be done in the background.</summary>
    /// <param name="current">A copy of where the spots of <see cref="Shape"/> are.</param>
    public Vector3[]? FindFollow(SculptField? skin, SculptField? head, Vector3[] current)
    {
        if (FollowsHead)
            skin = head;
        if (skin is not { IsEmpty: false } field || !FollowsSkin && !FollowsHead)
            return null;

        var follow = new Vector3[Places.Length];
        Parallel.For(0, follow.Length, v => follow[v] = field.Find(current[Spots[v]], null, out var offset, out _) ? offset : Vector3.Zero);
        return follow;
    }

    public void TakeFollow(Vector3[]? follow)
    {
        // Nothing followed before, and nothing does now.
        if (follow == null && !_follows)
            return;

        (_follow, _follows, _shaped) = (follow ?? new Vector3[Places.Length], follow != null, -1);
    }

    /// <summary>The shape as it was loaded, and how it would be saved now. Worked out while loading, as it takes a while.</summary>
    public (string From, string To)? Repacked { get; set; }

    public void Update()
    {
        var place = Place;
        if (_shaped == Shape.Version && place == _placed)
            return;

        (_shaped, _placed) = (Shape.Version, place);
        Revision++;
        for (var v = 0; v < Places.Length; v++)
            Places[v] = place.Apply(Part.Positions[v] + Shape.Offsets[Spots[v]] + _follow[v]);

        Array.Clear(Normals);
        var indices = Shown;
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var (a, b, c) = (indices[i], indices[i + 1], indices[i + 2]);
            var normal = Vector3.Cross(Places[b] - Places[a], Places[c] - Places[a]);
            Normals[a] += normal;
            Normals[b] += normal;
            Normals[c] += normal;
        }

        for (var v = 0; v < Normals.Length; v++)
            Normals[v] = Normals[v].LengthSquared() > 1e-24f ? Vector3.Normalize(Normals[v]) : Vector3.Zero;
    }

    private int[]? _shown;

    /// <summary>All triangles in the shape that is shown, also the hidden ones.</summary>
    private int[] _corners = [];

    /// <summary>The triangles that can be seen: without hidden parts, and in the shape the options of the mod ask for.</summary>
    public int[] Shown
        => _shown ??= FindShown();

    private int[] FindShown()
    {
        var indices = (int[])Part.Indices.Clone();
        foreach (var name in Source.Shapes ?? new HashSet<string>())
        {
            foreach (var (corner, vertex) in Part.Shapes.GetValueOrDefault(name) ?? [])
                indices[corner] = vertex;
        }

        _corners = indices;
        var off = Part.PartNames.Select(p => IsOff(p.Id) || ModTurnsOff(p.Attributes)).ToArray();
        return off.Any(o => o) ? indices.Where((_, i) => !off[Part.TriangleParts[i / 3]]).ToArray() : indices;
    }

    /// <summary>The parts that have anything in them.</summary>
    public IEnumerable<(string Id, string Name, string[] Attributes)> Parts
        => Part.PartNames.Where((_, i) => (_filled ??= Part.TriangleParts.ToHashSet()).Contains(i));

    private HashSet<int>? _filled;

    /// <summary>Whether the options of the mod hide a part already.</summary>
    public bool ModTurnsOff(string[] attributes)
        => Source.Off is { Count: > 0 } off && attributes.Any(off.Contains);

    public bool IsOff(string part)
        => Item.Off.GetValueOrDefault(ShapeKey)?.Contains(part) == true;

    /// <summary>Hides a part, or shows it again.</summary>
    public void Switch(string part, bool on)
    {
        var off = Item.Off.GetValueOrDefault(ShapeKey) ?? new HashSet<string>();
        if (on)
            off.Remove(part);
        else
            off.Add(part);
        if (off.Count > 0)
            Item.Off[ShapeKey] = off;
        else
            Item.Off.Remove(ShapeKey);
        (_shown, _shaped) = (null, -1);
    }

    /// <summary>Which places belong to a part.</summary>
    /// <param name="part">Counted as in the part names of the model, or -1 for all of them.</param>
    public bool[] PlacesOf(int part)
    {
        var found = new bool[Places.Length];
        if (part < 0)
        {
            Array.Fill(found, true);
            return found;
        }

        _ = Shown;
        for (var i = 0; i < _corners.Length; i++)
        {
            if (Part.TriangleParts[i / 3] == part)
                found[_corners[i]] = true;
        }

        return found;
    }

    /// <summary>The part closest to a place in the view.</summary>
    public (int Part, float Distance) PartAt(Vector3 seen)
    {
        _ = Shown;
        var (found, best) = (-1, float.MaxValue);
        var off = Part.PartNames.Select(p => IsOff(p.Id) || ModTurnsOff(p.Attributes)).ToArray();
        for (var t = 0; t < Part.TriangleParts.Length; t++)
        {
            if (off[Part.TriangleParts[t]])
                continue;

            var (a, b, c) = (Places[_corners[t * 3]], Places[_corners[t * 3 + 1]], Places[_corners[t * 3 + 2]]);
            var share = SculptFit.ClosestShare(seen, a, b, c);
            var distance = Vector3.Distance(seen, a * share.X + b * share.Y + c * share.Z);
            if (distance < best)
                (found, best) = (Part.TriangleParts[t], distance);
        }

        return (found, best);
    }

    /// <summary>The spot of the clothes closest to a place in the view, on the side turned towards the viewer. -1 if nothing is near.</summary>
    public int SpotAt(Vector3 seen, Vector3 toViewer, float reach, out Vector3 there)
    {
        there = Vector3.Zero;
        var (found, best) = (-1, reach * reach);
        for (var v = 0; v < Places.Length; v++)
        {
            var distance = Vector3.DistanceSquared(Places[v], seen);
            if (distance < best && Vector3.Dot(Normals[v], toViewer) > 0f)
                (found, best) = (v, distance);
        }

        if (found < 0)
            return -1;

        // From where it is seen to where it is before it was moved as a whole.
        there = Shape.Current[Spots[found]] + Place.Back(seen - Places[found]);
        return Spots[found];
    }
}
