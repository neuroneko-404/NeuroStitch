using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>How much a spot hangs on each limb. What is left over hangs on the torso.</summary>
/// <param name="Limbs">Left arm, right arm, left leg, right leg.</param>
/// <param name="Loose">Hangs on bones that belong to no limb, such as those of a skirt.</param>
/// <param name="Hand">How much of it hangs on a hand and its fingers.</param>
public readonly record struct LimbShare(Vector4 Limbs, bool Loose, float Hand = 0f)
{
    private const int HandBit = 8;

    private const int Torso = 4;
    private const int Free = 5;

    /// <summary>The limb a bone belongs to, judging by its name.</summary>
    public static int Of(string bone)
    {
        bool Has(params string[] parts)
            => parts.Any(p => bone.Contains(p, StringComparison.OrdinalIgnoreCase));

        if (bone.StartsWith("j_sk_", StringComparison.OrdinalIgnoreCase))
            return Free;

        var side = bone.EndsWith("_l", StringComparison.OrdinalIgnoreCase) ? 0 : bone.EndsWith("_r", StringComparison.OrdinalIgnoreCase) ? 1 : -1;
        if (side < 0)
            return Torso;

        return Has("asi", "daitai", "hiza") ? 2 + side
            : Has("hito", "_ko_", "kusu", "naka", "oya", "_te_") ? side | HandBit
            : Has("ude", "hte", "hiji", "kata", "nitoukin") ? side
            : Torso;
    }

    public static LimbShare At(ViewerModelPart model, int vertex, int[] limbs)
    {
        if (vertex + 1 >= model.InfluenceStart.Length)
            return new LimbShare(Vector4.Zero, true);

        var share = Vector4.Zero;
        var (free, total, hand) = (0f, 0f, 0f);
        for (var i = model.InfluenceStart[vertex]; i < model.InfluenceStart[vertex + 1]; i++)
        {
            var (limb, weight) = (limbs[model.InfluenceBones[i]], model.InfluenceWeights[i]);
            total += weight;
            if ((limb & HandBit) != 0)
                hand += weight;
            if ((limb & ~HandBit) is var main and < Torso)
                share[main] += weight;
            else if (limb == Free)
                free += weight;
        }

        return new LimbShare(share, total <= 0f || free > 0.5f, hand);
    }

    /// <summary>Whether two spots can belong together. A sleeve does not lie on the belly, and the left leg not on the right one.</summary>
    public bool Matches(in LimbShare other)
    {
        if (Loose || other.Loose)
            return true;

        var same = Vector4.Min(Limbs, other.Limbs);
        var torso = MathF.Min(1f - Vector4.Dot(Limbs, Vector4.One), 1f - Vector4.Dot(other.Limbs, Vector4.One));
        return Vector4.Dot(same, Vector4.One) + torso >= 0.15f;
    }
}

/// <param name="Offsets">How far every spot of the clothes is now from where the mod has it.</param>
/// <param name="InsideBefore">How many spots were inside the body.</param>
public sealed record SculptFitResult(Vector3[] Offsets, int InsideBefore, int InsideAfter);

/// <summary>
/// Makes clothes fit a body they were not made for. For every spot of the body it looks how far away the clothes are, and moves
/// all layers there by the same amount, so seams, folds and buttons keep their shape.
/// </summary>
public sealed class SculptFit
{
    private const float Far = 0.25f;
    private const float PatchSize = 0.012f;
    private BodySkin? _bodySkin;

    /// <summary>The bare skin of this body, for the skin that comes with clothes.</summary>
    public BodySkin Skin
        => _bodySkin ??= new BodySkin(_body);

    private const float SkinReach = 0.06f;
    private const float MaxMove = 0.2f;
    private const int Rounds = 4;
    private const int CalmRounds = 100;
    private const int MostCalmRounds = 600;

    /// <summary>How far evening out reaches along the fabric, in meters. Further bends boots away from the shoe.</summary>
    private const float CalmReach = 0.04f;

    /// <summary>How close two parts of a garment have to lie to move together, in meters.</summary>
    private const float BridgeReach = 0.01f;

    private readonly SculptMesh _body;
    private readonly bool _sculpted;
    private readonly Vector3[] _places;
    private readonly Vector3[] _normals;
    private readonly Vector3[] _ways;
    private readonly LimbShare[] _limbs;
    private readonly int[] _triangles;
    private readonly int[] _cornerStart;
    private readonly int[] _corners;
    private readonly int[][] _neighbors;
    private readonly PointTree _tree;
    private readonly SkinMap _skinMap;
    private readonly (string Bone, float Weight)[][] _weights;
    private readonly HashSet<string> _bones;

    /// <summary>The rim around parts that are left out. It says nothing about where clothes should be.</summary>
    private readonly bool[] _rim;

    /// <param name="body">The body to fit clothes to.</param>
    /// <param name="sculpted">Fit to the body as it is sculpted now, instead of to the untouched one.</param>
    public SculptFit(SculptMesh body, bool sculpted)
    {
        (_body, _sculpted) = (body, sculpted);

        // Clothes should not be wrapped around parts that they normally hide.
        var hidden = new bool[body.Base.Length];
        for (var m = 0; m < body.Models.Count; m++)
        {
            var (model, joined) = (body.Models[m], body.Joined[m]);
            var left = model.BoneNames.Select(IsHidden).ToArray();
            for (var v = 0; v < joined.Length && v + 1 < model.InfluenceStart.Length; v++)
            {
                for (var i = model.InfluenceStart[v]; i < model.InfluenceStart[v + 1]; i++)
                    hidden[joined[v]] |= left[model.InfluenceBones[i]] && model.InfluenceWeights[i] > 0.1f;
            }
        }

        var all = body.Parts.Where(p => p.Group == SculptGroup.Body).SelectMany(p => p.Indices).Chunk(3)
            .Where(t => !t.Any(i => hidden[i])).SelectMany(t => t).ToArray();

        // A body can come with underwear of its own. Only its outer side counts: the inner side faces the other way, so everything would seem to be inside the body.
        var bare = new bool[body.Base.Length];
        for (var m = 0; m < body.Models.Count; m++)
        {
            for (var v = 0; v < body.Joined[m].Length && v < body.Models[m].IsSkin.Length; v++)
                bare[body.Joined[m][v]] |= body.Models[m].IsSkin[v];
        }

        // Other clothes are worn instead of that underwear, not over it. Only where the skin goes on below it: many bodies have a hole there.
        var skinTree = new PointTree(all.Where(i => bare[i]).Distinct().Select(i => body.Base[i]).ToArray());
        var worn = new bool[body.Base.Length];
        for (var m = 0; m < body.Models.Count; m++)
        {
            var spots = body.Joined[m].Where(i => !bare[i]).Distinct().ToArray();
            var covered = 0;
            Parallel.ForEach(spots, i =>
            {
                Span<int> near = stackalloc int[1];
                Span<float> squares = stackalloc float[1];
                if (skinTree.Nearest(body.Base[i], 0.015f, near, squares) > 0)
                    System.Threading.Interlocked.Increment(ref covered);
            });
            if (covered < spots.Length * 0.99f)
                continue;

            foreach (var spot in spots)
                worn[spot] = true;
        }

        all = all.Chunk(3).Where(t => t.Count(i => worn[i]) < 2).SelectMany(t => t).ToArray();

        var fabric = all.Where(i => !bare[i]).Distinct().ToArray();
        if (fabric.Length > 0 && all.Any(i => bare[i]))
        {
            var fabricTree = new PointTree(fabric.Select(i => body.Base[i]).ToArray());
            var slices = all.Distinct().GroupBy(i => (int)MathF.Floor(body.Base[i].Y / 0.04f)).ToDictionary(g => g.Key, g => (Sum: g.Aggregate(Vector3.Zero, (sum, i) => sum + body.Base[i]), Count: g.Count()));
            var inner = new bool[body.Base.Length];
            Parallel.ForEach(fabric, i =>
            {
                var (place, normal) = (body.Base[i], body.BaseNormals[i]);
                var slice = slices[(int)MathF.Floor(place.Y / 0.04f)];
                var middle = slice.Sum / slice.Count;
                Span<int> near = stackalloc int[16];
                Span<float> squares = stackalloc float[16];
                var there = fabricTree.Nearest(place, 0.01f, near, squares);
                for (var n = 0; n < there; n++)
                {
                    var other = fabric[near[n]];
                    if (Vector3.Dot(normal, body.BaseNormals[other]) > -0.5f)
                        continue;

                    inner[i] = Vector3.DistanceSquared(place, middle) < Vector3.DistanceSquared(body.Base[other], middle);
                    break;
                }
            });
            all = all.Chunk(3).Where(t => t.Count(i => inner[i]) < 2).SelectMany(t => t).ToArray();
        }

        var used = all.Distinct().ToArray();
        var index = new Dictionary<int, int>(used.Length);
        foreach (var spot in used)
            index[spot] = index.Count;

        _triangles = all.Select(i => index[i]).ToArray();
        _places = used.Select(i => sculpted ? body.Current[i] : body.Base[i]).ToArray();
        _limbs = used.Select(i => body.Limbs[i]).ToArray();
        _neighbors = new int[used.Length][];
        for (var i = 0; i < used.Length; i++)
            _neighbors[i] = body.NeighborsOf(used[i]).ToArray().Where(index.ContainsKey).Select(n => index[n]).ToArray();

        _cornerStart = new int[used.Length + 1];
        foreach (var corner in _triangles)
            _cornerStart[corner + 1]++;
        for (var i = 0; i < used.Length; i++)
            _cornerStart[i + 1] += _cornerStart[i];
        var fill = (int[])_cornerStart.Clone();
        _corners = new int[_triangles.Length];
        for (var i = 0; i < _triangles.Length; i++)
            _corners[fill[_triangles[i]]++] = i / 3;

        _normals = new Vector3[used.Length];
        for (var i = 0; i < _triangles.Length; i += 3)
        {
            var (a, b, c) = (_triangles[i], _triangles[i + 1], _triangles[i + 2]);
            var normal = Vector3.Cross(_places[b] - _places[a], _places[c] - _places[a]);
            _normals[a] += normal;
            _normals[b] += normal;
            _normals[c] += normal;
        }

        Normalize(_normals);

        // Clothes move along softened directions, or small details of the skin would be pressed into the fabric.
        _ways = (Vector3[])_normals.Clone();
        for (var round = 0; round < 10; round++)
        {
            var next = new Vector3[_ways.Length];
            for (var i = 0; i < next.Length; i++)
                next[i] = _neighbors[i].Aggregate(_ways[i], (sum, n) => sum + _ways[n]);
            Normalize(next);
            _ways = next;
        }

        _tree = new PointTree(_places);
        _skinMap = new SkinMap(body, sculpted, hidden);
        _rim = new bool[used.Length];
        if (hidden.Any(h => h))
        {
            var parts = new PointTree(Enumerable.Range(0, hidden.Length).Where(i => hidden[i]).Select(i => sculpted ? body.Current[i] : body.Base[i]).ToArray());
            Parallel.For(0, _rim.Length, i =>
            {
                Span<int> near = stackalloc int[1];
                Span<float> square = stackalloc float[1];
                _rim[i] = parts.Nearest(_places[i], 0.02f, near, square) > 0;
            });
        }

        _weights = new (string, float)[used.Length][];
        for (var m = 0; m < body.Models.Count; m++)
        {
            var (model, joined) = (body.Models[m], body.Joined[m]);
            for (var v = 0; v < joined.Length; v++)
            {
                if (index.TryGetValue(joined[v], out var spot) && _weights[spot] == null && v + 1 < model.InfluenceStart.Length)
                    _weights[spot] = Enumerable.Range(model.InfluenceStart[v], model.InfluenceStart[v + 1] - model.InfluenceStart[v])
                        .Select(i => (model.BoneNames[model.InfluenceBones[i]], model.InfluenceWeights[i])).ToArray();
            }
        }

        for (var i = 0; i < _weights.Length; i++)
            _weights[i] = _weights[i]?.Where(w => !IsHidden(w.Bone)).ToArray() ?? [];
        _bones = _weights.SelectMany(w => w).Where(w => w.Weight > 0f).Select(w => w.Bone).ToHashSet();
    }

    /// <summary>
    /// Skin that comes with the clothes, such as legs down to the ankles or hands in gloves, goes exactly onto this body's skin.
    /// Where it ends, it meets this body's own feet, hands or neck exactly, so there is no seam and the body keeps its own feet.
    /// </summary>
    private void JoinSkin(SculptMesh clothes, bool[] skin, Vector3[] places, Touch[] touches, Func<int, float> keep)
    {
        var count = places.Length;
        if (!skin.Any(s => s))
            return;

        // Onto the skin of this body, all the way.
        for (var v = 0; v < count; v++)
        {
            if (skin[v] && touches[v] is { Found: true } touch && MathF.Abs(touch.Height) < 0.025f)
                places[v] += (touch.Place - places[v]) * keep(v);
        }

        // The edges of the body's own parts: where legs meet feet, arms meet hands and so on.
        var body = _body.Parts.Where(p => p.Group == SculptGroup.Body).ToList();
        var edges = new List<(Vector3 A, Vector3 B)>();
        foreach (var part in body)
        {
            foreach (var (a, b) in OpenEdges(part.Indices, _ => true))
                edges.Add((_sculpted ? _body.Current[a] : _body.Base[a], _sculpted ? _body.Current[b] : _body.Base[b]));
        }

        if (edges.Count == 0)
            return;

        var middles = new PointTree(edges.Select(e => (e.A + e.B) * 0.5f).ToArray());
        var ends = clothes.Parts.SelectMany(p => OpenEdges(p.Indices, v => skin[v])).SelectMany(e => new[] { e.A, e.B }).Distinct().ToArray();
        var steps = new Dictionary<int, Vector3>();
        // Taken once: memory taken inside a loop is only given back at the end, which can overflow with many edges.
        Span<int> near = stackalloc int[12];
        Span<float> squares = stackalloc float[12];
        foreach (var v in ends)
        {
            var found = middles.Nearest(places[v], 0.03f, near, squares);
            var (best, closest) = (0.006f, Vector3.Zero);
            for (var i = 0; i < found; i++)
            {
                var (a, b) = edges[near[i]];
                var line = b - a;
                var along = line.LengthSquared() < 1e-12f ? 0f : Math.Clamp(Vector3.Dot(places[v] - a, line) / line.LengthSquared(), 0f, 1f);
                var point = a + line * along;
                var distance = Vector3.Distance(point, places[v]);
                if (distance < best)
                    (best, closest) = (distance, point);
            }

            if (best < 0.006f)
                steps[v] = (closest - places[v]) * keep(v);
        }

        if (steps.Count == 0)
            return;

        // The skin next to the edge goes along a little, so the edge does not get a crease.
        var moved = new Dictionary<int, Vector3>(steps);
        var ring = steps.Keys.ToList();
        for (var round = 1; round <= 3 && ring.Count > 0; round++)
        {
            var next = new List<int>();
            foreach (var v in ring)
            {
                foreach (var n in clothes.NeighborsOf(v))
                {
                    if (!skin[n] || moved.ContainsKey(n))
                        continue;

                    moved[n] = moved[v] * (1f - round / 4f) * keep(n);
                    next.Add(n);
                }
            }

            ring = next;
        }

        foreach (var (v, step) in moved)
            places[v] += step;
    }

    /// <summary>Edges that belong to only one triangle: where a model ends.</summary>
    private static List<(int A, int B)> OpenEdges(int[] indices, Func<int, bool> use)
    {
        var used = new Dictionary<(int, int), int>();
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
            if (!use(a) || !use(b) || !use(c))
                continue;

            foreach (var (x, y) in new[] { (a, b), (b, c), (c, a) })
            {
                var key = x < y ? (x, y) : (y, x);
                used[key] = used.GetValueOrDefault(key) + 1;
            }
        }

        return used.Where(e => e.Value == 1).Select(e => e.Key).ToList();
    }

    /// <summary>The room left over skin that moves on its own bones, such as jiggle.</summary>
    private const float MovingRoom = 0.0015f;

    /// <summary>How much the skin at this spot hangs on bones that move by themselves: jiggle and the extra bones of body mods.</summary>
    private float Moving(in Touch touch)
    {
        var share = 0f;
        foreach (var (corner, part) in (ReadOnlySpan<(int, float)>)[(touch.A, touch.Share.X), (touch.B, touch.Share.Y), (touch.C, touch.Share.Z)])
        {
            if (corner < _weights.Length && _weights[corner] is { } weights)
                foreach (var (bone, weight) in weights)
                    if (IsExtra(bone) || bone.Contains("phys", StringComparison.OrdinalIgnoreCase))
                        share += weight * part;
        }

        return share;
    }

    internal static bool IsHidden(string bone)
        => bone.Contains("ochinko", StringComparison.OrdinalIgnoreCase) || bone.Contains("kougan", StringComparison.OrdinalIgnoreCase);

    /// <summary>Extra bones of body mods. Every body has its own set of them.</summary>
    private static bool IsExtra(string bone)
        => bone.StartsWith("iv_", StringComparison.OrdinalIgnoreCase) || bone.StartsWith("ya_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Lets clothes close to the skin hang on the same bones as the skin below them, so they also move along when a bone moves.
    /// </summary>
    /// <param name="place">Where the spot is on this body.</param>
    /// <param name="own">The bones the spot hangs on now.</param>
    /// <returns>Null if it should stay as it is.</returns>
    public Dictionary<string, float>? MatchBones(Vector3 place, (string Bone, float Weight)[] own)
    {
        // A ring hangs on one finger bone. With more of them it would bend along with the finger.
        if (own.Any(o => o.Weight > 0.95f && (LimbShare.Of(o.Bone) & 8) != 0))
            return null;

        // Skirts, capes and the like have bones of their own and keep those.
        // Not the plain bones of a body: some bodies move the chest with other bones only, and the fabric has to move along with those.
        var theirs = 0f;
        var head = 0f;
        var limbs = Vector4.Zero;
        foreach (var (bone, weight) in own)
        {
            if (IsHead(bone))
                head += weight;
            if (!IsBody(bone) && !_bones.Contains(bone))
                theirs += weight;
            if ((LimbShare.Of(bone) & 7) is var limb and < 4)
                limbs[limb] += weight;
        }

        if (own.Length == 0 || theirs > 0.95f || head > 0.5f || Find(place, new LimbShare(limbs, theirs > 0.5f)) is not { Found: true } touch)
            return null;

        // The bones of a hand are the same for every body, while its fingers can lie another way. The closest skin would be that of another finger.
        var hand = own.Where(o => (LimbShare.Of(o.Bone) & 8) != 0).Sum(o => o.Weight);
        var follow = Fade(MathF.Abs(touch.Height), 0.015f, 0.06f) * (1f - theirs) * (1f - Math.Clamp(hand * 2f, 0f, 1f));
        if (follow < 0.01f)
            return null;

        var mixed = new Dictionary<string, float>();
        var total = 0f;
        foreach (var (corner, share) in (ReadOnlySpan<(int, float)>)[(touch.A, touch.Share.X), (touch.B, touch.Share.Y), (touch.C, touch.Share.Z)])
        {
            foreach (var (bone, weight) in _weights[corner])
            {
                mixed[bone] = mixed.GetValueOrDefault(bone) + weight * share;
                total += weight * share;
            }
        }

        if (total < 0.3f)
            return null;

        foreach (var bone in mixed.Keys.ToArray())
            mixed[bone] *= follow / total;

        // What stays of the old weights: first the bones of its own, then a share of the others.
        var rest = theirs < 1f ? (1f - follow - theirs) / (1f - theirs) : 0f;
        foreach (var (bone, weight) in own)
        {
            var kept = !IsBody(bone) && !_bones.Contains(bone) ? weight : weight * MathF.Max(0f, rest);
            if (kept > 0f)
                mixed[bone] = mixed.GetValueOrDefault(bone) + kept;
        }

        return mixed;
    }

    private static bool IsHead(string bone)
        => new[] { "j_kao", "j_ago", "j_f_", "n_f_", "j_kami", "j_mimi", "j_zer", "n_ear", "j_ex_h", "j_ex_met" }.Any(b => bone.StartsWith(b, StringComparison.OrdinalIgnoreCase));

    /// <summary>The bones of a bare body from the neck down, without the hands.</summary>
    private static bool IsBody(string bone)
        => IsExtra(bone) || (LimbShare.Of(bone) & 8) == 0
            && new[] { "j_kosi", "j_sebo", "j_mune", "j_kubi", "j_sako", "j_ude", "j_asi", "n_hkata", "n_hhiji", "n_hte" }.Any(b => bone.StartsWith(b, StringComparison.OrdinalIgnoreCase));

    /// <summary>How much every spot hangs on the body, and not on the head, the hands or bones of its own.</summary>
    private static float[] OnBody(SculptMesh clothes)
    {
        var share = new float[clothes.Base.Length];
        for (var m = 0; m < clothes.Models.Count; m++)
        {
            var (model, joined) = (clothes.Models[m], clothes.Joined[m]);
            var body = model.BoneNames.Select(IsBody).ToArray();
            for (var v = 0; v < joined.Length && v + 1 < model.InfluenceStart.Length; v++)
            {
                var (sum, total) = (0f, 0f);
                for (var i = model.InfluenceStart[v]; i < model.InfluenceStart[v + 1]; i++)
                {
                    total += model.InfluenceWeights[i];
                    if (body[model.InfluenceBones[i]])
                        sum += model.InfluenceWeights[i];
                }

                if (total > 0f)
                    share[joined[v]] = sum / total;
            }
        }

        return share;
    }

    /// <summary>Whether at least some of a model hangs on the body, such as a garter in the slot of a ring.</summary>
    public static bool LiesOnBody(SculptMesh clothes)
        => OnBody(clothes) is { Length: > 0 } share && share.Count(s => s > 0.5f) >= share.Length * 0.05f;

    /// <summary>Big things that only touch the body, such as wings or a plush, are moved as a whole so they keep their shape.</summary>
    private void KeepBulky(SculptMesh clothes, bool[] skin, int[][] links, float[] onBody, Vector3[] places, float lying)
    {
        var seen = new bool[places.Length];
        var open = new Stack<int>();
        for (var first = 0; first < seen.Length; first++)
        {
            if (seen[first])
                continue;

            var piece = new List<int>();
            seen[first] = true;
            open.Push(first);
            while (open.TryPop(out var v))
            {
                piece.Add(v);
                foreach (var n in links[v])
                {
                    if (!seen[n])
                    {
                        seen[n] = true;
                        open.Push(n);
                    }
                }
            }

            if (piece.Any(v => skin[v] || onBody[v] < 0.5f))
                continue;

            // Judged by how it lies on the body now, as it can have been deep inside or far off before.
            var heights = piece.Select(v => Find(places[v], clothes.Limbs[v]) is { Found: true } touch ? touch.Height : Far).ToArray();
            if (heights.Count(h => h < 0.04f) >= piece.Count * lying)
                continue;

            var close = piece.Where((_, i) => heights[i] < 0.03f).ToArray();
            var step = close.Aggregate(Vector3.Zero, (sum, v) => sum + places[v] - clothes.Current[v]) / Math.Max(1, close.Length);
            foreach (var v in piece)
                places[v] = clothes.Current[v] + step;
        }
    }

    public bool IsEmpty
        => _places.Length == 0;

    /// <summary>Up to where shoes keep their own shape: just below the ankles.</summary>
    public float ShoeHeight
        => IsEmpty ? 0f : _places.Max(p => p.Y) * 0.055f;

    private static void Normalize(Vector3[] directions)
    {
        for (var i = 0; i < directions.Length; i++)
            directions[i] = directions[i].LengthSquared() > 1e-24f ? Vector3.Normalize(directions[i]) : Vector3.Zero;
    }

    /// <summary>The closest place on the body, and how far above the skin a spot is. Below zero is inside the body.</summary>
    private readonly record struct Touch(bool Found, float Height, Vector3 Place, int A, int B, int C, Vector3 Share)
    {
        public float Mix(float[] values)
            => values[A] * Share.X + values[B] * Share.Y + values[C] * Share.Z;

        public Vector3 Mix(Vector3[] values)
            => values[A] * Share.X + values[B] * Share.Y + values[C] * Share.Z;
    }

    private Touch Find(Vector3 place, in LimbShare limb)
    {
        Span<int> near = stackalloc int[32];
        Span<float> squares = stackalloc float[32];
        var count = _tree.Nearest(place, Far, near, squares);
        var best = float.MaxValue;
        var touch = default(Touch);
        var tried = 0;
        for (var i = 0; i < count && tried < 8; i++)
        {
            if (!limb.Matches(_limbs[near[i]]))
                continue;

            tried++;
            for (var t = _cornerStart[near[i]]; t < _cornerStart[near[i] + 1]; t++)
            {
                var at = _corners[t] * 3;
                var (a, b, c) = (_triangles[at], _triangles[at + 1], _triangles[at + 2]);
                var share = ClosestShare(place, _places[a], _places[b], _places[c]);
                var closest = _places[a] * share.X + _places[b] * share.Y + _places[c] * share.Z;
                var square = Vector3.DistanceSquared(place, closest);
                if (square >= best)
                    continue;

                best = square;
                var facing = _normals[a] * share.X + _normals[b] * share.Y + _normals[c] * share.Z;
                var height = MathF.Sqrt(square) * (Vector3.Dot(place - closest, facing) < 0f ? -1f : 1f);
                touch = new Touch(true, height, closest, a, b, c, share);
            }
        }

        return touch;
    }

    /// <summary>How far above a place there still is skin that faces outwards. 0 if there is none close by.</summary>
    private float Above(Vector3 place, Vector3 way, in LimbShare limb)
    {
        const float reach = 0.008f;
        if (way.LengthSquared() < 0.01f)
            return 0f;

        way = Vector3.Normalize(way);
        Span<int> near = stackalloc int[32];
        Span<float> squares = stackalloc float[32];
        var highest = 0f;
        for (var i = _tree.Nearest(place, 0.015f, near, squares) - 1; i >= 0; i--)
        {
            if (!limb.Matches(_limbs[near[i]]))
                continue;

            for (var t = _cornerStart[near[i]]; t < _cornerStart[near[i] + 1]; t++)
            {
                var at = _corners[t] * 3;
                var (a, b, c) = (_places[_triangles[at]], _places[_triangles[at + 1]], _places[_triangles[at + 2]]);
                var normal = Vector3.Cross(b - a, c - a);
                var facing = Vector3.Dot(normal, way);
                if (facing <= 0.5f * normal.Length())
                    continue;

                var distance = Vector3.Dot(a - place, normal) / facing;
                if (distance <= highest || distance > reach)
                    continue;

                var there = place + way * distance;
                if (Vector3.Dot(Vector3.Cross(b - a, there - a), normal) >= 0f && Vector3.Dot(Vector3.Cross(c - b, there - b), normal) >= 0f && Vector3.Dot(Vector3.Cross(a - c, there - c), normal) >= 0f)
                    highest = distance;
            }
        }

        return highest;
    }

    /// <summary>The point of a triangle closest to a place, as shares of its corners.</summary>
    internal static Vector3 ClosestShare(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        var (ab, ac, ap) = (b - a, c - a, p - a);
        var (d1, d2) = (Vector3.Dot(ab, ap), Vector3.Dot(ac, ap));
        if (d1 <= 0f && d2 <= 0f)
            return Vector3.UnitX;

        var bp = p - b;
        var (d3, d4) = (Vector3.Dot(ab, bp), Vector3.Dot(ac, bp));
        if (d3 >= 0f && d4 <= d3)
            return Vector3.UnitY;

        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
        {
            var v = d1 / (d1 - d3);
            return new Vector3(1f - v, v, 0f);
        }

        var cp = p - c;
        var (d5, d6) = (Vector3.Dot(ab, cp), Vector3.Dot(ac, cp));
        if (d6 >= 0f && d5 <= d6)
            return Vector3.UnitZ;

        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
        {
            var w = d2 / (d2 - d6);
            return new Vector3(1f - w, 0f, w);
        }

        var va = d3 * d6 - d5 * d4;
        if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f)
        {
            var w = (d4 - d3) / (d4 - d3 + (d5 - d6));
            return new Vector3(0f, 1f - w, w);
        }

        var sum = va + vb + vc;
        return MathF.Abs(sum) < 1e-20f ? Vector3.UnitX : new Vector3(va / sum, vb / sum, vc / sum);
    }

    private static float Fade(float value, float from, float to)
    {
        var t = Math.Clamp((value - from) / (to - from), 0f, 1f);
        return 1f - t * t * (3f - 2f * t);
    }

    /// <summary>Fits a piece, starting from the shape it has now.</summary>
    /// <param name="original">How much the clothes keep the look their maker gave them, from 0 to 1.</param>
    /// <param name="fresh">Forget the shape it has now and start from how the mod came.</param>
    /// <param name="together">Everything over the same skin rises together. It bends more, but can cover skin that shows otherwise.</param>
    public SculptFitResult Fit(SculptPiece piece, float gap, float snug, float original = 0f, bool fresh = false, bool together = false)
    {
        if (SculptRing.IsRing(piece) && !LiesOnBody(piece.Shape))
            return SculptRing.Fit(piece, _body, _sculpted, fresh);

        var below = piece.Key.EndsWith("_sho", StringComparison.Ordinal) ? ShoeHeight : 0f;
        if (piece.MadeFor == null)
        {
            var clothes = fresh ? new SculptMesh(piece.Shape.Models) : piece.Shape;
            return WithOwnHands(piece, clothes) is { } own
                ? own.Fit.Fit(clothes, piece.Skin, gap, snug, below, piece.IsLoose, piece.IsBulky, original, own.Steps, together)
                : Fit(clothes, piece.Skin, gap, snug, below, piece.IsLoose, piece.IsBulky, original, null, together);
        }

        // Together with the skin it was made for, so it is known how it should lie.
        var both = new SculptMesh([piece.Part, piece.MadeFor]);
        var skin = new bool[both.Base.Length];
        foreach (var spot in both.Joined[1])
            skin[spot] = true;
        var start = new Vector3[both.Base.Length];
        for (var v = 0; v < piece.Spots.Length; v++)
            (start[both.Joined[0][v]], skin[both.Joined[0][v]]) = (fresh ? Vector3.Zero : piece.Shape.Offsets[piece.Spots[v]], false);
        both.Apply(start);
        var result = Fit(both, skin, gap, snug, below, piece.IsLoose, piece.IsBulky, original);
        var offsets = fresh ? new Vector3[piece.Shape.Base.Length] : piece.Shape.Offsets.ToArray();
        for (var v = 0; v < piece.Spots.Length; v++)
            offsets[piece.Spots[v]] = result.Offsets[both.Joined[0][v]];
        return result with { Offsets = offsets };
    }

    /// <summary>
    /// Gloves that bring hands of their own: the game takes the bare hands away then, whichever ones are worn, so those say nothing.
    /// The body to fit to has the hands of the gloves instead, joined to its own arms.
    /// </summary>
    /// <returns>That body, and how far every spot of the gloves goes along with its hands. Null if it brings no hands.</returns>
    private (SculptFit Fit, Vector3[] Steps)? WithOwnHands(SculptPiece piece, SculptMesh clothes)
    {
        if (!piece.Key.EndsWith("_glv", StringComparison.Ordinal))
            return null;

        var drawn = new bool[clothes.Base.Length];
        foreach (var spot in clothes.Parts.SelectMany(p => p.Indices))
            drawn[spot] = true;
        var skin = Enumerable.Range(0, drawn.Length).Where(v => piece.Skin[v] && drawn[v]).ToArray();
        if (skin.Count(v => clothes.Limbs[v].Hand > 0.5f) < 200)
            return null;

        ViewerModelPart At(ViewerModelPart model, Vector3[] places, int[] indices, string slot)
            => new()
            {
                Label = model.Label, Group = "Body", Slot = slot, Positions = places, Indices = indices, BoneNames = model.BoneNames, InfluenceStart = model.InfluenceStart,
                InfluenceBones = model.InfluenceBones, InfluenceWeights = model.InfluenceWeights, Texture = model.Texture, IsSkin = model.IsSkin
            };

        var arms = new List<ViewerModelPart>();
        for (var m = 0; m < _body.Models.Count; m++)
        {
            var (model, joined) = (_body.Models[m], _body.Joined[m]);
            if (SculptMesh.GroupOf(model.Group) == SculptGroup.Body && model.Slot != "glv")
                arms.Add(At(model, joined.Select(s => _sculpted ? _body.Current[s] : _body.Base[s]).ToArray(), model.Indices, model.Slot));
        }

        var mesh = new SculptMesh(arms);
        var bare = new SculptFit(mesh, false);
        if (bare.IsEmpty || !mesh.Limbs.Any(l => l.Limbs.X + l.Limbs.Y > 0.5f))
            return null;

        // Where the hands meet the arms, they go onto them. The rest of the hand stays how the maker had it.
        var edges = mesh.Parts.SelectMany(p => OpenEdges(p.Indices, _ => true)).Select(e => (A: mesh.Base[e.A], B: mesh.Base[e.B])).ToArray();
        var middles = new PointTree(edges.Select(e => (e.A + e.B) * 0.5f).ToArray());
        var ends = clothes.Parts.SelectMany(p => OpenEdges(p.Indices, v => piece.Skin[v])).SelectMany(e => new[] { e.A, e.B }).ToHashSet();
        var found = new Vector3?[drawn.Length];
        Parallel.ForEach(skin, v =>
        {
            var place = clothes.Current[v];
            if (ends.Contains(v))
            {
                Span<int> near = stackalloc int[12];
                Span<float> squares = stackalloc float[12];
                var best = 0.01f;
                for (var i = middles.Nearest(place, 0.03f, near, squares) - 1; i >= 0; i--)
                {
                    var (a, b) = edges[near[i]];
                    var line = b - a;
                    var along = line.LengthSquared() < 1e-12f ? 0f : Math.Clamp(Vector3.Dot(place - a, line) / line.LengthSquared(), 0f, 1f);
                    if (Vector3.Distance(a + line * along, place) is var distance && distance < best)
                        (best, found[v]) = (distance, a + line * along - place);
                }

                if (found[v] != null)
                    return;
            }

            // Past the end of the arm there is nothing below it, only the end beside it.
            if (bare.Find(place, clothes.Limbs[v]) is { Found: true } touch && touch.Place - place is var way && way.Length() is var length && length < 0.02f
                && (length < 0.0003f || MathF.Abs(Vector3.Dot(way / length, Vector3.Normalize(touch.Mix(bare._normals)))) > 0.9f))
                found[v] = way;
        });

        var known = skin.Where(v => found[v] != null).ToArray();
        if (known.Length == 0)
            return null;

        var tree = new PointTree(known.Select(v => clothes.Current[v]).ToArray());
        var steps = new Vector3[drawn.Length];
        Parallel.For(0, steps.Length, v =>
        {
            Span<int> near = stackalloc int[24];
            Span<float> squares = stackalloc float[24];
            var there = drawn[v] ? tree.Nearest(clothes.Current[v], 0.05f, near, squares) : 0;
            var (sum, total) = (Vector3.Zero, 0f);
            for (var i = 0; i < there; i++)
            {
                var other = known[near[i]];
                if (!clothes.Limbs[v].Matches(clothes.Limbs[other]))
                    continue;

                var share = 1f / (squares[i] + 0.000004f);
                sum += found[other]!.Value * share;
                total += share;
            }

            // The fabric over the arm is fitted to the arm itself, so it only goes along close to the hands.
            if (total > 0f)
                steps[v] = found[v] ?? sum / total * Fade(MathF.Sqrt(squares[0]), 0f, 0.05f);
        });

        for (var m = 0; m < clothes.Models.Count; m++)
        {
            var (model, joined) = (clothes.Models[m], clothes.Joined[m]);
            var hands = model.Indices.Chunk(3).Where(t => t.All(i => i < joined.Length && piece.Skin[joined[i]])).SelectMany(t => t).ToArray();
            if (hands.Length > 0)
                arms.Add(At(model, joined.Select(s => clothes.Current[s] + steps[s]).ToArray(), hands, "glv"));
        }

        return (new SculptFit(new SculptMesh(arms), false), steps);
    }

    /// <param name="clothes">The clothes in the shape they have now. They are not changed here.</param>
    /// <param name="skin">The spots that are skin the clothes bring along. They show the body the clothes were made for.</param>
    /// <param name="gap">How far above the skin the innermost layer should be, in meters.</param>
    /// <param name="snug">How much loose clothes are pulled in, from 0 to 1.</param>
    /// <param name="keepBelow">Nothing moves below this height. Shoes need their own shape there.</param>
    /// <param name="loose">It came from a slot that can hold anything. Only what hangs on the body is fitted then.</param>
    /// <param name="bulky">It can be something big that only touches the body, such as the wings many mods put in the slot of a necklace.</param>
    /// <param name="original">How much the folds and lines of the fabric stay as the maker had them, from 0 to 1. At 0 the fabric bends along with every bump of the body.</param>
    /// <param name="hands">For gloves with hands of their own, which are part of this body then: how far every spot goes along with them.</param>
    /// <param name="wide">Everything over the same skin rises together, also what does not need it itself.</param>
    public SculptFitResult Fit(SculptMesh clothes, bool[] skin, float gap, float snug, float keepBelow, bool loose = false, bool bulky = false, float original = 0f,
        Vector3[]? hands = null, bool wide = false)
    {
        var onBody = loose ? OnBody(clothes) : null;
        var count = clothes.Base.Length;
        var places = clothes.Current.ToArray();
        var touches = new Touch[count];

        // Models can have other shapes of themselves inside, which only show at times. Those spots say nothing about how the clothes are now.
        var drawn = new bool[count];
        foreach (var spot in clothes.Parts.SelectMany(p => p.Indices))
            drawn[spot] = true;
        skin = skin.Select((s, v) => s && drawn[v]).ToArray();
        void Look()
            => Parallel.For(0, count, v => touches[v] = drawn[v] ? Find(places[v], clothes.Limbs[v]) : default);

        // Fingers are so close together that fabric would jump from one to the next, and gloves can be made for another pose.
        // Hands hardly differ between bodies anyway.
        float Keep(int v)
            => (onBody == null ? 1f : 1f - Fade(onBody[v], 0.2f, 0.8f)) * (1f - Math.Clamp(clothes.Limbs[v].Hand * 2f, 0f, 1f)) * (keepBelow <= 0f ? 1f : 1f - Fade(clothes.Base[v].Y, keepBelow, keepBelow + 0.06f));

        // The arm of this body meets the hand of a glove at the wrist, so the fabric there may have to rise, also where the hand did not have to move.
        // Fingers stay as they were made.
        float Rises(int v)
            => hands == null ? Keep(v) : MathF.Max(MathF.Max(Keep(v), Fade(clothes.Limbs[v].Hand, 0.4f, 0.7f)), Math.Clamp(hands[v].Length() / 0.0002f, 0f, 1f));

        var links = Links(clothes, drawn);
        // Not for shoes: the laces and straps would pull the stiff shoe out of shape.
        var together = keepBelow > 0f ? links : Bridge(clothes, skin, drawn, links, BridgeReach);
        var made = AsMade(clothes, skin, drawn, gap * 0.25f, Math.Clamp(snug * 2f - 1f, 0f, 1f), gap);

        // How high a spot is, counted so that the gap is where it should be.
        float High(int v, float height)
            => float.IsNaN(made[v]) ? height : height - made[v] + gap;

        int Inside()
            => Enumerable.Range(0, count).Count(v => !skin[v] && touches[v].Found && touches[v].Height < -0.0005f && Keep(v) > (hands == null ? 0.99f : 0.01f));

        Look();
        var before = Inside();

        // The skin in the clothes tells exactly how the other body differs from this one, if both use the same texture layout.
        var pinned = new Vector3?[count];
        void Pin()
        {
            for (var v = 0; v < count; v++)
                places[v] = pinned[v] ?? places[v];
        }

        if (hands != null)
        {
            for (var v = 0; v < count; v++)
            {
                places[v] += hands[v];
                if (skin[v])
                    pinned[v] = places[v];
            }
        }
        else if (_skinMap.Match(clothes, places, drawn) is { Length: > 0 } matched)
        {
            // The same skin on the other body, so there is nothing left to guess for these.
            // Only where it agrees with the skin around it: one wrong match would be a dent.
            var all = matched.ToDictionary(m => m.Spot, m => m.Step);
            foreach (var (spot, step) in matched)
            {
                var (sum, size, number) = (Vector3.Zero, 0f, 0);
                foreach (var n in clothes.NeighborsOf(spot))
                {
                    if (all.TryGetValue(n, out var other))
                        (sum, size, number) = (sum + other, size + Vector3.Distance(places[spot], places[n]), number + 1);
                }

                if (Keep(spot) > 0.99f && number > 2 && Vector3.Distance(sum / number, step) < size / number * 0.15f)
                    pinned[spot] = places[spot] + step;
            }

            var known = new PointTree(matched.Select(m => places[m.Spot]).ToArray());
            var steps = new Vector3[count];
            Parallel.For(0, count, v =>
            {
                Span<int> near = stackalloc int[24];
                Span<float> squares = stackalloc float[24];
                var there = known.Nearest(places[v], 0.12f, near, squares);
                var (sum, total, nearest) = (Vector3.Zero, 0f, -1f);
                var edge = there == near.Length ? MathF.Sqrt(squares[there - 1]) : 0.12f;
                for (var i = 0; i < there; i++)
                {
                    var (spot, step) = matched[near[i]];
                    if (!clothes.Limbs[v].Matches(clothes.Limbs[spot]))
                        continue;

                    var distance = MathF.Sqrt(squares[i]);
                    nearest = nearest < 0f ? distance : nearest;
                    var share = MathF.Max(1e-6f, edge - distance) / (edge * (distance + 0.002f));
                    sum += step * (share * share);
                    total += share * share;
                }

                if (total > 0f)
                    steps[v] = sum / total * Fade(nearest, 0.04f, 0.12f);
            });
            for (var v = 0; v < count; v++)
                places[v] += steps[v] * Keep(v);
        }

        for (var round = 0; round < Rounds; round++)
        {
            Look();

            var (amount, lowest) = Amounts(touches, skin, gap, round == 0 ? snug : 0f, round == 0, made, Keep);
            var steps = new Vector3[count];
            Parallel.For(0, count, v =>
            {
                var touch = touches[v];
                if (!touch.Found)
                    return;

                // Layers far above the innermost one, such as a cape, stay where they are.
                var above = High(v, touch.Height) - MathF.Min(High(v, touch.Height), touch.Mix(lowest));
                steps[v] = touch.Mix(_ways) * (touch.Mix(amount) * Fade(above, 0.04f, 0.16f) * Fade(touch.Height, 0.1f, 0.22f));
            });

            for (var soft = 0; soft < 4; soft++)
            {
                var next = new Vector3[count];
                Parallel.For(0, count, v =>
                {
                    var around = links[v];
                    var sum = Vector3.Zero;
                    foreach (var n in around)
                        sum += steps[n];
                    next[v] = around.Length == 0 ? steps[v] : (steps[v] + sum / around.Length) * 0.5f;
                });
                steps = next;
            }

            for (var v = 0; v < count; v++)
                places[v] += steps[v] * Keep(v);
            Pin();
        }

        // The skin in the clothes has to meet the skin of the other body parts, so it goes right onto the body.
        Look();
        for (var v = 0; v < count; v++)
        {
            if (skin[v] && touches[v].Found)
                places[v] += (touches[v].Place - places[v]) * (Fade(MathF.Abs(touches[v].Height), 0.006f, 0.02f) * Keep(v));
        }

        if (original > 0f)
            Calm(clothes, skin, together, places, original);
        Settle(clothes, together, places, original);
        Pin();

        // Evening out can press a few spots back into the body, so lift those gently.
        for (var round = 0; round < 10; round++)
        {
            Look();
            var lift = Lift(clothes, skin, places, made, gap * 0.5f, out var sunk);
            if (round > 2 && sunk == 0 && Inside() == 0)
                break;

            var (amount, _) = Amounts(touches, skin, gap * 0.6f, 0f, false, made, Keep);
            var needs = wide ? null : Needs(clothes, skin, touches, made, gap * 0.6f);
            var steps = new Vector3[count];
            Parallel.For(0, count, v =>
            {
                if (touches[v] is { Found: true, Height: < 0.02f } touch && !skin[v])
                    steps[v] = touch.Mix(_ways) * MathF.Max(MathF.Min(touch.Mix(amount), needs?[v] ?? float.MaxValue), lift[v]);
            });
            for (var soft = 0; soft < 3 + (int)(12f * original); soft++)
            {
                var last = steps;
                var next = new Vector3[count];
                Parallel.For(0, count, v => next[v] = links[v].Length == 0 ? last[v] : (last[v] + links[v].Aggregate(Vector3.Zero, (sum, n) => sum + last[n]) / links[v].Length) * 0.5f);
                steps = next;
            }

            for (var v = 0; v < count; v++)
                places[v] += steps[v] * Keep(v);
            Settle(clothes, together, places, original);
            Pin();
        }

        // Nails and rings on gloves belong to the hand in the gloves, which is not moved either. The same goes for straps on shoes.
        var small = SmallPieces(clothes, skin, links).Where(p => p.Any(v => Keep(v) > 0.01f)).ToList();
        var settled = onBody == null ? null : (Vector3[])places.Clone();
        KeepShape(clothes, skin, small, places);
        if (onBody != null)
        {
            // What hangs on the head or a finger is not for this body, also when it is small.
            foreach (var v in small.Where(p => p.Any(s => onBody[s] < 0.5f)).SelectMany(p => p))
                places[v] = settled![v];
        }

        if (onBody != null || bulky)
            KeepBulky(clothes, skin, links, onBody ?? OnBody(clothes), places, bulky ? 0.25f : 0.5f);

        // Small things on the skin pulled at it while evening out, which leaves dents and pinches. Lay it back there.
        Look();
        var around = new PointTree(small.SelectMany(p => p).Select(v => clothes.Base[v]).ToArray());
        Parallel.For(0, count, v =>
        {
            Span<int> near = stackalloc int[1];
            Span<float> square = stackalloc float[1];
            if (!skin[v] || !touches[v].Found || around.Nearest(clothes.Base[v], 0.02f, near, square) == 0)
                return;

            places[v] += (touches[v].Place - places[v]) * (Fade(MathF.Abs(touches[v].Height), 0.003f, 0.008f) * Fade(MathF.Sqrt(square[0]), 0.01f, 0.02f) * Keep(v));
        });

        // Tights and stockings lie like a second skin. Evening out leaves air below them, so pull them back to how close the maker had them.
        if (onBody == null && !bulky)
        {
            var inSmall = small.SelectMany(p => p).ToHashSet();
            for (var round = 0; round < 3; round++)
            {
                Look();
                Hug(clothes, skin, drawn, links, places, touches, made, inSmall, Keep);
            }
        }

        Pin();
        Look();
        var rise = new float[count];
        Parallel.For(0, count, v =>
        {
            // Evening out and keeping shapes can leave a spot just under the skin.
            if (skin[v] || touches[v] is not { Found: true, Height: > -0.012f } touch || Rises(v) < 0.99f)
                return;

            // Where this body sticks out, it has to be covered, also if the other body had a fold there.
            var open = Vector3.Dot(Vector3.Normalize(touch.Mix(_normals)), Vector3.Normalize(touch.Mix(_ways))) > 0.8f;
            var least = float.IsNaN(made[v]) || open ? gap * 0.25f : MathF.Min(made[v], gap * 0.25f);

            // Skin on jiggle and body mod bones moves in the game, by physics and poses. Leave it room, so it never shows through.
            if (Moving(touch) > 0.2f)
                least = MathF.Max(least, MovingRoom);
            if (touch.Height < least && (least > 0f || touch.Height > -0.006f))
                rise[v] = least - touch.Height;

            // Bodies can have skin in layers, so the closest one is not always the one that shows.
            if (Above(places[v], touch.Mix(_ways), clothes.Limbs[v]) is > 0f and var above)
                rise[v] = MathF.Max(rise[v], above + gap * 0.25f);
        });
        Cover(clothes, skin, places, made, gap * 0.25f, rise, Rises);
        for (var soft = 0; soft < 5 + (int)(12f * original); soft++)
        {
            var last = rise;
            rise = new float[count];
            Parallel.For(0, count, v => rise[v] = skin[v] || links[v].Length == 0 ? last[v] : MathF.Max(last[v], links[v].Sum(n => last[n]) / links[v].Length));
        }

        Parallel.For(0, count, v =>
        {
            if (rise[v] > 0f && touches[v].Found && !skin[v])
                places[v] += touches[v].Mix(_ways) * (rise[v] * Rises(v));
        });
        var unlayered = (Vector3[])places.Clone();
        Layer(clothes, skin, drawn, links, places, Keep, original);

        // Threads and buttons go along as a whole.
        foreach (var piece in small)
        {
            var step = piece.Aggregate(Vector3.Zero, (sum, v) => sum + places[v] - unlayered[v]) / piece.Length;
            foreach (var v in piece)
                places[v] = unlayered[v] + step;
        }

        Look();
        if (hands == null)
            JoinSkin(clothes, skin, places, touches, Keep);
        else
            Pin();
        Look();

        var offsets = new Vector3[count];
        for (var v = 0; v < count; v++)
        {
            var offset = places[v] - clothes.Base[v];
            var length = offset.Length();
            offsets[v] = !float.IsFinite(length) ? clothes.Offsets[v] : length > MaxMove ? offset * (MaxMove / length) : length < 2e-5f ? Vector3.Zero : offset;
        }

        // The other shapes go along with the spots they take the place of.
        var visible = Enumerable.Range(0, count).Where(v => drawn[v]).ToArray();
        var visibleTree = new PointTree(visible.Select(v => clothes.Base[v]).ToArray());
        var twins = new int[count];
        Array.Fill(twins, -1);
        for (var m = 0; m < clothes.Models.Count; m++)
        {
            foreach (var (other, shown) in clothes.Models[m].Twins)
                twins[clothes.Joined[m][other]] = clothes.Joined[m][shown];
        }

        Parallel.For(0, count, v =>
        {
            if (drawn[v])
                return;

            Span<int> near = stackalloc int[1];
            Span<float> square = stackalloc float[1];
            if (twins[v] >= 0 && drawn[twins[v]])
                offsets[v] = offsets[twins[v]];
            else if (visibleTree.Nearest(clothes.Base[v], 0.05f, near, square) > 0)
                offsets[v] = offsets[visible[near[0]]];
        });

        return new SculptFitResult(offsets, before, Inside());
    }

    /// <summary>Triangles to find the closest place on.</summary>
    private sealed class Surface
    {
        private readonly Vector3[] _places;
        private readonly int[] _spots;
        private readonly Dictionary<int, List<int>> _corners = new();
        private readonly int[] _triangles;
        private readonly PointTree _tree;

        public Surface(int[] triangles, Vector3[] places)
        {
            (_triangles, _places) = (triangles, places);
            for (var i = 0; i < triangles.Length; i++)
            {
                if (!_corners.TryGetValue(triangles[i], out var list))
                    _corners[triangles[i]] = list = new List<int>();
                list.Add(i / 3 * 3);
            }

            _spots = _corners.Keys.ToArray();
            _tree = new PointTree(_spots.Select(s => places[s]).ToArray());
        }

        public bool Closest(Vector3 place, float reach, out Vector3 there, out int triangle)
        {
            Span<int> near = stackalloc int[8];
            Span<float> squares = stackalloc float[8];
            (there, triangle) = (default, -1);
            var best = float.MaxValue;
            for (var i = _tree.Nearest(place, reach, near, squares) - 1; i >= 0; i--)
            {
                foreach (var t in _corners[_spots[near[i]]])
                {
                    var (a, b, c) = (_places[_triangles[t]], _places[_triangles[t + 1]], _places[_triangles[t + 2]]);
                    var share = ClosestShare(place, a, b, c);
                    var found = a * share.X + b * share.Y + c * share.Z;
                    if (Vector3.DistanceSquared(place, found) is var square && square < best)
                        (best, there, triangle) = (square, found, t);
                }
            }

            return triangle >= 0;
        }
    }

    /// <summary>Keeps garments that are worn over others on the outside, such as shorts over tights. Every mesh of the model counts as a garment.</summary>
    private void Layer(SculptMesh clothes, bool[] skin, bool[] drawn, int[][] links, Vector3[] places, Func<int, float> keep, float original)
    {
        const float margin = 0.0008f;
        const float deep = 0.012f;
        var count = places.Length;

        // With a garment below them, clothes often show another shape of themselves. That is the one that has to lie right.
        var other = new Vector3[count];
        var garments = new Dictionary<int, List<int>>();
        for (var m = 0; m < clothes.Models.Count; m++)
        {
            var (model, joined) = (clothes.Models[m], clothes.Joined[m]);
            if (model.Meshes.Length != joined.Length)
                continue;

            foreach (var (twin, shown) in model.Twins)
                other[joined[shown]] = clothes.Base[joined[twin]] - clothes.Base[joined[shown]];
            for (var i = 0; i + 2 < model.Indices.Length; i += 3)
            {
                var (a, b, c) = (joined[model.Indices[i]], joined[model.Indices[i + 1]], joined[model.Indices[i + 2]]);
                if (a == b || b == c || a == c || model.IsSkin[model.Indices[i]])
                    continue;

                if (!garments.TryGetValue(model.Meshes[model.Indices[i]], out var list))
                    garments[model.Meshes[model.Indices[i]]] = list = new List<int>();
                list.AddRange([a, b, c]);
            }
        }

        if (garments.Count is < 2 or > 12)
            return;

        var triangles = garments.Values.Select(g => g.ToArray()).ToArray();
        var spots = triangles.Select(t => t.Distinct().ToArray()).ToArray();
        var ways = new Vector3[count];
        Parallel.For(0, count, v =>
        {
            if (drawn[v] && !skin[v] && Find(places[v], clothes.Limbs[v]) is { Found: true } touch && touch.Mix(_ways) is var way && way.LengthSquared() > 0.01f)
                ways[v] = Vector3.Normalize(way);
        });

        // Above or below, but not beside it.
        static bool Over(Vector3 place, Vector3 there, Vector3 way, out float height)
        {
            height = Vector3.Dot(place - there, way);
            return way != Vector3.Zero && (place - there - way * height).Length() < 0.001f + MathF.Abs(height) * 0.5f;
        }

        // The left leg of the one has nothing to do with the right leg of the other.
        bool Same(int one, int two)
            => clothes.Limbs[one].Matches(clothes.Limbs[two]) && MathF.Sign(clothes.Base[one].X) * MathF.Sign(clothes.Base[two].X) >= 0 && Vector3.Dot(ways[one], ways[two]) > 0.3f;

        // Which is worn over which, as the maker had it.
        var start = new Vector3[count];
        for (var v = 0; v < count; v++)
            start[v] = clothes.Base[v] + other[v];
        var surfaces = triangles.Select(t => new Surface(t, start)).ToArray();
        var pairs = new List<(int Outer, int Inner)>();
        for (var a = 0; a < spots.Length; a++)
        for (var b = 0; b < a; b++)
        {
            var (above, below) = (0, 0);
            Parallel.ForEach(spots[a], v =>
            {
                if (!surfaces[b].Closest(start[v], 0.02f, out var there, out _) || !Over(start[v], there, ways[v], out var height))
                    return;

                if (height > 0.0002f)
                    System.Threading.Interlocked.Increment(ref above);
                else if (height < -0.0002f)
                    System.Threading.Interlocked.Increment(ref below);
            });
            if (above + below < 30)
                continue;
            if (above > 2.5f * below)
                pairs.Add((a, b));
            else if (below > 2.5f * above)
                pairs.Add((b, a));
        }

        for (var round = 0; round < 10; round++)
        {
            var worst = 0f;
            foreach (var (outer, inner) in pairs)
            {
                var now = new Vector3[count];
                for (var v = 0; v < count; v++)
                    now[v] = places[v] + other[v];
                var (over, under) = (new Surface(triangles[outer], now), new Surface(triangles[inner], now));
                var need = new float[count];
                Parallel.ForEach(spots[outer], v =>
                {
                    if (under.Closest(now[v], 0.02f, out var there, out var t) && Same(v, triangles[inner][t]) && Over(now[v], there, ways[v], out var height) && height is > -deep and < margin)
                        need[v] = margin - height;
                });
                var pushes = new (int Triangle, float Need)[spots[inner].Length];
                Parallel.For(0, pushes.Length, i =>
                {
                    var v = spots[inner][i];
                    pushes[i] = over.Closest(now[v], 0.02f, out var there, out var t) && Same(v, triangles[outer][t]) && Over(now[v], there, ways[v], out var height) && height is > -margin and < deep ? (t, margin + height) : (-1, 0f);
                });
                foreach (var (t, push) in pushes.Where(p => p.Triangle >= 0))
                {
                    for (var corner = 0; corner < 3; corner++)
                        need[triangles[outer][t + corner]] = MathF.Max(need[triangles[outer][t + corner]], push);
                }

                var pushed = spots[outer].Where(v => need[v] > 0.0001f).ToArray();
                if (pushed.Length == 0)
                    continue;

                // All of the fabric around it goes along, also the other side of thick fabric.
                worst = MathF.Max(worst, pushed.Max(v => need[v]));
                var tree = new PointTree(pushed.Select(v => now[v]).ToArray());
                var steps = new float[count];
                Parallel.ForEach(spots[outer], v =>
                {
                    Span<int> near = stackalloc int[48];
                    Span<float> squares = stackalloc float[48];
                    for (var i = tree.Nearest(now[v], 0.03f, near, squares) - 1; i >= 0; i--)
                    {
                        if (Same(v, pushed[near[i]]))
                            steps[v] = MathF.Max(steps[v], need[pushed[near[i]]] * Fade(MathF.Sqrt(squares[i]), 0.004f, 0.03f));
                    }
                });
                for (var soft = 0; soft < 6 + (int)(14f * original); soft++)
                {
                    var last = steps;
                    var next = new float[count];
                    Parallel.ForEach(spots[outer], v => next[v] = links[v].Length == 0 ? last[v] : (last[v] + links[v].Sum(n => last[n]) / links[v].Length) * 0.5f);
                    steps = next;
                }

                foreach (var v in spots[outer])
                {
                    if (!skin[v])
                        places[v] += ways[v] * (steps[v] * keep(v));
                }
            }

            if (worst < 0.0002f)
                break;
        }
    }

    /// <summary>Pulls fabric that is skintight down to the skin. Only the fabric moves, and only towards the body.</summary>
    private void Hug(SculptMesh clothes, bool[] skin, bool[] drawn, int[][] links, Vector3[] places, Touch[] touches, float[] made, HashSet<int> small, Func<int, float> keep)
    {
        const float tight = 0.005f;
        const float second = 0.0015f;
        const float most = 0.025f;
        var count = places.Length;
        var normals = new Vector3[count];
        foreach (var (_, indices) in clothes.Parts)
        {
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                var (a, b, c) = (indices[i], indices[i + 1], indices[i + 2]);
                var normal = Vector3.Cross(places[b] - places[a], places[c] - places[a]);
                (normals[a], normals[b], normals[c]) = (normals[a] + normal, normals[b] + normal, normals[c] + normal);
            }
        }

        // How much the fabric runs along the skin, from 0 to 1. Folds and loose cloth do not.
        var along = new float[count];
        Parallel.For(0, count, v =>
        {
            if (drawn[v] && !skin[v] && touches[v].Found && normals[v].LengthSquared() > 0f)
                along[v] = MathF.Abs(Vector3.Dot(Vector3.Normalize(normals[v]), Vector3.Normalize(touches[v].Mix(_normals))));
        });

        // Only parts that are skintight as a whole. A skirt that touches the hip somewhere keeps its folds.
        // Makers often cut the skin below tights away. Then a part that follows the body everywhere is taken for skintight.
        var like = new bool[count];
        var seen = new bool[count];
        for (var v = 0; v < count; v++)
        {
            if (seen[v] || !drawn[v] || skin[v])
                continue;

            var part = new List<int> { v };
            seen[v] = true;
            for (var i = 0; i < part.Count; i++)
            {
                foreach (var n in clothes.NeighborsOf(part[i]))
                {
                    if (!seen[n] && drawn[n] && !skin[n])
                    {
                        seen[n] = true;
                        part.Add(n);
                    }
                }
            }

            var on = part.Where(i => touches[i].Found).ToList();
            if (on.Count < 300 || on.Count < part.Count * 0.9f)
                continue;

            var ways = on.Select(i => along[i]).Order().ToArray();
            var measured = on.Where(i => !float.IsNaN(made[i])).ToList();
            if (measured.Count > on.Count * 0.5f)
            {
                if (ways[ways.Length / 2] > 0.97f && measured.Count(i => made[i] <= tight) > measured.Count * 0.75f)
                {
                    foreach (var i in part)
                        like[i] = true;
                }

                continue;
            }

            var heights = on.Select(i => touches[i].Height).Order().ToArray();
            if (ways[ways.Length / 2] < 0.985f || ways[ways.Length / 10] < 0.9f || heights[heights.Length / 2] > 0.008f)
                continue;

            foreach (var i in part)
                like[i] = true;
        }

        var pull = new float[count];
        var sure = new bool[count];
        Parallel.For(0, count, v =>
        {
            if (!drawn[v] || skin[v] || small.Contains(v) || touches[v] is not { Found: true } touch || along[v] < 0.6f)
                return;

            var known = !float.IsNaN(made[v]);
            if (!like[v] || known && made[v] > tight)
                return;

            // Over a fold of the body the fabric goes straight across.
            if (along[v] < 0.9f || Vector3.Dot(Vector3.Normalize(touch.Mix(_normals)), Vector3.Normalize(touch.Mix(_ways))) < 0.9f)
                return;

            sure[v] = true;
            pull[v] = Math.Clamp(touch.Height - (known ? MathF.Max(made[v], 0.0005f) : second), 0f, most);
        });

        // A single spot that would go much deeper than the fabric around it is a pit, such as a fold or a hole in the body.
        for (var even = 0; even < 4; even++)
        {
            var last = pull;
            pull = new float[count];
            Parallel.For(0, count, v =>
            {
                var sum = 0f;
                foreach (var n in links[v])
                    sum += last[n];
                pull[v] = links[v].Length == 0 ? 0f : MathF.Min(last[v], sum / links[v].Length * 1.1f + 0.0002f);
            });
        }

        for (var soft = 0; soft < 10; soft++)
        {
            var last = pull;
            pull = new float[count];
            Parallel.For(0, count, v =>
            {
                if (skin[v] || links[v].Length == 0)
                    return;

                var sum = 0f;
                foreach (var n in links[v])
                    sum += last[n];
                var mean = sum / links[v].Length;
                pull[v] = sure[v] ? (last[v] + mean) * 0.5f : mean * 0.8f;
            });
        }

        Parallel.For(0, count, v =>
        {
            if (pull[v] > 0f && touches[v].Found)
                places[v] -= touches[v].Mix(_ways) * (MathF.Min(pull[v], MathF.Max(0f, touches[v].Height)) * keep(v));
        });
    }

    /// <summary>
    /// How high every spot of the clothes lies above the skin they were made for, or NaN where that is not known.
    /// </summary>
    private static float[] AsMade(SculptMesh clothes, bool[] skin, bool[] drawn, float least, float tighter, float gap)
    {
        var made = new float[clothes.Base.Length];
        Array.Fill(made, float.NaN);
        var parts = clothes.Models.Where(m => m.IsSkin.Length > 0 && m.IsSkin.All(s => s)).ToList();
        if (parts.Count == 0 || parts.Count == clothes.Models.Count || parts.Sum(p => p.Indices.Length) < 300)
            return made;

        var own = new SculptFit(new SculptMesh(parts), false);
        if (own.IsEmpty)
            return made;

        Parallel.For(0, made.Length, v =>
        {
            if (!drawn[v] || skin[v] || own.Find(clothes.Base[v], clothes.Limbs[v]) is not { Found: true } touch || touch.Height is < -0.06f or > 0.06f)
                return;

            // Where the maker cut the skin away, the closest skin is somewhere beside it and says nothing.
            var away = clothes.Base[v] - touch.Place;
            if (away.Length() > 0.002f && MathF.Abs(Vector3.Dot(Vector3.Normalize(away), Vector3.Normalize(touch.Mix(own._normals)))) < 0.7f)
                return;

            // Fabric over a deep fold counts as inside the body, while it is just where it should be. On open skin it really is inside: a mistake of the maker.
            var open = Vector3.Dot(Vector3.Normalize(touch.Mix(own._normals)), Vector3.Normalize(touch.Mix(own._ways))) > 0.8f;
            var height = touch.Height < -0.002f && !open ? touch.Height : MathF.Max(touch.Height, least);
            made[v] = height > gap ? height + (gap - height) * tighter : height;
        });
        return made;
    }

    /// <summary>
    /// How far every spot has to rise so the fabric between the spots is above the skin too. Small bumps of the body can stick out
    /// through the middle of a triangle while all its corners are fine.
    /// </summary>
    private float[] Lift(SculptMesh clothes, bool[] skin, Vector3[] places, float[] made, float gap, out int sunk)
    {
        var lift = new float[places.Length];
        var below = 0;
        foreach (var (_, indices) in clothes.Parts)
        {
            var needs = new float[indices.Length / 3];
            Parallel.For(0, needs.Length, t =>
            {
                var (a, b, c) = (indices[t * 3], indices[t * 3 + 1], indices[t * 3 + 2]);
                var (pa, pb, pc) = (places[a], places[b], places[c]);
                var longest = MathF.Max(Vector3.Distance(pa, pb), MathF.Max(Vector3.Distance(pb, pc), Vector3.Distance(pc, pa)));
                if (skin[a] || skin[b] || skin[c] || longest is < 0.003f or > 0.08f || Vector3.Dot(Vector3.One, new Vector3(clothes.Limbs[a].Hand, clothes.Limbs[b].Hand, clothes.Limbs[c].Hand)) > 0f)
                    return;

                var least = float.IsNaN(made[a] + made[b] + made[c]) ? gap : MathF.Min(gap, MathF.Min(made[a], MathF.Min(made[b], made[c])));
                foreach (var place in (ReadOnlySpan<Vector3>)[(pa + pb + pc) / 3f, (pa + pb) * 0.5f, (pb + pc) * 0.5f, (pc + pa) * 0.5f])
                {
                    if (Find(place, clothes.Limbs[a]) is { Found: true, Height: > -0.02f } touch && touch.Height < least && !_rim[touch.A])
                        needs[t] = MathF.Max(needs[t], least - touch.Height);
                }
            });

            for (var t = 0; t < needs.Length; t++)
            {
                if (needs[t] > gap)
                    below++;
                for (var corner = 0; corner < 3; corner++)
                    lift[indices[t * 3 + corner]] = MathF.Max(lift[indices[t * 3 + corner]], needs[t]);
            }
        }

        sunk = below;
        return lift;
    }

    /// <summary>The neighbors of every spot, also those it only touches: the two sides of thick fabric, or a seam that is not joined.</summary>
    private static int[][] Links(SculptMesh clothes, bool[] drawn)
    {
        var tree = new PointTree(clothes.Base);
        var links = new int[clothes.Base.Length][];
        Parallel.For(0, links.Length, v =>
        {
            Span<int> near = stackalloc int[10];
            Span<float> squares = stackalloc float[10];
            var there = tree.Nearest(clothes.Base[v], 0.0025f, near, squares);
            var all = new List<int>(clothes.NeighborsOf(v).ToArray());
            for (var i = 0; i < there; i++)
            {
                if (near[i] != v && drawn[v] && drawn[near[i]] && !all.Contains(near[i]) && clothes.Limbs[v].Matches(clothes.Limbs[near[i]]))
                    all.Add(near[i]);
            }

            links[v] = all.ToArray();
        });
        return links;
    }

    /// <summary>The same links, and for every spot also the closest ones of other parts of the garment, so parts that lie on each other move together.</summary>
    private static int[][] Bridge(SculptMesh clothes, bool[] skin, bool[] drawn, int[][] links, float reach)
    {
        var count = clothes.Base.Length;
        var owner = new int[count];
        Array.Fill(owner, -1);
        var open = new Stack<int>();
        for (var first = 0; first < count; first++)
        {
            if (owner[first] >= 0 || skin[first] || !drawn[first])
                continue;

            owner[first] = first;
            open.Push(first);
            while (open.TryPop(out var v))
            {
                foreach (var n in clothes.NeighborsOf(v))
                {
                    if (skin[n] || !drawn[n] || owner[n] >= 0)
                        continue;

                    owner[n] = first;
                    open.Push(n);
                }
            }
        }

        var fabric = Enumerable.Range(0, count).Where(v => owner[v] >= 0).ToArray();
        var tree = new PointTree(fabric.Select(v => clothes.Base[v]).ToArray());
        var bridged = new int[count][];
        Parallel.For(0, count, v =>
        {
            bridged[v] = links[v];
            if (owner[v] < 0 || links[v].Length == 0)
                return;

            Span<int> near = stackalloc int[64];
            Span<float> squares = stackalloc float[64];
            var there = tree.Nearest(clothes.Base[v], reach, near, squares);
            var others = new List<int>();
            for (var i = 0; i < there && others.Count < 3; i++)
            {
                var n = fabric[near[i]];
                if (owner[n] != owner[v] && !links[v].Contains(n) && clothes.Limbs[v].Matches(clothes.Limbs[n]))
                    others.Add(n);
            }

            if (others.Count > 0)
                bridged[v] = [.. links[v], .. others];
        });
        return bridged;
    }

    /// <summary>Lets the fabric move in wide, calm waves only, so its own folds and lines come along as they are.</summary>
    private static void Calm(SculptMesh clothes, bool[] skin, int[][] links, Vector3[] places, float original)
    {
        var count = places.Length;
        var moved = new Vector3[count];
        for (var v = 0; v < count; v++)
            moved[v] = places[v] - clothes.Base[v];

        // Fabric with many spots needs more rounds to even out over the same distance.
        var rounds = new float[count];
        Parallel.For(0, count, v =>
        {
            var size = 0f;
            foreach (var n in links[v])
                size += Vector3.Distance(clothes.Base[v], clothes.Base[n]) / links[v].Length;
            var steps = CalmReach / MathF.Max(size, 1e-4f);
            rounds[v] = Math.Clamp(2f * steps * steps, CalmRounds, MostCalmRounds);
        });
        for (var soft = 0; soft < 10; soft++)
        {
            var last = rounds;
            var next = new float[count];
            Parallel.For(0, count, v => next[v] = links[v].Length == 0 ? last[v] : (last[v] + links[v].Sum(n => last[n]) / links[v].Length) * 0.5f);
            rounds = next;
        }

        for (var round = (int)MathF.Round(rounds.DefaultIfEmpty().Max() * original); round > 0; round--)
        {
            var last = moved;
            var next = new Vector3[count];
            Parallel.For(0, count, v =>
            {
                var sum = Vector3.Zero;
                foreach (var n in links[v])
                    sum += last[n];

                // The skin has to stay on the body.
                next[v] = skin[v] || links[v].Length < 2 || round > rounds[v] * original ? last[v] : (last[v] + sum / links[v].Length) * 0.5f;
            });
            moved = next;
        }

        for (var v = 0; v < count; v++)
            places[v] = clothes.Base[v] + moved[v];
    }

    /// <summary>Finds skin that sticks out through the fabric between its spots, and how far the fabric has to rise there.</summary>
    private void Cover(SculptMesh clothes, bool[] skin, Vector3[] places, float[] made, float gap, float[] rise, Func<int, float> keep)
    {
        var fabric = clothes.Parts.SelectMany(p => p.Indices.Chunk(3)).Where(t => !t.Any(v => skin[v] || keep(v) < 0.99f || made[v] < -0.001f)).SelectMany(t => t).ToArray();
        if (fabric.Length == 0)
            return;

        var surface = new Surface(fabric, places);
        var found = new (int Triangle, float Need)[_places.Length];
        Parallel.For(0, found.Length, i =>
        {
            found[i] = (-1, 0f);
            if (_rim[i] || _ways[i] == Vector3.Zero || !surface.Closest(_places[i], 0.012f, out var there, out var t) || !clothes.Limbs[fabric[t]].Matches(_limbs[i]))
                return;

            var height = Vector3.Dot(_places[i] - there, _ways[i]);
            if (height > -gap && (_places[i] - there - _ways[i] * height).Length() < 0.0005f + MathF.Abs(height) * 0.5f)
                found[i] = (t, height + gap);
        });
        foreach (var (t, need) in found.Where(f => f.Triangle >= 0))
        {
            for (var corner = 0; corner < 3; corner++)
                rise[fabric[t + corner]] = MathF.Max(rise[fabric[t + corner]], need);
        }
    }

    /// <summary>Evens out spots that moved very differently from those around them, or the fabric would get jagged there.</summary>
    private static void Settle(SculptMesh clothes, int[][] links, Vector3[] places, float original)
    {
        var count = places.Length;
        var moved = new Vector3[count];
        var size = new float[count];
        for (var v = 0; v < count; v++)
        {
            moved[v] = places[v] - clothes.Base[v];
            foreach (var n in links[v])
                size[v] += Vector3.Distance(clothes.Base[v], clothes.Base[n]) / links[v].Length;
        }

        var share = 0.12f - 0.07f * original;
        for (var round = 0; round < 60; round++)
        {
            var next = new Vector3[count];
            var changed = 0;
            Parallel.For(0, count, v =>
            {
                next[v] = moved[v];
                if (links[v].Length < 2)
                    return;

                var sum = Vector3.Zero;
                foreach (var n in links[v])
                    sum += moved[n];
                var middle = sum / links[v].Length;
                var apart = Vector3.Distance(middle, moved[v]);
                var allowed = MathF.Max(0.0001f, size[v] * share);
                if (apart <= allowed)
                    return;

                next[v] = Vector3.Lerp(middle, moved[v], allowed / apart * 0.8f);
                System.Threading.Interlocked.Increment(ref changed);
            });
            moved = next;
            if (changed == 0)
                break;
        }

        for (var v = 0; v < count; v++)
            places[v] = clothes.Base[v] + moved[v];
    }

    /// <summary>
    /// How far fabric has to rise for itself or for the fabric right next to it. Everything over the same skin shares one amount,
    /// so without this a bra that has to rise a lot takes the edge of a corset below it along and bends it.
    /// </summary>
    private static float[] Needs(SculptMesh clothes, bool[] skin, Touch[] touches, float[] made, float gap)
    {
        var needs = new float[touches.Length];
        for (var v = 0; v < needs.Length; v++)
        {
            if (!skin[v] && touches[v].Found)
                needs[v] = (float.IsNaN(made[v]) ? gap : made[v]) - touches[v].Height;
        }

        var low = Enumerable.Range(0, needs.Length).Where(v => needs[v] > 0f).ToArray();
        var tree = new PointTree(low.Select(v => clothes.Base[v]).ToArray());
        var most = new float[needs.Length];
        Parallel.For(0, most.Length, v =>
        {
            Span<int> near = stackalloc int[24];
            Span<float> squares = stackalloc float[24];
            var there = tree.Nearest(clothes.Base[v], 0.012f, near, squares);
            for (var i = 0; i < there; i++)
                most[v] = MathF.Max(most[v], needs[low[near[i]]] * Fade(MathF.Sqrt(squares[i]), 0.004f, 0.012f));
        });
        return most;
    }

    /// <summary>How far the clothes have to move outwards at every spot of the body, and how high the innermost layer is there.</summary>
    private (float[] Amount, float[] Lowest) Amounts(Touch[] touches, bool[] skin, float gap, float snug, bool useSkin, float[] made, Func<int, float> keep)
    {
        var size = _places.Length;
        var found = new float[size];
        var (skinSum, skinCount) = (new float[size], new int[size]);
        var fromMaker = new bool[size];
        Array.Fill(found, float.MaxValue);
        for (var v = 0; v < touches.Length; v++)
        {
            var touch = touches[v];
            if (!touch.Found)
                continue;

            foreach (var corner in (ReadOnlySpan<int>)[touch.A, touch.B, touch.C])
            {
                if (_rim[corner])
                    continue;

                if (!skin[v])
                {
                    // How the maker laid it on the skin is how it should lie here as well.
                    var high = float.IsNaN(made[v]) ? touch.Height : touch.Height - made[v] + gap;
                    fromMaker[corner] |= !float.IsNaN(made[v]);

                    // What stays where it is, such as the lower part of a shoe, would push the fabric around it further out every round.
                    if (high < gap)
                        high = gap - (gap - high) * keep(v);
                    found[corner] = MathF.Min(found[corner], high);
                }
                else if (useSkin && MathF.Abs(touch.Height) < SkinReach)
                {
                    skinSum[corner] += touch.Height;
                    skinCount[corner]++;
                }
            }
        }

        // The innermost layer of a small patch counts for the whole patch, so folds stay folds.
        var lowest = new float[size];
        Parallel.For(0, size, b =>
        {
            Span<int> near = stackalloc int[24];
            Span<float> squares = stackalloc float[24];
            var there = _tree.Nearest(_places[b], PatchSize, near, squares);
            lowest[b] = found[b];
            for (var i = 0; i < there; i++)
            {
                if (_limbs[b].Matches(_limbs[near[i]]))
                    lowest[b] = MathF.Min(lowest[b], found[near[i]]);
            }
        });

        var amount = new float[size];
        var push = new float[size];
        var known = new bool[size];
        for (var b = 0; b < size; b++)
        {
            push[b] = float.MinValue;
            var covered = lowest[b] < float.MaxValue;
            if (covered)
            {
                known[b] = true;
                var need = gap - lowest[b];
                if (need >= 0f)
                    amount[b] = push[b] = need;
                else if (fromMaker[b])
                    amount[b] = useSkin ? need * Fade(-need, 0.01f, 0.04f) : 0f;
                else
                    amount[b] = need * snug * Fade(lowest[b], 0.03f, 0.08f);
            }

            if (skinCount[b] > 0)
            {
                var wanted = -skinSum[b] / skinCount[b];
                amount[b] = covered ? MathF.Max(wanted, gap - lowest[b]) : wanted;
                known[b] = true;
            }
        }

        // Where nothing is known, the closest known spots decide.
        for (var round = 0; round < 24; round++)
        {
            var reached = new List<(int Spot, float Value)>();
            for (var b = 0; b < size; b++)
            {
                if (known[b])
                    continue;

                var (sum, total) = (0f, 0);
                foreach (var n in _neighbors[b])
                {
                    if (known[n])
                        (sum, total) = (sum + amount[n], total + 1);
                }

                if (total > 0)
                    reached.Add((b, sum / total * 0.95f));
            }

            foreach (var (spot, value) in reached)
                (known[spot], amount[spot]) = (true, value);
        }

        for (var round = 0; round < 12; round++)
        {
            var next = new float[size];
            Parallel.For(0, size, b =>
            {
                var around = _neighbors[b];
                var sum = 0f;
                foreach (var n in around)
                    sum += amount[n];
                next[b] = MathF.Max(push[b], around.Length == 0 ? amount[b] : (amount[b] + sum / around.Length) * 0.5f);
            });
            amount = next;
        }

        for (var b = 0; b < size; b++)
        {
            if (lowest[b] == float.MaxValue)
                lowest[b] = 0f;
        }

        return (amount, lowest);
    }

    /// <summary>Finds the same spot of skin on another body, by its place on the texture.</summary>
    private sealed class SkinMap
    {
        private const int Cells = 256;
        private const float MaxDistance = 0.15f;

        private readonly Dictionary<(int, int), List<(int A, int B, int C)>> _cells = new();
        private readonly List<(Vector2 Texture, Vector3 Place, LimbShare Limb)> _points = new();

        public SkinMap(SculptMesh body, bool sculpted, bool[] hidden)
        {
            for (var m = 0; m < body.Models.Count; m++)
            {
                var (model, joined) = (body.Models[m], body.Joined[m]);
                if (SculptMesh.GroupOf(model.Group) != SculptGroup.Body || model.Texture.Length != joined.Length)
                    continue;

                var start = _points.Count;
                var texture = FirstTile(model);
                for (var v = 0; v < joined.Length; v++)
                    _points.Add((texture[v], sculpted ? body.Current[joined[v]] : body.Base[joined[v]], body.Limbs[joined[v]]));

                for (var i = 0; i + 2 < model.Indices.Length; i += 3)
                {
                    var (a, b, c) = (model.Indices[i], model.Indices[i + 1], model.Indices[i + 2]);
                    if (!model.IsSkin[a] || hidden[joined[a]] || hidden[joined[b]] || hidden[joined[c]])
                        continue;

                    var (ta, tb, tc) = (texture[a], texture[b], texture[c]);
                    var (low, high) = (Vector2.Min(Vector2.Min(ta, tb), tc), Vector2.Max(Vector2.Max(ta, tb), tc));
                    if (!((high - low).Length() < 0.25f))
                        continue;

                    for (var x = Cell(low.X); x <= Cell(high.X); x++)
                    for (var y = Cell(low.Y); y <= Cell(high.Y); y++)
                    {
                        if (!_cells.TryGetValue((x, y), out var list))
                            _cells[(x, y)] = list = new List<(int, int, int)>();
                        list.Add((start + a, start + b, start + c));
                    }
                }
            }
        }

        /// <summary>The texture repeats, and some mods use the copy next to the first one. It shows the same skin.</summary>
        private static Vector2[] FirstTile(ViewerModelPart model)
        {
            var texture = (Vector2[])model.Texture.Clone();
            var moved = new bool[texture.Length];
            for (var i = 0; i + 2 < model.Indices.Length; i += 3)
            {
                var (a, b, c) = (model.Indices[i], model.Indices[i + 1], model.Indices[i + 2]);
                var middle = (model.Texture[a] + model.Texture[b] + model.Texture[c]) / 3f;
                var tile = new Vector2(MathF.Floor(middle.X), MathF.Floor(middle.Y));
                foreach (var v in (ReadOnlySpan<int>)[a, b, c])
                {
                    if (!moved[v])
                        (texture[v], moved[v]) = (texture[v] - tile, true);
                }
            }

            return texture;
        }

        private static int Cell(float value)
            => (int)MathF.Floor(value * Cells);

        /// <summary>The way from the skin in these clothes to the same skin on the body. Empty if the textures have another layout.</summary>
        public (int Spot, Vector3 Step)[] Match(SculptMesh clothes, Vector3[] places, bool[] drawn)
        {
            var steps = new Dictionary<int, Vector3>();
            var skin = new HashSet<int>();
            for (var m = 0; m < clothes.Models.Count; m++)
            {
                var (model, joined) = (clothes.Models[m], clothes.Joined[m]);
                if (model.Texture.Length != joined.Length)
                    continue;

                var texture = FirstTile(model);
                for (var v = 0; v < joined.Length; v++)
                {
                    var spot = joined[v];
                    if (!model.IsSkin[v] || !drawn[spot])
                        continue;

                    skin.Add(spot);
                    if (Find(texture[v], places[spot], clothes.Limbs[spot]) is { } place
                        && (!steps.TryGetValue(spot, out var known) || (place - places[spot]).LengthSquared() < known.LengthSquared()))
                        steps[spot] = place - places[spot];
                }
            }

            if (skin.Count < 50 || steps.Count < skin.Count * 0.6f)
                return [];

            // With another layout the matches are scattered all over, so neighbors would fly apart.
            var (apart, pairs) = (0, 0);
            foreach (var (spot, step) in steps)
            {
                foreach (var n in clothes.NeighborsOf(spot))
                {
                    if (!steps.TryGetValue(n, out var other))
                        continue;

                    pairs++;
                    if (Vector3.Distance(step, other) > 0.004f + Vector3.Distance(places[spot], places[n]))
                        apart++;
                }
            }

            if (pairs == 0 || apart > pairs * 0.05f)
                return [];

            // Single wrong matches stand out from the skin around them.
            var all = steps.Select(s => (Spot: s.Key, Step: s.Value)).ToArray();
            var tree = new PointTree(all.Select(s => places[s.Spot]).ToArray());
            var fits = new bool[all.Length];
            Parallel.For(0, all.Length, i =>
            {
                Span<int> near = stackalloc int[13];
                Span<float> squares = stackalloc float[13];
                var there = tree.Nearest(places[all[i].Spot], 0.05f, near, squares);
                Span<float> x = stackalloc float[there];
                Span<float> y = stackalloc float[there];
                Span<float> z = stackalloc float[there];
                for (var n = 0; n < there; n++)
                    (x[n], y[n], z[n]) = (all[near[n]].Step.X, all[near[n]].Step.Y, all[near[n]].Step.Z);
                x.Sort();
                y.Sort();
                z.Sort();
                fits[i] = Vector3.Distance(all[i].Step, new Vector3(x[there / 2], y[there / 2], z[there / 2])) < 0.012f;
            });
            return all.Where((_, i) => fits[i]).ToArray();
        }

        private Vector3? Find(Vector2 texture, Vector3 place, in LimbShare limb)
        {
            if (!float.IsFinite(texture.X + texture.Y) || !_cells.TryGetValue((Cell(texture.X), Cell(texture.Y)), out var list))
                return null;

            Vector3? found = null;
            var best = MaxDistance;
            foreach (var (a, b, c) in list)
            {
                var (pa, pb, pc) = (_points[a], _points[b], _points[c]);
                var (ab, ac, ap) = (pb.Texture - pa.Texture, pc.Texture - pa.Texture, texture - pa.Texture);
                var size = ab.X * ac.Y - ab.Y * ac.X;
                if (MathF.Abs(size) < 1e-14f)
                    continue;

                var second = (ap.X * ac.Y - ap.Y * ac.X) / size;
                var third = (ab.X * ap.Y - ab.Y * ap.X) / size;
                if (second < -0.02f || third < -0.02f || second + third > 1.02f || !limb.Matches(pa.Limb))
                    continue;

                var there = pa.Place * (1f - second - third) + pb.Place * second + pc.Place * third;
                var distance = Vector3.Distance(there, place);
                if (distance < best)
                    (best, found) = (distance, there);
            }

            return found;
        }
    }

    /// <summary>
    /// Separate pieces that are too small to be fabric, such as buttons, rings and stickers. They may touch the skin in a few spots.
    /// Parts of the same thing that lie against each other are taken together.
    /// </summary>
    private static List<int[]> SmallPieces(SculptMesh clothes, bool[] skin, int[][] links)
    {
        const float largest = 0.045f;
        var count = clothes.Base.Length;
        var owner = new int[count];
        Array.Fill(owner, -1);
        var seen = new bool[count];
        var pieces = new List<(List<int> Spots, Vector3 Low, Vector3 High)>();
        var open = new Stack<int>();
        for (var first = 0; first < count; first++)
        {
            if (seen[first] || skin[first])
                continue;

            var piece = new List<int>();
            var attached = new HashSet<int>();
            seen[first] = true;
            open.Push(first);
            while (open.TryPop(out var v))
            {
                piece.Add(v);
                foreach (var n in clothes.NeighborsOf(v))
                {
                    if (skin[n])
                        attached.Add(n);
                    else if (!seen[n])
                    {
                        seen[n] = true;
                        open.Push(n);
                    }
                }
            }

            var low = piece.Aggregate(new Vector3(float.MaxValue), (least, v) => Vector3.Min(least, clothes.Base[v]));
            var high = piece.Aggregate(new Vector3(float.MinValue), (most, v) => Vector3.Max(most, clothes.Base[v]));
            if (piece.Count < 2 || Vector3.Distance(low, high) >= largest || attached.Count > Math.Max(2, piece.Count / 10))
                continue;

            foreach (var v in piece)
                owner[v] = pieces.Count;
            pieces.Add((piece, low, high));
        }

        for (var p = 0; p < pieces.Count; p++)
        {
            foreach (var v in pieces[p].Spots.ToArray())
            {
                foreach (var n in links[v])
                {
                    var (mine, other) = (owner[v], owner[n]);
                    if (other < 0 || other == mine)
                        continue;

                    var (a, b) = (pieces[mine], pieces[other]);
                    var (low, high) = (Vector3.Min(a.Low, b.Low), Vector3.Max(a.High, b.High));
                    if (Vector3.Distance(low, high) >= largest)
                        continue;

                    foreach (var moved in b.Spots)
                        owner[moved] = mine;
                    a.Spots.AddRange(b.Spots);
                    pieces[mine] = (a.Spots, low, high);
                    pieces[other] = ([], Vector3.Zero, Vector3.Zero);
                }
            }
        }

        return pieces.Where(p => p.Spots.Count > 1).Select(p => p.Spots.ToArray()).ToList();
    }

    /// <summary>Gives small pieces their own shape back: they are only moved, turned and sized as a whole, as close as possible to where fitting put them.</summary>
    private void KeepShape(SculptMesh clothes, bool[] skin, List<int[]> pieces, Vector3[] places)
    {
        // How deep a piece was in its own skin, as a ring through the skin has to stay in it.
        var own = Enumerable.Range(0, skin.Length).Where(v => skin[v]).ToArray();
        var ownSkin = new PointTree(own.Select(v => clothes.Base[v]).ToArray());
        Parallel.ForEach(pieces, piece =>
        {
            var (from, to) = (Vector3.Zero, Vector3.Zero);
            foreach (var v in piece)
                (from, to) = (from + clothes.Base[v], to + places[v]);
            (from, to) = (from / piece.Length, to / piece.Length);

            var turn = BestTurn(piece.Select(v => (clothes.Base[v] - from, places[v] - to)));
            var (along, size) = (0f, 0f);
            foreach (var v in piece)
            {
                var arm = Vector3.Transform(clothes.Base[v] - from, turn);
                along += Vector3.Dot(arm, places[v] - to);
                size += arm.LengthSquared();
            }

            var scale = size > 1e-12f ? Math.Clamp(along / size, 0.8f, 1.5f) : 1f;
            var now = piece.Select(v => to + Vector3.Transform(clothes.Base[v] - from, turn) * scale).ToArray();

            if (Drape(clothes, piece, now, own, ownSkin) is { } draped)
            {
                for (var i = 0; i < piece.Length; i++)
                    places[piece[i]] = draped[i];
                return;
            }

            var (way, need) = (Vector3.Zero, 0f);
            Span<int> near = stackalloc int[1];
            Span<float> square = stackalloc float[1];
            for (var i = 0; i < piece.Length; i++)
            {
                if (Find(now[i], clothes.Limbs[piece[i]]) is not { Found: true, Height: > -0.02f and < 0.02f } touch)
                    continue;

                var wanted = 0.0003f;
                if (ownSkin.Nearest(clothes.Base[piece[i]], 0.02f, near, square) > 0)
                    wanted = MathF.Min(wanted, Vector3.Dot(clothes.Base[piece[i]] - clothes.Base[own[near[0]]], clothes.BaseNormals[own[near[0]]]));
                way += touch.Mix(_ways);
                need = MathF.Max(need, wanted - touch.Height);
            }

            var rise = way.LengthSquared() > 1e-6f ? Vector3.Normalize(way) * MathF.Min(need, 0.008f) : Vector3.Zero;
            for (var i = 0; i < piece.Length; i++)
                places[piece[i]] = now[i] + rise;
        });
    }

    /// <summary>
    /// Lays something flat, such as a sticker, along the skin as close as it was before: nothing pokes through and no edge stands off.
    /// Every spot only moves straight out of or into the skin, so seen from the front it keeps its shape.
    /// </summary>
    /// <returns>Null if it is not something flat on the skin.</returns>
    private Vector3[]? Drape(SculptMesh clothes, int[] piece, Vector3[] now, int[] own, PointTree ownSkin)
    {
        const float lowest = 0.0004f;
        if (own.Length == 0)
            return null;

        var heights = new float[piece.Length];
        var flat = 0;
        Span<int> near = stackalloc int[1];
        Span<float> square = stackalloc float[1];
        for (var i = 0; i < piece.Length; i++)
        {
            if (ownSkin.Nearest(clothes.Base[piece[i]], 0.015f, near, square) == 0)
                return null;

            heights[i] = Vector3.Dot(clothes.Base[piece[i]] - clothes.Base[own[near[0]]], clothes.BaseNormals[own[near[0]]]);
            flat += heights[i] is > -0.0015f and < 0.004f ? 1 : 0;
        }

        if (flat < piece.Length * 0.95f)
            return null;

        var way = Vector3.Zero;
        for (var i = 0; i < piece.Length; i++)
        {
            if (Find(now[i], clothes.Limbs[piece[i]]) is not { Found: true } touch || MathF.Abs(touch.Height) > 0.02f)
                return null;

            way += touch.Mix(_ways);
        }

        if (way.Length() < piece.Length * 0.7f)
            return null;

        way = Vector3.Normalize(way);
        var places = (Vector3[])now.Clone();
        var extra = new float[piece.Length];
        var index = new Dictionary<int, int>();
        for (var i = 0; i < piece.Length; i++)
            index[piece[i]] = i;
        var faces = clothes.Parts.SelectMany(p => p.Indices.Chunk(3)).Where(f => index.ContainsKey(f[0]) && index.ContainsKey(f[1]) && index.ContainsKey(f[2]))
            .Select(f => (A: index[f[0]], B: index[f[1]], C: index[f[2]])).ToArray();

        for (var round = 0; round < 6; round++)
        {
            for (var i = 0; i < places.Length; i++)
            {
                var wanted = Math.Clamp(heights[i], lowest, 0.004f) + extra[i];
                for (var step = 0; step < 4; step++)
                {
                    if (Find(places[i], clothes.Limbs[piece[i]]) is not { Found: true } touch)
                        return null;

                    places[i] += way * ((wanted - touch.Height) / MathF.Max(0.5f, Vector3.Dot(way, touch.Mix(_ways))));
                }
            }

            // Bumps of the skin can also come through between the spots.
            var more = new float[places.Length];
            foreach (var (a, b, c) in faces)
            {
                foreach (var (x, y, z) in (ReadOnlySpan<(float, float, float)>)[(0.34f, 0.33f, 0.33f), (0.5f, 0.5f, 0f), (0f, 0.5f, 0.5f), (0.5f, 0f, 0.5f), (0.6f, 0.2f, 0.2f), (0.2f, 0.6f, 0.2f), (0.2f, 0.2f, 0.6f)])
                {
                    if (Find(places[a] * x + places[b] * y + places[c] * z, clothes.Limbs[piece[a]]) is not { Found: true } touch || touch.Height >= lowest * 0.5f)
                        continue;

                    var need = lowest * 0.75f - touch.Height;
                    (more[a], more[b], more[c]) = (MathF.Max(more[a], need), MathF.Max(more[b], need), MathF.Max(more[c], need));
                }
            }

            if (more.All(m => m == 0f))
                break;
            for (var i = 0; i < extra.Length; i++)
                extra[i] = MathF.Min(extra[i] + more[i], 0.003f);
        }

        return places;
    }

    /// <summary>The turn that brings one set of arms closest to another (Horn's method).</summary>
    private static Quaternion BestTurn(IEnumerable<(Vector3 From, Vector3 To)> arms)
    {
        double xx = 0, xy = 0, xz = 0, yx = 0, yy = 0, yz = 0, zx = 0, zy = 0, zz = 0, size = 0;
        foreach (var (a, b) in arms)
        {
            (xx, xy, xz) = (xx + a.X * b.X, xy + a.X * b.Y, xz + a.X * b.Z);
            (yx, yy, yz) = (yx + a.Y * b.X, yy + a.Y * b.Y, yz + a.Y * b.Z);
            (zx, zy, zz) = (zx + a.Z * b.X, zy + a.Z * b.Y, zz + a.Z * b.Z);
            size += a.Length() * b.Length();
        }

        if (!(size > 1e-14))
            return Quaternion.Identity;

        // The answer is the largest eigenvector. Adding the size makes it the one that is left after repeating.
        double w = 1, x = 0, y = 0, z = 0;
        for (var round = 0; round < 300; round++)
        {
            var nw = (xx + yy + zz + size) * w + (yz - zy) * x + (zx - xz) * y + (xy - yx) * z;
            var nx = (yz - zy) * w + (xx - yy - zz + size) * x + (xy + yx) * y + (zx + xz) * z;
            var ny = (zx - xz) * w + (xy + yx) * x + (yy - xx - zz + size) * y + (yz + zy) * z;
            var nz = (xy - yx) * w + (zx + xz) * x + (yz + zy) * y + (zz - xx - yy + size) * z;
            var length = Math.Sqrt(nw * nw + nx * nx + ny * ny + nz * nz);
            if (!(length > 1e-20))
                return Quaternion.Identity;

            (w, x, y, z) = (nw / length, nx / length, ny / length, nz / length);
        }

        return new Quaternion((float)x, (float)y, (float)z, (float)w);
    }
}
