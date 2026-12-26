using Newtonsoft.Json.Linq;
using NeuroStitch.Features.Sculpt;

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
    }

    /// <summary>The hand a ring is on in the mod.</summary>
    public static Hands OwnHand(Piece ring)
        => ring.Slot == "ril" ? Hands.Left : Hands.Right;

    /// <summary>The slots a piece ends up in. Only a ring can have another one than its own.</summary>
    public static IReadOnlyList<string> SlotsOf(Piece piece, IReadOnlyDictionary<string, Hands>? hands)
        => piece.IsRing && hands != null && hands.TryGetValue(piece.Key, out var wish)
            ? wish switch { Hands.Right => ["rir"], Hands.Left => ["ril"], _ => ["rir", "ril"] }
            : [piece.Slot];

    private sealed partial class Work
    {
        /// <summary>
        /// Gives the other hand everything an option has for this ring. If the ring leaves its own hand, all of it goes away there.
        /// Done last, so the ring is on its new item already and has all its races.
        /// </summary>
        private void SetHands(Piece piece)
        {
            var slots = SlotsOf(piece, _wish.Hands);
            var other = piece.Slot == "rir" ? "ril" : "rir";
            if (!piece.IsRing || !slots.Contains(other))
                return;

            var stays = slots.Contains(piece.Slot);
            var item = _wish.Moves.GetValueOrDefault(piece.Key, piece.Id);
            var key = $"{item}_{piece.Slot}";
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
