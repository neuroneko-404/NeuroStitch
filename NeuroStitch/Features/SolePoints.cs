namespace NeuroStitch.Features;

/// <summary>The lowest places of the feet, or of the shoes on them, so a body can stand on the ground in any pose and with any body shape.</summary>
public sealed class SolePoints
{
    private readonly record struct Point(Vector3 Place, (string Bone, float Weight)[] Pull);

    private readonly List<Point> _points = [];

    /// <summary>All ways that do not point up. A foot can only touch the ground with a point that lies the farthest in one of them.</summary>
    private static readonly Vector3[] Ways = (
        from x in Enumerable.Range(-2, 5)
        from y in Enumerable.Range(-2, 3)
        from z in Enumerable.Range(-2, 5)
        where x != 0 || y != 0 || z != 0
        select Vector3.Normalize(new Vector3(x, y, z))).Distinct().ToArray();

    /// <summary>Finds the points under the feet or shoes, with the bones they follow.</summary>
    public SolePoints(IEnumerable<ViewerModelPart> parts)
        : this(parts.Select(p => (p, p.Indices, p.Positions)))
    { }

    /// <param name="shown">What can be seen: a body can not stand on shoes that are hidden. The triangles that are drawn, and where the corners are.</param>
    public SolePoints(IEnumerable<(ViewerModelPart Part, int[] Triangles, Vector3[] Places)> shown)
    {
        foreach (var (part, triangles, places) in shown)
        {
            var drawn = new bool[places.Length];
            for (var i = 0; i + 2 < triangles.Length; i += 3)
            {
                var (a, b, c) = (triangles[i], triangles[i + 1], triangles[i + 2]);
                // Parts that are switched off keep their corners, but all in one place.
                if (a != b && b != c && a != c)
                    drawn[a] = drawn[b] = drawn[c] = true;
            }

            // By the bone that pulls it the most, as toes can bend away from the rest of the foot.
            var corners = new Dictionary<string, List<int>>();
            for (var v = 0; v < places.Length && v + 1 < part.InfluenceStart.Length; v++)
            {
                if (!drawn[v])
                    continue;

                var (most, bone) = (0f, string.Empty);
                for (var i = part.InfluenceStart[v]; i < part.InfluenceStart[v + 1]; i++)
                {
                    if (part.InfluenceWeights[i] > most)
                        (most, bone) = (part.InfluenceWeights[i], part.BoneNames[part.InfluenceBones[i]]);
                }

                // Only what is on a foot: a long tail or cape may hang lower.
                if (!bone.StartsWith("j_asi_d_", StringComparison.Ordinal) && !bone.StartsWith("j_asi_e_", StringComparison.Ordinal) && (part.Slot != "sho" || places[v].Y > 0.1f))
                    continue;

                if (!corners.TryGetValue(bone, out var list))
                    corners[bone] = list = [];
                list.Add(v);
            }

            foreach (var v in corners.Values.SelectMany(list => Ways.Select(way => list.MaxBy(v => Vector3.Dot(places[v], way)))).Distinct())
            {
                var pull = new (string, float)[part.InfluenceStart[v + 1] - part.InfluenceStart[v]];
                for (var i = 0; i < pull.Length; i++)
                    pull[i] = (part.BoneNames[part.InfluenceBones[part.InfluenceStart[v] + i]], part.InfluenceWeights[part.InfluenceStart[v] + i]);
                _points.Add(new Point(places[v], pull));
            }
        }
    }

    /// <summary>How high the lowest point is in this pose, or null without feet.</summary>
    /// <param name="skins">How every bone moved, or null for how the models were made.</param>
    public float? Lowest(IReadOnlyDictionary<string, Matrix4x4>? skins)
    {
        if (skins == null)
            return _points.Count > 0 ? _points.Min(p => p.Place.Y) : null;

        var lowest = float.PositiveInfinity;
        foreach (var (place, pull) in _points)
        {
            var (height, total) = (0f, 0f);
            foreach (var (bone, weight) in pull)
            {
                if (!skins.TryGetValue(bone, out var skin))
                    continue;

                height += Vector3.Transform(place, skin).Y * weight;
                total += weight;
            }

            if (total > 0.01f)
                lowest = MathF.Min(lowest, height / total);
        }

        return float.IsFinite(lowest) ? lowest : null;
    }
}
