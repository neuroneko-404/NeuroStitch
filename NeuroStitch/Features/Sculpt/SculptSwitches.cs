using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NeuroBoneEditor.Features.Sculpt;
using Penumbra.GameData.Files;

namespace NeuroBoneEditor.Features;

/// <summary>One tick in Penumbra that hides a part of a model.</summary>
/// <param name="Name">What the tick is called.</param>
/// <param name="Attribute">The name in the model that the part listens to.</param>
/// <param name="Key">The item it belongs to, such as e6039_top.</param>
/// <param name="Parts">Which of <see cref="ViewerModelPart.PartNames"/> it hides, by id.</param>
public sealed record PartSwitch(string Name, string Attribute, string Key, string[] Parts);

public static partial class ModelMeshLoader
{
    private const int MaxAttributes = 32;

    /// <summary>
    /// A copy of a model in which every part of the clothes listens to a name of its own, so Penumbra can hide it. Skin is left alone.
    /// Nothing looks different until a switch is used.
    /// </summary>
    /// <returns>The same bytes and no switches if the model has no parts that can be switched.</returns>
    public static (byte[] Model, List<PartSwitch> Switches) AddSwitches(byte[] original, string gamePath)
    {
        var key = ModModels.KeyOf(gamePath);
        var mdl = new MdlFile(original);
        if (!mdl.Valid || ModModels.SwitchTargetOf(key) == null)
            return (original, []);

        // By their names, so a part has the same toggle in every size of the mod.
        // The same part is in every level of detail, as the same mesh with the same attributes.
        var found = new List<(string Name, int Mesh, uint Mask, long Size)>();
        for (var lod = 0; lod < Math.Min((int)mdl.LodCount, mdl.Lods.Length); lod++)
        {
            var info = mdl.Lods[lod];
            for (int m = info.MeshIndex; m < Math.Min(info.MeshIndex + info.MeshCount, mdl.Meshes.Length); m++)
            {
                if (mdl.Meshes[m].SubMeshCount == 0 || mdl.Meshes[m].MaterialIndex < mdl.Materials.Length && SkinRegex().IsMatch(mdl.Materials[mdl.Meshes[m].MaterialIndex]))
                    continue;

                foreach (var (mask, ranges) in PartsOf(mdl, m, split: false))
                {
                    if (ranges.Sum(r => r.End - r.Start) is var size and > 0)
                        found.Add((PartName(mdl, m, mask), m - info.MeshIndex, mask, lod == 0 ? size : 0));
                }
            }
        }

        var parts = found.GroupBy(f => f.Name).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        var room = MaxAttributes - mdl.Attributes.Length;
        if (parts.Count == 0 || room < 1)
            return (original, []);

        var slot = ModModels.SlotName(key);
        var names = mdl.Attributes.ToList();
        var switches = new List<PartSwitch>();
        var bits = new Dictionary<(int Mesh, uint Mask), uint>();
        void Add(string name, string code, IEnumerable<(string, int Mesh, uint Mask, long)> these)
        {
            var ids = these.Select(t => PartId(t.Mesh, t.Mask)).Distinct().ToArray();
            var bit = 1u << names.Count;
            names.Add(SwitchAttribute(key, code));
            switches.Add(new PartSwitch(name, names[^1], key, ids));
            foreach (var (_, mesh, mask, _) in these.DistinctBy(t => (t.Mesh, t.Mask)))
                bits[(mesh, mask)] = bits.GetValueOrDefault((mesh, mask)) | bit;
        }

        Add($"Hide {slot}", "all", found);
        var number = 0;
        foreach (var part in parts.Count > 1 ? parts.Take(room - 1) : [])
            Add($"Hide {slot}: {ClearName(part.Key, ++number)}", CodeOf(part.Key), part);

        for (var lod = 0; lod < Math.Min((int)mdl.LodCount, mdl.Lods.Length); lod++)
        {
            var info = mdl.Lods[lod];
            for (int m = info.MeshIndex; m < Math.Min(info.MeshIndex + info.MeshCount, mdl.Meshes.Length); m++)
            {
                var mesh = mdl.Meshes[m];
                for (int s = mesh.SubMeshIndex; s < Math.Min(mesh.SubMeshIndex + mesh.SubMeshCount, mdl.SubMeshes.Length); s++)
                {
                    if (bits.TryGetValue((m - info.MeshIndex, mdl.SubMeshes[s].AttributeIndexMask), out var add))
                        mdl.SubMeshes[s].AttributeIndexMask |= add;
                }
            }
        }

        mdl.Attributes = names.ToArray();
        return (mdl.Write(), switches);
    }

    /// <summary>The name in a model that a toggle listens to. Penumbra allows 30 characters.</summary>
    public static string SwitchAttribute(string key, string code)
        => $"atrx_neuro_{key}_{code}";

    /// <summary>Short, and always the same for a part with this name. Starts with a letter, so it is never one of the old numbers.</summary>
    private static string CodeOf(string name)
        => "p" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..6].ToLowerInvariant();

    /// <summary>Names of materials start with the number of the item, which says nothing.</summary>
    private static string ClearName(string name, int number)
    {
        var rest = MaterialStartRegex().Replace(name, string.Empty).Trim();
        return rest.Length < 2 ? $"part {number}" : $"{rest} ({number})";
    }

    [GeneratedRegex(@"^mt c\d{4}[a-z]\d{4}( (met|top|glv|dwn|sho|ear|nek|wrs|rir|ril)\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex MaterialStartRegex();
}
