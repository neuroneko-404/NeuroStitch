using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace NeuroStitch.Features.Sculpt;

/// <summary>The brushes. The numbers can be saved, so add new ones at the end.</summary>
public enum SculptTool
{
    PullOut,
    PushIn,
    Grab,
    Smooth,
    Relax,
    Restore,
    Bridge,
    Move,
    Rotate,
    Scale,
    Pinch,
    Flatten,
    Protect,
    Puff,
    Crease,
    Shrinkwrap
}

/// <summary>
/// The skin models joined into one surface that can be shaped with brushes. The models themselves are never changed:
/// only an offset is kept for every spot.
/// </summary>
public sealed class SculptMesh
{
    private const float JoinDistance = 0.0002f;
    private const int MaxUndo = 60;
    private const int SettleRounds = 4;

    private readonly int[] _triangles;
    private readonly int[] _neighborStart;
    private readonly int[] _neighbors;
    private readonly bool[] _border;
    private readonly Vector3[] _baseNormals;
    private readonly bool[] _onSkin;
    private readonly Vector3[] _normals;
    private readonly Vector3[] _current;
    private readonly Vector3[] _offsets;
    private readonly Vector3[] _before;
    private readonly float[] _weights;
    private readonly float[] _mirrorWeights;
    private readonly Vector3[] _scratch;

    // Of a step that only protected skin, X says how much.
    private readonly List<(int[] Index, Vector3[] Old, Vector3[] New, bool Protects)> _undo = new();
    private readonly List<(int[] Index, Vector3[] Old, Vector3[] New, bool Protects)> _redo = new();

    // How much of every spot is kept safe from brushes, from 0 to 1. Only for while sculpting: it is not saved.
    private readonly float[] _safe;
    private float[]? _safeBefore;
    private bool _stroke;

    /// <summary>Where every spot is on the untouched models.</summary>
    public readonly Vector3[] Base;
    public readonly SculptGroup[] Groups;
    public readonly IReadOnlyList<(SculptGroup Group, int[] Indices)> Parts;

    /// <summary>The separate pieces of the head and tail, such as horns and ears: what they are called and their triangles.</summary>
    public readonly IReadOnlyList<(SculptGroup Group, string Name, int[] Indices)> Pieces;

    /// <summary>Spots that can not be seen now, so the brushes leave them alone.</summary>
    private readonly bool[] _hidden;

    /// <summary>The models that were used, and which spot each of their own points became.</summary>
    public readonly IReadOnlyList<ViewerModelPart> Models;
    public readonly IReadOnlyList<int[]> Joined;

    /// <summary>Joins the models into one surface. Points in the same place become one spot, or a brush would tear the skin where the texture is cut.</summary>
    public SculptMesh(IEnumerable<ViewerModelPart> source)
    {
        var models = source.ToList();
        var loose = LooseSpots(models);
        var looseCells = new Dictionary<(int, int, int), List<int>>();
        var positions = new List<Vector3>();
        var groups = new List<SculptGroup>();
        var skinCells = new Dictionary<(int, int, int), List<int>>();
        var parts = new List<(SculptGroup, int[])>();
        var pieces = new Dictionary<(SculptGroup, string), List<int>>();
        var maps = new List<int[]>();
        var exact = new Dictionary<(bool Loose, Vector3 Place), int>();
        var used = new List<ViewerModelPart>();

        // Models repeat a spot where the texture is cut, and where one body part meets the next. Join those, or the skin would tear open.
        int Join(Vector3 place, SculptGroup group, Dictionary<(int, int, int), List<int>> cells)
        {
            var cell = ((int)MathF.Floor(place.X / JoinDistance), (int)MathF.Floor(place.Y / JoinDistance), (int)MathF.Floor(place.Z / JoinDistance));
            var (closest, best) = (-1, JoinDistance * JoinDistance);
            for (var x = -1; x <= 1; x++)
            for (var y = -1; y <= 1; y++)
            for (var z = -1; z <= 1; z++)
            {
                if (!cells.TryGetValue((cell.Item1 + x, cell.Item2 + y, cell.Item3 + z), out var there))
                    continue;

                foreach (var other in there)
                {
                    var distance = Vector3.DistanceSquared(positions[other], place);
                    if (distance > best || distance == best && closest >= 0)
                        continue;

                    (closest, best) = (other, distance);
                }
            }

            if (closest >= 0)
            {
                groups[closest] |= group;
                return closest;
            }

            if (!cells.TryGetValue(cell, out var list))
                cells[cell] = list = new List<int>(1);
            list.Add(positions.Count);
            positions.Add(place);
            groups.Add(group);
            return positions.Count - 1;
        }

        foreach (var model in models)
        {
            var group = GroupOf(model.Group);
            if (group == SculptGroup.None)
                continue;

            var joined = new int[model.Positions.Length];
            for (var v = 0; v < joined.Length; v++)
            {
                var cells = loose.Contains((model, v)) ? looseCells : skinCells;
                // The very same place is always the same spot, also if another spot came closer to it meanwhile.
                if (exact.TryGetValue((cells == looseCells, model.Positions[v]), out joined[v]))
                    groups[joined[v]] |= group;
                else
                    exact[(cells == looseCells, model.Positions[v])] = joined[v] = Join(model.Positions[v], group, cells);
            }

            maps.Add(joined);
            used.Add(model);

            var indices = new List<int>(model.Indices.Length);
            for (var i = 0; i + 2 < model.Indices.Length; i += 3)
            {
                var (a, b, c) = (joined[model.Indices[i]], joined[model.Indices[i + 1]], joined[model.Indices[i + 2]]);
                if (a == b || b == c || a == c)
                    continue;

                indices.AddRange([a, b, c]);
                if (group == SculptGroup.Body || i / 3 >= model.TriangleParts.Length)
                    continue;

                var piece = (group, model.PartNames[model.TriangleParts[i / 3]].Name);
                if (!pieces.TryGetValue(piece, out var list))
                    pieces[piece] = list = new List<int>();
                list.AddRange([a, b, c]);
            }

            parts.Add((group, indices.ToArray()));
        }

        Base = positions.ToArray();
        Groups = groups.ToArray();
        Parts = parts;
        Pieces = pieces.Select(p => (p.Key.Item1, p.Key.Item2, p.Value.ToArray())).ToList();
        _hidden = new bool[Base.Length];
        Models = used;
        Joined = maps;
        _triangles = parts.SelectMany(p => p.Item2).ToArray();
        _onSkin = new bool[Base.Length];
        foreach (var (model, joined) in used.Zip(maps))
        {
            for (var v = 0; v < joined.Length && model.IsSkin.Length == joined.Length; v++)
                _onSkin[joined[v]] |= model.IsSkin[v];
        }

        var count = Base.Length;
        _offsets = new Vector3[count];
        _before = new Vector3[count];
        _scratch = new Vector3[count];
        _safe = new float[count];
        _weights = new float[count];
        _mirrorWeights = new float[count];
        _current = (Vector3[])Base.Clone();
        _normals = new Vector3[count];
        _border = new bool[count];
        (_neighborStart, _neighbors) = FindNeighbors(count);
        UpdateNormals();
        _baseNormals = (Vector3[])_normals.Clone();
    }

    /// <summary>Spots no tool may move, such as the skin that clothes bring along. Null if all may move.</summary>
    public bool[]? Locked { get; set; }

    private bool IsLocked(int spot)
        => Locked is { } locked && locked[spot];

    public IReadOnlyList<Vector3> Current
        => _current;

    /// <summary>The way every spot faced before anything was moved.</summary>
    public IReadOnlyList<Vector3> BaseNormals
        => _baseNormals;

    public IReadOnlyList<Vector3> Normals
        => _normals;

    public IReadOnlyList<Vector3> Offsets
        => _offsets;

    /// <summary>How much of every spot is kept safe from brushes, from 0 to 1.</summary>
    public IReadOnlyList<float> Safe
        => _safe;

    public bool AnySafe
        => Array.Exists(_safe, s => s > 0f);

    /// <summary>From 0, a brush that fades out softly, to 1, one that works almost as much at its edge as in its middle.</summary>
    public float Hardness { get; set; }

    public bool CanUndo
        => _undo.Count > 0 && !_stroke;

    public bool CanRedo
        => _redo.Count > 0 && !_stroke;

    public bool IsChanged
    {
        get
        {
            if (_changedAt.Version != Version)
                _changedAt = (Version, _offsets.Any(o => o != Vector3.Zero));
            return _changedAt.Changed;
        }
    }

    private (int Version, bool Changed) _changedAt = (-1, false);

    /// <summary>Copies how the skin is now, to draw it in the background while brushes go on.</summary>
    public void CopyTo(Vector3[] places, Vector3[] normals, Vector3[]? offsets = null)
    {
        _current.CopyTo(places, 0);
        _normals.CopyTo(normals, 0);
        if (offsets != null)
            _offsets.CopyTo(offsets, 0);
    }

    /// <summary>Finds what the first brush needs, so the first stroke does not wait for it.</summary>
    public void Prepare()
        => FindAround();

    /// <summary>Goes up with every change, so the picture is only drawn again when needed.</summary>
    public int Version { get; private set; }

    /// <summary>
    /// Small things lying on the skin, such as stickers and jewelry, that happen to share a few spots with it. Joined together, moving the thing
    /// would pull a spike out of the skin. Clothes that meet the skin along an edge do stay joined, or a gap would open there.
    /// </summary>
    private static HashSet<(ViewerModelPart Model, int Vertex)> LooseSpots(List<ViewerModelPart> models)
    {
        const float largest = 0.045f;
        var loose = new HashSet<(ViewerModelPart, int)>();
        static (int, int, int) Key(Vector3 p)
            => ((int)MathF.Round(p.X / JoinDistance), (int)MathF.Round(p.Y / JoinDistance), (int)MathF.Round(p.Z / JoinDistance));

        var skin = new HashSet<(int, int, int)>();
        var cloth = new Dictionary<(int, int, int), int>();
        var spots = new List<((int, int, int) Key, Vector3 Place, List<(ViewerModelPart, int)> Vertices)>();
        var parent = new List<int>();
        int Root(int i)
        {
            while (parent[i] != i)
                i = parent[i] = parent[parent[i]];
            return i;
        }

        foreach (var model in models)
        {
            if (model.IsSkin.Length != model.Positions.Length || GroupOf(model.Group) == SculptGroup.None)
                continue;

            var own = new int[model.Positions.Length];
            for (var v = 0; v < own.Length; v++)
            {
                var key = Key(model.Positions[v]);
                own[v] = -1;
                if (model.IsSkin[v])
                {
                    skin.Add(key);
                    continue;
                }

                if (!cloth.TryGetValue(key, out own[v]))
                {
                    cloth[key] = own[v] = spots.Count;
                    parent.Add(spots.Count);
                    spots.Add((key, model.Positions[v], []));
                }

                spots[own[v]].Vertices.Add((model, v));
            }

            for (var i = 0; i + 2 < model.Indices.Length; i += 3)
            {
                var (a, b, c) = (own[model.Indices[i]], own[model.Indices[i + 1]], own[model.Indices[i + 2]]);
                if (a < 0 || b < 0 || c < 0)
                    continue;

                parent[Root(a)] = Root(b);
                parent[Root(b)] = Root(c);
            }
        }

        if (skin.Count == 0)
            return loose;

        foreach (var piece in Enumerable.Range(0, spots.Count).GroupBy(Root))
        {
            var shared = piece.Count(i => skin.Contains(spots[i].Key));
            if (shared == 0 || shared > Math.Max(2, piece.Count() / 10))
                continue;

            var low = piece.Aggregate(new Vector3(float.MaxValue), (least, i) => Vector3.Min(least, spots[i].Place));
            var high = piece.Aggregate(new Vector3(float.MinValue), (most, i) => Vector3.Max(most, spots[i].Place));
            if (Vector3.Distance(low, high) < largest)
                loose.UnionWith(piece.SelectMany(i => spots[i].Vertices));
        }

        return loose;
    }

    /// <summary>Takes pieces out of reach of the brushes. A spot that something visible also uses stays.</summary>
    public void Hide(IReadOnlySet<(SculptGroup, string)> names)
    {
        Array.Clear(_hidden);
        foreach (var piece in Pieces.Where(p => names.Contains((p.Group, p.Name))))
        {
            foreach (var spot in piece.Indices)
                _hidden[spot] = true;
        }

        foreach (var piece in Pieces.Where(p => !names.Contains((p.Group, p.Name))))
        {
            foreach (var spot in piece.Indices)
                _hidden[spot] = false;
        }

        foreach (var (_, indices) in Parts.Where(p => p.Group == SculptGroup.Body))
        {
            foreach (var spot in indices)
                _hidden[spot] = false;
        }
    }

    public static SculptGroup GroupOf(string modelGroup)
        => modelGroup switch
        {
            "Body" => SculptGroup.Body,
            "Face" => SculptGroup.Face,
            "Ear" => SculptGroup.Ear,
            "Tail" => SculptGroup.Tail,
            "Hair" => SculptGroup.Hair,
            _ => SculptGroup.None
        };

    /// <summary>Finds which spots are next to each other, and the rims of the skin. All lists are in one array, with where each starts.</summary>
    private (int[] Start, int[] List) FindNeighbors(int count)
    {
        // An edge with a triangle on only one side is the rim of the skin, such as around the eyes.
        var edges = new Dictionary<(int, int), int>(_triangles.Length);
        for (var i = 0; i < _triangles.Length; i++)
        {
            var a = _triangles[i];
            var b = _triangles[i % 3 == 2 ? i - 2 : i + 1];
            var edge = a < b ? (a, b) : (b, a);
            edges[edge] = edges.GetValueOrDefault(edge) + 1;
        }

        var start = new int[count + 1];
        foreach (var ((a, b), uses) in edges)
        {
            start[a + 1]++;
            start[b + 1]++;
            if (uses == 1)
                _border[a] = _border[b] = true;
        }

        for (var i = 0; i < count; i++)
            start[i + 1] += start[i];

        var fill = (int[])start.Clone();
        var list = new int[start[count]];
        foreach (var (a, b) in edges.Keys)
        {
            list[fill[a]++] = b;
            list[fill[b]++] = a;
        }

        return (start, list);
    }

    public ReadOnlySpan<int> NeighborsOf(int spot)
        => _neighbors.AsSpan(_neighborStart[spot].._neighborStart[spot + 1]);

    /// <summary>Works out again which way every spot faces, after spots were moved.</summary>
    private void UpdateNormals()
    {
        Array.Clear(_normals);
        for (var i = 0; i + 2 < _triangles.Length; i += 3)
        {
            var (a, b, c) = (_triangles[i], _triangles[i + 1], _triangles[i + 2]);
            var normal = Vector3.Cross(_current[b] - _current[a], _current[c] - _current[a]);
            _normals[a] += normal;
            _normals[b] += normal;
            _normals[c] += normal;
        }

        for (var v = 0; v < _normals.Length; v++)
        {
            var length = _normals[v].Length();
            _normals[v] = length > 1e-12f ? _normals[v] / length : Vector3.Zero;
        }
    }

    private const int Block = 4096;

    /// <summary>Every spot, in blocks that are done at the same time.</summary>
    private static void ForAll(int count, Action<int> work)
    {
        // Handing out so little work costs more time than doing it.
        if (count < Block * 2)
        {
            for (var v = 0; v < count; v++)
                work(v);
            return;
        }

        Parallel.For(0, (count + Block - 1) / Block, block =>
        {
            for (var v = block * Block; v < Math.Min(count, (block + 1) * Block); v++)
                work(v);
        });
    }

    // The triangles at every spot, to only light those again that a brush touched. Made when the first brush is used.
    private int[]? _aroundStart;
    private int[] _around = [];
    private int[] _mark = [];
    private int _marks;
    private readonly List<int> _held = new();
    private readonly List<int> _lit = new();

    /// <summary>Finds the triangles around every spot. Only done once, when it is first needed.</summary>
    private void FindAround()
    {
        if (_aroundStart != null)
            return;

        var start = new int[Base.Length + 1];
        foreach (var corner in _triangles)
            start[corner + 1]++;
        for (var v = 0; v < Base.Length; v++)
            start[v + 1] += start[v];
        var fill = (int[])start.Clone();
        _around = new int[_triangles.Length];
        for (var i = 0; i < _triangles.Length; i++)
            _around[fill[_triangles[i]]++] = i / 3 * 3;
        (_aroundStart, _mark) = (start, new int[Base.Length]);
    }

    /// <summary>The spots the brush works on now.</summary>
    private void FindHeld()
    {
        _held.Clear();
        for (var v = 0; v < _weights.Length; v++)
        {
            if (_weights[v] > 0f || _mirrorWeights[v] > 0f)
                _held.Add(v);
        }
    }

    /// <summary>The same as <see cref="Changed"/>, when only these spots moved. A body with hair has a hundred thousand others.</summary>
    private void ChangedAt(List<int> spots)
    {
        // With a very big brush it is quicker to do all of them.
        if (spots.Count > Base.Length / 8)
        {
            Changed();
            return;
        }

        FindAround();

        _marks++;
        _lit.Clear();
        foreach (var v in spots)
        {
            _current[v] = Base[v] + _offsets[v];
            for (var t = _aroundStart![v]; t < _aroundStart[v + 1]; t++)
            {
                for (var corner = 0; corner < 3; corner++)
                {
                    var other = _triangles[_around[t] + corner];
                    if (_mark[other] == _marks)
                        continue;

                    _mark[other] = _marks;
                    _lit.Add(other);
                }
            }
        }
        var around = _aroundStart!;
        ForAll(_lit.Count, i =>
        {
            var v = _lit[i];
            var normal = Vector3.Zero;
            for (var t = around[v]; t < around[v + 1]; t++)
            {
                var (a, b, c) = (_current[_triangles[_around[t]]], _current[_triangles[_around[t] + 1]], _current[_triangles[_around[t] + 2]]);
                normal += Vector3.Cross(b - a, c - a);
            }

            var length = normal.Length();
            _normals[v] = length > 1e-12f ? normal / length : Vector3.Zero;
        });
        Version++;
    }

    /// <summary>Whether the brush now tries to move skin further than the limit allows.</summary>
    public bool AtLimit { get; private set; }

    private void Changed()
    {
        for (var v = 0; v < _current.Length; v++)
            _current[v] = Base[v] + _offsets[v];
        UpdateNormals();
        Version++;
    }

    /// <summary>The way the skin around a place faces, of the side turned towards the viewer.</summary>
    public Vector3 FacingAt(Vector3 place, Vector3 toViewer)
        => FacingAt(place, toViewer, _current, _normals);

    /// <param name="places">From <see cref="CopyTo"/>.</param>
    public static Vector3 FacingAt(Vector3 place, Vector3 toViewer, Vector3[] places, Vector3[] normals)
    {
        var spot = SpotAt(place, toViewer, places, normals);
        return spot < 0 ? toViewer : normals[spot];
    }

    /// <summary>How strongly a brush works on every spot, from 0 to 1.</summary>
    /// <param name="facing">If given, only skin that faces roughly this way is touched, so the brush does not reach through an arm.</param>
    public void Weigh(float[] weights, Vector3 center, float radius, Vector3? facing, SculptGroup groups, bool alsoSafe = false)
        => Weigh(weights, center, radius, facing, groups, _current, _normals, alsoSafe);

    /// <param name="places">From <see cref="CopyTo"/>.</param>
    public void Weigh(float[] weights, Vector3 center, float radius, Vector3? facing, SculptGroup groups, Vector3[] places, Vector3[] normals, bool alsoSafe = false)
    {
        var full = Math.Clamp(Hardness, 0f, 1f) * 0.9f;
        var square = radius * radius;
        for (var v = 0; v < weights.Length; v++)
        {
            weights[v] = 0f;
            var distance = Vector3.DistanceSquared(places[v], center);
            if (distance >= square || _hidden[v] || IsLocked(v) || (Groups[v] & groups) == 0)
                continue;

            float weight;
            if (full <= 0f)
            {
                weight = 1f - distance / square;
            }
            else
            {
                // The middle works fully, and only the ring around it fades out.
                var ring = Math.Max(0f, (MathF.Sqrt(distance) / radius - full) / (1f - full));
                weight = 1f - ring * ring;
            }

            weight *= weight;
            if (!alsoSafe)
                weight *= 1f - _safe[v];
            if (facing is { } front)
                weight *= Math.Clamp((Vector3.Dot(normals[v], front) + 0.2f) / 0.5f, 0f, 1f);
            weights[v] = weight;
        }
    }

    /// <summary>The closest spot on the side turned towards the viewer, or -1.</summary>
    public int SpotAt(Vector3 place, Vector3 toViewer)
        => SpotAt(place, toViewer, _current, _normals);

    /// <summary>The spot closest to a place that faces the viewer, or -1.</summary>
    private static int SpotAt(Vector3 place, Vector3 toViewer, Vector3[] places, Vector3[] normals)
    {
        var (spot, best) = (-1, float.MaxValue);
        for (var v = 0; v < places.Length; v++)
        {
            var distance = Vector3.DistanceSquared(places[v], place);
            if (distance < best && Vector3.Dot(normals[v], toViewer) > 0f)
                (spot, best) = (v, distance);
        }

        return spot;
    }

    private static Vector3 Flip(Vector3 v)
        => v with { X = -v.X };

    public void BeginStroke()
    {
        Array.Copy(_offsets, _before, _offsets.Length);
        _stroke = true;
    }

    /// <summary>Starts painting which skin is kept safe.</summary>
    public void BeginProtect()
    {
        _safeBefore = (float[])_safe.Clone();
        _stroke = true;
    }

    /// <param name="amount">A share from 0 to 1, or below 0 to let the skin go again.</param>
    public void Protect(Vector3 center, Vector3 facing, float radius, float amount, bool mirror, SculptGroup groups)
    {
        if (_safeBefore == null)
            return;

        Weigh(_weights, center, radius, facing, groups, true);
        if (mirror)
            Weigh(_mirrorWeights, Flip(center), radius, Flip(facing), groups, true);
        else
            Array.Clear(_mirrorWeights);
        for (var v = 0; v < _safe.Length; v++)
        {
            var weight = MathF.Max(_weights[v], _mirrorWeights[v]) * Math.Clamp(MathF.Abs(amount), 0f, 1f);
            if (weight <= 0f)
                continue;

            // Almost is not enough: skin that is protected may not move at all.
            var now = amount > 0f ? _safe[v] + (1f - _safe[v]) * weight : _safe[v] * (1f - weight);
            _safe[v] = now > 0.97f ? 1f : now < 0.03f && amount < 0f ? 0f : now;
        }

        Version++;
    }

    /// <summary>Lets all skin go again.</summary>
    public void ProtectNothing()
        => ChangeSafe(_ => 0f);

    /// <summary>Protects what was not, and the other way around.</summary>
    public void SwapProtected()
        => ChangeSafe(s => 1f - s);

    private void ChangeSafe(Func<float, float> change)
    {
        if (_stroke)
            return;

        BeginProtect();
        for (var v = 0; v < _safe.Length; v++)
            _safe[v] = change(_safe[v]);
        Version++;
        EndStroke();
    }

    /// <summary>Marks what the Grab tool holds. Call after <see cref="BeginStroke"/>.</summary>
    public void BeginGrab(Vector3 center, float radius, bool mirror, SculptGroup groups)
    {
        Weigh(_weights, center, radius, null, groups);
        if (mirror)
            Weigh(_mirrorWeights, Flip(center), radius, null, groups);
        else
            Array.Clear(_mirrorWeights);
        FindHeld();
    }

    /// <summary>Holds more or less skin while it is being dragged.</summary>
    /// <param name="center">Where the skin was taken hold of, before it moved.</param>
    public void ResizeGrab(Vector3 center, float radius, bool mirror, SculptGroup groups, Vector3 move, float limit)
    {
        if (!_stroke)
            return;

        foreach (var v in _held)
            _offsets[v] = _before[v];
        ChangedAt(_held);
        BeginGrab(center, radius, mirror, groups);
        Grab(move, limit);
    }

    /// <param name="move">The whole way moved since the stroke began.</param>
    public void Grab(Vector3 move, float limit)
    {
        var mirrored = Flip(move);
        AtLimit = false;
        foreach (var v in _held)
        {
            var (one, two) = (_weights[v], _mirrorWeights[v]);

            // Where both sides hold the same skin, they share it.
            var step = (move * one + mirrored * two) * (MathF.Max(one, two) / (one + two));
            _offsets[v] = Limit(_before[v], _before[v] + step, limit);
            AtLimit |= Stopped(_offsets[v], _before[v] + step);
        }

        ChangedAt(_held);
    }

    private Vector3 _pivot;

    /// <summary>Marks what Move, Rotate and Scale work on. Call after <see cref="BeginStroke"/>.</summary>
    public void BeginTransform(Vector3 center, float radius, bool mirror, SculptGroup groups)
    {
        BeginGrab(center, radius, mirror, groups);

        // Turn and grow around the middle of what is held: inside an arm if the brush goes all around it, not at its surface.
        var (sum, total) = (Vector3.Zero, 0f);
        for (var v = 0; v < _weights.Length; v++)
        {
            sum += _current[v] * _weights[v];
            total += _weights[v];
        }

        _pivot = total > 0f ? sum / total : center;
    }

    /// <summary>Marks a whole part for Move, Rotate and Scale, such as a bow. All of it moves the same way. Call after <see cref="BeginStroke"/>.</summary>
    public void BeginPart(bool[] spots)
    {
        Array.Clear(_mirrorWeights);
        var (low, high) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        for (var v = 0; v < _weights.Length; v++)
        {
            _weights[v] = spots[v] && !IsLocked(v) ? 1f - _safe[v] : 0f;
            if (spots[v])
                (low, high) = (Vector3.Min(low, _current[v]), Vector3.Max(high, _current[v]));
        }

        FindHeld();
        _pivot = _held.Count > 0 ? RootOfTail(spots) ?? (low + high) * 0.5f : Vector3.Zero;
    }

    /// <summary>For every place on which side its strand is: 1 for the left of the character, -1 for the right, 0 for things in the middle, such as a band over the head.</summary>
    internal static int[] SidesOf(int[] triangles, Vector3[] places)
    {
        var (parent, used) = (Enumerable.Range(0, places.Length).ToArray(), new bool[places.Length]);
        int Root(int v)
        {
            while (parent[v] != v)
                v = parent[v] = parent[parent[v]];
            return v;
        }

        for (var i = 0; i + 2 < triangles.Length; i += 3)
        {
            var (a, b, c) = (triangles[i], triangles[i + 1], triangles[i + 2]);
            (used[a], used[b], used[c]) = (true, true, true);
            parent[Root(a)] = Root(b);
            parent[Root(b)] = Root(c);
        }

        var sides = new int[places.Length];
        foreach (var strand in Enumerable.Range(0, places.Length).Where(v => used[v]).GroupBy(Root))
        {
            // Hair of an ear may reach a bit over the middle, but something as far on both sides belongs to neither.
            var (low, high) = (strand.Min(v => places[v].X), strand.Max(v => places[v].X));
            var side = high <= 0f ? -1 : low >= 0f ? 1 : -low < high * 0.35f ? 1 : high < -low * 0.35f ? -1 : 0;
            foreach (var v in strand)
                sides[v] = side;
        }

        return sides;
    }

    private float[]? _alongTail;

    /// <summary>Where a tail is attached, so it turns and grows from there and does not come off the body. Null if this is not a whole tail.</summary>
    private Vector3? RootOfTail(bool[] spots)
    {
        if (_alongTail == null)
        {
            _alongTail = new float[Base.Length];
            Array.Fill(_alongTail, float.NaN);
            foreach (var (model, joined) in Models.Zip(Joined))
            {
                if (!model.BoneNames.Any(b => b.StartsWith("n_sippo", StringComparison.Ordinal)) || model.InfluenceStart.Length <= joined.Length)
                    continue;

                for (var v = 0; v < joined.Length; v++)
                {
                    var along = ModelMeshLoader.AlongTail(Enumerable.Range(model.InfluenceStart[v], model.InfluenceStart[v + 1] - model.InfluenceStart[v])
                        .Select(i => (model.BoneNames[model.InfluenceBones[i]], model.InfluenceWeights[i])));
                    if (float.IsFinite(along))
                        _alongTail[joined[v]] = along;
                }
            }
        }

        var tail = Enumerable.Range(0, spots.Length).Where(v => spots[v] && float.IsFinite(_alongTail[v])).OrderBy(v => _alongTail[v]).ToList();
        if (tail.Count < 20 || _alongTail[tail[^1]] - _alongTail[tail[0]] < 2.5f)
            return null;

        var root = tail.Take(Math.Max(6, tail.Count / 50)).ToList();
        return root.Aggregate(Vector3.Zero, (sum, v) => sum + _current[v]) / root.Count;
    }

    /// <summary>Everything is counted from the start of the stroke.</summary>
    /// <param name="turn">The axis, as long as the angle in radians.</param>
    public void Transform(Vector3 move, Vector3 turn, Vector3 scale, float limit)
    {
        var angle = turn.Length();
        var axis = angle > 1e-6f ? turn / angle : Vector3.UnitY;

        // Skin that is held less turns less far. Going there in a straight line instead would make it shrink.
        Vector3 Step(Vector3 place, float weight)
        {
            var arm = place - _pivot;
            var grown = arm * new Vector3(MathF.Pow(scale.X, weight), MathF.Pow(scale.Y, weight), MathF.Pow(scale.Z, weight));
            return Vector3.Transform(grown, Quaternion.CreateFromAxisAngle(axis, angle * weight)) - arm + move * weight;
        }

        AtLimit = false;
        foreach (var v in _held)
        {
            var (one, two) = (_weights[v], _mirrorWeights[v]);

            // Where both sides hold the same skin, they share it.
            var place = Base[v] + _before[v];
            var step = Vector3.Zero;
            if (one > 0f)
                step += Step(place, one) * one;
            if (two > 0f)
                step += Flip(Step(Flip(place), two)) * two;
            _offsets[v] = Limit(_before[v], _before[v] + step / (one + two), limit);
            AtLimit |= Stopped(_offsets[v], _before[v] + step / (one + two));
        }

        ChangedAt(_held);
    }

    /// <summary>Moves skin towards the middle of its neighbors a few times over: Relax along the skin, Bridge only outwards.</summary>
    private void Settle(SculptTool tool, Vector3 front, Vector3 mirrorFront, float amount, float limit)
    {
        var held = _held.Where(v => !_border[v] && _neighborStart[v] < _neighborStart[v + 1]).ToList();

        var next = new Vector3[held.Count];
        for (var round = 0; round < SettleRounds; round++)
        {
            for (var i = 0; i < next.Length; i++)
            {
                var v = held[i];
                var (start, end) = (_neighborStart[v], _neighborStart[v + 1]);
                var sum = Vector3.Zero;

                // Relax compares how far the spots were moved and not where they are. That undoes stretching by the sculpt,
                // but leaves the mod's own layout alone, or tattoos and other textures would slide over the skin.
                var from = tool == SculptTool.Relax ? _offsets : _current;
                for (var n = start; n < end; n++)
                    sum += from[_neighbors[n]];
                var step = sum / (end - start) - from[v];
                var outwards = Vector3.Dot(step, _normals[v]);
                if (tool == SculptTool.Relax)
                {
                    step -= _normals[v] * outwards;
                }
                else
                {
                    // Only dips have their neighbors above them. Lifting them partly along the whole patch keeps the walls of a fold from closing in.
                    var way = _normals[v] + front * _weights[v] + mirrorFront * _mirrorWeights[v];
                    step = outwards > 0f && way.LengthSquared() > 1e-8f ? Vector3.Normalize(way) * outwards : Vector3.Zero;
                }

                next[i] = Limit(_offsets[v], _offsets[v] + step * (MathF.Max(_weights[v], _mirrorWeights[v]) * Math.Clamp(amount, 0f, 1f)), limit);
            }

            for (var i = 0; i < next.Length; i++)
            {
                _offsets[held[i]] = next[i];
                _current[held[i]] = Base[held[i]] + next[i];
            }
        }

        ChangedAt(held);
    }

    /// <summary>For Shrinkwrap on clothes: where a spot should lie, just above the skin of the body. Null where there is no skin close by.</summary>
    public Func<Vector3, Vector3?>? WrapTarget { get; set; }

    /// <summary>Shrinkwrap for the whole piece at once. Can be undone like a stroke.</summary>
    public bool WrapAll(Func<Vector3, Vector3?> target, float limit)
    {
        BeginStroke();
        for (var v = 0; v < _offsets.Length; v++)
        {
            if (IsLocked(v) || target(_current[v]) is not { } goal)
                continue;

            _offsets[v] = Limit(_offsets[v], _offsets[v] + goal - _current[v], limit);
            _current[v] = Base[v] + _offsets[v];
        }

        Changed();
        return EndStroke();
    }

    /// <param name="amount">Distance for Pull out, Push in, Puff and Crease; for the others a share from 0 to 1. Below 0 does the opposite.</param>
    public void Dab(SculptTool tool, Vector3 center, Vector3 facing, float radius, float amount, float limit, bool mirror, SculptGroup groups)
    {
        Weigh(_weights, center, radius, facing, groups);
        if (mirror)
            Weigh(_mirrorWeights, Flip(center), radius, Flip(facing), groups);
        else
            Array.Clear(_mirrorWeights);
        FindHeld();
        var front = AverageNormal(_weights, facing);
        var mirrorFront = mirror ? AverageNormal(_mirrorWeights, Flip(facing)) : Vector3.Zero;
        AtLimit = false;
        if (tool is SculptTool.Relax or SculptTool.Bridge)
        {
            Settle(tool, front, mirrorFront, amount, limit);
            return;
        }

        // Flatten works towards one flat plane through the middle of what is under the brush.
        var (middle, mirrorMiddle) = tool == SculptTool.Flatten
            ? (AveragePlace(_weights, center), mirror ? AveragePlace(_mirrorWeights, Flip(center)) : default)
            : default;
        foreach (var v in _held)
        {
            var weight = MathF.Max(_weights[v], _mirrorWeights[v]);
            _scratch[v] = _offsets[v];
            switch (tool)
            {
                case SculptTool.PullOut or SculptTool.PushIn:
                {
                    // Partly along the whole patch and not only along each spot, so folds do not blow up like balloons.
                    var patch = front * _weights[v] + mirrorFront * _mirrorWeights[v];
                    var way = _normals[v] * 0.6f + (patch.LengthSquared() > 1e-12f ? Vector3.Normalize(patch) * 0.4f : Vector3.Zero);
                    if (way.LengthSquared() < 1e-8f)
                        break;

                    var step = Vector3.Normalize(way) * (amount * weight * (tool == SculptTool.PushIn ? -1f : 1f));
                    _scratch[v] = Limit(_offsets[v], _offsets[v] + step, limit);
                    AtLimit |= Stopped(_scratch[v], _offsets[v] + step);
                    break;
                }
                case SculptTool.Smooth:
                {
                    var (start, end) = (_neighborStart[v], _neighborStart[v + 1]);
                    if (_border[v] || start == end)
                        break;

                    var sum = Vector3.Zero;
                    for (var i = start; i < end; i++)
                        sum += _current[_neighbors[i]];
                    var step = sum / (end - start) - _current[v];
                    _scratch[v] = Limit(_offsets[v], _offsets[v] + step * (weight * Math.Clamp(amount, 0f, 1f)), limit);
                    break;
                }
                case SculptTool.Shrinkwrap:
                {
                    if (WrapTarget?.Invoke(_current[v]) is not { } goal)
                        break;

                    var step = (goal - _current[v]) * Math.Clamp(weight * amount, 0f, 1f);
                    _scratch[v] = Limit(_offsets[v], _offsets[v] + step, limit);
                    break;
                }
                case SculptTool.Puff:
                {
                    // Every spot goes its own way, so it gets round. The spots next to it count too, or small bumps would grow into spikes.
                    var way = _normals[v];
                    var (start, end) = (_neighborStart[v], _neighborStart[v + 1]);
                    for (var i = start; i < end; i++)
                        way += _normals[_neighbors[i]] / (end - start);
                    if (way.LengthSquared() < 1e-8f)
                        break;

                    var step = Vector3.Normalize(way) * (amount * weight);
                    _scratch[v] = Limit(_offsets[v], _offsets[v] + step, limit);
                    AtLimit |= Stopped(_scratch[v], _offsets[v] + step);
                    break;
                }
                case SculptTool.Crease:
                {
                    // Deep only in the middle of the brush, while the skin next to it is pulled towards the line.
                    var (one, two) = (_weights[v], _mirrorWeights[v]);
                    var deep = front * (one * one * one) + mirrorFront * (two * two * two);
                    var together = Along(center - _current[v], front) * one + (mirror ? Along(Flip(center) - _current[v], mirrorFront) * two : Vector3.Zero);
                    var share = Math.Min(MathF.Abs(amount) / MathF.Max(radius, 1e-4f) * 3f, 1f) * RoomToPinch(v);
                    var step = together * share - deep * amount;
                    if (one + two > 1f)
                        step /= one + two;
                    _scratch[v] = Limit(_offsets[v], _offsets[v] + step, limit);
                    AtLimit |= Stopped(_scratch[v], _offsets[v] + step);
                    break;
                }
                case SculptTool.Pinch:
                {
                    // Along the skin and not into it, so it gets a sharper line and not a hole.
                    var step = Along(center - _current[v], front) * _weights[v] + (mirror ? Along(Flip(center) - _current[v], mirrorFront) * _mirrorWeights[v] : Vector3.Zero);
                    // In the middle both sides pull at the same skin. Together they pull as hard as one.
                    if (mirror && _weights[v] + _mirrorWeights[v] > 1f)
                        step /= _weights[v] + _mirrorWeights[v];
                    step *= amount > 0f ? Math.Min(amount, 1f) * RoomToPinch(v) : Math.Max(amount, -1f);
                    _scratch[v] = Limit(_offsets[v], _offsets[v] + step, limit);
                    AtLimit |= Stopped(_scratch[v], _offsets[v] + step);
                    break;
                }
                case SculptTool.Flatten:
                {
                    // Skin that turns away at the side of the brush comes along less, or it would be pressed together.
                    var step = front * (Vector3.Dot(middle - _current[v], front) * _weights[v] * Facing(v, front));
                    if (mirror)
                        step += mirrorFront * (Vector3.Dot(mirrorMiddle - _current[v], mirrorFront) * _mirrorWeights[v] * Facing(v, mirrorFront));
                    // Where both sides of the mirror meet, they share the way.
                    if (_weights[v] + _mirrorWeights[v] > 1f)
                        step /= _weights[v] + _mirrorWeights[v];
                    step *= Math.Clamp(amount, 0f, 1f);
                    _scratch[v] = Limit(_offsets[v], _offsets[v] + step, limit);
                    AtLimit |= Stopped(_scratch[v], _offsets[v] + step);
                    break;
                }
                case SculptTool.Restore:
                {
                    var left = _offsets[v] * (1f - weight * Math.Clamp(amount, 0f, 1f));
                    _scratch[v] = left.LengthSquared() < 1e-10f ? Vector3.Zero : left;
                    break;
                }
            }
        }

        if (tool is SculptTool.Pinch or SculptTool.Flatten or SculptTool.PullOut or SculptTool.PushIn or SculptTool.Puff or SculptTool.Crease)
            KeepFromFolding();
        foreach (var v in _held)
            _offsets[v] = _scratch[v];
        ChangedAt(_held);
    }

    /// <summary>Spots whose skin would fold over, or be pressed to almost nothing, stay where they are.</summary>
    private void KeepFromFolding()
    {
        FindAround();
        var around = _aroundStart!;
        // Every spot that stays can make the skin next to it fold, so look again a few times.
        for (var round = 0; round < 4; round++)
        {
            var again = false;
            foreach (var v in _held)
            {
                if (_scratch[v] == _offsets[v])
                    continue;

                for (var i = around[v]; i < around[v + 1]; i++)
                {
                    var (a, b, c) = (_triangles[_around[i]], _triangles[_around[i] + 1], _triangles[_around[i] + 2]);
                    var now = Vector3.Cross(_current[b] - _current[a], _current[c] - _current[a]);
                    var (na, nb, nc) = (Base[a] + Wanted(a), Base[b] + Wanted(b), Base[c] + Wanted(c));
                    var next = Vector3.Cross(nb - na, nc - na);
                    var first = Vector3.Cross(Base[b] - Base[a], Base[c] - Base[a]);
                    var made = first.Length();
                    // Many small turns make a fold too, so it is also held against the body as it was made.
                    float Turned(Vector3 way)
                        => way.Length() * made is var size and > 1e-20f ? Vector3.Dot(way, first) / size : 1f;
                    var turned = Turned(next);
                    var folds = turned < 0.3f && turned < Turned(now);
                    if (!folds && Vector3.Dot(now, next) > 0.5f * now.Length() * next.Length() && (next.Length() > 0.12f * made || next.Length() >= now.Length()))
                        continue;

                    _scratch[v] = _offsets[v];
                    again = true;
                    break;
                }
            }

            if (!again)
                return;
        }
    }

    // Spots outside of the brush do not move.
    private Vector3 Wanted(int v)
        => MathF.Max(_weights[v], _mirrorWeights[v]) > 0f ? _scratch[v] : _offsets[v];

    private static Vector3 Along(Vector3 way, Vector3 normal)
        => way - normal * Vector3.Dot(way, normal);

    private float Facing(int v, Vector3 front)
        => Math.Clamp((Vector3.Dot(_normals[v], front) - 0.2f) / 0.5f, 0f, 1f);

    /// <summary>From 1 to 0: skin that was already pushed together a lot does not go any further, or it would fold.</summary>
    private float RoomToPinch(int v)
    {
        var (now, made) = (0f, 0f);
        for (var i = _neighborStart[v]; i < _neighborStart[v + 1]; i++)
        {
            now += Vector3.Distance(_current[v], _current[_neighbors[i]]);
            made += Vector3.Distance(Base[v], Base[_neighbors[i]]);
        }

        return made <= 0f ? 0f : Math.Clamp((now / made - 0.5f) / 0.3f, 0f, 1f);
    }

    private Vector3 AveragePlace(float[] weights, Vector3 fallback)
    {
        var (sum, total) = (Vector3.Zero, 0f);
        foreach (var v in _held)
        {
            sum += _current[v] * weights[v];
            total += weights[v];
        }

        return total > 1e-6f ? sum / total : fallback;
    }

    private Vector3 AverageNormal(float[] weights, Vector3 fallback)
    {
        var sum = Vector3.Zero;
        foreach (var v in _held)
        {
            if (weights[v] > 0f)
                sum += _normals[v] * weights[v];
        }

        return sum.LengthSquared() > 1e-12f ? Vector3.Normalize(sum) : fallback;
    }

    private static bool Stopped(Vector3 now, Vector3 wanted)
        => Vector3.DistanceSquared(now, wanted) > 1e-12f;

    // Skin that is already past the limit stays where it is, but does not go any further.
    private static Vector3 Limit(Vector3 old, Vector3 wanted, float limit)
    {
        var allowed = MathF.Max(limit, old.Length());
        var length = wanted.Length();
        return length > allowed ? wanted * (allowed / length) : wanted;
    }

    /// <returns>Whether anything changed.</returns>
    public bool EndStroke()
    {
        if (!_stroke)
            return false;

        _stroke = false;
        if (_safeBefore is { } before)
        {
            _safeBefore = null;
            var changed = Enumerable.Range(0, _safe.Length).Where(v => _safe[v] != before[v]).ToArray();
            if (changed.Length > 0)
                Remember((changed, changed.Select(v => new Vector3(before[v], 0f, 0f)).ToArray(), changed.Select(v => new Vector3(_safe[v], 0f, 0f)).ToArray(), true));
            // The shape is still the same.
            return false;
        }

        var moved = Enumerable.Range(0, _offsets.Length).Where(v => _offsets[v] != _before[v]).ToArray();
        if (moved.Length == 0)
            return false;

        Remember((moved, moved.Select(v => _before[v]).ToArray(), moved.Select(v => _offsets[v]).ToArray(), false));
        return true;
    }

    private void Remember((int[], Vector3[], Vector3[], bool) step)
    {
        _undo.Add(step);
        if (_undo.Count > MaxUndo)
            _undo.RemoveAt(0);
        _redo.Clear();
    }

    /// <summary>Puts back values, for undo and redo.</summary>
    private void Put(int[] index, Vector3[] values, bool protects)
    {
        for (var i = 0; i < index.Length; i++)
        {
            if (protects)
                _safe[index[i]] = values[i].X;
            else
                _offsets[index[i]] = values[i];
        }

        Changed();
    }

    public void Undo()
    {
        if (!CanUndo)
            return;

        var step = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add(step);
        Put(step.Index, step.Old, step.Protects);
    }

    public void Redo()
    {
        if (!CanRedo)
            return;

        var step = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add(step);
        Put(step.Index, step.New, step.Protects);
    }

    /// <summary>Takes over a whole new shape at once. Can be undone.</summary>
    public bool Apply(Vector3[] offsets)
    {
        BeginStroke();
        offsets.CopyTo(_offsets, 0);
        Changed();
        return EndStroke();
    }

    /// <summary>Back to the untouched models. Can be undone.</summary>
    public bool Clear()
    {
        BeginStroke();
        Array.Clear(_offsets);
        Changed();
        return EndStroke();
    }

    /// <summary>Puts a saved sculpt on these models, also if it was made on a slightly different body.</summary>
    public void Load(IReadOnlyCollection<SculptPoint> points)
        => TakeLoaded(FindOffsets(points));

    /// <summary>The second half of <see cref="Load"/>, with what <see cref="FindOffsets"/> found.</summary>
    public void TakeLoaded(Vector3[] offsets)
    {
        _undo.Clear();
        _redo.Clear();
        (_stroke, _safeBefore) = (false, null);
        Array.Clear(_safe);
        offsets.CopyTo(_offsets, 0);
        Changed();
    }

    /// <summary>The slow half of <see cref="Load"/>. Changes nothing, so it can be done in the background.</summary>
    public Vector3[] FindOffsets(IReadOnlyCollection<SculptPoint> points)
    {
        var offsets = new Vector3[Base.Length];
        foreach (var group in (ReadOnlySpan<SculptGroup>)[SculptGroup.Hair, SculptGroup.Tail, SculptGroup.Ear, SculptGroup.Face, SculptGroup.Body])
        {
            var field = new SculptField(points, group);
            if (field.IsEmpty)
                continue;

            Parallel.For(0, Base.Length, v =>
            {
                if ((Groups[v] & group) != 0 && field.Find(Base[v], _baseNormals[v], out var offset, out _, _onSkin[v]))
                    offsets[v] = offset;
            });
        }

        return offsets;
    }

    /// <summary>
    /// What to save: everything that moved, plus the unmoved skin around it. Without that, skin nearby would be pulled along.
    /// </summary>
    public List<SculptPoint> ToPoints()
        => ToPoints(_offsets, _current);

    /// <summary>The same as <see cref="ToPoints()"/> for how it is right now, to find in the background while brushes go on.</summary>
    public Func<List<SculptPoint>> ToPointsLater()
    {
        var (offsets, current) = ((Vector3[])_offsets.Clone(), (Vector3[])_current.Clone());
        return () => ToPoints(offsets, current);
    }

    /// <summary>The sculpt as points to save. Next to what moved, some skin that did not move is saved too, so the change stops there.</summary>
    private List<SculptPoint> ToPoints(Vector3[] offsets, Vector3[] current)
    {
        var moved = Enumerable.Range(0, offsets.Length).Where(v => offsets[v] != Vector3.Zero).Select(v => Base[v]).ToArray();
        var points = new List<SculptPoint>();
        if (moved.Length == 0)
            return points;

        var tree = new PointTree(moved);
        var keep = new bool[Base.Length];
        Parallel.For(0, Base.Length, v =>
        {
            Span<int> near = stackalloc int[1];
            Span<float> distance = stackalloc float[1];
            keep[v] = tree.Nearest(Base[v], SculptField.Reach * 1.5f, near, distance) > 0;
        });

        var turns = Turns(offsets, current);
        for (var v = 0; v < Base.Length; v++)
        {
            if (keep[v])
                points.Add(new SculptPoint(Base[v], _baseNormals[v], offsets[v], turns[v], Groups[v] | (_onSkin[v] ? SculptGroup.Skin : 0)));
        }

        // A shape is looked up by place. A point that was joined to one spot can lie closer to another one that moved in another way,
        // so those are saved with their own place too. Else they would stay behind, or go along with the wrong part.
        var all = new PointTree(Base);
        for (var m = 0; m < Models.Count; m++)
        {
            var (places, joined) = (Models[m].Positions, Joined[m]);
            var apart = new bool[places.Length];
            Parallel.For(0, places.Length, v =>
            {
                var spot = joined[v];
                if (!keep[spot] || places[v] == Base[spot])
                    return;

                // Any other spot that a joined point near here can belong to.
                Span<int> near = stackalloc int[16];
                Span<float> distance = stackalloc float[16];
                var found = all.Nearest(places[v], JoinDistance * 2.5f, near, distance);
                for (var i = 0; i < found && !apart[v]; i++)
                    apart[v] = Vector3.DistanceSquared(offsets[near[i]], offsets[spot]) > 1e-8f;
            });
            for (var v = 0; v < places.Length; v++)
            {
                if (apart[v])
                    points.Add(new SculptPoint(places[v], _baseNormals[joined[v]], offsets[joined[v]], turns[joined[v]], Groups[joined[v]] | (_onSkin[joined[v]] ? SculptGroup.Skin : 0)));
            }
        }

        return points;
    }

    /// <summary>
    /// How far the surface turned at every spot. Thin fabric often has a front and a back in the very same place. Those face opposite ways and
    /// would cancel each other out, which leaves a random direction and black marks in the game. Both sides turn alike, so the back counts as front here.
    /// </summary>
    private Vector3[] Turns(Vector3[] offsets, Vector3[] current)
    {
        var count = _triangles.Length / 3;
        (bool[] IsSkin, Vector3[] Before, Vector3[] Main) made;
        lock (_onSkin)
            made = _untouched ??= Untouched();
        var (isSkin, before, main) = made;
        var (from, to) = (new Vector3[Base.Length], new Vector3[Base.Length]);
        for (var t = 0; t < count; t++)
        {
            var (a, b, c) = (_triangles[t * 3], _triangles[t * 3 + 1], _triangles[t * 3 + 2]);
            var now = Vector3.Cross(current[b] - current[a], current[c] - current[a]);
            foreach (var v in (ReadOnlySpan<int>)[a, b, c])
            {
                if (!isSkin[t] && _onSkin[v])
                    continue;

                var side = Vector3.Dot(before[t], main[v]) < 0f ? -1f : 1f;
                from[v] += before[t] * side;
                to[v] += now * side;
            }
        }

        var turns = new Vector3[Base.Length];
        for (var v = 0; v < turns.Length; v++)
        {
            var (old, now) = (from[v].Length(), to[v].Length());
            if (offsets[v] != Vector3.Zero || from[v] != to[v])
                turns[v] = old > 1e-12f && now > 1e-12f ? Turn(from[v] / old, to[v] / now) : Vector3.Zero;
        }

        return turns;
    }

    private (bool[] IsSkin, Vector3[] Before, Vector3[] Main)? _untouched;

    /// <summary>What <see cref="Turns"/> needs of the models as they came. That never changes, so it is only found once and not after every stroke.</summary>
    private (bool[] IsSkin, Vector3[] Before, Vector3[] Main) Untouched()
    {
        var count = _triangles.Length / 3;

        // Where something lies against the skin in the same spot, the skin decides. A wrong direction shows the most there.
        var skinFaces = new HashSet<(int, int, int)>();
        foreach (var (model, joined) in Models.Zip(Joined))
        {
            for (var i = 0; i + 2 < model.Indices.Length; i += 3)
            {
                var (a, b, c) = (model.Indices[i], model.Indices[i + 1], model.Indices[i + 2]);
                if (model.IsSkin.Length != joined.Length || !model.IsSkin[a] || !model.IsSkin[b] || !model.IsSkin[c])
                    continue;

                skinFaces.Add((joined[a], joined[b], joined[c]));
            }
        }

        var isSkin = new bool[count];
        var before = new Vector3[count];
        var main = new Vector3[Base.Length];
        for (var t = 0; t < count; t++)
        {
            var (a, b, c) = (_triangles[t * 3], _triangles[t * 3 + 1], _triangles[t * 3 + 2]);
            before[t] = Vector3.Cross(Base[b] - Base[a], Base[c] - Base[a]);
            isSkin[t] = skinFaces.Contains((a, b, c));
            foreach (var v in (ReadOnlySpan<int>)[a, b, c])
            {
                if ((isSkin[t] || !_onSkin[v]) && before[t].LengthSquared() > main[v].LengthSquared())
                    main[v] = before[t];
            }
        }

        return (isSkin, before, main);
    }

    private static Vector3 Turn(Vector3 from, Vector3 to)
    {
        var axis = Vector3.Cross(from, to);
        var sine = axis.Length();
        return sine < 1e-5f || from == Vector3.Zero || to == Vector3.Zero ? Vector3.Zero : axis * (MathF.Atan2(sine, Vector3.Dot(from, to)) / sine);
    }
}
