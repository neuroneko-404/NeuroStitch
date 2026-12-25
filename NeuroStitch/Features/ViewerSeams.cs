using System.Numerics;

namespace NeuroStitch.Features;

/// <summary>
/// The body is made of loose pieces: face, chest, hands, legs and feet. Each one works out its own light, which gives a line where two of them meet.
/// This gives the corners that lie on each other the same light.
/// </summary>
public sealed class ViewerSeams
{
    // Corners of two pieces this close together belong to the same spot.
    private const float Close = 0.0002f;

    private ViewerModelPart[] _known = [];
    private List<(ViewerModelPart Part, int Corner)[]> _spots = new();

    /// <summary>Call it after the light of every piece is done. Only pieces with real colors need it.</summary>
    public void Join(IReadOnlyList<ViewerModelPart> parts)
    {
        var painted = parts.Where(p => p.Paints != null && p.Facing.Length == p.Positions.Length).ToArray();
        if (!painted.SequenceEqual(_known))
            (_known, _spots) = (painted, Find(painted));

        foreach (var spot in _spots)
        {
            var sum = Vector3.Zero;
            foreach (var (part, corner) in spot)
                sum += part.Facing[corner];
            if (!(sum.Length() > 1e-3f))
                continue;

            var facing = Vector3.Normalize(sum);
            foreach (var (part, corner) in spot)
                part.Facing[corner] = facing;
        }
    }

    /// <summary>Finds the spots where skin of two or more pieces meets. Only the edge of a piece can do that.</summary>
    private static List<(ViewerModelPart, int)[]> Find(ViewerModelPart[] parts)
    {
        var spots = new Dictionary<(int, int, int), List<(ViewerModelPart Part, int Corner)>>();
        foreach (var part in parts)
        {
            // Taken away in the meantime.
            if (part.Paints is not { } paints)
                continue;

            for (var v = 0; v < part.Positions.Length; v++)
            {
                if (paints[v] is not { IsSkin: true })
                    continue;

                var at = part.Positions[v] / Close;
                var key = ((int)MathF.Round(at.X), (int)MathF.Round(at.Y), (int)MathF.Round(at.Z));
                if (!spots.TryGetValue(key, out var there))
                    spots[key] = there = new();
                there.Add((part, v));
            }
        }

        return spots.Values.Where(s => s.Any(c => c.Part != s[0].Part)).Select(s => s.ToArray()).ToList();
    }
}
