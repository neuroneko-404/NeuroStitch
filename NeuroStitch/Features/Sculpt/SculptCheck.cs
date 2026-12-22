using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>Looks at fitted clothes from all sides and compares them with how their maker had them.</summary>
/// <param name="Skin">How much of the fabric has skin coming through, in percent.</param>
/// <param name="MadeSkin">The same for the body it was made for, or null if that body is not known.</param>
/// <param name="Stretch">How much longer or shorter the fabric became on average, in percent.</param>
public sealed record SculptCheck(float Skin, float? MadeSkin, float Stretch)
{
    private const int Size = 360;
    private const float FreeStretch = 10f;
    private const float SkinCounts = 6f;
    private const float Deep = 0.015f;

    /// <summary>A finger is so thin that the far side of a ring would seem to be just under the skin.</summary>
    private const float DeepFinger = 0.002f;
    private static readonly float[] Sides = [0f, 0.8f, 2.4f, 3.9f, 5.5f];

    /// <summary>Skin that shows now and did not before.</summary>
    public float ExtraSkin
        => MathF.Max(0f, Skin - (MadeSkin ?? 0f));

    /// <summary>How close the fabric still is to what its maker made, from 0 to 100.</summary>
    public float LikeOriginal
        => Math.Clamp(100f - Stretch, 0f, 100f);

    /// <summary>How well it fits, from 0 to 100. Clothes for another body have to stretch a bit, so only a lot of it counts. Skin that shows is seen right away, so that counts much more than its size.</summary>
    public float Score
        => Math.Clamp(100f - ExtraSkin * SkinCounts - MathF.Max(0f, Stretch - FreeStretch) * 0.5f, 0f, 100f);

    /// <summary>The part of the bare body the game takes away for a piece, as that brings its own: feet or hands.</summary>
    public static string? Replaces(string key)
        => key.EndsWith("_sho", StringComparison.Ordinal) ? "sho" : key.EndsWith("_glv", StringComparison.Ordinal) ? "glv" : null;

    /// <summary>The skin that is below a piece in the game. Shoes take the place of the bare feet, and gloves that of the bare hands.</summary>
    public static List<int[]> Below(SculptPiece piece, SculptMesh body)
        => SculptRing.IsRing(piece) && !SculptFit.LiesOnBody(piece.Shape) ? SculptRing.Below(piece, body) : body.Parts.Where((p, i) => p.Group == SculptGroup.Body && !(Replaces(piece.Key) is { } slot && body.Models[i].Slot == slot)).Select(p => p.Indices).ToList();

    /// <param name="places">Where the points of <see cref="SculptPiece.Part"/> are now.</param>
    /// <param name="body">The body it is worn on.</param>
    /// <param name="own">Where the points of <see cref="SculptPiece.Shape"/> are now, to also look at skin the piece brings itself.</param>
    /// <returns>Null if there is no fabric to look at.</returns>
    public static SculptCheck? Of(SculptPiece piece, Vector3[] places, Vector3[] body, IReadOnlyList<int[]> bodyTriangles, Vector3[]? own = null)
    {
        var part = piece.Part;
        var shown = piece.Shown;
        var fabric = Enumerable.Range(0, shown.Length / 3).Where(t => !part.IsSkin[shown[t * 3]]).SelectMany(t => new[] { shown[t * 3], shown[t * 3 + 1], shown[t * 3 + 2] }).ToArray();
        if (fabric.Length == 0)
            return null;

        var deep = SculptRing.IsRing(piece) && !SculptFit.LiesOnBody(piece.Shape) ? DeepFinger : Deep;
        float? made = piece.Shape.Parts.Count > 1 ? Seen(part.Positions, fabric, piece.Shape.Base, [piece.Shape.Parts[1].Indices], deep)
            : piece.MadeFor is { } skin ? Seen(part.Positions, fabric, skin.Positions, [skin.Indices], deep)
            : null;

        // Gloves and shoes also cover skin they bring themselves.
        if (Replaces(piece.Key) != null && own is { Length: > 0 } && piece.Shape.Parts.Count > 1)
        {
            bodyTriangles = bodyTriangles.Append(piece.Shape.Parts[1].Indices.Select(i => i + body.Length).ToArray()).ToList();
            body = [..body, ..own];
        }

        return new SculptCheck(Seen(places, fabric, body, bodyTriangles, deep), made, Stretched(part.Positions, places, fabric));
    }

    /// <summary>How much of the fabric lies just behind skin, seen from a few sides.</summary>
    public static float Seen(Vector3[] fabric, int[] triangles, Vector3[] skin, IReadOnlyList<int[]> skinTriangles, float deep = Deep)
    {
        var low = triangles.Select(i => fabric[i]).Aggregate(Vector3.Min);
        var high = triangles.Select(i => fabric[i]).Aggregate(Vector3.Max);
        var (middle, size) = ((low + high) * 0.5f, high - low);
        var scale = Size * 0.94f / MathF.Max(0.001f, MathF.Max(size.X, MathF.Max(size.Y, size.Z)));
        var (front, back) = (new MeshRasterizer(), new MeshRasterizer());
        var (covered, all) = (0, 0);

        // Only skin that faces the viewer. Without a head one can look into the neck, and its far side is no skin that shows.
        var center = skinTriangles.SelectMany(t => t).Select(i => skin[i]).DefaultIfEmpty().Aggregate((a, b) => a + b) / Math.Max(1, skinTriangles.Sum(t => t.Length));
        var volume = 0d;
        foreach (var t in skinTriangles)
        {
            for (var i = 0; i + 2 < t.Length; i += 3)
                volume += Vector3.Dot(skin[t[i]] - center, Vector3.Cross(skin[t[i + 1]] - center, skin[t[i + 2]] - center));
        }
        foreach (var yaw in Sides)
        {
            var (sin, cos) = MathF.SinCos(yaw);
            Vector3 Turn(Vector3 p)
            {
                p -= middle;
                return new Vector3(Size * 0.5f + (p.X * cos - p.Z * sin) * scale, Size * 0.5f - p.Y * scale, (p.X * sin + p.Z * cos) * scale);
            }

            front.Render(Size, Size, [(fabric.Select(Turn).ToArray(), triangles)]);
            var turned = skin.Select(Turn).ToArray();
            back.Render(Size, Size, skinTriangles.Select(t => (turned, Facing(turned, t, volume > 0d))).ToList());
            for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (front.DepthAt(x, y) is not { } depth)
                    continue;

                all++;
                if (back.DepthAt(x, y) is { } other && other > depth + 0.0002f * scale && other < depth + deep * scale)
                    covered++;
            }
        }

        return 100f * covered / Math.Max(1, all);
    }

    private static int[] Facing(Vector3[] turned, int[] triangles, bool outward)
    {
        var found = new List<int>(triangles.Length / 2);
        for (var i = 0; i + 2 < triangles.Length; i += 3)
        {
            var (a, b, c) = (turned[triangles[i]], turned[triangles[i + 1]], turned[triangles[i + 2]]);
            // The picture is upside down, which swaps the direction around a triangle.
            if ((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X) < 0f == outward)
                found.AddRange([triangles[i], triangles[i + 1], triangles[i + 2]]);
        }

        return found.ToArray();
    }

    private static float Stretched(Vector3[] before, Vector3[] after, int[] triangles)
    {
        var (sum, count) = (0d, 0);
        for (var i = 0; i < triangles.Length; i++)
        {
            var (a, b) = (triangles[i], triangles[i % 3 == 2 ? i - 2 : i + 1]);
            var length = Vector3.Distance(before[a], before[b]);
            if (length < 0.001f)
                continue;

            sum += MathF.Abs(Vector3.Distance(after[a], after[b]) / length - 1f);
            count++;
        }

        return (float)(100d * sum / Math.Max(1, count));
    }
}
