using System;
using System.Collections.Generic;
using System.Numerics;

namespace NeuroStitch.Features;

/// <summary>One bone edit from the template, in the form the viewer needs.</summary>
public readonly record struct ViewerBoneEdit(Vector3 Translation, Quaternion Rotation, Vector3 Scaling,
    bool Propagate, bool PropagateRotation, bool PropagateScale, Vector3? ChildScaling);

/// <summary>A still pose for the viewer, instead of the live one.</summary>
/// <param name="Name">Shown on the button.</param>
/// <param name="ArmDegrees">How far the arms point up from straight out to the side. Below zero points them down.</param>
/// <param name="LegDegrees">How far each leg points away from straight down.</param>
/// <param name="Help">Shown when hovering it.</param>
/// <param name="Straight">Whether arms, hands and legs are one straight line, also if the body shape bends them.</param>
public sealed record ViewerPose(string Name, float ArmDegrees, float LegDegrees, string Help, bool Straight = false)
{
    public static readonly ViewerPose T = new("T-pose", 0f, 30f, "Arms straight out, legs apart. Every part is easy to reach.");
    public static readonly ViewerPose A = new("A-pose", -45f, 8f, "Arms down at an angle, legs a little apart. Shoulders and armpits look the most natural, the way 3D models are made.");
    public static readonly ViewerPose Star = new("Star", 25f, 30f, "Like the Vitruvian Man: arms raised a little, legs wide apart. Good for the sides, armpits and inner legs.");
    public static readonly ViewerPose Together = new("Feet together", 0f, 2f, "Like the Vitruvian Man: arms straight out, legs closed. Shows how legs and hips look when standing.");

    /// <summary>Not in the list, as only the bone editor can show the other arms and legs with it.</summary>
    public static readonly ViewerPose Vitruvian = new("Vitruvian Man", 0f, 2f,
        "The drawing with the circle and the square, to compare your sizes with.\nThe straight hands should touch the square, the raised hands and the spread feet the circle.", true);

    /// <summary>No pose at all: how the models were made. Not in the list, as it is what the view shows without a pose.</summary>
    public static readonly ViewerPose AsMade = new("As made", 0f, 0f, string.Empty);

    public static readonly ViewerPose[] All = [T, A, Star, Together];
}

/// <summary>Replaces the live pose in the viewer with a still pose. The character in the game is not touched.</summary>
public static class ViewerTPose
{
    /// <summary>
    /// Overwrite the live positions in <paramref name="nodes"/> with a still pose, then put the bone edits on top.
    /// All other bones, including the face, stay in the neutral pose the models were made in.
    /// </summary>
    public static void Apply(List<BoneNode> nodes, IReadOnlyDictionary<string, ViewerBoneEdit> edits, ViewerPose? pose = null)
    {
        pose ??= ViewerPose.T;
        var count = nodes.Count;

        // The face and hair skeletons repeat a few body bones. Treat repeats as one bone,
        // so that moving the neck also moves everything on the head.
        var byName = new Dictionary<string, int>();
        var source = new int[count];
        var parents = new int[count];
        for (var i = 0; i < count; i++)
        {
            source[i] = nodes[i].Name.Length == 0 || byName.TryAdd(nodes[i].Name, i) ? i : byName[nodes[i].Name];
            var parent = nodes[i].Parent;
            parents[i] = parent >= 0 && parent < i ? source[parent] : -1;
        }

        var moved = new Matrix4x4[count];
        var positions = new Vector3[count];
        var rotations = new Quaternion[count];
        var scales = new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            if (source[i] != i)
                continue;

            var fromParent = parents[i] >= 0 ? moved[parents[i]] : Matrix4x4.Identity;
            moved[i] = fromParent * LimbTurn(nodes, byName, i, fromParent, pose);
            Split(nodes[i].Rest * moved[i], out scales[i], out rotations[i], out positions[i]);
        }

        var below = new bool[count];
        for (var i = 0; i < count; i++)
        {
            if (source[i] == i && edits.TryGetValue(nodes[i].Name, out var edit))
                ApplyEdit(i, edit, source, parents, below, positions, rotations, scales);
        }

        if (pose.Straight)
            Straighten(pose, byName, source, parents, below, positions, rotations);

        for (var i = 0; i < count; i++)
        {
            var s = source[i];
            var placed = Join(scales[s], rotations[s], positions[s]);
            var usable = Matrix4x4.Invert(nodes[s].Rest, out var inverseRest);
            nodes[i] = nodes[i] with
            {
                Position = positions[s],
                Skin = usable ? inverseRest * placed : Matrix4x4.Identity,
                HasSkin = usable
            };
        }
    }

    /// <summary>Puts bone edits on a skeleton that is posed already, such as one moment of an animation.</summary>
    /// <param name="placed">Where every bone is, in the order of <paramref name="nodes"/>. Changed in place.</param>
    public static void Shape(IReadOnlyList<BoneNode> nodes, Matrix4x4[] placed, IReadOnlyDictionary<string, ViewerBoneEdit> edits)
    {
        var count = nodes.Count;
        // Repeated bones count as one, as in Apply.
        var byName = new Dictionary<string, int>();
        var source = new int[count];
        var parents = new int[count];
        for (var i = 0; i < count; i++)
        {
            source[i] = nodes[i].Name.Length == 0 || byName.TryAdd(nodes[i].Name, i) ? i : byName[nodes[i].Name];
            var parent = nodes[i].Parent;
            parents[i] = parent >= 0 && parent < i ? source[parent] : -1;
        }

        var positions = new Vector3[count];
        var rotations = new Quaternion[count];
        var scales = new Vector3[count];
        for (var i = 0; i < count; i++)
        {
            if (source[i] == i)
                Split(placed[i], out scales[i], out rotations[i], out positions[i]);
        }

        var below = new bool[count];
        for (var i = 0; i < count; i++)
        {
            if (source[i] == i && edits.TryGetValue(nodes[i].Name, out var edit))
                ApplyEdit(i, edit, source, parents, below, positions, rotations, scales);
        }

        for (var i = 0; i < count; i++)
        {
            var s = source[i];
            placed[i] = Join(scales[s], rotations[s], positions[s]);
        }
    }

    // Arms go out to the sides at the angle of the pose; legs are turned outwards from the hip.
    private static Matrix4x4 LimbTurn(List<BoneNode> nodes, Dictionary<string, int> byName, int index, in Matrix4x4 fromParent, ViewerPose pose)
    {
        if (pose == ViewerPose.AsMade)
            return Matrix4x4.Identity;

        var name = nodes[index].Name;
        var end = name switch
        {
            "j_ude_a_l" => "j_ude_b_l",
            "j_ude_a_r" => "j_ude_b_r",
            "j_ude_b_l" => "j_te_l",
            "j_ude_b_r" => "j_te_r",
            "j_asi_a_l" => "j_asi_d_l",
            "j_asi_a_r" => "j_asi_d_r",
            _ => null
        };
        if (end == null || !byName.TryGetValue(end, out var endIndex))
            return Matrix4x4.Identity;

        var pivot = Vector3.Transform(nodes[index].Rest.Translation, fromParent);
        var direction = Vector3.Transform(nodes[endIndex].Rest.Translation, fromParent) - pivot;
        if (direction.Length() < 1e-5f)
            return Matrix4x4.Identity;

        var side = nodes[index].Rest.Translation.X < 0f ? -1f : 1f;
        Quaternion turn;
        if (name.StartsWith("j_asi", StringComparison.Ordinal))
        {
            var current = MathF.Atan2(direction.X * side, -direction.Y);
            turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, side * (pose.LegDegrees * MathF.PI / 180f - current));
        }
        else
        {
            direction = Vector3.Normalize(direction);
            var up = pose.ArmDegrees * MathF.PI / 180f;
            var target = new Vector3(side * MathF.Cos(up), MathF.Sin(up), 0f);
            var axis = Vector3.Cross(direction, target);
            if (axis.Length() < 1e-6f)
                return Matrix4x4.Identity;

            turn = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(Vector3.Dot(direction, target), -1f, 1f)));
        }

        return Matrix4x4.CreateTranslation(-pivot) * Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(pivot);
    }

    // From the body outwards, as every piece takes the next ones with it.
    private static readonly (string Bone, string End)[] Limbs =
        [("j_ude_a_", "j_ude_b_"), ("j_ude_b_", "j_te_"), ("j_te_", "j_naka_a_"), ("j_asi_a_", "j_asi_b_"), ("j_asi_b_", "j_asi_d_")];

    /// <summary>Puts the joints of every arm and leg in one line. The pieces only turn, so the body shape stays on them.</summary>
    private static void Straighten(ViewerPose pose, Dictionary<string, int> byName, int[] source, int[] parents, bool[] below, Vector3[] positions, Quaternion[] rotations)
    {
        foreach (var (sideName, side) in (ReadOnlySpan<(string, float)>)[("l", 1f), ("r", -1f)])
        {
            // A foot stays as flat as it was, or the body would stand on its toes.
            var foot = byName.GetValueOrDefault("j_asi_d_" + sideName, -1);
            var flat = foot >= 0 ? rotations[foot] : Quaternion.Identity;
            foreach (var (boneName, endName) in Limbs)
            {
                if (!byName.TryGetValue(boneName + sideName, out var bone) || !byName.TryGetValue(endName + sideName, out var end))
                    continue;

                var pivot = positions[bone];
                var now = positions[end] - pivot;
                if (now.Length() < 1e-4f)
                    continue;

                var isLeg = boneName.StartsWith("j_asi", StringComparison.Ordinal);
                var (sin, cos) = MathF.SinCos((isLeg ? pose.LegDegrees : pose.ArmDegrees) * MathF.PI / 180f);
                var wanted = isLeg ? new Vector3(side * sin, -cos, 0f) : new Vector3(side * cos, sin, 0f);
                now = Vector3.Normalize(now);
                var axis = Vector3.Cross(now, wanted);
                if (axis.Length() < 1e-6f)
                    continue;

                var turn = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.Acos(Math.Clamp(Vector3.Dot(now, wanted), -1f, 1f)));
                Turn(bone, turn);
            }

            if (foot >= 0)
                Turn(foot, Quaternion.Normalize(Quaternion.Concatenate(Quaternion.Inverse(rotations[foot]), flat)));
        }

        void Turn(int bone, Quaternion turn)
        {
            var pivot = positions[bone];
            Array.Clear(below);
            below[bone] = true;
            rotations[bone] = Quaternion.Concatenate(rotations[bone], turn);
            for (var i = bone + 1; i < below.Length; i++)
            {
                if (source[i] != i || parents[i] < 0 || !below[parents[i]])
                    continue;

                below[i] = true;
                positions[i] = pivot + Vector3.Transform(positions[i] - pivot, turn);
                rotations[i] = Quaternion.Concatenate(rotations[i], turn);
            }
        }
    }

    // Mirrors ModelBone.ApplyModelTransform and PropagateChildren, so edits look the same as in the live view.
    private static void ApplyEdit(int bone, in ViewerBoneEdit edit, int[] source, int[] parents, bool[] below,
        Vector3[] positions, Quaternion[] rotations, Vector3[] scales)
    {
        var oldPosition = positions[bone];
        var oldRotation = rotations[bone];
        var oldScale = scales[bone];

        scales[bone] *= edit.Scaling;
        rotations[bone] = Quaternion.Multiply(oldRotation, edit.Rotation);
        positions[bone] += Vector3.Transform(edit.Translation, rotations[bone]);
        if (!edit.Propagate)
            return;

        var origin = positions[bone];
        var shift = origin - oldPosition;
        var change = Matrix4x4.Identity;
        if (edit.PropagateScale)
            change *= Matrix4x4.CreateScale(Times(edit.ChildScaling is { } child ? oldScale * child : scales[bone], oldScale));
        if (edit.PropagateRotation)
            change *= Matrix4x4.CreateFromQuaternion(rotations[bone] / oldRotation);

        Array.Clear(below);
        for (var i = bone + 1; i < below.Length; i++)
        {
            if (source[i] != i || parents[i] < 0 || !(parents[i] == bone || below[parents[i]]))
                continue;

            below[i] = true;
            var position = shift + origin + Vector3.Transform(positions[i] - origin, change);
            if (!change.IsIdentity)
                Split(Join(scales[i], rotations[i], Vector3.Zero) * change, out scales[i], out rotations[i], out _);
            positions[i] = position;
        }
    }

    // How many times larger each side became. A side that had no size stays as it is, as dividing by it
    // would give numbers that are none, and everything below the bone would vanish from the picture.
    private static Vector3 Times(Vector3 now, Vector3 before)
    {
        static float One(float now, float before)
            => MathF.Abs(before) < 1e-6f ? 1f : now / before;

        return new Vector3(One(now.X, before.X), One(now.Y, before.Y), One(now.Z, before.Z));
    }

    private static Matrix4x4 Join(Vector3 scale, Quaternion rotation, Vector3 position)
        => Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);

    // Matrix4x4.Decompose gives up on unevenly stretched bones, so find the closest pure rotation step by step instead.
    private static void Split(Matrix4x4 matrix, out Vector3 scale, out Quaternion rotation, out Vector3 position)
    {
        position = matrix.Translation;
        matrix.Translation = Vector3.Zero;
        var x = new Vector3(matrix.M11, matrix.M12, matrix.M13);
        var y = new Vector3(matrix.M21, matrix.M22, matrix.M23);
        var z = new Vector3(matrix.M31, matrix.M32, matrix.M33);
        scale = new Vector3(x.Length(), y.Length(), z.Length());
        rotation = Quaternion.Identity;
        if (scale.X < 1e-6f || scale.Y < 1e-6f || scale.Z < 1e-6f)
            return;

        x /= scale.X;
        y /= scale.Y;
        z /= scale.Z;
        var turn = new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f);
        for (var i = 0; i < 12; i++)
        {
            if (!Matrix4x4.Invert(turn, out var inverse))
                return;

            turn = (turn + Matrix4x4.Transpose(inverse)) * 0.5f;
        }

        rotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(turn));
    }
}
