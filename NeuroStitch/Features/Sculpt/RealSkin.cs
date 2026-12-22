using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Penumbra.GameData.Data;
using Penumbra.GameData.Files;

namespace NeuroBoneEditor.Features.Sculpt;

/// <summary>
/// Tops and legs bring a copy of the skin around them, made for another body. Moved onto this body it still has other points, bones and
/// light, so it moves and shines differently. Here that copy is taken out, and the skin of the body itself goes in, exactly as it is.
/// </summary>
public static class RealSkin
{
    /// <summary>Skin of the body this close to skin of the clothes was there in the clothes too, in meters.</summary>
    private const float Shown = 0.004f;

    /// <summary>Skin of the clothes this close to the body is the same skin, in meters.</summary>
    private const float Same = 0.002f;

    /// <summary>A part of the body from another slot goes in when the clothes bring at least this much of it, such as the legs of a bodysuit.</summary>
    private const float Enough = 0.3f;

    /// <param name="model">The clothes, fitted to the body already.</param>
    /// <param name="body">The files of the bare body.</param>
    /// <param name="steps">How a model of a race is fitted to the character. Null for no change.</param>
    /// <param name="toRace">Makes a model of the first race one of the second. Null if there is no way.</param>
    /// <returns>The clothes with the real skin, or as they were if they have none or it is not the skin of this body.</returns>
    public static byte[] Apply(byte[] model, string gamePath, IEnumerable<(byte[] Bytes, string GamePath)> body, IReadOnlyDictionary<string, string> boneParents,
        Func<ushort, List<RacialDeformer>?> steps, Func<byte[], ushort, ushort, byte[]?> toRace)
    {
        var slot = SlotOf(gamePath);
        if (slot is not ("top" or "dwn" or "sho") || Read(model, gamePath, steps, boneParents) is not { } own)
            return model;

        var race = ModelMeshLoader.ModelRace(gamePath);
        var ownSkin = new BodySkin(new SculptMesh([own]));
        var parts = new List<(byte[] Bytes, ViewerModelPart Part, bool[] Never, bool[] Keep)>();
        foreach (var (file, path) in body.Where(b => SlotOf(b.GamePath) is "top" or "dwn"))
        {
            var bodyRace = ModelMeshLoader.ModelRace(path);
            if ((bodyRace == race ? file : toRace(file, bodyRace, race)) is not { } bytes || Read(bytes, gamePath, steps, boneParents) is not { } part)
                continue;

            var never = Weighted(part, SculptFit.IsHidden);
            var near = part.Positions.Select((p, v) => !never[v] && ownSkin.Near(p) <= Shown).ToArray();
            var used = part.Indices.Distinct().ToArray();
            if (used.Count(v => near[v]) >= used.Length * (SlotOf(path) == slot ? 0.001f : Enough))
                parts.Add((bytes, part, never, part.Indices.Chunk(3).Select(t => t.Any(v => near[v]) && !t.Any(v => never[v])).ToArray()));
        }

        if (parts.Count == 0)
            return model;

        // Hands and feet that come with the clothes stay: those are not part of these models of the body.
        var there = new BodySkin(new SculptMesh(parts.Select(p => p.Part).ToArray()));
        var ends = Weighted(own, bone => (LimbShare.Of(bone) & 8) != 0 || bone.StartsWith("j_asi_d", StringComparison.Ordinal) || bone.StartsWith("j_asi_e", StringComparison.Ordinal));
        var same = own.Positions.Select(p => there.Near(p) <= Same).ToArray();
        var drawn = own.Indices.Distinct().Where(v => !ends[v]).ToArray();
        if (drawn.Length == 0 || drawn.Count(v => same[v]) < drawn.Length * 0.5f)
            return model;

        // Clothes can have a strip of skin so narrow that it lies between the corners of the triangles of the body.
        foreach (var t in own.Indices.Chunk(3))
        {
            var (a, b, c) = (own.Positions[t[0]], own.Positions[t[1]], own.Positions[t[2]]);
            foreach (var place in (ReadOnlySpan<Vector3>)[a, b, c, (a + b) * 0.5f, (b + c) * 0.5f, (c + a) * 0.5f, (a + b + c) / 3f])
            {
                if (there.Below(place, Same) is { } on && !parts[on.Model].Part.Indices.AsSpan(on.Triangle * 3, 3).ToArray().Any(v => parts[on.Model].Never[v]))
                    parts[on.Model].Keep[on.Triangle] = true;
            }
        }

        // One row more around it, which ends below the fabric, so there is no gap where the clothes lay a bit off the body.
        foreach (var (_, part, never, keep) in parts)
        {
            // Spots that are on a seam of the texture are in the file more than once.
            var edge = part.Indices.Where((_, i) => keep[i / 3]).Select(v => part.Positions[v]).ToHashSet();
            for (var t = 0; t < keep.Length; t++)
                keep[t] |= Enumerable.Range(t * 3, 3).Select(i => part.Indices[i]).ToArray() is var corners && corners.Any(v => edge.Contains(part.Positions[v])) && !corners.Any(v => never[v]);
        }

        var clothes = new MdlFile(model);
        var hairs = SeeThrough(clothes);
        Drop(clothes, own, own.Indices.Chunk(3).Select(t => t.Any(v => ends[v]) ? t.All(v => same[v]) : t.Any(v => same[v])).ToArray(), hairs);
        var result = clothes.Write();
        try
        {
            foreach (var (bytes, part, _, keep) in parts)
            {
                // Cards with body hair only where the clothes had them too. Piercings and the like stay out.
                var real = new MdlFile(bytes);
                Drop(real, part, keep.Select(k => !k).ToArray(), SeeThrough(real).Except(SeeThrough(real, hairs)).ToHashSet(), true);
                result = ModelJoiner.Join(result, real.Write());
            }
        }
        catch (InvalidOperationException)
        {
            // No room for it in one model. The skin of the clothes lies on the body as well as it can.
            return model;
        }

        return result;

        // The meshes of see-through cards on the skin, all of them or those with a material that is also in the clothes.
        HashSet<int> SeeThrough(MdlFile mdl, HashSet<int>? alsoIn = null)
        {
            var names = alsoIn?.Select(m => clothes.Materials[clothes.Meshes[m].MaterialIndex]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Enumerable.Range(mdl.Lods[0].MeshIndex, mdl.Lods[0].MeshCount).Where(m => m < mdl.Meshes.Length && mdl.Meshes[m].MaterialIndex < mdl.Materials.Length
                && mdl.Materials[mdl.Meshes[m].MaterialIndex] is var name && ModelMeshLoader.IsSkinCard(name) && names?.Contains(name) != false).ToHashSet();
        }
    }

    private static string SlotOf(string gamePath)
        => Path.GetFileNameWithoutExtension(gamePath).Split('_')[^1].ToLowerInvariant();

    private static ViewerModelPart? Read(byte[] bytes, string gamePath, Func<ushort, List<RacialDeformer>?> steps, IReadOnlyDictionary<string, string> boneParents)
    {
        if (ModelMeshLoader.ReadModel(bytes, gamePath, true, strict: true) is not { } part || part.Indices.Length < 3)
            return null;

        if (steps(ModelMeshLoader.ModelRace(gamePath)) is { } way)
            ModelMeshLoader.Refit(part, way, boneParents);
        part.Group = "Body";
        return part;
    }

    /// <summary>The spots that hang on these bones for more than a little.</summary>
    private static bool[] Weighted(ViewerModelPart part, Func<string, bool> bone)
    {
        var wanted = part.BoneNames.Select(bone).ToArray();
        return Enumerable.Range(0, part.Positions.Length)
            .Select(v => Enumerable.Range(part.InfluenceStart[v], part.InfluenceStart[v + 1] - part.InfluenceStart[v]).Any(i => wanted[part.InfluenceBones[i]] && part.InfluenceWeights[i] > 0.1f)).ToArray();
    }

    /// <summary>Takes triangles out of a model. They stay in the file with all corners in one spot, which is not drawn.</summary>
    /// <param name="part">The skin of the model, with every triangle in the order of the file.</param>
    /// <param name="drop">For each triangle of the part.</param>
    /// <param name="whole">Meshes that are taken out completely.</param>
    /// <param name="onlySkin">Everything that is not in the part goes as well, except see-through cards that are not in <paramref name="whole"/>.</param>
    private static void Drop(MdlFile mdl, ViewerModelPart part, bool[] drop, HashSet<int> whole, bool onlySkin = false)
    {
        var data = mdl.RemainingData;
        var gone = new Dictionary<int, HashSet<int>>();
        var next = new Dictionary<int, int>();
        for (var t = 0; t < drop.Length; t++)
        {
            var mesh = part.Meshes[part.Indices[t * 3]];
            var at = next.GetValueOrDefault(mesh);
            next[mesh] = at + 1;
            if (!gone.TryGetValue(mesh, out var list))
                gone[mesh] = list = [];
            if (drop[t])
                list.Add(at);
        }

        var lod = mdl.Lods[0];
        for (int m = lod.MeshIndex; m < Math.Min(lod.MeshIndex + lod.MeshCount, mdl.Meshes.Length); m++)
        {
            var mesh = mdl.Meshes[m];
            var card = mesh.MaterialIndex < mdl.Materials.Length && ModelMeshLoader.IsSkinCard(mdl.Materials[mesh.MaterialIndex]);
            var all = whole.Contains(m) || onlySkin && !card && !gone.ContainsKey(m);
            if (!all && gone.GetValueOrDefault(m) is not { Count: > 0 })
                continue;

            bool Gone(int triangle)
                => all || gone[m].Contains(triangle);

            for (var i = 0; i < mesh.IndexCount; i++)
            {
                var at = mdl.IndexOffset[0] + 2L * (mesh.StartIndex + i);
                if (Gone(i / 3) && at + 2 <= data.Length)
                    (data[at], data[at + 1]) = (0, 0);
            }

            // The other shapes of the model would bring corners of them back.
            foreach (var change in mdl.Shapes.SelectMany(s => mdl.ShapeMeshes.Skip(s.ShapeMeshStartIndex[0]).Take(s.ShapeMeshCount[0])).Where(c => c.MeshIndexOffset == mesh.StartIndex))
            {
                for (var c = (long)change.ShapeValueOffset; c < Math.Min((long)change.ShapeValueOffset + change.ShapeValueCount, mdl.ShapeValues.Length); c++)
                {
                    var value = mdl.ShapeValues[(int)c];
                    if (!Gone(value.BaseIndicesIndex / 3))
                        continue;

                    value.ReplacingVertexIndex = 0;
                    mdl.ShapeValues[(int)c] = value;
                }
            }
        }
    }
}
