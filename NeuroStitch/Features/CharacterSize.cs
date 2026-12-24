using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace NeuroStitch.Features;

/// <summary>How large the game shows a character. The models are the same for everyone of a race: the height from the character creation comes on top.</summary>
public static unsafe class CharacterSize
{
    /// <param name="address">Of the character, or 0.</param>
    /// <returns>1 when it is as large as the models, or not known.</returns>
    public static float Of(nint address)
    {
        if (address == 0)
            return 1f;

        var shown = (CharacterBase*)((Character*)address)->GameObject.DrawObject;
        if (shown == null || shown->Skeleton == null)
            return 1f;

        var size = shown->Skeleton->Transform.Scale.Y;
        return float.IsFinite(size) && size is > 0.1f and < 10f ? size : 1f;
    }
}
