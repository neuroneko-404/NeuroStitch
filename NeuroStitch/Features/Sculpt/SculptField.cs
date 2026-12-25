using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;

namespace NeuroStitch.Features.Sculpt;

/// <summary>Which part of the character a spot belongs to. The numbers are saved, so never change what one of them means.</summary>
[Flags]
public enum SculptGroup : byte
{
    None = 0,
    Body = 1,
    Face = 2,
    Ear = 4,
    Tail = 8,
    Hair = 32,
    All = Body | Face | Ear | Tail | Hair,

    /// <summary>Saved along with the part: this spot is skin. Something that lies on the skin can have a spot in the very same place.</summary>
    Skin = 16
}

/// <summary>One spot of skin and how the sculpt changes it.</summary>
/// <param name="Position">Where the spot is on the untouched model.</param>
/// <param name="Normal">The way the untouched skin faces.</param>
/// <param name="Offset">How far the spot is moved.</param>
/// <param name="Turn">How the skin is turned there: the axis, as long as the angle in radians.</param>
public readonly record struct SculptPoint(Vector3 Position, Vector3 Normal, Vector3 Offset, Vector3 Turn, SculptGroup Group);

/// <summary>
/// A sculpt as a cloud of moved spots, without any of the mod's own model in it. It is looked up by place,
/// so it also fits other sizes of the same body, and clothes that lie on the skin.
/// </summary>
public sealed class SculptField
{
    /// <summary>Closer than this counts as the very same spot.</summary>
    private const float Same = 0.00025f;

    /// <summary>Things this close to the skin follow it fully, things at <see cref="Reach"/> or further not at all.</summary>
    private const float Close = 0.03f;
    public const float Reach = 0.08f;

    private const int Neighbors = 8;

    private readonly SculptPoint[] _points;
    private readonly PointTree _tree;

    public SculptField(IEnumerable<SculptPoint> points, SculptGroup group)
    {
        _points = points.Where(p => (p.Group & group) != 0).ToArray();
        _tree = new PointTree(_points.Select(p => p.Position).ToArray());
    }

    public bool IsEmpty
        => _points.Length == 0;

    /// <param name="normal">If given, skin that faces the other way is ignored, such as the other leg.</param>
    /// <param name="skin">If given, whether skin or clothes are looked up, for where both have a spot in the very same place.</param>
    public bool Find(Vector3 position, Vector3? normal, out Vector3 offset, out Vector3 turn, bool? skin = null)
    {
        offset = turn = Vector3.Zero;
        Span<int> near = stackalloc int[Neighbors * 3];
        Span<float> distances = stackalloc float[Neighbors * 3];
        var found = _tree.Nearest(position, Reach, near, distances);
        if (found == 0)
            return false;

        if (distances[0] <= Same * Same)
        {
            var same = 0;
            if (skin is { } wanted)
            {
                for (var i = 0; i < found && MathF.Sqrt(distances[i]) <= MathF.Sqrt(distances[0]) + 0.0001f; i++)
                {
                    if ((_points[near[i]].Group & SculptGroup.Skin) != 0 != wanted)
                        continue;

                    same = i;
                    break;
                }
            }

            (offset, turn) = (_points[near[same]].Offset, _points[near[same]].Turn);
            return offset != Vector3.Zero || turn != Vector3.Zero;
        }

        if (normal is { } facing)
        {
            var kept = 0;
            for (var i = 0; i < found; i++)
            {
                if (Vector3.Dot(_points[near[i]].Normal, facing) < -0.1f)
                    continue;

                (near[kept], distances[kept]) = (near[i], distances[i]);
                kept++;
            }

            found = kept;
            if (found == 0)
                return false;
        }

        // The furthest one found counts for nothing, so there is no jump where one neighbor takes over from another.
        var used = Math.Min(found, Neighbors);
        var edge = found > Neighbors ? MathF.Sqrt(distances[Neighbors]) : Reach * 1.001f;
        var total = 0f;
        for (var i = 0; i < used; i++)
        {
            var distance = MathF.Sqrt(distances[i]);
            var share = MathF.Max(0f, edge - distance) / (edge * (distance + 1e-5f));
            share *= share;
            offset += _points[near[i]].Offset * share;
            turn += _points[near[i]].Turn * share;
            total += share;
        }

        if (total <= 0f)
            return false;

        var fade = Math.Clamp((Reach - MathF.Sqrt(distances[0])) / (Reach - Close), 0f, 1f);
        fade = fade * fade * (3f - 2f * fade) / total;
        offset *= fade;
        turn *= fade;
        return offset.LengthSquared() > 1e-14f || turn.LengthSquared() > 1e-10f;
    }

    private const int SaveVersion = 1;

    /// <summary>Makes a text of a sculpt, to save it. A change in what is written needs a new SaveVersion.</summary>
    public static string Pack(IReadOnlyCollection<SculptPoint> points)
    {
        using var packed = new MemoryStream();
        using (var zip = new DeflateStream(packed, CompressionLevel.Fastest))
        using (var writer = new BinaryWriter(zip))
        {
            writer.Write(SaveVersion);
            writer.Write(points.Count);
            foreach (var p in points)
            {
                Write(writer, p.Position);
                Write(writer, p.Normal);
                Write(writer, p.Offset);
                Write(writer, p.Turn);
                writer.Write((byte)p.Group);
            }
        }

        return Convert.ToBase64String(packed.ToArray());
    }

    /// <summary>Reads what Pack made. Throws if a newer version of the plugin saved it.</summary>
    public static List<SculptPoint> Unpack(string text)
    {
        var points = new List<SculptPoint>();
        if (string.IsNullOrEmpty(text))
            return points;

        using var zip = new DeflateStream(new MemoryStream(Convert.FromBase64String(text)), CompressionMode.Decompress);
        using var reader = new BinaryReader(zip);
        var version = reader.ReadInt32();
        if (version != SaveVersion)
            throw new InvalidDataException($"This sculpt was saved by a newer version ({version}).");

        var count = reader.ReadInt32();
        for (var i = 0; i < count; i++)
        {
            var point = new SculptPoint(Read(reader), Read(reader), Read(reader), Read(reader), (SculptGroup)reader.ReadByte());
            if (!float.IsFinite(point.Position.LengthSquared() + point.Normal.LengthSquared() + point.Offset.LengthSquared() + point.Turn.LengthSquared()))
                throw new InvalidDataException("This sculpt file is damaged.");

            points.Add(point);
        }

        return points;
    }

    private static void Write(BinaryWriter writer, Vector3 v)
    {
        writer.Write(v.X);
        writer.Write(v.Y);
        writer.Write(v.Z);
    }

    private static Vector3 Read(BinaryReader reader)
        => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
}

/// <summary>Finds the points closest to a place quickly (a k-d tree).</summary>
public sealed class PointTree
{
    private readonly Vector3[] _points;
    private readonly int[] _order;

    public PointTree(Vector3[] points)
    {
        _points = points;
        _order = new int[points.Length];
        for (var i = 0; i < _order.Length; i++)
            _order[i] = i;

        Split(0, _order.Length, 0, new float[points.Length]);
    }

    private static float Along(Vector3 v, int axis)
        => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    /// <summary>Builds the tree: sorts a range along one axis, puts the middle one in the middle, and does the same with both halves.</summary>
    private void Split(int start, int end, int axis, float[] keys)
    {
        if (end - start < 2)
            return;

        for (var i = start; i < end; i++)
            keys[i] = Along(_points[_order[i]], axis);
        Array.Sort(keys, _order, start, end - start);
        var middle = (start + end) / 2;
        Split(start, middle, (axis + 1) % 3, keys);
        Split(middle + 1, end, (axis + 1) % 3, keys);
    }

    /// <summary>Fills <paramref name="near"/> with the closest points, closest first, and their squared distances. Returns how many there are.</summary>
    public int Nearest(Vector3 place, float reach, Span<int> near, Span<float> squares)
    {
        var count = 0;
        Search(0, _order.Length, 0, place, reach * reach, near, squares, ref count);
        return count;
    }

    /// <summary>Looks through the half of the tree the place is in, and through the other one only if something there can be closer.</summary>
    private void Search(int start, int end, int axis, Vector3 place, float limit, Span<int> near, Span<float> squares, ref int count)
    {
        while (start < end)
        {
            var middle = (start + end) / 2;
            var index = _order[middle];
            var square = Vector3.DistanceSquared(_points[index], place);
            if (square <= limit && (count < near.Length || square < squares[count - 1]))
            {
                var at = count < near.Length ? count++ : count - 1;
                for (; at > 0 && squares[at - 1] > square; at--)
                    (near[at], squares[at]) = (near[at - 1], squares[at - 1]);
                (near[at], squares[at]) = (index, square);
            }

            var side = Along(place, axis) - Along(_points[index], axis);
            axis = (axis + 1) % 3;
            if (side < 0f)
                Search(start, middle, axis, place, limit, near, squares, ref count);
            else
                Search(middle + 1, end, axis, place, limit, near, squares, ref count);

            if (side * side > (count < near.Length ? limit : MathF.Min(limit, squares[count - 1])))
                return;

            if (side < 0f)
                start = middle + 1;
            else
                end = middle;
        }
    }
}
