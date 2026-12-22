using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.ModelStructs;

namespace NeuroStitch.Features.Sculpt;

/// <summary>Puts two models into one, such as the ears of one tail mod and the tail of another. Nothing in either of them moves.</summary>
public static class ModelJoiner
{
    private const int MaxAttributes = 32;

    /// <summary>The game has room for this many materials in one model (CharacterBase.MaterialsPerSlot).</summary>
    public const int MaxMaterials = 10;

    /// <summary>The game breaks models with more points than fit in this many bytes: parts vanish or shoot out as black shards.</summary>
    public const int MaxPointBytes = 16 * 1024 * 1024;

    /// <summary>The materials that something visible uses. Parts that are hidden do not count.</summary>
    public static HashSet<string> UsedMaterials(MdlFile mdl)
        => Seen(mdl).Select(m => mdl.Meshes[m.Mesh].MaterialIndex).Where(m => m < mdl.Materials.Length).Select(m => mdl.Materials[m]).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Hats, hair and tops can have bones of their own, which only exist while that item is worn. On another item those parts
    /// hang on the head or chest instead, else they would be pulled out of shape.
    /// </summary>
    public static string CommonBone(string bone)
        => bone.StartsWith("j_ex_met", StringComparison.OrdinalIgnoreCase) || bone.StartsWith("j_ex_h", StringComparison.OrdinalIgnoreCase) ? "j_kao" : bone.StartsWith("j_ex_top", StringComparison.OrdinalIgnoreCase) ? "j_sebo_c" : bone;

    /// <summary>The meshes of the closest level of detail that can be seen, each with its parts that can be seen.</summary>
    private static List<(int Mesh, List<MdlStructs.SubmeshStruct> Parts)> Seen(MdlFile mdl)
    {
        // Hidden parts have triangles with all corners in one spot, see ModelMeshLoader.Hide.
        bool Any(long start, long count)
        {
            for (var i = start; i + 2 < start + count; i += 3)
            {
                var at = mdl.IndexOffset[0] + 2 * i;
                if (at + 6 > mdl.RemainingData.Length)
                    return false;

                var (x, y, z) = (BitConverter.ToUInt16(mdl.RemainingData, (int)at), BitConverter.ToUInt16(mdl.RemainingData, (int)at + 2), BitConverter.ToUInt16(mdl.RemainingData, (int)at + 4));
                if (x != y || y != z)
                    return true;
            }

            return false;
        }

        var found = new List<(int, List<MdlStructs.SubmeshStruct>)>();
        var lod = mdl.Lods[0];
        for (int m = lod.MeshIndex; m < Math.Min(lod.MeshIndex + lod.MeshCount, mdl.Meshes.Length); m++)
        {
            var mesh = mdl.Meshes[m];
            var parts = mdl.SubMeshes.Skip(mesh.SubMeshIndex).Take(mesh.SubMeshCount).Where(s => Any(s.IndexOffset, s.IndexCount)).ToList();
            if (parts.Count > 0 || mesh.SubMeshCount == 0 && Any(mesh.StartIndex, mesh.IndexCount))
                found.Add((m, parts));
        }

        return found;
    }

    /// <summary>One model for another slot, such as a ring that becomes glasses. Everything seen now stays, and the game does not switch any of it.</summary>
    /// <exception cref="InvalidOperationException">It does not fit. The message says why, simply.</exception>
    public static byte[] ForOtherSlot(byte[] model)
        => Join(model, null, true);

    /// <summary>Hangs a whole model on one bone, for something small that was moved to another place of the body, such as a ring on a face.</summary>
    public static byte[] HangOn(byte[] model, string bone)
    {
        var mdl = new MdlFile(ForOtherSlot(model));
        mdl.Bones = mdl.Bones.Select(_ => bone).ToArray();
        return ForOtherSlot(mdl.Write());
    }

    /// <summary>The model without everything that uses these materials. What is left out stays in it, but can not be seen.</summary>
    public static byte[] Without(byte[] model, Func<string, bool> material)
    {
        var mdl = new MdlFile(model);
        var lod = mdl.Lods[0];
        for (int m = lod.MeshIndex; m < Math.Min(lod.MeshIndex + lod.MeshCount, mdl.Meshes.Length); m++)
        {
            var mesh = mdl.Meshes[m];
            if (mesh.MaterialIndex >= mdl.Materials.Length || !material(mdl.Materials[mesh.MaterialIndex]))
                continue;

            var from = (int)mdl.IndexOffset[0] + 2 * (int)mesh.StartIndex;
            var indices = mdl.RemainingData.AsSpan(from, Math.Min(2 * (int)mesh.IndexCount, mdl.RemainingData.Length - from));
            for (var i = 2; i + 1 < indices.Length; i += 2)
                (indices[i], indices[i + 1]) = (indices[0], indices[1]);
        }

        return mdl.Write();
    }

    /// <summary>One model with everything of both that can be seen. Only the closest level of detail is kept, the game then uses that one at any distance.</summary>
    /// <param name="foreign">The second is from another slot, such as a hat that goes on a top. What the game switches by slot is then left as it looks now.</param>
    /// <exception cref="InvalidOperationException">The two do not fit in one model. The message says why, simply.</exception>
    public static byte[] Join(byte[] first, byte[]? second, bool foreign = false)
    {
        var (a, b) = (new MdlFile(first), new MdlFile(second ?? first));
        if (!a.Valid || !b.Valid || a.LodCount == 0 || b.LodCount == 0)
            throw new InvalidOperationException("one of the models could not be read");

        if (foreign)
        {
            b.Bones = b.Bones.Select(CommonBone).ToArray();
            b.Attributes = [];
            b.Shapes = [];
            if (second == null)
                a = b;
        }

        var materials = UsedMaterials(a).Union(UsedMaterials(b), StringComparer.OrdinalIgnoreCase).ToArray();
        if (materials.Length > MaxMaterials)
            throw new InvalidOperationException($"together they have {materials.Length} materials, but the game can only show {MaxMaterials} in one model. Snip something off: for two tails, untick Ears at one and Tail at the other. For the rest, use Show / hide at the top right of the view");

        var bones = a.Bones.Union(b.Bones, StringComparer.Ordinal).ToArray();
        var attributes = a.Attributes.Union(b.Attributes, StringComparer.Ordinal).ToArray();
        if (attributes.Length > MaxAttributes)
            throw new InvalidOperationException($"together they have more than {MaxAttributes} parts that can be switched");

        var joined = new MdlFile(first)
        {
            Version = MdlFile.V6,
            LodCount = 1,
            Bones = bones,
            Attributes = attributes,
            Materials = materials,
            Radius = MathF.Max(a.Radius, b.Radius),
            ExtraLods = [],
            TerrainShadowMeshes = [],
            TerrainShadowSubMeshes = [],
            BoundingBoxes = Around(a.BoundingBoxes, b.BoundingBoxes),
            ModelBoundingBoxes = Around(a.ModelBoundingBoxes, b.ModelBoundingBoxes),
        };
        joined.Flags2 &= ~MdlStructs.ModelFlags2.ExtraLodEnabled;
        joined.BoneBoundingBoxes = bones.Select(bone =>
        {
            var (i, j) = (Array.IndexOf(a.Bones, bone), Array.IndexOf(b.Bones, bone));
            return i < 0 ? b.BoneBoundingBoxes[j] : j < 0 ? a.BoneBoundingBoxes[i] : Around(a.BoneBoundingBoxes[i], b.BoneBoundingBoxes[j]);
        }).ToArray();

        var declarations = new List<MdlStructs.VertexDeclarationStruct>();
        var meshes = new List<MeshStruct>();
        var subMeshes = new List<MdlStructs.SubmeshStruct>();
        var tables = new List<BoneTableStruct>();
        var boneMap = new List<ushort>();
        var shapes = new List<(string Name, uint Mesh, MdlStructs.ShapeValueStruct[] Values)>();
        var (vertices, indices) = (new List<byte>(), new List<byte>());

        void Add(MdlFile mdl)
        {
            var (vertexStart, indexStart) = ((uint)vertices.Count, (uint)indices.Count / 2);
            var firstTable = tables.Count;
            foreach (var table in mdl.BoneTables)
            {
                var used = table.BoneIndex.Take((int)table.BoneCount).Select(i => (ushort)Array.IndexOf(bones, mdl.Bones[i])).ToArray();
                tables.Add(new BoneTableStruct { BoneIndex = used, BoneCount = (uint)used.Length });
            }

            foreach (var (m, parts) in Seen(mdl))
            {
                var mesh = mdl.Meshes[m];
                foreach (var shape in mdl.Shapes)
                {
                    foreach (var change in mdl.ShapeMeshes.Skip(shape.ShapeMeshStartIndex[0]).Take(shape.ShapeMeshCount[0]).Where(c => c.MeshIndexOffset == mesh.StartIndex))
                        shapes.Add((shape.ShapeName, mesh.StartIndex + indexStart, mdl.ShapeValues.Skip((int)change.ShapeValueOffset).Take((int)change.ShapeValueCount).ToArray()));
                }

                var firstSub = subMeshes.Count;
                var boneCount = mesh.BoneTableIndex < mdl.BoneTables.Length ? (int)mdl.BoneTables[mesh.BoneTableIndex].BoneCount : 0;
                foreach (var old in parts)
                {
                    var sub = old;
                    sub.IndexOffset += indexStart;

                    // Which bones of the table of its mesh a part uses. In many mods this points past the end of the list, so then it gets all of them.
                    var used = mdl.SubMeshBoneMap.Skip(old.BoneStartIndex).Take(old.BoneCount).ToArray();
                    if (used.Length != old.BoneCount || used.Length == 0 || used.Any(i => i >= boneCount))
                        used = Enumerable.Range(0, boneCount).Select(i => (ushort)i).ToArray();
                    (sub.BoneStartIndex, sub.BoneCount) = ((ushort)boneMap.Count, (ushort)used.Length);
                    boneMap.AddRange(used);
                    sub.AttributeIndexMask = 0;
                    for (var i = 0; i < mdl.Attributes.Length; i++)
                    {
                        if ((old.AttributeIndexMask >> i & 1) != 0)
                            sub.AttributeIndexMask |= 1u << Array.IndexOf(attributes, mdl.Attributes[i]);
                    }

                    subMeshes.Add(sub);
                }

                (mesh.SubMeshIndex, mesh.SubMeshCount) = ((ushort)firstSub, (ushort)parts.Count);
                var material = mesh.MaterialIndex < mdl.Materials.Length ? mdl.Materials[mesh.MaterialIndex] : string.Empty;
                mesh.MaterialIndex = (ushort)Math.Max(0, Array.FindIndex(materials, n => n.Equals(material, StringComparison.OrdinalIgnoreCase)));
                if (mesh.BoneTableIndex < mdl.BoneTables.Length)
                    mesh.BoneTableIndex = (ushort)(mesh.BoneTableIndex + firstTable);
                mesh.StartIndex += indexStart;
                mesh.VertexBufferOffset1 += vertexStart;
                mesh.VertexBufferOffset2 += vertexStart;
                mesh.VertexBufferOffset3 += vertexStart;
                meshes.Add(mesh);
                declarations.Add(mdl.VertexDeclarations[m]);
            }

            vertices.AddRange(mdl.RemainingData.AsSpan((int)mdl.VertexOffset[0], (int)mdl.VertexBufferSize[0]));
            indices.AddRange(mdl.RemainingData.AsSpan((int)mdl.IndexOffset[0], (int)mdl.IndexBufferSize[0]));
            vertices.AddRange(new byte[(16 - vertices.Count % 16) % 16]);
            indices.AddRange(new byte[(16 - indices.Count % 16) % 16]);
        }

        Add(a);
        if (second != null)
            Add(b);
        if (meshes.Count == 0)
            throw new InvalidOperationException("everything in them is hidden");
        // A single model that is this big came that way, so only joining is stopped.
        if (second != null && vertices.Count > MaxPointBytes)
            throw new InvalidOperationException($"together they are too detailed for the game ({vertices.Count / 1048576f:0.0} MB of points, and 16 is the most). Leave one of them out, or use a lighter version of it");

        var shapeMeshes = new List<MdlStructs.ShapeMeshStruct>();
        var shapeValues = new List<MdlStructs.ShapeValueStruct>();
        joined.Shapes = shapes.GroupBy(s => s.Name).Select(group =>
        {
            var start = shapeMeshes.Count;
            foreach (var (_, mesh, values) in group)
            {
                shapeMeshes.Add(new MdlStructs.ShapeMeshStruct { MeshIndexOffset = mesh, ShapeValueOffset = (uint)shapeValues.Count, ShapeValueCount = (uint)values.Length });
                shapeValues.AddRange(values);
            }

            return new MdlFile.Shape { ShapeName = group.Key, ShapeMeshStartIndex = [(ushort)start, 0, 0], ShapeMeshCount = [(ushort)(shapeMeshes.Count - start), 0, 0] };
        }).ToArray();
        if (shapeValues.Count > ushort.MaxValue || boneMap.Count > ushort.MaxValue)
            throw new InvalidOperationException("together they are too big for one model");

        joined.VertexDeclarations = declarations.ToArray();
        joined.Meshes = meshes.ToArray();
        joined.SubMeshes = subMeshes.ToArray();
        joined.BoneTables = tables.ToArray();
        joined.SubMeshBoneMap = boneMap.ToArray();
        joined.ShapeMeshes = shapeMeshes.ToArray();
        joined.ShapeValues = shapeValues.ToArray();
        joined.VertexOffset = [0, 0, 0];
        joined.IndexOffset = [(uint)vertices.Count, 0, 0];
        joined.VertexBufferSize = [(uint)vertices.Count, 0, 0];
        joined.IndexBufferSize = [(uint)indices.Count, 0, 0];
        joined.RemainingData = [.. vertices, .. indices];
        var count = (ushort)meshes.Count;
        // The other kinds of meshes, such as water, are not used on characters: they start after the last one, and there are none.
        joined.Lods =
        [
            new MdlStructs.LodStruct
            {
                MeshCount = count, WaterMeshIndex = count, ShadowMeshIndex = count, VerticalFogMeshIndex = count,
                Unknown1 = a.Lods[0].Unknown1,
                VertexBufferSize = (uint)vertices.Count, IndexBufferSize = (uint)indices.Count, VertexDataOffset = 0, IndexDataOffset = (uint)vertices.Count,
            },
            new MdlStructs.LodStruct { MeshIndex = count, WaterMeshIndex = count, ShadowMeshIndex = count, VerticalFogMeshIndex = count },
            new MdlStructs.LodStruct { MeshIndex = count, WaterMeshIndex = count, ShadowMeshIndex = count, VerticalFogMeshIndex = count },
        ];
        return joined.Write();
    }

    private static MdlStructs.BoundingBoxStruct Around(MdlStructs.BoundingBoxStruct a, MdlStructs.BoundingBoxStruct b)
        => new() { Min = a.Min.Zip(b.Min, MathF.Min).ToArray(), Max = a.Max.Zip(b.Max, MathF.Max).ToArray() };
}
