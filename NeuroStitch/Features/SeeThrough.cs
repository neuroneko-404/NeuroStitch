using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Tex.Buffers;
using Lumina.Data.Structs;

namespace NeuroBoneEditor.Features;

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

    private SeeThrough(int width, int height, byte[] shown)
    {
        _sizes.Add((width, height, shown));
        while (width > 4 && height > 4)
        {
            var (w, h) = (width / 2, height / 2);
            var half = new byte[w * h];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var at = y * 2 * width + x * 2;
                half[y * w + x] = (byte)((shown[at] + shown[at + 1] + shown[at + width] + shown[at + width + 1] + 2) / 4);
            }

            (width, height, shown) = (w, h, half);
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

    public bool IsShown(int size, float u, float v)
    {
        var (width, height, shown) = _sizes[size];
        u -= MathF.Floor(u);
        v -= MathF.Floor(v);
        return !(u >= 0f && v >= 0f) || shown[Math.Min(height - 1, (int)(v * height)) * width + Math.Min(width - 1, (int)(u * width))] >= Least;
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
        var colors = TextureBuffer.FromTextureFormat(TexFile.Attribute.TextureType2D, format, width, height, 1, [bytes.Length], bytes, PlatformId.Win32)
            .Filter(0, 0, TexFile.TextureFormat.B8G8R8A8).RawData;
        if (colors.Length < width * height * 4)
            return null;

        var shown = new byte[width * height];
        for (var i = 0; i < shown.Length; i++)
            shown[i] = colors[i * 4 + channel];

        // All or nothing see-through means this texture is used in another way.
        return shown.Any(s => s < Least) && shown.Any(s => s >= Least) ? new SeeThrough(width, height, shown) : null;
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

        var found = new Dictionary<int, SeeThrough>();
        foreach (var (mesh, name) in part.Materials)
        {
            try
            {
                var path = MaterialPath(part, gamePath, files, name);
                if (Read(path) is { Length: > 0 } material && Find(material, Read) is { } shown)
                    found[mesh] = shown;
            }
            catch (Exception)
            {
                // Then this one stays solid, as before.
            }
        }

        if (found.Count > 0)
            part.SeeThrough = part.Meshes.Select(m => found.GetValueOrDefault(m)).ToArray();
    }
}
