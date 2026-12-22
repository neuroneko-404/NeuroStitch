using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>
/// Fits rings. Metal does not bend, so every ring keeps its shape: it is only moved and made a bit bigger, and only as much
/// as needed to lie around the finger. A ring that already does is left alone.
/// </summary>
public static class SculptRing
{
    private const int Sides = 24;
    private const float Reach = 0.03f;
    private const float Above = 0.0003f;
    private const float MaxGrow = 1.35f;
    private const float MaxMove = 0.004f;
    private static readonly string[] Fingers = ["j_hito_", "j_naka_", "j_kusu_", "j_ko_", "j_oya_"];

    public static bool IsRing(SculptPiece piece)
        => (piece.Key.EndsWith("_rir", StringComparison.Ordinal) || piece.Key.EndsWith("_ril", StringComparison.Ordinal)) && piece.Part.BoneNames.Any(b => FingerOf(b) != null);

    /// <param name="fresh">Start from how the mod has it, instead of from the shape it has now.</param>
    public static SculptFitResult Fit(SculptPiece piece, SculptMesh body, bool sculpted, bool fresh)
    {
        var shape = piece.Shape;
        var offsets = fresh ? new Vector3[shape.Base.Length] : shape.Offsets.ToArray();
        var skin = FingersOf(body.Models, body.Joined, body.Base.Length);
        var places = sculpted ? body.Current : body.Base;
        var (before, after) = (0, 0);
        foreach (var ring in Rings(shape))
        {
            var (name, spots) = (ring.Finger, ring.Spots);
            if (spots.Length < 3)
                continue;

            var here = spots.Select(v => shape.Base[v] + offsets[v]).ToArray();
            var low = here.Aggregate(Vector3.Min);
            var high = here.Aggregate(Vector3.Max);
            var triangles = body.Parts.Where(p => p.Group == SculptGroup.Body).SelectMany(p => p.Indices.Chunk(3)).Where(t => t.Length == 3 && t.All(v => skin[v] == name)
                && Vector3.Distance(Vector3.Clamp(places[t[0]], low, high), places[t[0]]) < Reach).ToArray();
            if (triangles.Length < 4 || Around(triangles, places) is not { } axis)
                continue;

            var (point, way) = axis;
            var side = Vector3.Normalize(Vector3.Cross(way, MathF.Abs(way.Y) < 0.8f ? Vector3.UnitY : Vector3.UnitX));
            var up = Vector3.Cross(way, side);
            var along = here.Select(p => Vector3.Dot(p - point, way)).Order().ToArray();
            var (from, to) = (along[along.Length / 10] - 0.0005f, along[along.Length * 9 / 10] + 0.0005f);

            // How thick the finger is in every direction, below the ring only.
            var finger = new float[Sides];
            foreach (var t in triangles)
            {
                for (var i = 0; i <= 8; i++)
                for (var j = 0; i + j <= 8; j++)
                {
                    var p = places[t[0]] + (places[t[1]] - places[t[0]]) * (i / 8f) + (places[t[2]] - places[t[0]]) * (j / 8f) - point;
                    if (Vector3.Dot(p, way) is var far && (far < from || far > to))
                        continue;

                    var (x, y) = (Vector3.Dot(p, side), Vector3.Dot(p, up));
                    var s = SideOf(x, y);
                    finger[s] = MathF.Max(finger[s], MathF.Sqrt(x * x + y * y));
                }
            }

            var flat = here.Select(p => new Vector2(Vector3.Dot(p - point, side), Vector3.Dot(p - point, up))).ToArray();
            var middle = flat.Aggregate(Vector2.Zero, (sum, p) => sum + p) / flat.Length;
            var (move, grow) = (Vector2.Zero, 1f);

            // How far the outside of the ring is below the skin, for every direction.
            float[] Short()
            {
                var outer = new float[Sides];
                foreach (var p in flat)
                {
                    var q = middle + (p - middle) * grow + move;
                    var s = SideOf(q.X, q.Y);
                    outer[s] = MathF.Max(outer[s], q.Length());
                }

                return outer.Select((o, s) => o > 0f && finger[s] > 0f ? finger[s] + Above - o : float.NegativeInfinity).ToArray();
            }

            var start = Short();
            before += start.Count(s => s > Above);
            var missing = start;
            for (var round = 0; round < 60 && missing.Max() > 0f; round++)
            {
                var pull = Vector2.Zero;
                for (var s = 0; s < Sides; s++)
                {
                    var angle = (s + 0.5f) * MathF.Tau / Sides - MathF.PI;
                    if (missing[s] > 0f)
                        pull += new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * missing[s];
                }

                // Moving comes first. Only when two sides pull against each other does it have to grow.
                move += pull * 0.5f;
                if (move.Length() > MaxMove)
                    move *= MaxMove / move.Length();
                var size = MathF.Max(0.003f, finger.Max());
                grow = MathF.Min(MaxGrow, grow * (1f + MathF.Max(0f, missing.Max() - pull.Length()) / size * 0.5f + 0.0005f));
                missing = Short();
            }

            after += Math.Min(missing.Count(s => s > Above), start.Count(s => s > Above));
            if (grow == 1f && move == Vector2.Zero)
                continue;

            var center = point + side * middle.X + up * middle.Y + way * ((from + to) * 0.5f);
            // It can not be made to fit, for example because it is meant to be inside. The way it came is the best guess then.
            if (missing.Count(s => s > Above) * 2 > start.Count(s => s > Above))
                continue;

            foreach (var v in spots)
            {
                var place = shape.Base[v] + offsets[v];
                offsets[v] = center + (place - center) * grow + side * move.X + up * move.Y - shape.Base[v];
            }
        }

        return new SculptFitResult(offsets, before, after);
    }

    /// <summary>The skin of only the fingers that have a ring. Other fingers are so close that they would seem to cover it.</summary>
    public static List<int[]> Below(SculptPiece piece, SculptMesh body)
    {
        var on = FingersOf(piece.Shape.Models, piece.Shape.Joined, piece.Shape.Base.Length).OfType<string>().ToHashSet();
        var skin = FingersOf(body.Models, body.Joined, body.Base.Length);
        return body.Parts.Where(p => p.Group == SculptGroup.Body).Select(p => p.Indices.Chunk(3).Where(t => t.All(v => skin[v] is { } f && on.Contains(f))).SelectMany(t => t).ToArray()).Where(t => t.Length > 0).ToList();
    }

    private static int SideOf(float x, float y)
        => Math.Clamp((int)((MathF.Atan2(y, x) + MathF.PI) / MathF.Tau * Sides), 0, Sides - 1);

    /// <summary>The finger and the hand a bone belongs to, or null if it is no finger.</summary>
    private static string? FingerOf(string bone)
    {
        var finger = Fingers.FirstOrDefault(f => bone.StartsWith(f, StringComparison.OrdinalIgnoreCase));
        return finger == null ? null : finger + char.ToLowerInvariant(bone[^1]);
    }

    private static string?[] FingersOf(IReadOnlyList<ViewerModelPart> models, IReadOnlyList<int[]> joined, int count)
    {
        var found = new string?[count];
        for (var m = 0; m < models.Count; m++)
        {
            var model = models[m];
            var names = model.BoneNames.Select(FingerOf).ToArray();
            for (var v = 0; v < joined[m].Length && v + 1 < model.InfluenceStart.Length; v++)
            {
                var best = 0f;
                for (var i = model.InfluenceStart[v]; i < model.InfluenceStart[v + 1]; i++)
                {
                    if (model.InfluenceWeights[i] > best)
                        (best, found[joined[m][v]]) = (model.InfluenceWeights[i], names[model.InfluenceBones[i]]);
                }
            }
        }

        return found;
    }

    /// <summary>Every ring with the finger it is on. Stones and bands can be loose from each other, so what touches goes together.</summary>
    private static List<(string Finger, int[] Spots)> Rings(SculptMesh shape)
    {
        var fingers = FingersOf(shape.Models, shape.Joined, shape.Base.Length);
        var found = new List<(string Finger, List<int> Spots, Vector3 Low, Vector3 High)>();
        var seen = new bool[shape.Base.Length];
        for (var first = 0; first < seen.Length; first++)
        {
            if (seen[first])
                continue;

            var piece = new List<int> { first };
            seen[first] = true;
            for (var i = 0; i < piece.Count; i++)
            {
                foreach (var n in shape.NeighborsOf(piece[i]))
                {
                    if (!seen[n])
                    {
                        seen[n] = true;
                        piece.Add(n);
                    }
                }
            }

            // Something that spans more fingers, such as a chain between two rings, can not follow both.
            var on = piece.Select(v => fingers[v]).Distinct().ToList();
            if (on is not [{ } finger])
                continue;

            var low = piece.Select(v => shape.Base[v]).Aggregate(Vector3.Min) - new Vector3(0.0003f);
            var high = piece.Select(v => shape.Base[v]).Aggregate(Vector3.Max) + new Vector3(0.0003f);
            for (var i = found.Count - 1; i >= 0; i--)
            {
                var other = found[i];
                if (other.Finger != finger || low.X > other.High.X || low.Y > other.High.Y || low.Z > other.High.Z || high.X < other.Low.X || high.Y < other.Low.Y || high.Z < other.Low.Z)
                    continue;

                piece.AddRange(other.Spots);
                (low, high) = (Vector3.Min(low, other.Low), Vector3.Max(high, other.High));
                found.RemoveAt(i);
                i = found.Count;
            }

            found.Add((finger, piece, low, high));
        }

        return found.Select(f => (f.Finger, f.Spots.ToArray())).ToList();
    }

    /// <summary>The line through the middle of a finger.</summary>
    private static (Vector3 Point, Vector3 Way)? Around(int[][] triangles, IReadOnlyList<Vector3> places)
    {
        // Every bit of skin faces away from the line, so the line is the way that the skin faces least.
        var (point, total) = (Vector3.Zero, 0f);
        var normals = new List<Vector3>();
        foreach (var t in triangles)
        {
            var (a, b, c) = (places[t[0]], places[t[1]], places[t[2]]);
            var normal = Vector3.Cross(b - a, c - a);
            var area = normal.Length();
            (point, total) = (point + (a + b + c) / 3f * area, total + area);
            normals.Add(normal);
        }

        if (total <= 0f)
            return null;

        point /= total;
        float Facing(Vector3 way) => normals.Sum(n => MathF.Abs(Vector3.Dot(n, way)));
        var best = Vector3.UnitX;
        var least = float.MaxValue;
        for (var i = 0; i < 400; i++)
        {
            var y = (i + 0.5f) / 400f;
            var (sin, cos) = MathF.SinCos(i * 2.399963f);
            var way = new Vector3(cos * MathF.Sqrt(1f - y * y), y, sin * MathF.Sqrt(1f - y * y));
            if (Facing(way) is var facing && facing < least)
                (least, best) = (facing, way);
        }

        return (point, best);
    }
}
