using System;
using System.Numerics;

namespace NeuroBoneEditor.Features;

/// <summary>The sums behind the corner gizmo. All angles in and out are in degrees, like the sliders.</summary>
public static class GizmoMath
{
    /// <summary>The directions of a bone's own X, Y and Z axes, or the plain axes if the bone has no usable rotation.</summary>
    public static Vector3[] BoneAxes(in Matrix4x4 bone)
    {
        var x = new Vector3(bone.M11, bone.M12, bone.M13);
        var y = new Vector3(bone.M21, bone.M22, bone.M23);
        x /= x.Length();
        y -= x * Vector3.Dot(x, y);
        y /= y.Length();
        var z = Vector3.Cross(x, y);
        return float.IsFinite(x.LengthSquared() + y.LengthSquared() + z.LengthSquared()) && z.LengthSquared() > 0.5f
            ? [x, y, z]
            : [Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
    }

    /// <summary>How far to go along an axis so that its point on screen follows the mouse.</summary>
    /// <param name="axis">The axis as seen on screen. Shorter than 1 when it points towards or away from the viewer.</param>
    public static float AlongAxis(Vector2 mouse, Vector2 axis)
        => Vector2.Dot(mouse, axis) / MathF.Max(axis.LengthSquared(), 0.1f);

    /// <summary>Turn a rotation edit around one of the bone's own axes (0 = X, 1 = Y, 2 = Z).</summary>
    public static Vector3 Turn(Vector3 rotation, int axis, float degrees)
    {
        var direction = axis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
        var turned = Quaternion.Multiply(FromSliders(rotation), Quaternion.CreateFromAxisAngle(direction, degrees * MathF.PI / 180f));
        return ToSliders(Quaternion.Normalize(turned), rotation);
    }

    /// <summary>Same as VectorExtensions.ToQuaternion, which is how Customize+ reads its rotation sliders.</summary>
    public static Quaternion FromSliders(Vector3 degrees)
        => Quaternion.CreateFromYawPitchRoll(degrees.X * MathF.PI / 180f, degrees.Y * MathF.PI / 180f, degrees.Z * MathF.PI / 180f);

    /// <summary>The slider values for a rotation. Many sets of values give the same rotation; this picks the one closest to <paramref name="near"/>.</summary>
    public static Vector3 ToSliders(Quaternion rotation, Vector3 near)
    {
        const float toDegrees = 180f / MathF.PI;
        var m = Matrix4x4.CreateFromQuaternion(rotation);
        var pitch = MathF.Asin(Math.Clamp(-m.M32, -1f, 1f)) * toDegrees;
        if (MathF.Abs(m.M32) > 0.99999f)
        {
            // Straight up or down: the first and last slider do the same thing, so leave the last one alone.
            var side = m.M32 < 0f ? 1f : -1f;
            var sum = MathF.Atan2(-m.M13, m.M11) * toDegrees;
            return Nearest(new Vector3(sum + side * near.Z, pitch, near.Z), near);
        }

        var first = new Vector3(MathF.Atan2(m.M31, m.M33) * toDegrees, pitch, MathF.Atan2(m.M12, m.M22) * toDegrees);
        var second = new Vector3(first.X + 180f, 180f - first.Y, first.Z + 180f);
        first = Nearest(first, near);
        second = Nearest(second, near);
        return Vector3.DistanceSquared(first, near) <= Vector3.DistanceSquared(second, near) ? first : second;
    }

    private static Vector3 Nearest(Vector3 angles, Vector3 near)
        => new(Nearest(angles.X, near.X), Nearest(angles.Y, near.Y), Nearest(angles.Z, near.Z));

    // The sliders stop at 360 degrees either way.
    private static float Nearest(float angle, float near)
    {
        angle += 360f * MathF.Round((near - angle) / 360f);
        return angle > 360f ? angle - 360f : angle < -360f ? angle + 360f : angle;
    }

    public static float DistanceToLine(Vector2 point, Vector2 from, Vector2 to)
    {
        var line = to - from;
        var length = line.LengthSquared();
        var t = length < 1e-6f ? 0f : Math.Clamp(Vector2.Dot(point - from, line) / length, 0f, 1f);
        return Vector2.Distance(point, from + line * t);
    }
}
