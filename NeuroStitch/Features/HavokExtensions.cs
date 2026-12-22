using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;

namespace NeuroStitch.Features;

internal static class HavokExtensions
{
    public static Vector3 ToVector3(this hkVector4f v)
        => new(v.X, v.Y, v.Z);

    public static Quaternion ToQuaternion(this hkQuaternionf q)
        => new(q.X, q.Y, q.Z, q.W);
}
