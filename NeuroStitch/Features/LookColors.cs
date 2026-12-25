using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.MaterialStructs;
using Penumbra.GameData.Structs;

namespace NeuroStitch.Features;

/// <summary>What a character has on it now, for everything the designs leave as it is.</summary>
/// <param name="Customize">The 26 numbers of the character creation, or empty.</param>
/// <param name="Stains">The two dyes of every slot, in the order of the game: head, body, hands, legs, feet, ears, neck, wrists, right and left ring.</param>
public sealed record WornColors(byte[] Customize, (byte First, byte Second)[] Stains);

/// <summary>All colors of a look: skin, lips, hair, eyes, dyes and the advanced dyes of Glamourer. Later designs go over earlier ones.</summary>
public sealed class LookColors
{
    private static readonly string[] Slots = ["Head", "Body", "Hands", "Legs", "Feet", "Ears", "Neck", "Wrists", "RFinger", "LFinger"];

    public Vector3 Skin = new(0.85f, 0.70f, 0.62f);
    public Vector3 Hair = new(0.45f);
    public Vector3 Highlight = new(0.45f);
    public Vector3 LeftEye = new(0.6f);
    public Vector3 RightEye = new(0.6f);
    public Vector3 Feature = new(0.5f);

    /// <summary>The last number is how much of it covers the lips.</summary>
    public Vector4 Lips;

    public readonly (byte First, byte Second)[] Stains = new (byte, byte)[10];

    /// <summary>Advanced dyes: the values to change, by slot, material and row.</summary>
    public readonly Dictionary<(int Slot, int Material, int Row), JObject> Advanced = new();

    /// <summary>Puts together the colors of the designs.</summary>
    /// <param name="table">The file human.cmp of the game, with the colors to choose from.</param>
    public static LookColors Of(IEnumerable<JObject?> designs, WornColors worn, byte[]? table)
    {
        var result = new LookColors();
        var all = designs.OfType<JObject>().ToList();
        worn.Stains.AsSpan(0, Math.Min(10, worn.Stains.Length)).CopyTo(result.Stains);
        if (table != null && table.Length >= Marshal.SizeOf<CmpData>())
            result.FromTable(all, worn.Customize, MemoryMarshal.Read<CmpData>(table));

        foreach (var design in all)
        {
            result.AddParameters(design["Parameters"] as JObject);
            result.AddDyes(design);
        }

        return result;
    }

    /// <summary>The colors that are picked in the character creation, which only saves their numbers.</summary>
    private void FromTable(List<JObject> designs, byte[] customize, in CmpData table)
    {
        int Now(int at, int mask = 0xFF)
            => at < customize.Length ? customize[at] & mask : 0;
        // The last design that has something to say about it, or else what you have now.
        int Value(string name, int now)
            => designs.Select(d => (d["Customize"] as JObject)?[name] as JObject).LastOrDefault(v => v?.Value<bool?>("Apply") == true)?.Value<int?>("Value") ?? now;

        var (clan, gender) = (Value("Clan", Now(4)), Value("Gender", Now(1)));
        if (clan is < 1 or > 16)
            return;

        var race = table.Races[(clan - 1) * 2 + (gender & 1)];
        Vector3 Color(ImSharp.Rgba32 color)
            => new Vector3(color.R, color.G, color.B) / 255f;

        Skin = Color(race.Skin[Value("SkinColor", Now(8)) & 0xFF]);
        Hair = Color(race.Hair[Value("HairColor", Now(10)) & 0xFF].Main);
        Highlight = Value("Highlights", Now(7, 0x80)) != 0 ? Color(table.Parameters.HairHighlights[Value("HighlightsColor", Now(11)) & 0xFF]) : Hair;
        LeftEye = Color(table.Parameters.Eyes[Value("EyeColorLeft", Now(15)) & 0xFF]);
        RightEye = Color(table.Parameters.Eyes[Value("EyeColorRight", Now(9)) & 0xFF]);
        Feature = Color(table.Parameters.Features[Value("TattooColor", Now(13)) & 0xFF]);
        if (Value("Lipstick", Now(19, 0x80)) == 0)
            return;

        // Dark and light lipstick are two lists of 128.
        var lips = Value("LipColor", Now(20)) & 0xFF;
        var color = lips < 128 ? table.Parameters.LipsDark[lips] : table.Parameters.LipsLight[lips - 128];
        Lips = new Vector4(Color(color), color.A / 255f);
    }

    /// <summary>Glamourer can also save any color of its own, in place of one from the list.</summary>
    private void AddParameters(JObject? parameters)
    {
        // The game multiplies these by themselves, so a color below zero looks the same as one above it.
        Vector3 Read(string name, Vector3 now)
            => parameters?[name] is JObject color && color.Value<bool?>("Apply") == true && color["Red"] != null
                ? Vector3.Min(Vector3.Abs(new Vector3(color.Value<float>("Red"), color.Value<float?>("Green") ?? 0f, color.Value<float?>("Blue") ?? 0f)), new Vector3(4f))
                : now;

        (Skin, Hair) = (Read("SkinDiffuse", Skin), Read("HairDiffuse", Hair));
        (Highlight, Feature) = (Read("HairHighlight", Highlight), Read("FeatureColor", Feature));
        (LeftEye, RightEye) = (Read("LeftEye", LeftEye), Read("RightEye", RightEye));
        if (parameters?["LipDiffuse"] is JObject lips && lips.Value<bool?>("Apply") == true)
            Lips = new Vector4(Read("LipDiffuse", default), lips.Value<float?>("Alpha") ?? 0f);
    }

    /// <summary>The dyes of the items, and the advanced dyes.</summary>
    private void AddDyes(JObject design)
    {
        for (var i = 0; i < Slots.Length; i++)
        {
            if ((design["Equipment"] as JObject)?[Slots[i]] is JObject item && item.Value<bool?>("ApplyStain") == true)
                Stains[i] = ((byte)(item.Value<int?>("Stain") ?? 0), (byte)(item.Value<int?>("Stain2") ?? 0));
        }

        foreach (var saved in (design["Materials"] as JObject)?.Properties() ?? [])
        {
            // The kind of thing, the slot, the material and the row, two digits each. Kind 1 is the character, the others are weapons.
            if (!uint.TryParse(saved.Name, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var key) || key >> 24 != 1 || saved.Value is not JObject row)
                continue;

            var place = ((int)(key >> 16 & 0xFF), (int)(key >> 8 & 0xFF), (int)(key & 0xFF));
            if (row.Value<bool?>("Revert") == true)
                Advanced.Remove(place);
            else if (row.Value<bool?>("Enabled") != false)
                Advanced[place] = row;
        }
    }

    /// <summary>Changes one row of the colors of a material as an advanced dye says. The colors are saved as roots, so they are squared again.</summary>
    public static void Apply(ref ColorTableRow row, JObject dye)
    {
        Half Squared(string name, Half now)
            => dye.Value<float?>(name) is { } value && float.IsFinite(value) ? (Half)(value * MathF.Abs(value)) : now;
        HalfColor Color(string name, HalfColor now)
            => new(Squared(name + "R", now.Red), Squared(name + "G", now.Green), Squared(name + "B", now.Blue));
        Half Plain(string name, Half now)
            => dye.Value<float?>(name) is { } value && float.IsFinite(value) ? (Half)value : now;

        row.DiffuseColor = Color("Diffuse", row.DiffuseColor);
        row.SpecularColor = Color("Specular", row.SpecularColor);
        row.EmissiveColor = Color("Emissive", row.EmissiveColor);
        if (dye.Value<string>("Mode") == "Dawntrail")
        {
            row.Roughness = Plain("Roughness", row.Roughness);
            row.Metalness = Plain("Metalness", row.Metalness);
        }
        else
        {
            row.Scalar3 = Plain("Gloss", row.Scalar3);
            row.Scalar7 = Plain("SpecularA", row.Scalar7);
        }
    }
}
