using System.Buffers.Binary;
using System.Text;

namespace NeuroStitch.Features.Merge;

/// <summary>
/// The names inside animation files. The game looks for an animation by its name, and every emote asks for another one,
/// so an animation only plays on another emote when it has the name that emote asks for. The movement itself is never changed.
/// </summary>
public static class PapNames
{
    private const int HeaderSize = 26;
    private const int EntrySize = 40;
    private const int NameSize = 32;

    /// <summary>The names of the animations in a .pap file, or null if it is not one.</summary>
    public static List<string>? Of(ReadOnlySpan<byte> pap)
    {
        if (pap.Length < HeaderSize || !pap.StartsWith("pap "u8))
            return null;

        var count = BinaryPrimitives.ReadInt16LittleEndian(pap[8..]);
        var info = BinaryPrimitives.ReadInt32LittleEndian(pap[14..]);
        if (count < 0 || info < HeaderSize || (long)info + count * EntrySize > pap.Length)
            return null;

        var names = new List<string>();
        for (var i = 0; i < count; i++)
            names.Add(TextAt(pap.Slice(info + i * EntrySize, NameSize), 0));
        return names;
    }

    /// <summary>The same animation file with other names in it, or null if that can not be done.</summary>
    public static byte[]? Rename(byte[] pap, IReadOnlyDictionary<string, string> names)
    {
        if (Of(pap) is not { Count: > 0 } old || !old.Any(names.ContainsKey) || names.Values.Any(n => n.Length >= NameSize - 1 || !Ascii.IsValid(n)))
            return null;

        var info = BinaryPrimitives.ReadInt32LittleEndian(pap.AsSpan(14));
        var foot = BinaryPrimitives.ReadInt32LittleEndian(pap.AsSpan(22));
        if (foot < info || foot >= pap.Length)
            return null;

        using var made = new MemoryStream(pap.Length + 256);
        made.Write(pap, 0, foot);
        var from = foot;
        for (var i = 0; i < old.Count; i++)
        {
            // Every animation has its own list of what happens in it, one after the other.
            while (from < pap.Length && pap[from] == 0)
                from++;
            if (SizeAt(pap, from) is not { } size || Timeline(pap.AsSpan(from, size), names) is not { } timeline)
                return null;

            // They start at the same steps of four as before.
            while ((made.Length - from) % 4 != 0)
                made.WriteByte(0);
            made.Write(timeline);
            from += size;
        }

        made.Write(pap, from, pap.Length - from);
        var result = made.ToArray();
        for (var i = 0; i < old.Count; i++)
        {
            if (!names.TryGetValue(old[i], out var name))
                continue;

            var place = result.AsSpan(info + i * EntrySize, NameSize);
            place.Clear();
            Encoding.ASCII.GetBytes(name, place);
        }

        return result;
    }

    /// <summary>The same .tmb file with other names in it, or null if that can not be done.</summary>
    public static byte[]? RenameTimeline(byte[] file, IReadOnlyDictionary<string, string> names)
        => SizeAt(file, 0) is { } size && Timeline(file.AsSpan(0, size), names) is { } made ? [.. made, .. file.AsSpan(size)] : null;

    private static int? SizeAt(ReadOnlySpan<byte> file, int at)
        => at + 12 <= file.Length && file[at..].StartsWith("TMLB"u8) && BinaryPrimitives.ReadInt32LittleEndian(file[(at + 4)..]) is var size && size >= 12 && size <= file.Length - at
            ? size
            : null;

    /// <summary>Changes the names inside the timeline of an animation. New names go at the end, as the old places have no room for longer ones. Null if it can not be read.</summary>
    private static byte[]? Timeline(ReadOnlySpan<byte> old, IReadOnlyDictionary<string, string> names)
    {
        var made = new List<byte>(old.Length + 64);
        made.AddRange(old);
        var places = new Dictionary<string, int>();
        var count = BinaryPrimitives.ReadInt32LittleEndian(old[8..]);
        var at = 12;
        for (var i = 0; i < count; i++)
        {
            if (at + 8 > old.Length)
                return null;

            var size = BinaryPrimitives.ReadInt32LittleEndian(old[(at + 4)..]);
            if (size < 8 || size > old.Length - at)
                return null;

            // Only the parts that play an animation tell its name: how far it is from here to the text.
            if (old[at..].StartsWith("C009"u8) || old[at..].StartsWith("C010"u8))
            {
                for (var field = at + 12; field + 4 <= at + size; field += 4)
                {
                    var text = (long)at + 8 + BinaryPrimitives.ReadInt32LittleEndian(old[field..]);
                    if (text <= at + size || text >= old.Length || old[(int)text - 1] != 0 && text != TextStart(old, count))
                        continue;
                    if (TextAt(old, (int)text) is not { Length: > 3 } name || !names.TryGetValue(name, out var wanted))
                        continue;

                    if (!places.TryGetValue(name, out var place))
                    {
                        // The last text can be replaced. Behind any other one there is more, so the new one goes to the end.
                        if (text + name.Length + 1 == made.Count)
                            made.RemoveRange((int)text, name.Length + 1);
                        places[name] = place = made.Count;
                        made.AddRange(Encoding.ASCII.GetBytes(wanted));
                        made.Add(0);
                    }

                    Write(made, field, place - at - 8);
                }
            }

            at += size;
        }

        Write(made, 4, made.Count);
        return made.ToArray();
    }

    private static int TextStart(ReadOnlySpan<byte> timeline, int count)
    {
        // Behind the parts there can be numbers first, and the first text comes right behind those.
        var at = 12;
        for (var i = 0; i < count && at + 8 <= timeline.Length; i++)
            at += Math.Max(8, BinaryPrimitives.ReadInt32LittleEndian(timeline[(at + 4)..]));
        for (var i = 0; i < count && at < timeline.Length && !char.IsAsciiLetter((char)timeline[at]); i++)
            at += 2;
        return at;
    }

    private static void Write(List<byte> into, int at, int value)
    {
        for (var i = 0; i < 4; i++)
            into[at + i] = (byte)(value >> (8 * i));
    }

    private static string TextAt(ReadOnlySpan<byte> bytes, int at)
    {
        var rest = bytes[at..];
        var end = MemoryExtensions.IndexOf(rest, (byte)0);
        return Encoding.Latin1.GetString(end < 0 ? rest : rest[..end]);
    }
}
