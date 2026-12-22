using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>
/// The bare skin of the body exactly as it is in the game. Legs and tops bring skin of their own, which is shown instead of the body.
/// With this it lies exactly on the body, with the same texture and light, so nobody can see which of the two is there.
/// </summary>
public sealed class BodySkin
{
    /// <summary>Skin up to this far from the body is put on it, in meters. Further away it is another part.</summary>
    private const float Reach = 0.005f;

    /// <summary>Two places on the texture closer than this are the same spot of skin. The whole texture is 1.</summary>
    private const float SameTexture = 0.02f;

    /// <summary>Triangles this much further than the closest one still touch the same spot, in meters.</summary>
    private const float Touching = 0.00005f;

    public readonly record struct Spot(Vector3 Place, Vector2 Texture, Vector3 Normal, Vector4 Tangent);

    private readonly List<(Vector3 Place, Vector2 Texture, Vector3 Normal, Vector4 Tangent)> _corners = [];
    private readonly List<(int A, int B, int C)> _triangles = [];
    private readonly List<(int Model, int Triangle)> _from = [];
    private readonly PointTree _tree;

    public BodySkin(SculptMesh body)
    {
        for (var m = 0; m < body.Models.Count; m++)
        {
            var (model, joined) = (body.Models[m], body.Joined[m]);
            if (SculptMesh.GroupOf(model.Group) != SculptGroup.Body || model.Texture.Length != joined.Length || model.Normals.Length != joined.Length)
                continue;

            var start = _corners.Count;
            for (var v = 0; v < joined.Length; v++)
                _corners.Add((body.Base[joined[v]], model.Texture[v], model.Normals[v], model.Tangents[v]));
            for (var i = 0; i + 2 < model.Indices.Length; i += 3)
            {
                var (a, b, c) = (model.Indices[i], model.Indices[i + 1], model.Indices[i + 2]);
                if (!model.IsSkin[a] || a == b || b == c || a == c)
                    continue;

                _triangles.Add((start + a, start + b, start + c));
                _from.Add((m, i / 3));
            }
        }

        _tree = new PointTree(_triangles.Select(t => (_corners[t.A].Place + _corners[t.B].Place + _corners[t.C].Place) / 3f).ToArray());
    }

    /// <summary>How far a place is from this skin, in meters. Infinite when it is further than a few millimeters.</summary>
    public float Near(Vector3 place)
        => Closest(place, Vector2.Zero, false)?.Distance ?? float.PositiveInfinity;

    /// <summary>The triangle a place lies on: the number of its model, and its own number there. Null if there is none this close.</summary>
    public (int Model, int Triangle)? Below(Vector3 place, float reach)
    {
        Span<int> near = stackalloc int[32];
        Span<float> squares = stackalloc float[32];
        var there = _tree.Nearest(place, 0.03f, near, squares);
        ((int, int)? found, var best) = (null, reach);
        for (var i = 0; i < there; i++)
        {
            var (a, b, c) = _triangles[near[i]];
            var share = SculptFit.ClosestShare(place, _corners[a].Place, _corners[b].Place, _corners[c].Place);
            var distance = Vector3.Distance(place, _corners[a].Place * share.X + _corners[b].Place * share.Y + _corners[c].Place * share.Z);
            if (distance <= best)
                (best, found) = (distance, _from[near[i]]);
        }

        return found;
    }

    /// <summary>Where every spot of a mesh with skin belongs on the body. Null for spots that are no part of it.</summary>
    /// <param name="places">Where the skin was fitted to.</param>
    /// <param name="sameTexture">Whether the skin uses the texture in the same way as the body. If not, it needs to keep its own places on it.</param>
    /// <returns>Null if this is not the skin of this body, such as clothes that were fitted to another one.</returns>
    public Spot?[]? Match(Vector3[] places, Vector2[] texture, out bool sameTexture)
    {
        var closest = new (Spot Spot, float Distance, float Apart)?[places.Length];
        Parallel.For(0, places.Length, v => closest[v] = Closest(places[v], texture[v], false));
        var found = closest.Where(c => c is { Distance: < 0.0015f }).Select(c => c!.Value).ToArray();
        sameTexture = found.Count(c => c.Apart < SameTexture) > found.Length * 0.6f;
        if (places.Length == 0 || found.Length < places.Length * 0.8f)
            return null;

        var spots = new Spot?[places.Length];
        var same = sameTexture;
        Parallel.For(0, places.Length, v =>
        {
            // Where two sheets of skin lie close together, the texture tells which one it is.
            var best = same && closest[v] is { Apart: >= SameTexture } ? Closest(places[v], texture[v], true) : closest[v];
            if (best is { } on)
                spots[v] = on.Spot with { Texture = same ? on.Spot.Texture : texture[v] };
        });

        // Where the texture has a seam, more spots are in one place. They have to stay together, or there are tiny holes along the seam.
        foreach (var together in Enumerable.Range(0, places.Length).GroupBy(v => places[v]).Where(g => g.Count() > 1))
        {
            if (together.Where(v => spots[v] != null).OrderBy(v => Vector3.DistanceSquared(spots[v]!.Value.Place, places[v])).Select(v => spots[v]).FirstOrDefault() is not { } one)
                continue;

            foreach (var v in together)
                spots[v] = (spots[v] ?? one with { Texture = texture[v] }) with { Place = one.Place, Normal = one.Normal };
        }

        return spots;
    }

    private (Spot Spot, float Distance, float Apart)? Closest(Vector3 place, Vector2 texture, bool sameOnly)
    {
        Span<int> near = stackalloc int[32];
        Span<float> squares = stackalloc float[32];
        var there = _tree.Nearest(place, 0.03f, near, squares);
        (Spot Spot, float Distance, float Apart)? found = null;
        var (best, bestApart) = (Reach, float.MaxValue);
        for (var i = 0; i < there; i++)
        {
            var (a, b, c) = _triangles[near[i]];
            var (pa, pb, pc) = (_corners[a], _corners[b], _corners[c]);
            var share = SculptFit.ClosestShare(place, pa.Place, pb.Place, pc.Place);
            var on = pa.Place * share.X + pb.Place * share.Y + pc.Place * share.Z;
            var distance = Vector3.Distance(place, on);
            if (distance > best + Touching)
                continue;

            // The texture repeats, so whole steps are the same place. The skin stays in the copy it was in.
            var at = pa.Texture * share.X + pb.Texture * share.Y + pc.Texture * share.Z;
            at += new Vector2(MathF.Round(texture.X - at.X), MathF.Round(texture.Y - at.Y));
            var apart = Vector2.Distance(at, texture);
            if (!float.IsFinite(apart))
                apart = float.MaxValue;
            if (sameOnly && apart >= SameTexture || distance > best - Touching && apart >= bestApart)
                continue;

            var normal = pa.Normal * share.X + pb.Normal * share.Y + pc.Normal * share.Z;
            var most = share.X >= share.Y && share.X >= share.Z ? pa : share.Y >= share.Z ? pb : pc;
            var tangent = Direction(pa.Tangent, most.Tangent) * share.X + Direction(pb.Tangent, most.Tangent) * share.Y + Direction(pc.Tangent, most.Tangent) * share.Z;
            if (normal.LengthSquared() < 0.01f)
                continue;

            (best, bestApart) = (MathF.Min(best, distance), apart);
            found = (new Spot(on, at, Vector3.Normalize(normal), new Vector4(tangent.LengthSquared() > 0.01f ? Vector3.Normalize(tangent) : Vector3.Zero, most.Tangent.W)), distance, apart);
        }

        return found;
    }

    private static Vector3 Direction(Vector4 tangent, Vector4 like)
        => tangent.W * like.W < 0f ? Vector3.Zero : new Vector3(tangent.X, tangent.Y, tangent.Z);
}
