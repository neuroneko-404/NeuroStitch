using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace NeuroStitch.Features;

/// <summary>
/// Shows models as flat triangles, with fewer and larger ones for every step. Only the picture changes:
/// the triangles use a part of the corners of the real model, so they follow every edit of it.
/// </summary>
public static class PolygonLook
{
    /// <summary>The steps from smooth to very few triangles.</summary>
    public static readonly string[] Names = ["Smooth", "All triangles", "Fewer triangles", "Even fewer", "Low poly", "Very low poly"];

    /// <summary>How large the area is that becomes one corner, for every step.</summary>
    private static readonly float[] Sizes = [0f, 0f, 0.008f, 0.014f, 0.024f, 0.04f];

    /// <summary>Faces have much smaller shapes than bodies.</summary>
    private const float Fine = 0.4f;

    private static readonly ConditionalWeakTable<int[], Dictionary<(int, bool), int[]>> Known = new();

    public static bool IsCoarse(int step)
        => Sizes[Math.Clamp(step, 0, Sizes.Length - 1)] > 0f;

    /// <param name="indices">The triangles. The result is remembered for this list, so it must not change later.</param>
    /// <param name="place">Where a corner is on the model before it is posed or edited.</param>
    /// <param name="fine">For faces.</param>
    public static int[] Simplify(int[] indices, Func<int, Vector3> place, int step, bool fine)
    {
        if (!IsCoarse(step) || indices.Length == 0)
            return indices;

        var known = Known.GetValue(indices, _ => new Dictionary<(int, bool), int[]>());
        if (known.TryGetValue((step, fine), out var done))
            return done;

        return known[(step, fine)] = Join(indices, place, Sizes[Math.Min(step, Sizes.Length - 1)], fine);
    }

    /// <summary>Joins corners that are close together, so there are fewer and larger triangles.</summary>
    private static int[] Join(int[] indices, Func<int, Vector3> place, float size, bool fine)
    {
        // Models repeat a corner where the texture is cut.
        var spots = new Dictionary<Vector3, int>();
        var corners = new int[indices.Length];
        var places = new List<Vector3>();
        var samples = new List<int>();
        for (var i = 0; i < indices.Length; i++)
        {
            var at = place(indices[i]);
            if (!spots.TryGetValue(at, out corners[i]))
            {
                spots[at] = corners[i] = places.Count;
                places.Add(at);
                samples.Add(indices[i]);
            }
        }

        // An edge with one triangle is where this model ends and maybe another one begins. Those corners are joined among each other,
        // and equally far on every model. Both sides then keep the same ones, and no gap opens.
        var edges = new Dictionary<(int, int), int>();
        for (var i = 0; i + 2 < corners.Length; i += 3)
        for (var c = 0; c < 3; c++)
        {
            var (a, b) = (corners[i + c], corners[i + (c + 1) % 3]);
            var edge = a < b ? (a, b) : (b, a);
            edges[edge] = edges.GetValueOrDefault(edge) + 1;
        }

        var border = new bool[places.Count];
        foreach (var ((a, b), count) in edges)
        {
            if (count == 1)
                border[a] = border[b] = true;
        }

        (bool, bool, int, int, int) CellOf(int spot)
        {
            // The same on the left and the right, so a body stays even.
            var p = places[spot];
            var cell = border[spot] || fine ? size * Fine : size;
            return (border[spot], p.X < 0f, (int)(MathF.Abs(p.X) / cell), (int)MathF.Floor(p.Y / cell), (int)MathF.Floor(p.Z / cell));
        }

        var keep = new int[places.Count];
        foreach (var cell in Enumerable.Range(0, places.Count).GroupBy(CellOf))
        {
            var middle = cell.Aggregate(Vector3.Zero, (sum, s) => sum + places[s]) / cell.Count();
            var best = cell.MinBy(s => Vector3.DistanceSquared(places[s], middle));
            foreach (var spot in cell)
                keep[spot] = best;
        }

        var result = new List<int>();
        var seen = new HashSet<(int, int, int)>();
        for (var i = 0; i + 2 < corners.Length; i += 3)
        {
            var (a, b, c) = (keep[corners[i]], keep[corners[i + 1]], keep[corners[i + 2]]);
            if (a == b || b == c || a == c)
                continue;

            var low = Math.Min(a, Math.Min(b, c));
            var high = Math.Max(a, Math.Max(b, c));
            if (seen.Add((low, a + b + c - low - high, high)))
                result.AddRange([samples[a], samples[b], samples[c]]);
        }

        return result.ToArray();
    }
}
