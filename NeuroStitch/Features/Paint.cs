using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Tex.Buffers;
using Lumina.Data.Structs;

namespace NeuroStitch.Features;

/// <summary>A texture file, as plain pixels: blue, green, red and alpha, one byte each.</summary>
public sealed record Pixels(int Width, int Height, byte[] Data)
{
    /// <summary>Reads a texture file. Null if it is not one.</summary>
    /// <param name="most">Not larger than this. Files hold smaller copies of themselves, and those are quicker to read.</param>
    public static Pixels? Read(byte[]? file, int most)
    {
        if (file is not { Length: > 80 })
            return null;

        var format = (TexFile.TextureFormat)BitConverter.ToUInt32(file, 4);
        int width = BitConverter.ToUInt16(file, 8), height = BitConverter.ToUInt16(file, 10);
        var sizes = Math.Clamp(file[14] & 0x7F, 1, 13);
        var size = 0;
        while (size + 1 < sizes && Math.Max(width, height) > most)
        {
            (width, height) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
            size++;
        }

        var start = (int)BitConverter.ToUInt32(file, 28 + size * 4);
        if (width < 1 || height < 1 || width > 8192 || height > 8192 || start < 80 || start >= file.Length)
            return null;

        var next = size + 1 < sizes ? (int)BitConverter.ToUInt32(file, 28 + (size + 1) * 4) : file.Length;
        var bytes = file[start..(next > start && next <= file.Length ? next : file.Length)];
        var data = Unpack(format, width, height, bytes);
        if (data.Length < width * height * 4)
            return null;

        // Some big textures have no smaller copy of their own. Those are made smaller here, or they take far too much memory.
        while (Math.Max(width, height) > most && width > 1 && height > 1)
        {
            data = Halve(data, width, height);
            (width, height) = (width / 2, height / 2);
        }

        return new Pixels(width, height, data);
    }

    /// <summary>
    /// Unpacks the pixels of a texture. A large one is cut into bands that are done side by side: textures are stored in rows of
    /// blocks of four by four pixels, so every band can be unpacked like a small texture of its own.
    /// </summary>
    internal static byte[] Unpack(TexFile.TextureFormat format, int width, int height, byte[] bytes)
    {
        byte[] Part(int rows, byte[] data)
            => TextureBuffer.FromTextureFormat(TexFile.Attribute.TextureType2D, format, width, rows, 1, [data.Length], data, PlatformId.Win32)
                .Filter(0, 0, TexFile.TextureFormat.B8G8R8A8).RawData;

        // Only when the data is exactly as large as a texture of this size: half, one, two or four bytes per pixel.
        long pixels = (long)width * height;
        var bands = Math.Min(Paint.Workers, height / 128);
        if (bands < 2 || width % 4 != 0 || height % 4 != 0
         || bytes.Length != pixels / 2 && bytes.Length != pixels && bytes.Length != pixels * 2 && bytes.Length != pixels * 4)
            return Part(height, bytes);

        var result = new byte[pixels * 4];
        var row = bytes.Length / (height / 4);
        var whole = true;
        Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = Paint.Workers }, band =>
        {
            var (from, to) = (height / 4 * band / bands, height / 4 * (band + 1) / bands);
            var part = Part((to - from) * 4, bytes[(from * row)..(to * row)]);
            if (part.Length >= (to - from) * 16 * width)
                part.AsSpan(0, (to - from) * 16 * width).CopyTo(result.AsSpan(from * 16 * width));
            else
                whole = false;
        });
        return whole ? result : [];
    }

    /// <summary>The same picture at half the size: every four pixels become their average.</summary>
    private static byte[] Halve(byte[] data, int width, int height)
    {
        var (w, h) = (width / 2, height / 2);
        var half = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        for (var c = 0; c < 4; c++)
        {
            var at = (y * 2 * width + x * 2) * 4 + c;
            half[(y * w + x) * 4 + c] = (byte)((data[at] + data[at + 4] + data[at + width * 4] + data[at + width * 4 + 4] + 2) / 4);
        }

        return half;
    }

    /// <summary>The color at a place from 0 to 1, blended between the four pixels around it: red, green, blue and alpha.</summary>
    public Vector4 At(float u, float v)
    {
        var (x, y) = (u * Width - 0.5f, v * Height - 0.5f);
        var (left, up) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (across, down) = (x - left, y - up);
        // Right on a pixel, as in a picture as large as the result: nothing to blend.
        if (across == 0f && down == 0f)
            return Dot(left, up);

        var above = Vector4.Lerp(Dot(left, up), Dot(left + 1, up), across);
        return Vector4.Lerp(above, Vector4.Lerp(Dot(left, up + 1), Dot(left + 1, up + 1), across), down);
    }

    /// <summary>The same without blending, for textures that hold numbers and not colors.</summary>
    public Vector4 Exact(float u, float v)
        => Dot((int)(u * Width), (int)(v * Height));

    private Vector4 Dot(int x, int y)
    {
        var at = (Math.Clamp(y, 0, Height - 1) * Width + Math.Clamp(x, 0, Width - 1)) * 4;
        return new Vector4(Data[at + 2], Data[at + 1], Data[at], Data[at + 3]) * (1f / 255f);
    }
}

/// <summary>
/// The finished surface of one material, with all its colors already mixed: what color every place has, how see-through it is,
/// which way its small bumps face, and how much it shines. So drawing it is quick.
/// </summary>
public sealed class Paint
{
    /// <summary>One place of a surface, from 0 to 1.</summary>
    /// <param name="Bump">How far it is tilted sideways and down. Zero is flat.</param>
    /// <param name="Glow">Light of its own.</param>
    /// <param name="Metal">Metal has shine in its own color, and little color besides that.</param>
    public readonly record struct Spot(Vector4 Color, Vector2 Bump, float Shine, float Smooth, float Metal, Vector3 Glow);

    // The picture again and again at half the size, so far away textures do not flicker.
    private readonly List<(int Width, int Height, uint[] Colors, uint[] Details)> _sizes = [];
    private readonly List<uint[]> _glows = [];

    /// <summary>Whether this is skin, which has to go on without a line from one piece of the body to the next.</summary>
    public bool IsSkin { get; init; }

    /// <summary>Whether nothing of it is see-through, or so little that it is never left out.</summary>
    public bool IsSolid { get; }

    /// <summary>How many bytes it takes.</summary>
    public long Size
        => _sizes.Sum(s => 8L * s.Colors.Length) + _glows.Sum(g => 4L * g.Length);

    /// <summary>The largest size of this surface.</summary>
    internal (int Width, int Height) LargestSize
        => (_sizes[0].Width, _sizes[0].Height);

    // Every size of it, for the graphics card.
    internal IReadOnlyList<Array> ColorLevels
        => _sizes.ConvertAll(s => (Array)s.Colors);

    internal IReadOnlyList<Array> DetailLevels
        => _sizes.ConvertAll(s => (Array)s.Details);

    internal IReadOnlyList<Array> GlowLevels
        => _glows.ConvertAll(g => (Array)g);

    /// <summary>Mixes a surface once.</summary>
    /// <param name="mix">Gives what is at a place of the texture, from 0 to 1.</param>
    public Paint(int width, int height, Func<float, float, Spot> mix)
    {
        var dots = new Dots(width, height);
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = Workers }, y =>
        {
            for (var x = 0; x < width; x++)
                dots.Set(x, y, mix((x + 0.5f) / width, (y + 0.5f) / height));
        });
        IsSolid = Finish(dots);
    }

    /// <summary>
    /// Mixes a surface once, from what up to three textures have at every place.
    /// Keep the call to mix right here in the loop. It once went through a second small function, and that crashed the game under
    /// Wine now and then: a pointer inside .NET went bad while many threads were mixing.
    /// </summary>
    /// <param name="mix">Gets the diffuse, normal and mask texture at a place, in that order.</param>
    public Paint(int width, int height, Pixels? diffuse, Pixels? normal, Pixels? mask, Func<Vector4, Vector4, Vector4, Spot> mix)
    {
        var dots = new Dots(width, height);
        Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = Workers }, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var (u, v) = ((x + 0.5f) / width, (y + 0.5f) / height);
                dots.Set(x, y, mix(diffuse?.At(u, v) ?? Vector4.One, normal?.At(u, v) ?? new Vector4(0.5f, 0.5f, 1f, 1f),
                    mask?.At(u, v) ?? new Vector4(0.3f, 0.6f, 1f, 1f)));
            }
        });
        IsSolid = Finish(dots);
    }

    /// <summary>The largest size of a surface while it is being mixed. Several threads fill it, each its own rows.</summary>
    private sealed class Dots(int width, int height)
    {
        public readonly int Width = width, Height = height;
        public readonly uint[] Colors = new uint[width * height], Details = new uint[width * height], Glows = new uint[width * height];
        public volatile bool Glowing;

        /// <summary>Keeps one place.</summary>
        public void Set(int x, int y, in Spot spot)
        {
            var at = y * Width + x;
            Colors[at] = Pack(spot.Color);
            Details[at] = Pack(new Vector4(spot.Bump * 0.5f + new Vector2(0.5f), spot.Shine,
                (MathF.Round(Math.Clamp(spot.Smooth, 0f, 1f) * 15f) * 16f + MathF.Round(Math.Clamp(spot.Metal, 0f, 1f) * 15f)) / 255f));
            if ((Glows[at] = Pack(new Vector4(spot.Glow, 0f))) != 0 && !Glowing)
                Glowing = true;
        }
    }

    /// <summary>Keeps the mixed surface, and makes all smaller sizes of it.</summary>
    /// <returns>Whether nothing of it is see-through.</returns>
    private bool Finish(Dots dots)
    {
        var (width, height, colors, details, glows, glowing) = (dots.Width, dots.Height, dots.Colors, dots.Details, dots.Glows, dots.Glowing);
        var isSolid = colors.All(c => c >> 24 >= 210);
        _sizes.Add((width, height, colors, details));
        if (glowing)
            _glows.Add(glows);
        while (width > 4 && height > 4)
        {
            (colors, details, glows) = (Half(colors, width, height, true), Half(details, width, height, false), glowing ? Half(glows, width, height, false) : glows);
            (width, height) = (width / 2, height / 2);
            _sizes.Add((width, height, colors, details));
            if (glowing)
                _glows.Add(glows);
        }

        return isSolid;
    }

    /// <summary>Leaves most of the computer to the game.</summary>
    internal static int Workers
        => Math.Clamp(Environment.ProcessorCount / 3, 1, 8);

    private static uint Pack(Vector4 value)
    {
        value = Vector4.Clamp(value, Vector4.Zero, Vector4.One) * 255f + new Vector4(0.5f);
        return (uint)value.X | (uint)value.Y << 8 | (uint)value.Z << 16 | (uint)value.W << 24;
    }

    /// <summary>The same picture at half the size.</summary>
    /// <param name="byAlpha">What can not be seen does not count for the color, or thin hair gets a dark edge.</param>
    private static uint[] Half(uint[] from, int width, int height, bool byAlpha)
    {
        var (w, h) = (width / 2, height / 2);
        var to = new uint[w * h];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var at = y * 2 * width + x * 2;
            var (a, b, c, d) = (from[at], from[at + 1], from[at + width], from[at + width + 1]);
            if (a == b && c == d && a == c)
            {
                to[y * w + x] = a;
                continue;
            }

            var (wa, wb, wc, wd) = byAlpha ? ((a >> 24) + 1, (b >> 24) + 1, (c >> 24) + 1, (d >> 24) + 1) : (1u, 1u, 1u, 1u);
            var all = wa + wb + wc + wd;
            uint Mean(int shift)
                => ((a >> shift & 0xFF) * wa + (b >> shift & 0xFF) * wb + (c >> shift & 0xFF) * wc + (d >> shift & 0xFF) * wd + all / 2) / all;
            // Smoothness and metal share a byte, and can not be averaged as one number.
            var last = byAlpha ? ((a >> 24) + (b >> 24) + (c >> 24) + (d >> 24) + 2) / 4 : a >> 24;
            to[y * w + x] = Mean(0) | Mean(8) << 8 | Mean(16) << 16 | last << 24;
        }

        return to;
    }

    /// <summary>Which size fits a triangle, from its corners on the texture and how many pixels it covers.</summary>
    public int SizeFor(Vector2 a, Vector2 b, Vector2 c, float pixels)
    {
        var (u, v) = (b - a, c - a);
        var texels = MathF.Abs(u.X * v.Y - u.Y * v.X) * _sizes[0].Width * _sizes[0].Height;
        // A little sharper than one to one, as the picture is made smaller afterwards.
        return texels <= pixels ? 0 : Math.Clamp((int)MathF.Round(0.5f * MathF.Log2(texels / MathF.Max(pixels, 0.01f)) - 0.25f), 0, _sizes.Count - 1);
    }

    /// <summary>The color at a place of the texture. Places outside of it repeat, as in the game.</summary>
    public Vector4 ColorAt(int size, float u, float v)
    {
        var (width, height, colors, _) = _sizes[size];
        var (x, y) = ((u - MathF.Floor(u)) * width - 0.5f, (v - MathF.Floor(v)) * height - 0.5f);
        var (left, up) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (across, down) = (x - left, y - up);
        var (right, below) = (left + 1 >= width ? 0 : left + 1, (up + 1 >= height ? 0 : up + 1) * width);
        (left, up) = (left < 0 ? width - 1 : Math.Min(left, width - 1), (up < 0 ? height - 1 : Math.Min(up, height - 1)) * width);
        var above = Vector4.Lerp(Unpack(colors[up + left]), Unpack(colors[up + right]), across);
        return Vector4.Lerp(above, Vector4.Lerp(Unpack(colors[below + left]), Unpack(colors[below + right]), across), down);
    }

    /// <summary>Only how solid it is there, which is quicker. The same as the last number of <see cref="ColorAt"/>.</summary>
    public float AlphaAt(int size, float u, float v)
    {
        var (width, height, colors, _) = _sizes[size];
        var (x, y) = ((u - MathF.Floor(u)) * width - 0.5f, (v - MathF.Floor(v)) * height - 0.5f);
        var (left, up) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (across, down) = (x - left, y - up);
        var (right, below) = (left + 1 >= width ? 0 : left + 1, (up + 1 >= height ? 0 : up + 1) * width);
        (left, up) = (left < 0 ? width - 1 : Math.Min(left, width - 1), (up < 0 ? height - 1 : Math.Min(up, height - 1)) * width);
        var (a, b, c, d) = (colors[up + left] >> 24, colors[up + right] >> 24, colors[below + left] >> 24, colors[below + right] >> 24);
        if (a == b && c == d && a == c)
            return a * (1f / 255f);

        var above = a + ((float)b - a) * across;
        return (above + (c + ((float)d - c) * across - above) * down) * (1f / 255f);
    }

    /// <summary>Bumps, shine, smoothness, metal and glow at a place of the texture.</summary>
    public (Vector2 Bump, float Shine, float Smooth, float Metal, Vector3 Glow) DetailAt(int size, float u, float v)
    {
        var (width, height, _, details) = _sizes[size];
        var at = Math.Min(height - 1, (int)((v - MathF.Floor(v)) * height)) * width + Math.Min(width - 1, (int)((u - MathF.Floor(u)) * width));
        var detail = details[at];
        var glow = _glows.Count > 0 && _glows[size][at] is > 0 and var light ? Unpack(light) : default;
        return (new Vector2((detail & 0xFF) - 127.5f, (detail >> 8 & 0xFF) - 127.5f) / 127.5f, (detail >> 16 & 0xFF) / 255f, (detail >> 28) / 15f, (detail >> 24 & 0xF) / 15f, new Vector3(glow.X, glow.Y, glow.Z));
    }

    private static Vector4 Unpack(uint color)
        => new Vector4(color & 0xFF, color >> 8 & 0xFF, color >> 16 & 0xFF, color >> 24) * (1f / 255f);
}
