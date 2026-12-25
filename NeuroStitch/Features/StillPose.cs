using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.Features;

/// <summary>
/// Shows models in one of the still poses of <see cref="ViewerPose"/>, instead of the pose they were made in.
/// Only for showing: what is sculpted or fitted stays in the pose the models were made in.
/// </summary>
public sealed class StillPose
{
    private static readonly IReadOnlyDictionary<string, ViewerBoneEdit> NoEdits = new Dictionary<string, ViewerBoneEdit>();

    private readonly Dictionary<string, Matrix4x4> _skins = new();
    private readonly ConcurrentDictionary<ViewerModelPart, (Matrix4x4[] Palette, bool[] Has, Matrix4x4 Fallback)> _palettes = new();
    private readonly ConcurrentDictionary<SculptMesh, (int[] Model, int[] Vertex)> _spots = new();

    public ViewerPose Pose { get; }

    /// <summary>How every bone moved, by name.</summary>
    public IReadOnlyDictionary<string, Matrix4x4> Skins
        => _skins;

    private StillPose(ViewerPose pose)
        => Pose = pose;

    /// <summary>Puts the bones of the character in <paramref name="nodes"/> into the pose.</summary>
    /// <returns>Null if there were no bones to pose.</returns>
    public static StillPose? Of(List<BoneNode> nodes, ViewerPose pose, IReadOnlyDictionary<string, ViewerBoneEdit>? edits = null)
    {
        if (nodes.Count == 0)
            return null;

        ViewerTPose.Apply(nodes, edits ?? NoEdits, pose);
        var still = new StillPose(pose);
        foreach (var node in nodes)
        {
            if (node.HasSkin && node.Name.Length > 0)
                still._skins.TryAdd(node.Name, node.Skin);
        }

        return still._skins.Count > 0 ? still : null;
    }

    /// <summary>Where a vertex of a model is in the pose, and which way its surface faces.</summary>
    /// <param name="place">Where it is now in the pose the model was made in, such as after a sculpt.</param>
    public (Vector3 Place, Vector3 Normal) Move(ViewerModelPart part, int vertex, Vector3 place, Vector3 normal)
    {
        if (vertex + 1 >= part.InfluenceStart.Length)
            return (place, normal);

        var (palette, has, fallback) = PaletteOf(part);
        var (sum, way, total) = (Vector3.Zero, Vector3.Zero, 0f);
        for (var i = part.InfluenceStart[vertex]; i < part.InfluenceStart[vertex + 1]; i++)
        {
            var bone = part.InfluenceBones[i];
            if (bone >= has.Length || !has[bone])
                continue;

            var weight = part.InfluenceWeights[i];
            sum += Vector3.Transform(place, palette[bone]) * weight;
            way += Vector3.TransformNormal(normal, palette[bone]) * weight;
            total += weight;
        }

        if (total < 1e-4f)
            return (Vector3.Transform(place, fallback), Direction(Vector3.TransformNormal(normal, fallback), normal));

        return (sum / total, Direction(way, normal));
    }

    /// <summary>All spots of a joined mesh in the pose.</summary>
    public void Move(SculptMesh mesh, IReadOnlyList<Vector3> places, IReadOnlyList<Vector3> normals, Vector3[] posedPlaces, Vector3[] posedNormals)
    {
        var (model, vertex) = SpotsOf(mesh);
        for (var s = 0; s < places.Count && s < posedPlaces.Length; s++)
        {
            (posedPlaces[s], posedNormals[s]) = model[s] < 0
                ? (places[s], normals[s])
                : Move(mesh.Models[model[s]], vertex[s], places[s], normals[s]);
        }
    }

    /// <summary>What <see cref="Move(ViewerModelPart, int, Vector3, Vector3)"/> does to one corner, the other way around.</summary>
    /// <returns>False if it can not be undone, such as where a bone is made so small that nothing is left.</returns>
    public bool BackFrom(ViewerModelPart part, int vertex, out Matrix4x4 back)
    {
        back = Matrix4x4.Identity;
        if (vertex + 1 >= part.InfluenceStart.Length)
            return true;

        var (palette, has, fallback) = PaletteOf(part);
        var (sum, total) = (default(Matrix4x4), 0f);
        for (var i = part.InfluenceStart[vertex]; i < part.InfluenceStart[vertex + 1]; i++)
        {
            var bone = part.InfluenceBones[i];
            if (bone >= has.Length || !has[bone])
                continue;

            sum += palette[bone] * part.InfluenceWeights[i];
            total += part.InfluenceWeights[i];
        }

        var there = total < 1e-4f ? fallback : sum * (1f / total);
        return MathF.Abs(there.GetDeterminant()) > 1e-6f && Matrix4x4.Invert(there, out back);
    }

    // A spot of a joined mesh can come from more than one model; any one of them moves it the same way.
    private (int[] Model, int[] Vertex) SpotsOf(SculptMesh mesh)
    {
        if (_spots.TryGetValue(mesh, out var known))
            return known;

        var count = mesh.Current.Count;
        var (model, vertex) = (new int[count], new int[count]);
        Array.Fill(model, -1);
        for (var m = 0; m < mesh.Models.Count; m++)
        {
            var joined = mesh.Joined[m];
            for (var v = 0; v < joined.Length; v++)
            {
                var spot = joined[v];
                if (spot >= 0 && spot < count && model[spot] < 0)
                    (model[spot], vertex[spot]) = (m, v);
            }
        }

        // Only a few meshes are shown at a time: the body, and the skin some clothes bring.
        if (_spots.Count > 16)
            _spots.Clear();
        return _spots[mesh] = (model, vertex);
    }

    /// <summary>How each bone of a model moves in this pose. Remembered for each model.</summary>
    private (Matrix4x4[] Palette, bool[] Has, Matrix4x4 Fallback) PaletteOf(ViewerModelPart part)
    {
        if (_palettes.TryGetValue(part, out var known))
            return known;

        var palette = new Matrix4x4[part.BoneNames.Length];
        var has = new bool[palette.Length];
        for (var i = 0; i < palette.Length; i++)
            has[i] = _skins.TryGetValue(part.BoneNames[i], out palette[i]);

        // Vertices without bones of their own follow the head or the hips.
        var main = part.Kind is "Face" or "Hair" or "Ear" ? "j_kao" : "j_kosi";
        var fallback = _skins.TryGetValue(main, out var found) ? found : Matrix4x4.Identity;
        if (_palettes.Count > 256)
            _palettes.Clear();
        return _palettes[part] = (palette, has, fallback);
    }

    private static Vector3 Direction(Vector3 way, Vector3 before)
        => way.LengthSquared() > 1e-12f ? Vector3.Normalize(way) : before;
}
