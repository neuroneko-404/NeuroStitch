using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace NeuroStitch.Features.Sculpt;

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

    /// <summary>The parts that get a toggle in Penumbra to hide them, by <see cref="PartSwitch.Attribute"/>, and the name the user gave each.</summary>
    public Dictionary<string, string> SwitchParts { get; set; } = new();

    [Newtonsoft.Json.JsonIgnore]
    public bool IsChanged
        => Places.Count > 0 || Shapes.Count > 0 || Off.Count > 0;

    /// <param name="content">From <see cref="ModelMeshLoader.ContentHash"/>.</param>
    public static string ShapeKey(string key, string content)
        => $"{key}@{content}";

    public bool Changes(string key)
        => Places.ContainsKey(key) || Shapes.Keys.Concat(Off.Keys).Any(s => s.StartsWith(key + "@", StringComparison.Ordinal));

    public SculptItem Copy()
        => new()
        {
            Mod = Mod, Name = Name, Options = Options.ToDictionary(o => o.Key, o => o.Value.ToList()),
            Places = new Dictionary<string, SculptPlace>(Places), Hidden = new HashSet<string>(Hidden),
            Shapes = new Dictionary<string, string>(Shapes), SwitchParts = new Dictionary<string, string>(SwitchParts),
            Off = Off.ToDictionary(o => o.Key, o => o.Value.ToHashSet())
        };
}

/// <summary>One model of an item, as drawn in the view.</summary>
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
            Skin[Spots[v]] |= part.IsSkin[v];
        // The body is for NeuroSculpt. Ears and tails are skin too, but those are what is worked on here.
        if (Replaces == SculptGroup.None)
            Shape.Locked = Skin;
        if (shape.Length > 0)
            Shape.Load(SculptField.Unpack(shape));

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

    /// <summary>The slot in the name of the model, such as "top", "til" for a tail or "zer" for ears.</summary>
    public string Slot
        => Key.Split('_')[^1];

    public bool IsHair
        => Slot == "hir";

    /// <summary>A tail, or ears such as those of Viera: the view then shows these instead of the character's own.</summary>
    public SculptGroup Replaces
        => Slot switch { "hir" => SculptGroup.Hair, "til" => SculptGroup.Tail, "zer" => SculptGroup.Ear, _ => SculptGroup.None };

    /// <summary>The shape as it was loaded, and how it would be saved now. Worked out while loading, as it takes a while.</summary>
    public (string From, string To)? Repacked { get; set; }

    /// <summary>Works out where every point is now, from the shape and the place. Does nothing if neither changed.</summary>
    public void Update()
    {
        var place = Place;
        if (_shaped == Shape.Version && place == _placed)
            return;

        (_shaped, _placed) = (Shape.Version, place);
        Revision++;
        for (var v = 0; v < Places.Length; v++)
            Places[v] = place.Apply(Part.Positions[v] + Shape.Offsets[Spots[v]]);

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

    /// <summary>The triangles that can be seen, without the parts that are hidden or that the options of the mod turn off.</summary>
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

    /// <summary>Which places belong to a set of objects that is moved together.</summary>
    /// <param name="set">A part with all its layers, and one of its <see cref="ObjectsOf"/>, -1 for all of them, or <see cref="LeftSide"/> or <see cref="RightSide"/>.</param>
    public bool[] PlacesOf(IEnumerable<(int Part, int Object)> set)
    {
        var found = new bool[Places.Length];
        foreach (var (part, thing) in set)
        {
            var of = thing < -1 ? SidesOf(part) : ObjectsOf(part).Of;
            if (thing < -1)
            {
                for (var v = 0; v < found.Length; v++)
                    found[v] |= of[v] == thing;
                continue;
            }

            for (var v = 0; v < found.Length; v++)
                found[v] |= of[v] >= 0 && (thing < 0 || of[v] == thing);
        }

        return found;
    }

    /// <summary>The spots of <see cref="Shape"/> that belong to a set, as in <see cref="PlacesOf(IEnumerable{ValueTuple{int, int}})"/>.</summary>
    public bool[] SpotsOf(IEnumerable<(int Part, int Object)> set)
    {
        var (places, spots) = (PlacesOf(set), new bool[Shape.Base.Length]);
        for (var v = 0; v < places.Length; v++)
            spots[Spots[v]] |= places[v];
        return spots;
    }

    private readonly Dictionary<string, (string[] Names, int[] Of)> _objects = new();

    /// <summary>
    /// The loose objects a part is made of, such as the two ears that a mod has in one part. Parts with the same name are layers of the same thing,
    /// such as the skin and the fur of an ear, so an object has all layers.
    /// </summary>
    /// <returns>A short name for each object, and for every place which object it is, or -1 if it is another part.</returns>
    public (string[] Names, int[] Of) ObjectsOf(int part)
    {
        var name = Part.PartNames[part].Name;
        return _objects.TryGetValue(name, out var known) ? known : _objects[name] = FindObjects(name);
    }

    /// <summary>Instead of an object of a part: all of the part that is on the left or the right side of the character.</summary>
    public const int LeftSide = -2, RightSide = -3;

    private readonly Dictionary<string, int[]> _sides = new();

    /// <summary>
    /// For every place on which side of the character its strand of a part is: <see cref="LeftSide"/>, <see cref="RightSide"/> or 0 for things in the middle.
    /// Fur of two ears often touches in the middle, so here only what is really joined counts as one.
    /// </summary>
    private int[] SidesOf(int part)
    {
        var name = Part.PartNames[part].Name;
        if (_sides.TryGetValue(name, out var known))
            return known;

        _ = Shown;
        var corners = Enumerable.Range(0, _corners.Length / 3).Where(t => Part.PartNames[Part.TriangleParts[t]].Name == name)
            .SelectMany(t => new[] { _corners[t * 3], _corners[t * 3 + 1], _corners[t * 3 + 2] }).ToArray();
        return _sides[name] = SculptMesh.SidesOf(corners, Part.Positions).Select(s => s > 0 ? LeftSide : s < 0 ? RightSide : 0).ToArray();
    }

    /// <summary>What some parts have on the left and on the right of the character, such as all layers and piercings of one ear.</summary>
    public ((int Part, int Object)[] Left, (int Part, int Object)[] Right) OnSides(IEnumerable<(int Part, int Object)> set)
    {
        var parts = set.Select(s => s.Part).ToList();
        return (parts.Where(p => SidesOf(p).Contains(LeftSide)).Select(p => (p, LeftSide)).ToArray(),
            parts.Where(p => SidesOf(p).Contains(RightSide)).Select(p => (p, RightSide)).ToArray());
    }

    // Things closer together than this belong together, such as the loose hairs of one ear.
    private const float ObjectGap = 0.005f;

    /// <summary>Splits a piece in loose objects, such as each ear: triangles that share a point belong together.</summary>
    private (string[] Names, int[] Of) FindObjects(string name)
    {
        _ = Shown;
        var (parent, used) = (new int[Places.Length], new bool[Places.Length]);
        for (var v = 0; v < parent.Length; v++)
            parent[v] = v;

        int Root(int v)
        {
            while (parent[v] != v)
                v = parent[v] = parent[parent[v]];
            return v;
        }

        for (var i = 0; i + 2 < _corners.Length; i += 3)
        {
            if (Part.PartNames[Part.TriangleParts[i / 3]].Name != name)
                continue;

            var (a, b, c) = (_corners[i], _corners[i + 1], _corners[i + 2]);
            (used[a], used[b], used[c]) = (true, true, true);
            parent[Root(a)] = Root(b);
            parent[Root(b)] = Root(c);
        }

        // As the maker placed them, so what was moved apart or together stays the same object.
        var cells = new Dictionary<(int X, int Y, int Z), int>();
        for (var v = 0; v < used.Length; v++)
        {
            if (!used[v])
                continue;

            var at = Part.Positions[v] / ObjectGap;
            var cell = ((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y), (int)MathF.Floor(at.Z));
            if (!cells.TryAdd(cell, v))
                parent[Root(v)] = Root(cells[cell]);
        }

        foreach (var (cell, v) in cells)
        {
            for (var x = -1; x <= 1; x++)
            for (var y = -1; y <= 1; y++)
            for (var z = -1; z <= 1; z++)
            {
                if (cells.TryGetValue((cell.X + x, cell.Y + y, cell.Z + z), out var other))
                    parent[Root(v)] = Root(other);
            }
        }

        var groups = Enumerable.Range(0, used.Length).Where(v => used[v]).GroupBy(Root)
            .Select(g => (Places: g.ToList(), Middle: g.Aggregate(Vector3.Zero, (sum, v) => sum + Part.Positions[v]) / g.Count())).OrderByDescending(g => g.Places.Count).ToList();
        var of = new int[used.Length];
        Array.Fill(of, -1);
        if (groups.Count == 0)
            return ([], of);

        // Crumbs, such as one loose hair, go with the closest real object.
        var real = groups.Where(g => g.Places.Count * 12 >= groups[0].Places.Count).OrderByDescending(g => g.Middle.X).ToList();
        foreach (var group in groups)
        {
            var into = real.FindIndex(r => r.Places == group.Places);
            if (into < 0)
                into = Enumerable.Range(0, real.Count).MinBy(r => Vector3.DistanceSquared(real[r].Middle, group.Middle));
            foreach (var v in group.Places)
                of[v] = into;
        }

        // Left and right are those of the character.
        var sides = real.Count == 2 && real[0].Middle.X > 0.002f && real[1].Middle.X < -0.002f;
        return (sides ? ["Left", "Right"] : Enumerable.Range(1, real.Count).Select(n => $"{n}").ToArray(), of);
    }

    /// <summary>The part closest to a place in the view, and which of its <see cref="ObjectsOf"/>.</summary>
    public (int Part, int Object, float Distance) PartAt(Vector3 seen)
    {
        _ = Shown;
        var (found, corner, best) = (-1, -1, float.MaxValue);
        var off = Part.PartNames.Select(p => IsOff(p.Id) || ModTurnsOff(p.Attributes)).ToArray();
        for (var t = 0; t < Part.TriangleParts.Length; t++)
        {
            if (off[Part.TriangleParts[t]])
                continue;

            var (a, b, c) = (Places[_corners[t * 3]], Places[_corners[t * 3 + 1]], Places[_corners[t * 3 + 2]]);
            var share = Triangle.ClosestShare(seen, a, b, c);
            var distance = Vector3.Distance(seen, a * share.X + b * share.Y + c * share.Z);
            if (distance < best)
                (found, corner, best) = (Part.TriangleParts[t], _corners[t * 3], distance);
        }

        return (found, found < 0 ? -1 : ObjectsOf(found).Of[corner], best);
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
