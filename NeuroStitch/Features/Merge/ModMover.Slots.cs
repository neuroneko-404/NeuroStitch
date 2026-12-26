using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Enums;
using Penumbra.GameData.Files;
using Penumbra.GameData.Structs;

namespace NeuroStitch.Features.Merge;

/// <summary>
/// The part that puts a piece in another slot, such as a ring that is really a jacket on glasses, or a hat on a bracelet.
/// Every slot has its own folders, its own names for the parts a toggle can hide, and its own rules for what it hides on the body.
/// </summary>
public static partial class ModMover
{
    /// <summary>Whether this number of an item is one of glasses.</summary>
    public static bool IsGlassesId(string id)
        => ModModels.IsGlasses($"{id}_met");

    /// <summary>The slot a piece lands in, as in the names of models. Glasses have that of hats there.</summary>
    /// <param name="slots">The new slot for each piece that gets another one, by its key. "gls" for glasses.</param>
    public static string SlotOn(Piece piece, IReadOnlyDictionary<string, string>? slots)
        => slots?.GetValueOrDefault(piece.Key) switch { null => piece.Slot, "gls" => "met", var slot => slot };

    /// <summary>Whether a piece leaves its own slot. Hats and glasses are two, although their models are named the same.</summary>
    private static bool ChangesSlot(Piece piece, string to, string slot)
        => slot != piece.Slot || IsGlassesId(to) != ModModels.IsGlasses(piece.Key);

    /// <summary>The folder kind of an item in game paths.</summary>
    private static string KindOf(string id)
        => id[0] == 'a' ? "accessory" : "equipment";

    /// <summary>A game path of one item, for another one. Clothes and jewelry are in different folders.</summary>
    private static string Onto(string path, string from, string to)
        => path.Replace($"/{KindOf(from)}/{from}/", $"/{KindOf(to)}/{to}/").Replace($"/{from}/", $"/{to}/");

    // The parts a toggle of an item can hide, such as "atr_rv_a" on a ring. The first letter is that of the slot.
    [GeneratedRegex("^atr_[mtgdsenwr]v_(?=[a-j]$)")]
    private static partial Regex PartRegex();

    // The skin of the body, which the game only finds for clothes.
    [GeneratedRegex(@"mt_c\d{4}b\d{4}", RegexOptions.IgnoreCase)]
    private static partial Regex SkinRegex();

    // The game does not hide parts of glasses, but Penumbra does for names that start like this. The letter of the part comes after it.
    private const string GlassesPart = "atrx_neuro_";
    private const string RedrawHint = "On glasses: redraw yourself after changing this (/penumbra redraw self).";

    /// <summary>The name a part has in another slot, "gls" for glasses.</summary>
    private static string PartOn(string attribute, string slot)
        => slot == "gls" ? PartRegex().Replace(attribute, GlassesPart) : PartRegex().Replace(attribute, $"atr_{slot switch { "met" => 'm', "top" => 't', "glv" => 'g', "dwn" => 'd', "sho" => 's', "ear" => 'e', "nek" => 'n', "wrs" => 'w', _ => 'r' }}v_");

    /// <summary>
    /// The model for another slot. The parts of toggles get the names of that slot. Parts that the game itself hides, such as a collar under a helmet,
    /// just stay, as it only does that in their own slot. On jewelry and glasses skin is left out.
    /// </summary>
    /// <param name="clothes">Whether it lands on clothes, so not on jewelry or glasses.</param>
    private static byte[] ForSlot(byte[] model, string slot, bool clothes)
    {
        try
        {
            var mdl = new MdlFile(model);
            if (!mdl.Valid)
                return model;

            // Of two versions, one for races with a tail and one for those without, the game only picks one on clothes. Elsewhere the closed one stays.
            var tails = !clothes && mdl.Attributes.Contains("atr_tlh") ? Array.IndexOf(mdl.Attributes, "atr_tls") : -1;
            var skin = clothes ? [] : mdl.Materials.Select((m, i) => (Name: m, Index: i)).Where(m => SkinRegex().IsMatch(m.Name)).Select(m => m.Index).ToHashSet();
            for (var l = 0; l < mdl.LodCount; l++)
            {
                var lod = mdl.Lods[l];
                for (int m = lod.MeshIndex; m < Math.Min(lod.MeshIndex + lod.MeshCount, mdl.Meshes.Length); m++)
                {
                    var mesh = mdl.Meshes[m];
                    if (skin.Contains(mesh.MaterialIndex))
                    {
                        Blank(mdl, l, mesh.StartIndex, mesh.IndexCount);
                        continue;
                    }

                    foreach (var part in mdl.SubMeshes.Skip(mesh.SubMeshIndex).Take(mesh.SubMeshCount).Where(s => tails >= 0 && (s.AttributeIndexMask >> tails & 1) != 0))
                        Blank(mdl, l, part.IndexOffset, part.IndexCount);
                }
            }

            // The game wants every material in the list, also those of parts that are gone.
            if (skin.Count > 0 && Enumerable.Range(0, mdl.Materials.Length).FirstOrDefault(i => !skin.Contains(i), -1) is >= 0 and var other)
                mdl.Materials = mdl.Materials.Select((m, i) => skin.Contains(i) ? mdl.Materials[other] : m).ToArray();

            var kept = mdl.Attributes.Select((name, index) => (Name: name, Index: index))
                .Where(a => PartRegex().IsMatch(a.Name) || a.Name.StartsWith("atrx_", StringComparison.OrdinalIgnoreCase) || clothes && a.Name is "atr_tls" or "atr_tlh").ToList();
            foreach (ref var part in mdl.SubMeshes.AsSpan())
            {
                var (old, now) = (part.AttributeIndexMask, 0u);
                for (var i = 0; i < kept.Count; i++)
                    now |= (old >> kept[i].Index & 1) << i;
                part.AttributeIndexMask = now;
            }

            mdl.Attributes = kept.Select(a => PartOn(a.Name, slot)).ToArray();
            // Bones that only exist while the old item is worn.
            mdl.Bones = mdl.Bones.Select(ModelJoiner.CommonBone).ToArray();
            return mdl.Write();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A model that can not be read is copied as it is.
            return model;
        }
    }

    /// <summary>Puts all corners of some triangles in one spot, so nothing of them can be seen.</summary>
    private static void Blank(MdlFile mdl, int lod, uint start, uint count)
    {
        var from = (int)mdl.IndexOffset[lod] + 2 * (int)start;
        var indices = MemoryMarshal.Cast<byte, ushort>(mdl.RemainingData.AsSpan(from, Math.Min(2 * (int)count, mdl.RemainingData.Length - from)));
        if (indices.Length > 0)
            indices.Fill(indices[0]);
    }

    private sealed partial class Work
    {
        // Models that are changed for another slot: their place in the new mod, the file they are made from, and what to do.
        private readonly Dictionary<string, (string Source, Func<byte[], byte[]> Change)> _forSlot = new(StringComparer.OrdinalIgnoreCase);

        private string SlotOn(Piece piece)
            => ModMover.SlotOn(piece, _wish.Slots);

        /// <summary>Whether a piece lands in another slot than its own.</summary>
        private bool ChangesSlot(Piece piece)
            => ModMover.ChangesSlot(piece, _wish.Moves.GetValueOrDefault(piece.Key, piece.Id), SlotOn(piece));

        /// <summary>
        /// Marks the models of a piece that got another slot. They are changed one at a time while the mod is written, as all sizes together can be very big.
        /// Done after the races and hands, because those are made from the same files.
        /// </summary>
        private void SetSlot(Piece piece)
        {
            if (!ChangesSlot(piece))
                return;

            var (to, slot) = (_wish.Moves.GetValueOrDefault(piece.Key, piece.Id), SlotOn(piece));
            var clothes = to[0] == 'e' && !IsGlassesId(to);
            foreach (var landed in SlotsOf(piece, _wish.Hands, _wish.Slots))
            {
                foreach (var (_, file, _) in ModelsOf($"{to}_{landed}").ToList())
                {
                    var relative = ((string)file.Value!).Replace('/', '\\');
                    if ((_reshaped.GetValueOrDefault(relative) ?? OnDisk(relative)) is not { } source)
                        continue;

                    var place = $"slots\\{slot}\\{relative}";
                    _forSlot[place] = (source, model => ForSlot(model, IsGlassesId(to) ? "gls" : slot, clothes));
                    file.Value = place;
                }
            }

            if (IsGlassesId(to))
                PartsOnGlasses(int.Parse(to[1..]));
            if (!clothes && _materials[piece.Key].Any(SkinRegex().IsMatch))
                _notes.Add($"{ModModels.SlotName(piece.Key)}: its bits of skin are left out, as skin only works on clothes. Your own body shows there.");
        }

        /// <summary>
        /// Lets toggles work on glasses. The game has a number that says which parts of an item show, but does not look at it for glasses.
        /// So wherever the mod says that number, the same is said about each part by its name.
        /// </summary>
        private void PartsOnGlasses(int id)
        {
            foreach (var group in ((JArray)_meta["Groups"]!).OfType<JObject>().Where(g => (string?)g["Type"] == "Imc" && g["Identifier"] is JObject what && AboutGlasses(what, id)).ToList())
            {
                if (AsCombinations(group, "Equipment", id, ["Head"], $"chara/equipment/e{id:D4}/model/c0101e{id:D4}_met.mdl") is not { } list)
                {
                    _notes.Add($"The toggles in \"{(string?)group["Name"]}\" do not work on glasses.");
                    continue;
                }

                group.Replace(list);
                _data.AddRange(((JArray)list["Containers"]!).OfType<JObject>());
            }

            var said = _data.Select(d => (Data: d, Mask: Changes(d).Where(c => (string?)c["Type"] == "Imc" && c["Manipulation"] is JObject what && AboutGlasses(what, id))
                .Select(c => Number(c["Manipulation"]!["Entry"]?["AttributeMask"])).DefaultIfEmpty(-1).First())).Where(d => d.Mask >= 0).ToList();
            var hidden = said.Aggregate(0, (all, d) => all | ~d.Mask & 1023);
            foreach (var (data, mask) in said)
            {
                for (var part = 0; part < 10; part++)
                {
                    if ((hidden >> part & 1) != 0)
                        Told(data).Add(new JObject
                        {
                            ["Type"] = "Atr",
                            ["Manipulation"] = new JObject { ["Slot"] = "Glasses", ["Id"] = id, ["Attribute"] = $"{GlassesPart}{(char)('a' + part)}", ["Entry"] = (mask >> part & 1) != 0 },
                        });
                }
            }
        }

        /// <summary>The game never shows a hidden part of glasses again until the character is drawn anew, so every list that hides parts says so.</summary>
        private void HintRedraw()
        {
            var any = false;
            foreach (var group in ((JArray)_meta["Groups"]!).OfType<JObject>())
            {
                var parts = new[] { "Options", "Containers" }.SelectMany(k => (group[k] as JArray)?.OfType<JObject>() ?? []).SelectMany(o => (o["Manipulations"] as JArray)?.OfType<JObject>() ?? []);
                if (!parts.Any(c => (string?)c["Type"] == "Atr" && (string?)c["Manipulation"]?["Slot"] == "Glasses") || ((string?)group["Description"] ?? string.Empty).Contains(RedrawHint))
                    continue;

                any = true;
                group["Description"] = $"{(string?)group["Description"]}\n{RedrawHint}".Trim();
            }

            if (any)
                _notes.Add(RedrawHint);
        }

        private static bool AboutGlasses(JObject what, int id)
            => (string?)what["ObjectType"] == "Equipment" && Number(what["PrimaryId"]) == id && (string?)what["EquipSlot"] == "Head";

        /// <summary>What clothes in a new slot hide on the body: nothing. Hats also show on races where the game leaves most of them out.</summary>
        private static JObject HidesNothing(string slot, int id)
        {
            var place = Enum.Parse<EquipSlot>(slot);
            var shows = Eqp.DefaultEntry | EqpEntry.BodyEnabled | EqpEntry.LegsEnabled | EqpEntry.HandsEnabled | EqpEntry.FeetEnabled | EqpEntry.HeadEnabled
                | EqpEntry.HeadShowHrothgarHat | EqpEntry.HeadShowVieraHat;
            return new JObject { ["Type"] = "Eqp", ["Manipulation"] = new JObject { ["SetId"] = id, ["Slot"] = slot, ["Entry"] = (ulong)(shows & Eqp.Mask(place)) } };
        }

        /// <summary>The rule of Penumbra that keeps jewelry visible under other clothes, or null for slots without one.</summary>
        private static string? KeepsVisible(string slot)
            => slot switch { "Ears" => "DoNotHideEarrings", "Neck" => "DoNotHideNecklace", "Wrists" => "DoNotHideBracelets", "RFinger" => "DoNotHideRingR", "LFinger" => "DoNotHideRingL", _ => null };
    }
}
