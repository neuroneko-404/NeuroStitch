using System;
using System.Numerics;

namespace NeuroBoneEditor.Features.Posing;

/// <summary>Where one bone is, seen from the feet of the character.</summary>
public readonly record struct BonePose(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    public static readonly BonePose Identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    public bool IsUsable
        => float.IsFinite(Position.LengthSquared() + Rotation.LengthSquared() + Scale.LengthSquared()) && Rotation.LengthSquared() > 0.5f
            && MathF.Min(MathF.Abs(Scale.X), MathF.Min(MathF.Abs(Scale.Y), MathF.Abs(Scale.Z))) > 1e-4f;

    public static BonePose From(in Matrix4x4 m)
    {
        var (x, y, z) = (new Vector3(m.M11, m.M12, m.M13), new Vector3(m.M21, m.M22, m.M23), new Vector3(m.M31, m.M32, m.M33));
        var scale = new Vector3(x.Length(), y.Length(), z.Length());
        x /= scale.X;
        y /= scale.Y;
        z /= scale.Z;
        var rotation = Quaternion.CreateFromRotationMatrix(new Matrix4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, 0f, 0f, 0f, 1f));
        return new BonePose(m.Translation, Quaternion.Normalize(rotation), scale);
    }

    public Matrix4x4 ToMatrix()
        => Matrix4x4.CreateScale(Scale) * Matrix4x4.CreateFromQuaternion(Rotation) * Matrix4x4.CreateTranslation(Position);

    /// <summary>The same bone as seen from another one. Sizes are not passed on from bone to bone.</summary>
    public BonePose From(in BonePose parent)
    {
        var back = Quaternion.Conjugate(parent.Rotation);
        return new BonePose(Vector3.Transform(Position - parent.Position, back), Quaternion.Normalize(back * Rotation), Scale);
    }

    /// <summary>The opposite of <see cref="From(in BonePose)"/>.</summary>
    public BonePose On(in BonePose parent)
        => new(parent.Position + Vector3.Transform(Position, parent.Rotation), Quaternion.Normalize(parent.Rotation * Rotation), Scale);
}
