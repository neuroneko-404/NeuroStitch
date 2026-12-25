using System.Buffers.Binary;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Animation.Animation;
using FFXIVClientStructs.Havok.Animation.Playback;
using FFXIVClientStructs.Havok.Animation.Playback.Control;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using FFXIVClientStructs.Havok.Common.Base.Types;
using FFXIVClientStructs.Havok.Common.Serialize.Resource;
using FFXIVClientStructs.Havok.Common.Serialize.Util;
using NeuroStitch.Features.Posing;

namespace NeuroStitch.Features;

/// <summary>
/// A movement from an animation file, to show on the character in a window. The game itself unpacks it, all at once, and after that nothing
/// of the game is used any more. The way to ask the game for it was learned from VFXEditor (MIT License, 0ceal0t).
/// </summary>
public sealed unsafe class PapMotion
{
    /// <summary>More are not kept. Longer movements get fewer a second.</summary>
    private const int MostFrames = 1800;
    private const float Step = 1f / 30f;
    private const float Longest = 900f;

    /// <summary>The answer when it is only too early. Asking again helps.</summary>
    public const string NotLoaded = "Your character is not loaded yet.";

    private readonly string[] _names;
    private readonly int[] _parents;
    private readonly BonePose[][] _frames;

    public float Duration { get; }

    private PapMotion(string[] names, int[] parents, BonePose[][] frames, float duration)
        => (_names, _parents, _frames, Duration) = (names, parents, frames, duration);

    /// <summary>Main thread only.</summary>
    /// <param name="address">The character whose bones it is for.</param>
    /// <param name="index">Which of the animations in the file.</param>
    /// <param name="temporary">A file to use for a moment.</param>
    /// <returns>The movement, or what to tell the user.</returns>
    public static (PapMotion? Motion, string Problem) Read(nint address, byte[] pap, int index, string temporary)
    {
        const string broken = "This animation can not be shown.";
        if (pap.Length < 26 || !pap.AsSpan().StartsWith("pap "u8))
            return (null, broken);

        var count = BinaryPrimitives.ReadInt16LittleEndian(pap.AsSpan(8));
        var info = BinaryPrimitives.ReadInt32LittleEndian(pap.AsSpan(14));
        var start = BinaryPrimitives.ReadInt32LittleEndian(pap.AsSpan(18));
        var end = BinaryPrimitives.ReadInt32LittleEndian(pap.AsSpan(22));
        if (index < 0 || index >= count || info < 26 || (long)info + count * 40 > pap.Length || start < 26 || end > pap.Length || (long)end - start < 64)
            return (null, broken);

        // The game does not look at what it gets, so only give it what it can read.
        var magic = BinaryPrimitives.ReadUInt64LittleEndian(pap.AsSpan(start));
        if (magic is not (0x10C0C01057E0E057 or 0xD011FACECAB00D1E))
            return (null, broken);

        var binding = BinaryPrimitives.ReadInt16LittleEndian(pap.AsSpan(info + index * 40 + 34));
        var drawObject = address == 0 ? null : (CharacterBase*)((Character*)address)->GameObject.DrawObject;
        if (drawObject == null || drawObject->Skeleton == null || drawObject->Skeleton->PartialSkeletonCount == 0)
            return (null, NotLoaded);

        var pose = drawObject->Skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
            return (null, NotLoaded);

        var registry = hkBuiltinTypeRegistry.Instance();
        if (registry == null)
            return (null, broken);

        hkResource* resource = null;
        var path = nint.Zero;
        try
        {
            File.WriteAllBytes(temporary, pap[start..end]);
            path = Marshal.StringToHGlobalAnsi(temporary);
            var options = new hkSerializeUtil.LoadOptions
            {
                TypeInfoRegistry = registry->GetTypeInfoRegistry(),
                ClassNameRegistry = registry->GetClassNameRegistry(),
                Flags = new hkFlags<hkSerializeUtil.LoadOptionBits, int> { Storage = (int)hkSerializeUtil.LoadOptionBits.Default },
            };
            resource = hkSerializeUtil.LoadFromFile((byte*)path, null, &options);
            if (resource == null)
                return (null, broken);

            var root = (hkRootLevelContainer*)resource->GetContentsPointer("hkRootLevelContainer"u8, registry->GetTypeInfoRegistry());
            var container = root == null ? null : (hkaAnimationContainer*)root->findObjectByName("hkaAnimationContainer"u8, null);
            if (container == null || binding < 0 || binding >= container->Bindings.Length || container->Bindings[binding].ptr == null)
                return (null, broken);

            // The file says itself which race its bones are of. Where it lies does not: mods often give one file to every race,
            // and the longer neck and back of another race must not end up on your character.
            var own = BinaryPrimitives.ReadInt16LittleEndian(pap.AsSpan(10)) == BoneSkeletonReader.RaceCode(address);
            return Sample(pose->Skeleton, container->Bindings[binding].ptr, own);
        }
        finally
        {
            if (resource != null)
                resource->RemoveReference();
            if (path != nint.Zero)
                Marshal.FreeHGlobal(path);
            try
            {
                File.Delete(temporary);
            }
            catch (Exception)
            {
                // Something still looks at it, such as a virus scanner. The next one goes over it.
            }
        }
    }

    /// <summary>The game writes to every bone the animation names without looking if there is one, which breaks its memory. So nothing is played that does not fit.</summary>
    private static bool Fits(FFXIVClientStructs.Havok.Animation.Rig.hkaSkeleton* skeleton, hkaAnimationBinding* binding, hkaAnimation* animation)
    {
        static bool Inside(FFXIVClientStructs.Havok.Common.Base.Container.Array.hkArray<short> list, int tracks, int there)
        {
            // Without a list, every track goes to the bone with the same number.
            if (list.Length == 0)
                return tracks <= there;
            if (list.Length < tracks || list.Data == null)
                return false;

            for (var i = 0; i < list.Length; i++)
            {
                if (list[i] < 0 || list[i] >= there)
                    return false;
            }

            return true;
        }

        var parts = binding->PartitionIndices;
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] < 0 || parts[i] >= skeleton->Partitions.Length)
                return false;
        }

        return Inside(binding->TransformTrackToBoneIndices, animation->NumberOfTransformTracks, skeleton->Bones.Length)
            && Inside(binding->FloatTrackToFloatSlotIndices, animation->NumberOfFloatTracks, skeleton->FloatSlots.Length);
    }

    /// <summary>Lets the game work out every bone for each moment, and copies the result. After this nothing of the game is needed any more.</summary>
    private static (PapMotion?, string) Sample(FFXIVClientStructs.Havok.Animation.Rig.hkaSkeleton* skeleton, hkaAnimationBinding* binding, bool own)
    {
        var animation = binding->Animation.ptr;
        var bones = skeleton->Bones.Length;
        if (animation == null || bones is 0 or > 2000 || skeleton->ReferencePose.Length < bones || skeleton->ParentIndices.Length < bones
         || animation->Duration is not (>= 0 and <= Longest) || animation->NumberOfTransformTracks <= 0)
            return (null, "This animation can not be shown.");
        if (binding->BlendHint.Storage != 0)
            return (null, "This animation only works on top of another one, so it can not be shown by itself.");
        if (!Fits(skeleton, binding, animation))
            return (null, "This animation moves bones that your character does not have now, so it is not shown. It was made for a bigger skeleton, such as IVCS.");

        var (names, parents, rest) = (new string[bones], new int[bones], new BonePose[bones]);
        for (var i = 0; i < bones; i++)
        {
            names[i] = skeleton->Bones[i].Name.String ?? string.Empty;
            parents[i] = skeleton->ParentIndices[i] is var parent && parent < i ? parent : -1;
            rest[i] = From(skeleton->ReferencePose[i]);
        }

        var duration = animation->Duration;
        var frames = new BonePose[Math.Clamp((int)MathF.Round(duration / Step) + 1, 1, MostFrames)][];
        var control = (hkaAnimationControl*)Zeroed(sizeof(hkaAnimationControl));
        var animated = (hkaAnimatedSkeleton*)Zeroed(sizeof(hkaAnimatedSkeleton));
        var transforms = (hkQsTransformf*)Zeroed((bones + 1) * sizeof(hkQsTransformf));
        var floats = (float*)Zeroed((skeleton->FloatSlots.Length + 4) * sizeof(float));
        try
        {
            control->Ctor1(binding);
            animated->Ctor1(skeleton);
            animated->addAnimationControl(control);
            try
            {
                for (var f = 0; f < frames.Length; f++)
                {
                    control->LocalTime = frames.Length == 1 ? 0 : duration * f / (frames.Length - 1);
                    animated->sampleAndCombineAnimations(transforms, floats);
                    var frame = frames[f] = new BonePose[bones];
                    for (var i = 0; i < bones; i++)
                        frame[i] = From(transforms[i]) is { IsUsable: true } usable ? usable : rest[i];
                }
            }
            finally
            {
                animated->removeAnimationControl(control);
            }
        }
        finally
        {
            NativeMemory.AlignedFree(floats);
            NativeMemory.AlignedFree(transforms);
            NativeMemory.AlignedFree(animated);
            NativeMemory.AlignedFree(control);
        }

        if (!own)
            KeepProportions(names, rest, frames);
        return (new PapMotion(names, parents, frames, duration), string.Empty);

        static void* Zeroed(int size)
        {
            var made = NativeMemory.AlignedAlloc((nuint)size, 16);
            NativeMemory.Clear(made, (nuint)size);
            return made;
        }
    }

    /// <summary>A movement of another race turns the bones, but does not make them longer. How high the hips are follows the length of the legs.</summary>
    private static void KeepProportions(string[] names, BonePose[] rest, BonePose[][] frames)
    {
        var (mine, theirs) = (0f, 0f);
        foreach (var bone in (string[])["j_asi_b_l", "j_asi_c_l", "j_asi_d_l"])
        {
            if (Array.IndexOf(names, bone) is >= 0 and var i)
                (mine, theirs) = (mine + rest[i].Position.Length(), theirs + frames[0][i].Position.Length());
        }

        var share = theirs > 0.01f && mine > 0.01f ? Math.Clamp(mine / theirs, 0.4f, 2.5f) : 1f;
        foreach (var frame in frames)
        {
            for (var i = 0; i < frame.Length; i++)
                frame[i] = frame[i] with { Position = names[i] is "n_root" or "n_hara" ? frame[i].Position * share : rest[i].Position };
        }
    }

    private static BonePose From(in hkQsTransformf t)
        => new(t.Translation.ToVector3(), t.Rotation.ToQuaternion(), t.Scale.ToVector3());

    /// <summary>Where every bone of the body is at a moment, by its name.</summary>
    private Dictionary<string, Matrix4x4> BodyAt(float time)
    {
        var at = Duration <= 0 || _frames.Length == 1 ? 0f : Math.Clamp(time / Duration, 0f, 1f) * (_frames.Length - 1);
        var (first, part) = ((int)at, at - (int)at);
        var (a, b) = (_frames[first], _frames[Math.Min(first + 1, _frames.Length - 1)]);
        var model = new Matrix4x4[a.Length];
        var found = new Dictionary<string, Matrix4x4>();
        for (var i = 0; i < a.Length; i++)
        {
            var local = new BonePose(Vector3.Lerp(a[i].Position, b[i].Position, part), Quaternion.Slerp(a[i].Rotation, b[i].Rotation, part), Vector3.Lerp(a[i].Scale, b[i].Scale, part)).ToMatrix();
            model[i] = _parents[i] >= 0 ? local * model[_parents[i]] : local;
            if (_names[i].Length > 0)
                found.TryAdd(_names[i], model[i]);
        }

        return found;
    }

    /// <summary>How far every bone moved the skin on it, at a moment.</summary>
    /// <param name="nodes">The bones of the character. The face, hair and so on hang on the body and go along with it.</param>
    public Dictionary<string, Matrix4x4> SkinsAt(float time, IReadOnlyList<BoneNode> nodes, IReadOnlyList<HeldWeapon>? weapons = null,
        IReadOnlyDictionary<string, ViewerBoneEdit>? edits = null)
    {
        var body = BodyAt(time);
        var (model, skins) = (new Matrix4x4[nodes.Count], new Dictionary<string, Matrix4x4>());
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (body.TryGetValue(node.Name, out var moved))
                model[i] = moved;
            else if (node.Parent >= 0 && node.Parent < i && Matrix4x4.Invert(nodes[node.Parent].Rest, out var up))
                model[i] = node.Rest * up * model[node.Parent];
            else
                model[i] = node.Rest;
        }

        // Your own bone scaling on top, as it is in the game.
        if (edits is { Count: > 0 })
            ViewerTPose.Shape(nodes, model, edits);

        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            // A weapon was made around the bone it hangs on, so it does not have to come from anywhere.
            foreach (var weapon in weapons ?? [])
            {
                if (weapon.Bone == node.Name)
                    skins.TryAdd(weapon.Key, weapon.Place * model[i]);
            }

            if (node.HasSkin && node.Name.Length > 0 && Matrix4x4.Invert(node.Rest, out var back))
                skins.TryAdd(node.Name, back * model[i]);
        }

        return skins;
    }

    /// <summary>The room it takes, over the whole movement.</summary>
    public (Vector3 Low, Vector3 High) Room()
    {
        var (low, high) = (new Vector3(float.MaxValue), new Vector3(float.MinValue));
        for (var i = 0; i <= 24; i++)
        {
            var body = BodyAt(Duration * i / 24f);
            foreach (var bone in (string[])["j_kao", "j_te_l", "j_te_r", "j_asi_d_l", "j_asi_d_r", "j_asi_c_l", "j_asi_c_r", "j_kosi", "j_ude_b_l", "j_ude_b_r"])
            {
                if (body.TryGetValue(bone, out var place))
                    (low, high) = (Vector3.Min(low, place.Translation), Vector3.Max(high, place.Translation));
            }
        }

        // The bones are inside, so there is more around them. The most of it is the head.
        return low.X > high.X ? (new Vector3(-0.5f, 0, -0.5f), new Vector3(0.5f, 1.8f, 0.5f)) : (low - new Vector3(0.15f, 0.12f, 0.15f), high + new Vector3(0.15f, 0.30f, 0.15f));
    }
}
