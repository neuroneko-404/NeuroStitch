using System.Text.RegularExpressions;
using Penumbra.GameData.Files;
using Penumbra.GameData.Files.AtchStructs;

namespace NeuroStitch.Features;

/// <summary>A weapon in the hand of a character: it hangs on one bone, and goes where that one goes.</summary>
/// <param name="Key">The name to look for in what <see cref="PapMotion.SkinsAt"/> gives.</param>
/// <param name="Place">Where it is on the bone.</param>
public sealed partial record HeldWeapon(string Key, string Bone, Matrix4x4 Place)
{
    [GeneratedRegex(@"^chara/weapon/w(?<id>\d{4})/", RegexOptions.IgnoreCase)]
    private static partial Regex WeaponRegex();

    public static bool IsWeapon(string gamePath)
        => WeaponRegex().IsMatch(gamePath);

    /// <summary>The kind the game has for a weapon, in its list of where weapons go. The first two numbers are the job, and the second ones of a pair start at 51.</summary>
    private static (string Kind, string Bone) KindOf(int id)
        => (id / 100, id % 100 > 50) switch
        {
            (1, _) => ("sld", "n_buki_tate_l"),
            (2, _) => ("swd", "n_buki_r"),
            (3, false) => ("clw", "n_buki_r"),
            (4, _) => ("2ax", "n_buki_r"),
            (5, _) => ("2sp", "n_buki_l"),
            (6, false) => ("2bw", "n_buki_l"),
            (6, true) => ("qvr", "j_buki_sebo_r"),
            (8 or 10, _) => ("2st", "n_buki_r"),
            (15, _) => ("2sw", "n_buki_r"),
            (17, _) => ("2bk", "n_buki_r"),
            (20, true) => ("bag", "j_buki2_kosi_l"),
            (21, _) => id == 2199 ? ("crd", "j_buki_kosi_l") : ("2gl", "n_buki_l"),
            (22, false) => ("2kt", "n_buki_r"),
            (22, true) => ("ksh", "j_buki_kosi_l"),
            (23, true) => ("orb", "n_buki_l"),
            (25, _) => ("2gb", "n_buki_r"),
            (27, _) => ("2ff", "n_throw"),
            (28, _) => ("2km", "n_buki_r"),
            (29, false) => ("brs", "n_buki_r"),
            (29, true) => ("plt", "n_buki_l"),
            // The second fist of newer weapons.
            (88, _) => ("bl2", "n_buki_l"),
            (_, true) => ("bl2", "n_buki_l"),
            _ => ("swd", "n_buki_r"),
        };

    /// <param name="table">The list of the game for the race of the character, or null.</param>
    public static HeldWeapon? Of(string gamePath, AtchFile? table)
    {
        if (WeaponRegex().Match(gamePath) is not { Success: true } match)
            return null;

        var (kind, bone) = KindOf(int.Parse(match.Groups["id"].Value));
        var place = Matrix4x4.Identity;
        // The first of the places is the one with the weapon drawn.
        if (table?.GetPoint((AtchType)(((uint)kind[0] << 16) | ((uint)kind[1] << 8) | kind[2])) is { Entries.Length: > 0 } point && point.Entries[0] is { Scale: > 0 } drawn)
        {
            bone = drawn.BoneAsString();
            place = Matrix4x4.CreateScale(drawn.Scale) * Matrix4x4.CreateRotationX(drawn.RotationX) * Matrix4x4.CreateRotationY(drawn.RotationY)
                * Matrix4x4.CreateRotationZ(drawn.RotationZ) * Matrix4x4.CreateTranslation(drawn.Offset);
        }

        return new HeldWeapon($"weapon {gamePath}", bone, place);
    }

    /// <summary>Hangs a whole model on this weapon's place. Its own bones, such as the string of a bow, stay still.</summary>
    public void Hang(ViewerModelPart part)
    {
        var count = part.Positions.Length;
        part.BoneNames = [Key];
        part.InfluenceStart = Enumerable.Range(0, count + 1).ToArray();
        part.InfluenceBones = new ushort[count];
        part.InfluenceWeights = Enumerable.Repeat(1f, count).ToArray();
    }
}
