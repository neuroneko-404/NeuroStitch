using Newtonsoft.Json.Linq;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Files;

namespace NeuroStitch.Features.Merge;

/// <summary>
/// The part that puts a ring on the other hand, or on both. For the game the right and the left ring are two slots, each with its own model.
/// The model itself is not changed, as many mods use a ring for something else, such as a jacket.
/// </summary>
public static partial class ModMover
{
    /// <summary>The hands a ring is for.</summary>
    [Flags]
    public enum Hands
    {
        Right = 1,
        Left = 2,
        Both = Right | Left,

        /// <summary>Both, with a list in the new mod to pick the hand in Penumbra.</summary>
        Choice = Both | 4,
    }

    /// <summary>The hand a ring is on in the mod.</summary>
    public static Hands OwnHand(Piece ring)
        => ring.Slot == "ril" ? Hands.Left : Hands.Right;

    /// <summary>The slots a piece ends up in: one, or two for a ring on both hands.</summary>
    public static IReadOnlyList<string> SlotsOf(Piece piece, IReadOnlyDictionary<string, Hands>? hands, IReadOnlyDictionary<string, string>? slots = null)
        => SlotOn(piece, slots) is "rir" or "ril" && hands != null && hands.TryGetValue(piece.Key, out var wish)
            ? wish switch { Hands.Right => ["rir"], Hands.Left => ["ril"], _ => ["rir", "ril"] }
            : [SlotOn(piece, slots)];

    /// <summary>
    /// The items that have the very same ring on both hands in every option. Those are one thing to wear, so the page shows them as one.
    /// </summary>
    public static HashSet<string> SameOnBothHands(string folder)
    {
        var meta = ModMerger.Load(folder);
        var pieces = PiecesOf(meta).Where(p => p.IsRing).GroupBy(p => p.Id).Where(g => g.Count() == 2).Select(g => g.Key).ToHashSet();
        foreach (var data in AllData(meta))
        {
            var files = Entries(data, "Files").Concat(Entries(data, "FileSwaps")).Select(f => (Model: ModelRegex().Match(Norm(f.Name)), File: Norm((string)f.Value!))).Where(f => f.Model.Success).ToList();
            HashSet<string> Of(string key)
                => files.Where(f => f.Model.Groups["key"].Value == key).Select(f => $"{f.Model.Groups["race"].Value} {f.File}").ToHashSet();
            pieces.RemoveWhere(id => !Of($"{id}_rir").SetEquals(Of($"{id}_ril")));
        }

        return pieces;
    }

    private sealed partial class Work
    {
        /// <summary>Takes a ring out of the copy of the options: its models, what is said about it, and its own toggles.</summary>
        private void Drop(string key)
        {
            var (slot, id) = ModModels.TargetOf(key)!.Value;
            foreach (var data in _data)
            {
                foreach (var entry in Entries(data, "Files").Concat(Entries(data, "FileSwaps")).Where(e => ModelRegex().Match(Norm(e.Name)) is { Success: true } m && m.Groups["key"].Value == key).ToList())
                    entry.Remove();
                foreach (var change in Changes(data).Where(c => IsAbout(c, slot, id)))
                    change.Remove();
            }

            foreach (var group in ((JArray)_meta["Groups"]!).OfType<JObject>().Where(g => (string?)g["Type"] == "Imc" && g["Identifier"] is JObject what
                         && (string?)what["ObjectType"] == "Accessory" && Number(what["PrimaryId"]) == id && (string?)what["EquipSlot"] == slot).ToList())
            {
                foreach (var data in ModMerger.DataOf(group))
                    _data.Remove(data);
                group.Remove();
            }
        }

        /// <summary>
        /// Gives the other hand everything an option has for this ring. If the ring leaves its own hand, all of it goes away there.
        /// Done last, so the ring is on its new item already and has all its races.
        /// </summary>
        private void SetHands(Piece piece)
        {
            var slots = SlotsOf(piece, _wish.Hands, _wish.Slots);
            var own = SlotOn(piece);
            var other = own == "rir" ? "ril" : "rir";
            if (own is not ("rir" or "ril") || !slots.Contains(other))
                return;

            var stays = slots.Contains(own);
            var item = _wish.Moves.GetValueOrDefault(piece.Key, piece.Id);
            var key = $"{item}_{own}";
            var (slot, id) = ModModels.TargetOf(key)!.Value;
            var otherSlot = ModModels.TargetOf($"{item}_{other}")!.Value.Slot;

            // What the game has for the ring itself, where the mod says nothing. Without this the other hand could look for other colors.
            foreach (var (variant, entry) in StitchWriter.Entries($"chara/accessory/{item}/model/c0101{key}.mdl", (_, path) => _game.Read(path)))
            {
                if (variant > 0 && !Changes(_always).Any(c => (string?)c["Type"] == "Imc" && IsAbout(c, slot, id) && Number(c["Manipulation"]!["Variant"]) == variant))
                    Told(_always).Add(new JObject
                    {
                        ["Type"] = "Imc",
                        ["Manipulation"] = new JObject { ["ObjectType"] = "Accessory", ["PrimaryId"] = id, ["Variant"] = variant, ["EquipSlot"] = slot, ["Entry"] = ImcEntry(entry) },
                    });
            }

            var races = new HashSet<ushort>();
            foreach (var data in _data)
            {
                foreach (var list in (string[])["Files", "FileSwaps"])
                {
                    foreach (var entry in Entries(data, list))
                    {
                        if (ModelRegex().Match(Norm(entry.Name)) is not { Success: true } match || match.Groups["key"].Value != key)
                            continue;

                        races.Add(ushort.Parse(match.Groups["race"].Value));
                        ((JObject)data[list]!)[StitchWriter.TargetPath(Norm(entry.Name), item, other)] = (string)entry.Value!;
                        if (!stays)
                            entry.Remove();
                    }
                }

                foreach (var change in Changes(data).Where(c => IsAbout(c, slot, id)))
                {
                    // Which races have a model is told anew below.
                    if ((string?)change["Type"] != "Eqdp")
                        Told(data).Add(ForHand(change, otherSlot));
                    if (!stays)
                        change.Remove();
                }
            }

            TellRaces(otherSlot, id, races, AllRaces.Select(r => r.Race));
            HandToggles(slot, id, otherSlot, stays);
        }

        /// <summary>
        /// The list in the new mod to pick the hand: right, left or both. A hand that is off gets a ring without anything to see, above all other lists,
        /// so every size and option of the mod works the same on either hand.
        /// </summary>
        private void AddHandList(Piece piece)
        {
            if (_wish.Hands?.GetValueOrDefault(piece.Key) != Hands.Choice || SlotOn(piece) is not ("rir" or "ril"))
                return;

            var item = _wish.Moves.GetValueOrDefault(piece.Key, piece.Id);
            var models = ((string[])["rir", "ril"]).ToDictionary(s => s, s => ModelsOf($"{item}_{s}").Select(m => (Path: Norm(m.File.Name), File: ((string)m.File.Value!).Replace('/', '\\'))).ToList());
            var source = models.Values.SelectMany(m => m).Select(m => _forSlot.TryGetValue(m.File, out var changed) ? changed.Source : _reshaped.GetValueOrDefault(m.File) ?? OnDisk(m.File)).FirstOrDefault(f => f != null);
            if (source == null)
            {
                _notes.Add("There is no list to pick the hand, as the models of this ring could not be read. It is on both hands.");
                return;
            }

            // Made from a model of the ring itself, so the game finds all it asks for.
            var place = $"hands\\{item}_empty.mdl";
            _forSlot[place] = (source, Empty);
            JObject Option(string name, string? off)
                => new()
                {
                    ["Id"] = Guid.NewGuid().ToString(), ["Name"] = name,
                    ["Files"] = new JObject((off == null ? [] : models[off].Select(m => m.Path).Distinct()).Select(p => new JProperty(p, place))),
                };
            var groups = (JArray)_meta["Groups"]!;
            var taken = groups.OfType<JObject>().Select(g => (string?)g["Name"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var title = "Ring hand";
            for (var n = 2; taken.Contains(title); n++)
                title = $"Ring hand {n}";
            var group = new JObject
            {
                ["Type"] = "Single", ["Id"] = Guid.NewGuid().ToString(), ["Name"] = title, ["Description"] = "On which hand you see it. Wear the ring on that hand.",
                ["Priority"] = groups.OfType<JObject>().Select(g => Number(g["Priority"])).Append(0).Max() + 1, ["DefaultSettings"] = 2,
                ["Options"] = new JArray(Option("Right ring", "ril"), Option("Left ring", "rir"), Option("Both", null)),
            };
            groups.Add(group);
            _data.AddRange(ModMerger.DataOf(group));
        }

        /// <summary>The same model with nothing to see in it.</summary>
        private static byte[] Empty(byte[] model)
        {
            var mdl = new MdlFile(model);
            for (var l = 0; l < mdl.LodCount; l++)
            {
                var lod = mdl.Lods[l];
                for (int m = lod.MeshIndex; m < Math.Min(lod.MeshIndex + lod.MeshCount, mdl.Meshes.Length); m++)
                    Blank(mdl, l, mdl.Meshes[m].StartIndex, mdl.Meshes[m].IndexCount);
            }

            return mdl.Write();
        }

        /// <summary>
        /// The toggles of Penumbra that hide parts of a model are for one slot each. So with both hands the other one gets its own.
        /// </summary>
        private void HandToggles(string slot, int id, string otherSlot, bool stays)
        {
            var groups = (JArray)_meta["Groups"]!;
            foreach (var group in groups.OfType<JObject>().Where(g => (string?)g["Type"] == "Imc" && g["Identifier"] is JObject what
                         && (string?)what["ObjectType"] == "Accessory" && Number(what["PrimaryId"]) == id && (string?)what["EquipSlot"] == slot).ToList())
            {
                if (!stays)
                {
                    group["Identifier"]!["EquipSlot"] = otherSlot;
                    continue;
                }

                var copy = (JObject)group.DeepClone();
                copy["Identifier"]!["EquipSlot"] = otherSlot;
                // Penumbra knows a group and its options by their ids, so the copy needs new ones.
                foreach (var part in (copy["Options"] as JArray)?.OfType<JObject>().Prepend(copy) ?? [copy])
                {
                    if (part["Id"] != null)
                        part["Id"] = Guid.NewGuid().ToString();
                }

                var hand = otherSlot == "LFinger" ? "left ring" : "right ring";
                var taken = groups.OfType<JObject>().Select(g => (string?)g["Name"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var name = $"{(string?)group["Name"]} ({hand})";
                for (var n = 2; taken.Contains(name); n++)
                    name = $"{(string?)group["Name"]} ({hand} {n})";
                copy["Name"] = name;
                group.AddAfterSelf(copy);
                _notes.Add($"The toggles in \"{(string?)group["Name"]}\" are there twice now, as Penumbra needs its own for each hand. The ones for the other hand are in \"{name}\".");
            }
        }

        private static List<JObject> Changes(JObject data)
            => (data["Manipulations"] as JArray)?.OfType<JObject>().ToList() ?? [];

        /// <summary>Whether a change of an option is about this ring on this hand.</summary>
        private static bool IsAbout(JObject change, string slot, int id)
            => change["Manipulation"] is JObject what && (string?)change["Type"] switch
            {
                "Imc" => (string?)what["ObjectType"] == "Accessory" && Number(what["PrimaryId"]) == id && (string?)what["EquipSlot"] == slot,
                "Eqdp" => Number(what["SetId"]) == id && (string?)what["Slot"] == slot,
                "Atr" or "Shp" => what["Id"] != null && Number(what["Id"]) == id && (string?)what["Slot"] == slot,
                "GlobalEqp" => (string?)what["Type"] == (slot == "RFinger" ? "DoNotHideRingR" : "DoNotHideRingL") && Number(what["Condition"]) == id,
                _ => false,
            };

        /// <summary>The same change, for the other hand.</summary>
        private static JObject ForHand(JObject change, string otherSlot)
        {
            var copy = (JObject)change.DeepClone();
            var what = copy["Manipulation"]!;
            switch ((string?)copy["Type"])
            {
                case "Imc":
                    what["EquipSlot"] = otherSlot;
                    break;
                case "GlobalEqp":
                    what["Type"] = otherSlot == "RFinger" ? "DoNotHideRingR" : "DoNotHideRingL";
                    break;
                default:
                    what["Slot"] = otherSlot;
                    break;
            }

            return copy;
        }
    }
}
