using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Penumbra.GameData.Files;

namespace NeuroStitch.Features;

/// <summary>The separate parts inside a model, such as the shorts and the tights of one leg item, and hiding them.</summary>
public static partial class ModelMeshLoader
{
    private static string PartId(int mesh, uint mask)
        => $"{mesh}.{mask:X}";

    // Marks the part of a mesh that follows the head, such as ears that a mod put inside the model of a tail.
    // Models have at most 32 attributes, but this bit is only used where they have fewer.
    private const uint HeadBit = 0x8000_0000;

    private static string[] AttributesOf(MdlFile mdl, uint mask)
        => mdl.Attributes.Where((_, i) => i < 32 && ((mask & ~HeadBit) >> i & 1) != 0).ToArray();

    /// <summary>
    /// Pieces of a mesh that are switched by the same attributes belong together. The ranges count from the start of the mesh.
    /// In a model with both tail and head bones, such as a tail with ears, what follows the head is a piece of its own:
    /// that way the ears can be snipped off one tail and the tail off another, on any race.
    /// </summary>
    /// <param name="split">False to keep pieces that follow the head together with the rest, for attributes that the game switches.</param>
    private static List<(uint Mask, List<(long Start, long End)> Ranges)> PartsOf(MdlFile mdl, int meshIndex, bool split = true)
    {
        var mesh = mdl.Meshes[meshIndex];
        var parts = Enumerable.Range(mesh.SubMeshIndex, mesh.SubMeshCount).Where(s => s < mdl.SubMeshes.Length).Select(s => mdl.SubMeshes[s])
            .GroupBy(s => s.AttributeIndexMask)
            .Select(g => (g.Key, g.Select(s => ((long)s.IndexOffset - mesh.StartIndex, (long)s.IndexOffset - mesh.StartIndex + s.IndexCount)).ToList())).ToList();
        if (parts.Count == 0)
            parts = [(0u, [(0L, (long)mesh.IndexCount)])];
        if (!split || OnHead(mdl, meshIndex) is not { } onHead)
            return parts;

        var found = new List<(uint Mask, List<(long Start, long End)> Ranges)>();
        foreach (var (mask, ranges) in parts)
        {
            var (head, rest) = (new List<(long Start, long End)>(), new List<(long Start, long End)>());
            foreach (var (start, end) in ranges)
            {
                for (var i = Math.Max(0, start); i + 3 <= Math.Min(end, onHead.Length * 3L); i += 3)
                {
                    var into = onHead[i / 3] ? head : rest;
                    if (into.Count > 0 && into[^1].End == i)
                        into[^1] = (into[^1].Start, i + 3);
                    else
                        into.Add((i, i + 3));
                }
            }

            if (head.Count == 0 || rest.Count == 0)
                found.Add((mask, ranges));
            else
            {
                found.Add((mask, rest));
                found.Add((mask | HeadBit, head));
            }
        }

        return found;
    }

    /// <summary>For each of <see cref="ViewerModelPart.PartNames"/>: whether most of it follows the head, such as the ears in the model of a tail.</summary>
    public static bool[] PartsOnHead(ViewerModelPart part)
    {
        var (head, all) = (new float[part.PartNames.Length], new float[part.PartNames.Length]);
        for (var t = 0; t < part.TriangleParts.Length; t++)
        {
            var (group, vertex) = (part.TriangleParts[t], part.Indices[t * 3]);
            for (var i = part.InfluenceStart[vertex]; i < part.InfluenceStart[vertex + 1]; i++)
            {
                all[group] += part.InfluenceWeights[i];
                if (IsHeadBone(part.BoneNames[part.InfluenceBones[i]]))
                    head[group] += part.InfluenceWeights[i];
            }
        }

        return head.Select((h, i) => h > all[i] * 0.5f).ToArray();
    }

    private static readonly string[] HeadBones = ["j_kao", "j_mimi", "j_zer", "n_ear", "j_kami", "j_ago", "j_f_", "n_f_", "j_ex_h"];

    private static bool IsHeadBone(string bone)
        => HeadBones.Any(b => bone.StartsWith(b, StringComparison.OrdinalIgnoreCase));

    /// <summary>For each triangle of a mesh in a model with tail and head bones: whether it follows the head. Null for other models.</summary>
    private static bool[]? OnHead(MdlFile mdl, int meshIndex)
    {
        if (mdl.Attributes.Length >= 32 || !mdl.Bones.Any(b => b.Contains("sippo", StringComparison.OrdinalIgnoreCase)) || !mdl.Bones.Any(IsHeadBone))
            return null;

        var lod = 0;
        while (lod + 1 < Math.Min((int)mdl.LodCount, mdl.Lods.Length) && meshIndex >= mdl.Lods[lod].MeshIndex + mdl.Lods[lod].MeshCount)
            lod++;

        var mesh = mdl.Meshes[meshIndex];
        var (starts, bones, weights) = (new List<int>(), new List<ushort>(), new List<float>());
        ReadInfluences(mdl, meshIndex, starts, bones, weights, lod);
        if (starts.Count != mesh.VertexCount)
            return null;

        var share = new float[mesh.VertexCount];
        for (var v = 0; v < share.Length; v++)
        {
            for (var i = v == 0 ? 0 : starts[v - 1]; i < starts[v]; i++)
            {
                if (IsHeadBone(mdl.Bones[bones[i]]))
                    share[v] += weights[i];
            }
        }

        var data = mdl.RemainingData;
        var onHead = new bool[mesh.IndexCount / 3];
        for (var t = 0; t < onHead.Length; t++)
        {
            var sum = 0f;
            for (var c = 0; c < 3; c++)
            {
                var at = (long)mdl.IndexOffset[lod] + 2L * (mesh.StartIndex + t * 3 + c);
                if (at + 2 > data.Length)
                    return null;

                var vertex = BitConverter.ToUInt16(data, (int)at);
                sum += vertex < share.Length ? share[vertex] : 0f;
            }

            onHead[t] = sum >= 1.5f;
        }

        return onHead;
    }

    /// <summary>A name for a part, from the names in the model that switch it, or else from its material.</summary>
    private static string PartName(MdlFile mdl, int meshIndex, uint mask)
    {
        if ((mask & HeadBit) != 0)
            return $"{PartName(mdl, meshIndex, mask & ~HeadBit)} on the head (ears)";

        var attributes = AttributesOf(mdl, mask);
        var name = attributes.Length > 0
            ? string.Join(" ", attributes.Select(a => a.StartsWith("atrx_", StringComparison.OrdinalIgnoreCase) ? a[5..] : a.StartsWith("atr_", StringComparison.OrdinalIgnoreCase) ? a[4..] : a))
            : mdl.Meshes[meshIndex].MaterialIndex < mdl.Materials.Length
                ? Path.GetFileNameWithoutExtension(mdl.Materials[mdl.Meshes[meshIndex].MaterialIndex])
                : "part";
        return name.Replace('_', ' ').Trim();
    }

    /// <summary>
    /// Some tails use the material of the ears for the core of the tail. Parts with the same name count as layers of one thing,
    /// so the core would move and hide together with an ear. Here it gets a name of its own. Only for the view: toggles keep the names they have.
    /// </summary>
    private static List<(string Id, string Name, string[] Attributes)> TellTailFromEars(MdlFile mdl, int firstMesh, List<(string Id, string Name, string[] Attributes)> parts)
    {
        var shared = parts.GroupBy(p => p.Name).Where(g => g.Select(p => MeshOf(p.Id)).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        if (shared.Count == 0)
            return parts;

        // Null: not a model with tail and head bones. A mesh that is partly ears has the ears split off already.
        var onHead = parts.Where(p => shared.Contains(p.Name)).Select(p => MeshOf(p.Id)).Distinct()
            .ToDictionary(m => m, m => OnHead(mdl, firstMesh + m) is { Length: > 0 } head ? head.Count(h => h) * 2 > head.Length : (bool?)null);
        foreach (var name in shared)
        {
            var meshes = parts.Where(p => p.Name == name).Select(p => onHead[MeshOf(p.Id)]).ToList();
            if (!meshes.Contains(true) || !meshes.Contains(false))
                continue;

            for (var i = 0; i < parts.Count; i++)
            {
                if (parts[i].Name == name && onHead[MeshOf(parts[i].Id)] == false)
                    parts[i] = parts[i] with { Name = $"{name} (part of the tail)" };
            }
        }

        return parts;

        static int MeshOf(string id)
            => int.Parse(id[..id.IndexOf('.')], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>What the shapes in a model change: which corner of a triangle goes to which other point.</summary>
    private static IEnumerable<(string Name, int Corner, int Vertex)> ShapeChanges(MdlFile mdl, int meshIndex, int lod)
    {
        foreach (var shape in mdl.Shapes)
        {
            for (int s = shape.ShapeMeshStartIndex[lod]; s < Math.Min(shape.ShapeMeshStartIndex[lod] + shape.ShapeMeshCount[lod], mdl.ShapeMeshes.Length); s++)
            {
                var changes = mdl.ShapeMeshes[s];
                if (changes.MeshIndexOffset != mdl.Meshes[meshIndex].StartIndex)
                    continue;

                for (var c = (long)changes.ShapeValueOffset; c < Math.Min((long)changes.ShapeValueOffset + changes.ShapeValueCount, mdl.ShapeValues.Length); c++)
                    yield return (shape.ShapeName, mdl.ShapeValues[(int)c].BaseIndicesIndex, mdl.ShapeValues[(int)c].ReplacingVertexIndex);
            }
        }
    }

    /// <summary>A copy of a model in which some parts can not be seen. Everything else stays where it is.</summary>
    /// <param name="hidden">Names from <see cref="ViewerModelPart.PartNames"/>.</param>
    /// <returns>Null if it has none of these parts.</returns>
    public static byte[]? Hide(byte[] original, IReadOnlySet<string> hidden)
    {
        var mdl = new MdlFile(original);
        if (hidden.Count == 0 || !mdl.Valid)
            return null;

        var data = (byte[])mdl.RemainingData.Clone();
        var touched = false;
        for (var lod = 0; lod < Math.Min((int)mdl.LodCount, mdl.Lods.Length); lod++)
        {
            var info = mdl.Lods[lod];
            for (int m = info.MeshIndex; m < Math.Min(info.MeshIndex + info.MeshCount, mdl.Meshes.Length); m++)
            {
                var mesh = mdl.Meshes[m];
                foreach (var (mask, ranges) in PartsOf(mdl, m))
                {
                    if (!hidden.Contains(PartId(m - info.MeshIndex, mask)))
                        continue;

                    // Triangles with all corners in one spot are not drawn.
                    foreach (var (start, end) in ranges)
                    {
                        for (var i = Math.Max(0, start); i < Math.Min(end, mesh.IndexCount); i++)
                        {
                            var at = (long)mdl.IndexOffset[lod] + 2L * (mesh.StartIndex + i);
                            if (at + 2 <= data.Length)
                                (data[at], data[at + 1], touched) = (0, 0, true);
                        }
                    }

                    // The other shapes of the model would bring corners of them back.
                    foreach (var shape in mdl.Shapes)
                    {
                        for (int s = shape.ShapeMeshStartIndex[lod]; s < Math.Min(shape.ShapeMeshStartIndex[lod] + shape.ShapeMeshCount[lod], mdl.ShapeMeshes.Length); s++)
                        {
                            var changes = mdl.ShapeMeshes[s];
                            if (changes.MeshIndexOffset != mesh.StartIndex)
                                continue;

                            for (var c = (long)changes.ShapeValueOffset; c < Math.Min((long)changes.ShapeValueOffset + changes.ShapeValueCount, mdl.ShapeValues.Length); c++)
                            {
                                var change = mdl.ShapeValues[(int)c];
                                if (!ranges.Any(r => change.BaseIndicesIndex >= r.Start && change.BaseIndicesIndex < r.End))
                                    continue;

                                change.ReplacingVertexIndex = 0;
                                mdl.ShapeValues[(int)c] = change;
                            }
                        }
                    }
                }
            }
        }

        if (!touched)
            return null;

        mdl.RemainingData = data;
        return mdl.Write();
    }
}
