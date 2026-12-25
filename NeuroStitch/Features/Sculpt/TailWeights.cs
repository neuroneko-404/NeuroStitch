using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Penumbra.GameData.Files;

namespace NeuroStitch.Features;

/// <summary>
/// A tail that was made shorter or longer still follows the bones of the tail it was. Its tip then swings around a place that is not in the tail
/// any more, which looks lumpy. Here every point gets the bones that the tail had at the place where the point is now.
/// </summary>
public static partial class ModelMeshLoader
{
    private static readonly string[] TailBones = ["j_kosi", "n_sippo_a", "n_sippo_b", "n_sippo_c", "n_sippo_d", "n_sippo_e"];

    /// <summary>How far along the tail a point is, from its bones: 0 at the hips, 5 at the last bone. NaN if it does not follow the tail.</summary>
    internal static float AlongTail(IEnumerable<(string Bone, float Weight)> follows)
    {
        var (sum, share, tail) = (0f, 0f, 0f);
        foreach (var (bone, weight) in follows)
        {
            var at = Array.IndexOf(TailBones, bone);
            if (at < 0)
                continue;

            sum += at * weight;
            share += weight;
            if (at > 0)
                tail += weight;
        }

        return share > 0.6f && tail > 0.05f ? sum / share : float.NaN;
    }

    private sealed class TailLine
    {
        private const int PerBone = 8;
        private readonly List<(float Along, Vector3 Place, float[] Follows)> _steps = [];

        /// <summary>Works out the middle line of a tail, and which bones pull at each place along it.</summary>
        public TailLine(IEnumerable<(float Along, Vector3 Place, float[] Follows)> points)
        {
            foreach (var step in points.GroupBy(p => (int)MathF.Round(p.Along * PerBone)).Where(g => g.Count() >= 3).OrderBy(g => g.Key))
            {
                var all = step.ToList();
                var follows = Enumerable.Range(0, TailBones.Length).Select(b => all.Average(p => p.Follows[b])).ToArray();
                _steps.Add((all.Average(p => p.Along), all.Aggregate(Vector3.Zero, (sum, p) => sum + p.Place) / all.Count, follows));
            }

            // Fur sticks out more on one side here and there, and the line should not zigzag along with it.
            for (var round = 0; round < 3; round++)
            {
                var old = _steps.ToArray();
                for (var i = 1; i + 1 < old.Length; i++)
                    _steps[i] = old[i] with { Place = (old[i - 1].Place + old[i].Place * 2f + old[i + 1].Place) * 0.25f };
            }
        }

        public bool IsUsable
            => _steps.Count >= 8 && _steps[^1].Along - _steps[0].Along >= 2f;

        /// <summary>How far along the tail a place is, and what the tail follows there.</summary>
        public float At(Vector3 place, Span<float> follows)
        {
            var (best, step, share) = (float.MaxValue, 0, 0f);
            for (var i = 0; i + 1 < _steps.Count; i++)
            {
                var (from, way) = (_steps[i].Place, _steps[i + 1].Place - _steps[i].Place);
                var t = way.LengthSquared() > 1e-12f ? Math.Clamp(Vector3.Dot(place - from, way) / way.LengthSquared(), 0f, 1f) : 0f;
                var distance = Vector3.DistanceSquared(place, from + way * t);
                if (distance < best)
                    (best, step, share) = (distance, i, t);
            }

            for (var b = 0; b < follows.Length; b++)
                follows[b] = _steps[step].Follows[b] + (_steps[step + 1].Follows[b] - _steps[step].Follows[b]) * share;
            return _steps[step].Along + (_steps[step + 1].Along - _steps[step].Along) * share;
        }
    }

    /// <param name="bytes">The changed file. Only the bones that points of the tail follow are changed in it.</param>
    /// <param name="start">Where the data of the meshes starts in it.</param>
    private static void FollowNewTail(MdlFile mdl, byte[] bytes, int start)
    {
        if (!mdl.Bones.Contains(TailBones[2]))
            return;

        var data = mdl.RemainingData;
        for (var lod = 0; lod < Math.Min((int)mdl.LodCount, mdl.Lods.Length); lod++)
        {
            var info = mdl.Lods[lod];
            var meshes = new List<(int Mesh, Vector3[] Old, Vector3[] New, float[] Along, float[][] Follows)>();
            foreach (var m in Enumerable.Range(info.MeshIndex, info.MeshCount).Concat(Enumerable.Range(info.ShadowMeshIndex, info.ShadowMeshCount))
                         .Where(m => m < mdl.Meshes.Length && m < mdl.VertexDeclarations.Length).Distinct())
            {
                int count = mdl.Meshes[m].VertexCount;
                if (count == 0 || FindElement(mdl, m, MdlFile.VertexUsage.Position, lod) is not { } position || !position.Fits(data, count))
                    continue;

                var (starts, bones, weights) = (new List<int> { 0 }, new List<ushort>(), new List<float>());
                ReadInfluences(mdl, m, starts, bones, weights, lod);
                var (old, now, along, follows) = (new Vector3[count], new Vector3[count], new float[count], new float[count][]);
                for (var v = 0; v < count; v++)
                {
                    old[v] = ReadDirection(data, position.At(v), position.Type);
                    now[v] = ReadDirection(bytes, start + position.At(v), position.Type);
                    follows[v] = new float[TailBones.Length];
                    var all = Enumerable.Range(starts[v], starts[v + 1] - starts[v]).Select(i => (Bone: mdl.Bones[bones[i]], Weight: weights[i])).ToList();
                    along[v] = AlongTail(all);
                    foreach (var (bone, weight) in all)
                    {
                        if (Array.IndexOf(TailBones, bone) is var b and >= 0)
                            follows[v][b] += weight;
                    }
                }

                if (along.Any(float.IsFinite))
                    meshes.Add((m, old, now, along, follows));
            }

            // The line goes through the tail itself, not through a bow next to it.
            float Reach(float[] along)
                => along.Where(float.IsFinite).ToList() is { Count: > 0 } found ? found.Max() - found.Min() : 0f;

            var longest = meshes.Select(m => Reach(m.Along)).DefaultIfEmpty(0f).Max();
            var line = new TailLine(meshes.Where(m => Reach(m.Along) >= longest * 0.7f)
                .SelectMany(m => Enumerable.Range(0, m.Old.Length).Where(v => float.IsFinite(m.Along[v])).Select(v => (m.Along[v], m.Old[v], m.Follows[v]))));
            if (!line.IsUsable)
                continue;

            foreach (var (m, old, now, along, follows) in meshes)
            {
                if (IsOtherSize(old, now, along))
                    FollowLine(mdl, m, lod, bytes, start, line, old, now, along, follows);
            }
        }
    }

    /// <summary>Whether what follows the tail got bigger or smaller. Brushing it a bit, or moving it, leaves its bones as the maker chose them.</summary>
    private static bool IsOtherSize(Vector3[] old, Vector3[] now, float[] along)
    {
        var on = Enumerable.Range(0, old.Length).Where(v => float.IsFinite(along[v])).ToList();
        double Spread(Vector3[] places)
        {
            var middle = on.Aggregate(Vector3.Zero, (sum, v) => sum + places[v]) / on.Count;
            return Math.Sqrt(on.Sum(v => (double)Vector3.DistanceSquared(places[v], middle)));
        }

        return Spread(old) is var before and > 1e-6 && Math.Abs(Spread(now) / before - 1d) > 0.03;
    }

    /// <summary>Gives every point of a mesh the bones of the place it has along the line now.</summary>
    private static void FollowLine(MdlFile mdl, int meshIndex, int lod, byte[] bytes, int start, TailLine line, Vector3[] old, Vector3[] now, float[] along, float[][] follows)
    {
        var mesh = mdl.Meshes[meshIndex];
        if (FindElement(mdl, meshIndex, MdlFile.VertexUsage.BlendWeights, lod) is not { } weightElement
            || FindElement(mdl, meshIndex, MdlFile.VertexUsage.BlendIndices, lod) is not { } boneElement || mesh.BoneTableIndex >= mdl.BoneTables.Length)
            return;

        // A mesh can only use the bones in its own list.
        var table = mdl.BoneTables[mesh.BoneTableIndex];
        var slotOf = TailBones.Select(bone => Enumerable.Range(0, Math.Min((int)table.BoneCount, table.BoneIndex.Length))
            .FirstOrDefault(s => table.BoneIndex[s] < mdl.Bones.Length && mdl.Bones[table.BoneIndex[s]] == bone, -1)).ToArray();
        var slots = Math.Min(weightElement.Size, boneElement.Size);
        Span<float> there = stackalloc float[TailBones.Length];
        Span<float> before = stackalloc float[TailBones.Length];
        for (var v = 0; v < old.Length; v++)
        {
            if (!float.IsFinite(along[v]) || old[v] == now[v])
                continue;

            // Hardly further along the tail: as the maker made it. So the change starts softly at the hips.
            var shift = MathF.Abs(line.At(now[v], there) - line.At(old[v], before));
            var share = Math.Clamp(shift / 0.35f, 0f, 1f);
            share = share * share * (3f - 2f * share);
            if (share <= 0f)
                continue;

            var wanted = new List<(int Slot, float Weight)>();
            for (var b = 0; b < there.Length; b++)
            {
                if (slotOf[b] >= 0 && follows[v][b] + (there[b] - follows[v][b]) * share is var weight and > 0.002f)
                    wanted.Add((slotOf[b], weight));
            }

            // Bones that are not of the tail keep their part, such as the hips or bones that let a bow swing. The tail shares the rest.
            var tail = wanted.Sum(w => w.Weight);
            if (tail <= 0f)
                continue;

            var others = new List<(int Slot, float Weight)>();
            for (var s = 0; s < slots; s++)
            {
                var (slot, weight) = (bytes[start + boneElement.At(v) + s], bytes[start + weightElement.At(v) + s] / 255f);
                if (weight > 0f && !slotOf.Contains(slot))
                    others.Add((slot, weight));
            }

            var room = Math.Max(0f, 1f - others.Sum(o => o.Weight));
            wanted = wanted.Select(w => (w.Slot, w.Weight * room / tail)).Concat(others).OrderByDescending(w => w.Item2).Take(slots).ToList();
            var total = wanted.Sum(w => w.Weight);
            if (total <= 0f)
                continue;

            // All shares together have to be exactly 255, or the point moves too little or too much.
            var left = 255;
            for (var s = slots - 1; s >= 0; s--)
            {
                var part = s == 0 ? left : s < wanted.Count ? (int)MathF.Round(wanted[s].Weight / total * 255f) : 0;
                left -= part;
                bytes[start + weightElement.At(v) + s] = (byte)part;
                bytes[start + boneElement.At(v) + s] = (byte)(s < wanted.Count ? wanted[s].Slot : 0);
            }
        }
    }
}
