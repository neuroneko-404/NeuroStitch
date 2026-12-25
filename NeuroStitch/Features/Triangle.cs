namespace NeuroStitch.Features;

/// <summary>Sums with triangles, used to find the skin that is closest to a spot of the clothes.</summary>
public static class Triangle
{
    /// <summary>How much of each corner the spot of a triangle closest to a place has.</summary>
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
}
