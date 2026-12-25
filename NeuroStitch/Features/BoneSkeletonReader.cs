using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace NeuroStitch.Features;

/// <summary>One bone of the character in the game: which one it hangs on, where it is now, and how it pulls the skin along.</summary>
/// <param name="Rest">Where the bone sits in the neutral pose the models were made in.</param>
/// <param name="Skin">Moves a vertex from the rest pose to where this bone is now.</param>
/// <param name="HasSkin">False when the bone has no usable rest pose or live pose.</param>
public readonly record struct BoneNode(string Name, int Parent, Vector3 Position, Matrix4x4 Rest, Matrix4x4 Skin, bool HasSkin);

public static unsafe class BoneSkeletonReader
{
    /// <summary>Copies the bones of a character out of the memory of the game. Only on the main thread. False if the character is not loaded (yet).</summary>
    public static bool Read(nint address, List<BoneNode> nodes)
    {
        nodes.Clear();
        if (address == 0)
            return false;

        var charPtr = (Character*)address;
        var drawObj = charPtr->GameObject.DrawObject;
        if (drawObj == null)
            return false;

        var characterBase = (CharacterBase*)drawObj;
        var skeleton = characterBase->Skeleton;
        if (skeleton == null)
            return false;

        // The face, hair and so on are separate skeletons that share a few bones with the body.
        // Shared bones use the body's rest pose, so every piece hangs off the same spot.
        var sharedRest = new Dictionary<string, Matrix4x4>();
        for (var i = 0; i < skeleton->PartialSkeletonCount; i++)
        {
            var pose = skeleton->PartialSkeletons[i].GetHavokPose(0);
            if (pose == null)
                continue;

            var count = pose->Skeleton->Bones.Length;
            var offset = nodes.Count;
            var rest = new Matrix4x4[count];
            for (var j = 0; j < count; j++)
            {
                var transform = pose->AccessBoneModelSpace(j, hkaPose.PropagateOrNot.DontPropagate);
                var position = Vector3.Zero;
                var live = Matrix4x4.Identity;
                if (transform != null)
                {
                    live = ToMatrix(*transform);
                    position = transform->Translation.ToVector3();
                    if (float.IsNaN(position.X) || float.IsNaN(position.Y) || float.IsNaN(position.Z))
                        position = Vector3.Zero;
                }

                int parent = pose->Skeleton->ParentIndices[j];
                var name = pose->Skeleton->Bones[j].Name.String ?? string.Empty;
                var haveRest = j < pose->Skeleton->ReferencePose.Length;
                rest[j] = haveRest ? ToMatrix(pose->Skeleton->ReferencePose[j]) : Matrix4x4.Identity;
                if (parent >= 0 && parent < j)
                    rest[j] *= rest[parent];
                if (name.Length > 0 && !sharedRest.TryAdd(name, rest[j]))
                    rest[j] = sharedRest[name];

                var skin = Matrix4x4.Identity;
                var haveSkin = transform != null && haveRest && Matrix4x4.Invert(rest[j], out var inverseRest)
                    && IsFinite(skin = inverseRest * live);
                nodes.Add(new BoneNode(name, parent >= 0 && parent < count ? offset + parent : -1, position, rest[j], skin, haveSkin));
            }
        }

        return nodes.Count > 0;
    }

    /// <summary>The body the game shows for a character now, or 0. The game makes a new one when it is redrawn, such as with another body mod or sculpt.</summary>
    public static nint DrawnBody(nint address)
        => address == 0 ? 0 : (nint)((Character*)address)->GameObject.DrawObject;

    public static ushort ObjectIndex(nint address)
        => ((Character*)address)->GameObject.ObjectIndex;

    /// <summary>Race code of the character's skeleton, such as 801, or 0 if it is not a human model.</summary>
    public static ushort RaceCode(nint address)
    {
        var characterBase = address == 0 ? null : (CharacterBase*)((Character*)address)->GameObject.DrawObject;
        return characterBase != null && characterBase->GetModelType() == CharacterBase.ModelType.Human
            ? ((Human*)characterBase)->RaceSexId
            : (ushort)0;
    }

    /// <summary>The colors and dyes a character has now.</summary>
    public static WornColors ColorsOf(nint address)
    {
        var characterBase = address == 0 ? null : (CharacterBase*)((Character*)address)->GameObject.DrawObject;
        if (characterBase == null || characterBase->GetModelType() != CharacterBase.ModelType.Human)
            return new WornColors([], []);

        var customize = new byte[26];
        for (var i = 0; i < customize.Length; i++)
            customize[i] = ((Human*)characterBase)->Customize.Data[i];
        var stains = new List<(byte, byte)>();
        foreach (var item in ((Character*)address)->DrawData.EquipmentModelIds)
            stains.Add((item.Stain0, item.Stain1));
        return new WornColors(customize, stains.ToArray());
    }

    /// <summary>
    /// Which parts of each model the game shows now, by the name of its file: one bit for every attribute in the file.
    /// Hair and ears carry versions of some parts, such as bangs for under a hat, and the game shows only one of them.
    /// </summary>
    public static Dictionary<string, uint> ShownParts(nint address)
    {
        var found = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var characterBase = address == 0 ? null : (CharacterBase*)((Character*)address)->GameObject.DrawObject;
        if (characterBase == null)
            return found;

        for (var i = 0; i < characterBase->SlotCount; i++)
        {
            var model = characterBase->Models[i];
            if (model == null || model->ModelResourceHandle == null)
                continue;

            found[FileOf(model)] = model->EnabledAttributeIndexMask;
        }

        return found;
    }

    private static string FileOf(FFXIVClientStructs.FFXIV.Client.Graphics.Render.Model* model)
    {
        var name = model->ModelResourceHandle->ResourceHandle.FileName.ToString();
        // Penumbra puts its own marks in front of files from mods: |...|path
        if (name.StartsWith('|') && name.IndexOf('|', 1) is > 0 and var end)
            name = name[(end + 1)..];
        return ModelMeshLoader.FileKey(name);
    }

    /// <summary>A number that changes when the character is drawn with other models. 0 while there is no character.</summary>
    /// <param name="redraws">Also changes when the game draws the same models anew.</param>
    /// <param name="without">Files with this in their path do not count.</param>
    public static int ModelsKey(nint address, bool redraws = true, string? without = null)
    {
        var body = DrawnBody(address);
        if (body == 0)
            return 0;

        var characterBase = (CharacterBase*)body;
        var hash = new HashCode();
        hash.Add(redraws ? body : 0);
        hash.Add(RaceCode(address));
        for (var i = 0; i < characterBase->SlotCount; i++)
        {
            var model = characterBase->Models[i];
            if (model != null && model->ModelResourceHandle != null && FileOf(model) is var file)
                hash.Add(without != null && file.Contains(without, StringComparison.Ordinal) ? without : file);
            else
                hash.Add(i);
        }

        var key = hash.ToHashCode();
        return key == 0 ? 1 : key;
    }

    private static Matrix4x4 ToMatrix(in hkQsTransformf transform)
        => Matrix4x4.CreateScale(transform.Scale.ToVector3())
            * Matrix4x4.CreateFromQuaternion(transform.Rotation.ToQuaternion())
            * Matrix4x4.CreateTranslation(transform.Translation.ToVector3());

    private static bool IsFinite(in Matrix4x4 m)
        => float.IsFinite(m.M11 + m.M12 + m.M13 + m.M21 + m.M22 + m.M23 + m.M31 + m.M32 + m.M33 + m.M41 + m.M42 + m.M43);
}
