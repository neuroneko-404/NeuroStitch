using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Lumina.Data.Files;

namespace NeuroStitch.Features;

/// <summary>
/// Where a texture is see-through. Lashes and hair are flat cards with the hairs painted on them, so without this they look like solid blocks.
/// </summary>
public sealed class SeeThrough
{
    /// <summary>Larger than this is not needed for the viewer.</summary>
    private const int MaxSize = 1024;

    /// <summary>Less visible than this is left out. Low, because thin hairs fade when the picture gets smaller.</summary>
    private const byte Least = 90;

    // The same picture again and again at half the size, so far away hair does not flicker.
    private readonly List<(int Width, int Height, byte[] Shown)> _sizes = [];

    // The light and dark lines of the strands, from the bumps on the same texture. 128 is flat.
    private readonly List<byte[]> _lines = [];

    // For every dot: 1 when it and all dots around it are shown, 2 when none is, and 0 at an edge.
    private readonly List<byte[]> _around = [];

    /// <summary>For every pixel: how much of what is around it can be seen, to know quickly whether it is near an edge.</summary>
    private static byte[] AroundOf(int width, int height, byte[] shown)
    {
        var around = new byte[shown.Length];
        // First how many of each dot and the two next to it are shown, so no dot is looked at more than needed.
        var across = new byte[shown.Length];
        System.Threading.Tasks.Parallel.For(0, height, y =>
        {
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var (left, right) = (x == 0 ? width - 1 : x - 1, x + 1 == width ? 0 : x + 1);
                across[row + x] = (byte)((shown[row + left] >= Least ? 1 : 0) + (shown[row + x] >= Least ? 1 : 0) + (shown[row + right] >= Least ? 1 : 0));
            }
        });
        System.Threading.Tasks.Parallel.For(0, height, y =>
        {
            var (up, here, down) = ((y == 0 ? height - 1 : y - 1) * width, y * width, (y + 1 == height ? 0 : y + 1) * width);
            for (var x = 0; x < width; x++)
            {
                var count = across[up + x] + across[here + x] + across[down + x];
                around[here + x] = (byte)(count == 9 ? 1 : count == 0 ? 2 : 0);
            }
        });
        return around;
    }

    /// <summary>The largest size of this texture.</summary>
    internal (int Width, int Height) LargestSize
        => (_sizes[0].Width, _sizes[0].Height);

    // Every size of it, for the graphics card.
    internal IReadOnlyList<Array> ShownLevels
        => _sizes.ConvertAll(s => (Array)s.Shown);

    internal IReadOnlyList<Array> LineLevels
        => _lines.ConvertAll(l => (Array)l);

    /// <summary>Also makes smaller and smaller versions of the texture, for models that are far away in the view.</summary>
    private SeeThrough(int width, int height, byte[] shown, byte[] lines)
    {
        _lines.Add(lines);
        _around.Add(AroundOf(width, height, shown));
        _sizes.Add((width, height, shown));
        while (width > 4 && height > 4)
        {
            var (w, h) = (width / 2, height / 2);
            var half = new byte[w * h];
            var fewer = new byte[w * h];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var at = y * 2 * width + x * 2;
                half[y * w + x] = (byte)((shown[at] + shown[at + 1] + shown[at + width] + shown[at + width + 1] + 2) / 4);
                fewer[y * w + x] = (byte)((lines[at] + lines[at + 1] + lines[at + width] + lines[at + width + 1] + 2) / 4);
            }

            (width, height, shown, lines) = (w, h, half, fewer);
            _lines.Add(lines);
            _around.Add(AroundOf(width, height, shown));
            _sizes.Add((width, height, shown));
        }
    }

    /// <summary>Which size fits a triangle, from its corners on the texture and how many pixels it covers.</summary>
    public int SizeFor(Vector2 a, Vector2 b, Vector2 c, float pixels)
    {
        var (u, v) = (b - a, c - a);
        var texels = MathF.Abs(u.X * v.Y - u.Y * v.X) * _sizes[0].Width * _sizes[0].Height;
        return texels <= pixels ? 0 : Math.Clamp((int)MathF.Round(0.5f * MathF.Log2(texels / MathF.Max(pixels, 0.01f))), 0, Math.Min(3, _sizes.Count - 1));
    }

    /// <summary>Whether a place of the texture can be seen. Places outside of it repeat, as in the game.</summary>
    public bool IsShown(int size, float u, float v)
    {
        var (width, height, shown) = _sizes[size];
        u -= MathF.Floor(u);
        v -= MathF.Floor(v);
        if (!(u >= 0f && v >= 0f))
            return true;

        // Most places are far from an edge: the smallest and largest value around it already tell.
        var near = _around[size][Math.Min(height - 1, (int)(v * height)) * width + Math.Min(width - 1, (int)(u * width))];
        if (near != 0)
            return near == 1;

        // Blended between the four dots around this place. Else every dot is a square block from close by.
        var (x, y) = (u * width - 0.5f, v * height - 0.5f);
        var (left, up) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (across, down) = (x - left, y - up);
        var (right, below) = (left + 1 >= width ? 0 : left + 1, (up + 1 >= height ? 0 : up + 1) * width);
        (left, up) = (left < 0 ? width - 1 : Math.Min(left, width - 1), (up < 0 ? height - 1 : Math.Min(up, height - 1)) * width);
        var above = shown[up + left] + (shown[up + right] - shown[up + left]) * across;
        var under = shown[below + left] + (shown[below + right] - shown[below + left]) * across;
        return above + (under - above) * down >= Least;
    }

    /// <summary>How much lighter or darker the bumps of the strands make this place, around 1.</summary>
    public float LineAt(int size, float u, float v)
    {
        var (width, height, _) = _sizes[size];
        var lines = _lines[size];
        u -= MathF.Floor(u);
        v -= MathF.Floor(v);
        if (!(u >= 0f && v >= 0f))
            return 1f;

        var (x, y) = (MathF.Max(0f, u * width - 0.5f), MathF.Max(0f, v * height - 0.5f));
        var (left, up) = (Math.Min((int)x, width - 1), Math.Min((int)y, height - 1));
        var (right, below) = (Math.Min(left + 1, width - 1), Math.Min(up + 1, height - 1) * width);
        var (across, down) = (x - left, y - up);
        up *= width;
        var above = lines[up + left] + (lines[up + right] - lines[up + left]) * across;
        var under = lines[below + left] + (lines[below + right] - lines[below + left]) * across;
        return 1f + (above + (under - above) * down - 128f) * (0.65f / 128f);
    }

    /// <param name="material">The material file.</param>
    /// <param name="read">Reads a file by its game path.</param>
    /// <returns>Null if nothing is see-through, or if it can not be read.</returns>
    public static SeeThrough? Find(byte[] material, Func<string, byte[]?> read)
    {
        var file = new Penumbra.GameData.Files.MtrlFile(material);

        // Hair and most other shaders keep it in different places of the same texture.
        var channel = file.ShaderPackage.Name switch
        {
            "hair.shpk" => 3,
            "character.shpk" or "characterlegacy.shpk" or "characterglass.shpk" or "charactertransparency.shpk" => 0,
            _ => -1,
        };
        var normal = Array.FindIndex(file.ShaderPackage.Samplers, s => s.SamplerId == Penumbra.GameData.Files.ShpkFile.NormalSamplerId);
        if (channel < 0 || normal < 0 || file.ShaderPackage.Samplers[normal].TextureIndex >= file.Textures.Length)
            return null;

        return read(file.Textures[file.ShaderPackage.Samplers[normal].TextureIndex].Path) is { Length: > 80 } texture ? Decode(texture, channel) : null;
    }

    /// <param name="channel">0 is blue, 3 is alpha.</param>
    private static SeeThrough? Decode(byte[] data, int channel)
    {
        var format = (TexFile.TextureFormat)BitConverter.ToUInt32(data, 4);
        int width = BitConverter.ToUInt16(data, 8), height = BitConverter.ToUInt16(data, 10);
        var sizes = Math.Clamp(data[14] & 0x7F, 1, 13);
        var size = 0;
        while (size + 1 < sizes && Math.Max(width, height) > MaxSize)
        {
            (width, height) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
            size++;
        }

        var start = (int)BitConverter.ToUInt32(data, 28 + size * 4);
        if (width < 4 || height < 4 || width > 8192 || height > 8192 || start < 80 || start >= data.Length)
            return null;

        var next = size + 1 < sizes ? (int)BitConverter.ToUInt32(data, 28 + (size + 1) * 4) : data.Length;
        var bytes = data[start..(next > start && next <= data.Length ? next : data.Length)];
        var colors = Pixels.Unpack(format, width, height, bytes);
        if (colors.Length < width * height * 4)
            return null;

        var shown = new byte[width * height];
        for (var i = 0; i < shown.Length; i++)
            shown[i] = colors[i * 4 + channel];

        // The bumps go sideways and up. Strands run up and down on most hair, so sideways counts most.
        var lines = new byte[shown.Length];
        for (var i = 0; i < lines.Length; i++)
            lines[i] = (byte)Math.Clamp(128f + (colors[i * 4 + 2] - 128f) + 0.5f * (colors[i * 4 + 1] - 128f), 0f, 255f);

        // All or nothing see-through means this texture is used in another way.
        return shown.Any(s => s < Least) && shown.Any(s => s >= Least) ? new SeeThrough(width, height, shown, lines) : null;
    }

    /// <summary>
    /// Splits a model for a view that draws joined spots: those that need the corners of the model itself, and all others.
    /// The first are eyes, see-through textures, and horns, ears and tails. Those often have a front and a back in the same place, which would cancel out each other's light when joined.
    /// </summary>
    /// <param name="joined">Which spot every corner of the model became.</param>
    /// <param name="shown">Which triangles to keep, or null for all.</param>
    public static (int[] Own, int[] Joined) Split(ViewerModelPart part, int[] joined, Func<int, bool>? shown = null)
    {
        var (eyes, thin) = (part.Eyes, part.SeeThrough);
        var (own, rest) = (new List<int>(), new List<int>());
        var loose = part.Materials.Where(m => part.Group != "Face" || !m.Value.Contains("_fac_a", StringComparison.OrdinalIgnoreCase)).Select(m => m.Key).ToHashSet();
        for (var i = 0; i + 2 < part.Indices.Length; i += 3)
        {
            var (a, b, c) = (part.Indices[i], part.Indices[i + 1], part.Indices[i + 2]);
            if (joined[a] == joined[b] || joined[b] == joined[c] || joined[a] == joined[c] || shown?.Invoke(i / 3) == false)
                continue;

            if (loose.Contains(part.Meshes[a]) || thin?[a] != null && !float.IsNaN(part.Texture[a].X + part.Texture[b].X + part.Texture[c].X) || eyes != null && !float.IsNaN(eyes[a].X + eyes[b].X + eyes[c].X))
                own.AddRange([a, b, c]);
            else
                rest.AddRange([joined[a], joined[b], joined[c]]);
        }

        return (own.ToArray(), rest.ToArray());
    }

    /// <summary>Races share hair, and the game then takes the material of another race: c0201 in the name instead of c0801.</summary>
    private static string WithoutRace(string path)
        => Path.GetFileName(path).ToLowerInvariant() is var name && name.StartsWith("mt_c", StringComparison.Ordinal) && name.Length > 8 ? name[8..] : name;

    /// <summary>Models only name the material. Its folder depends on the version the character wears.</summary>
    public static string MaterialPath(ViewerModelPart part, string gamePath, IReadOnlyDictionary<string, string> files, string name)
    {
        var file = Path.GetFileName(name);
        return files.Keys.FirstOrDefault(k => k.EndsWith("/" + file, StringComparison.OrdinalIgnoreCase))
            ?? files.Keys.FirstOrDefault(k => WithoutRace(k) == WithoutRace(file))
            ?? (name.Contains("chara/") ? name : $"{gamePath[..Math.Max(0, gamePath.IndexOf("/model/", StringComparison.OrdinalIgnoreCase))]}/material/{(part.Kind is "Hair" or "Tail" ? "v0001/" : "")}{file}");
    }

    /// <summary>Finds what is see-through on a model.</summary>
    /// <param name="files">Every file the character uses: the file for each game path.</param>
    public static void Apply(ViewerModelPart part, string gamePath, IReadOnlyDictionary<string, string> files, Func<string, string, byte[]?> readFile)
    {
        byte[]? Read(string path)
            => readFile(files.GetValueOrDefault(path, path), path);

        // Unpacking the textures takes the longest of all when a look is opened, so several are done at once.
        var found = new System.Collections.Concurrent.ConcurrentDictionary<int, SeeThrough>();
        System.Threading.Tasks.Parallel.ForEach(part.Materials, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Paint.Workers }, material =>
        {
            var (mesh, name) = material;
            try
            {
                var path = MaterialPath(part, gamePath, files, name);
                if (Read(path) is { Length: > 0 } file && Find(file, Read) is { } shown)
                    found[mesh] = shown;
            }
            catch (Exception)
            {
                // Then this one stays solid, as before.
            }
        });

        if (!found.IsEmpty)
            part.SeeThrough = part.Meshes.Select(m => found.GetValueOrDefault(m)).ToArray();
    }
}
