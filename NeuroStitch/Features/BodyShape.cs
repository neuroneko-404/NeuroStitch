using System.Numerics;
using Dalamud.Plugin;
using Newtonsoft.Json.Linq;

namespace NeuroStitch.Features;

/// <summary>
/// The bone scaling on your character, as the Neuro Bone Editor or Customize+ puts it on in the game. Both answer the same
/// questions of other plugins. Without it, an animation shows a plain body and not yours.
/// </summary>
public static class BodyShape
{
    /// <summary>Main thread only. Empty if there is no profile, or no plugin to ask.</summary>
    public static Dictionary<string, ViewerBoneEdit> Read(IDalamudPluginInterface pi, ushort index)
    {
        var edits = new Dictionary<string, ViewerBoneEdit>(StringComparer.Ordinal);
        try
        {
            var active = pi.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter").InvokeFunc(index);
            if (active.Item2 is not { } profile)
                return edits;

            var said = pi.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId").InvokeFunc(profile).Item2;
            if (said != null)
                Add(said, edits);
        }
        catch (Exception)
        {
            // Neither of the two plugins is there: then the body is shown as it is made.
        }

        return edits;
    }

    /// <summary>Reads a profile as the plugins give it out. Throws if it is not one.</summary>
    public static void Add(string profile, Dictionary<string, ViewerBoneEdit> edits)
    {
        if (JObject.Parse(profile)["Bones"] is not JObject bones)
            return;

        foreach (var (name, value) in bones)
        {
            // The root moves the whole character, which says nothing about the shape.
            if (name == "n_root" || value is not JObject bone)
                continue;

            var (move, turn) = (Of(bone["Translation"], Vector3.Zero), Of(bone["Rotation"], Vector3.Zero));
            var (size, childSize) = (Of(bone["Scaling"], Vector3.One), Of(bone["ChildScaling"], Vector3.One));
            var (moves, turns, grows) = (Yes(bone, "PropagateTranslation"), Yes(bone, "PropagateRotation"), Yes(bone, "PropagateScale"));
            var own = Yes(bone, "ChildScaleIndependent");
            var radians = turn * (MathF.PI / 180f);
            edits[name] = new ViewerBoneEdit(move, Quaternion.CreateFromYawPitchRoll(radians.X, radians.Y, radians.Z), size,
                moves || turns || grows, turns && turn != Vector3.Zero, grows && (size != Vector3.One || own && childSize != Vector3.One),
                own ? childSize : null);
        }
    }

    private static bool Yes(JObject bone, string name)
        => bone.Value<bool?>(name) ?? false;

    private static Vector3 Of(JToken? token, Vector3 without)
        => token is JObject v ? new Vector3(Real(v, "X", without.X), Real(v, "Y", without.Y), Real(v, "Z", without.Z)) : without;

    // A number that is not one would make the whole body vanish from the picture.
    private static float Real(JObject vector, string name, float without)
        => vector.Value<float?>(name) is { } number && float.IsFinite(number) ? Math.Clamp(number, -512f, 512f) : without;
}
