using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NeuroStitch.Features;

/// <summary>
/// Draws grey triangles into an image and remembers the depth of every pixel, so the nearest surface always wins.
/// Both sides of every triangle are drawn.
/// </summary>
public sealed class MeshRasterizer
{
    private uint[] _pixels = Array.Empty<uint>();
    private float[] _depths = Array.Empty<float>();
    private uint[] _small = Array.Empty<uint>();

    // How many dots are drawn next to each other for every pixel, and the size of the picture in those dots.
    private int _fine = 1;
    private int _wide;
    private int _high;

    private static double _fineTime;
    private static long _fineAt;

    /// <summary>Whether this computer draws a fine picture in this time, in ms. A view that stands still always gets a fine one, however long it takes.</summary>
    public static bool FineFits(double most)
        => Volatile.Read(ref _fineTime) < most || Environment.TickCount64 - Volatile.Read(ref _fineAt) > 15000;

    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>The finished image: 4 bytes per pixel (red, green, blue, alpha).</summary>
    public ReadOnlySpan<byte> Pixels => MemoryMarshal.AsBytes((_fine > 1 ? _small : _pixels).AsSpan(0, Width * Height));

    /// <param name="meshes">Corners in pixels (Z is also in pixels, larger is nearer) and three indices per triangle.</param>
    /// <param name="colors">A color (0 to 255) for every corner, blended across the triangles. Without it, everything is flat grey.</param>
    /// <param name="parts">The model of every mesh or null, to paint its eyes and leave out what is see-through on its textures.</param>
    /// <param name="tints">A color (0 to 1) to mix into every mesh, or zero to leave it grey.</param>
    /// <param name="fine">Four dots for every pixel, so thin hair and the edges have no steps. Takes longer.</param>
    /// <param name="facets">Show every triangle flat and with its edges, and without what is see-through.</param>
    public void Render(int width, int height, IReadOnlyList<(Vector3[] Corners, int[] Indices)> meshes, Vector3[]? colors = null, IReadOnlyList<ViewerModelPart?>? parts = null, IReadOnlyList<Vector3>? tints = null, bool facets = false, bool fine = true)
    {
        Width = width;
        Height = height;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _fine = fine ? 2 : 1;
        (_wide, _high) = (width * _fine, height * _fine);
        (width, height) = (_wide, _high);
        if (_pixels.Length < width * height)
        {
            _pixels = new uint[width * height];
            _depths = new float[width * height];
        }

        if (_fine > 1 && _small.Length < Width * Height)
            _small = new uint[Width * Height];

        // Each strip of the image belongs to one worker, so they never touch the same pixel.
        // There are more strips than workers, as the character fills some strips more than others.
        var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, fine ? 14 : 8);
        var strips = Math.Clamp(Height / (fine ? 16 : 32), 1, workers * 5);
        FindRows(meshes, strips);
        Parallel.For(0, strips, new ParallelOptions { MaxDegreeOfParallelism = workers }, strip =>
        {
            var top = Height * strip / strips * _fine;
            var bottom = Height * (strip + 1) / strips * _fine;
            Array.Clear(_pixels, top * width, (bottom - top) * width);
            Array.Fill(_depths, float.NegativeInfinity, top * width, (bottom - top) * width);
            for (var m = 0; m < meshes.Count; m++)
            {
                var (corners, indices) = meshes[m];
                var rows = _rows[m];
                var part = parts?[m];
                var eye = part?.Eyes;
                var tint = tints?[m] ?? default;
                var tones = part != null && part.Tones.Length == corners.Length ? part.Tones : null;
                var (thin, places) = (facets ? null : part?.SeeThrough, part?.Texture);
                // Strands of fur stand every way, also sideways to the view. Full light and shadow would turn short fur into dark speckles.
                var fur = part?.Kind is "Ear" or "Tail";
                var shades = !facets && part != null && part.Shades.Length == corners.Length ? part.Shades : null;
                for (var t = 0; t + 2 < indices.Length; t += 3)
                {
                    if (rows[t / 3] is var (first, last) && (strip < first || strip > last))
                        continue;

                    var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
                    var light = shades == null ? default : new Vector3(shades[a], shades[b], shades[c]);
                    if (eye != null && eye[a].X + eye[b].X + eye[c].X is var known && !float.IsNaN(known))
                        DrawTriangle(corners[a], corners[b], corners[c], top, bottom, false, new Vector3(eye[a], 0f), new Vector3(eye[b], 0f), new Vector3(eye[c], 0f), true, light: light, tint: tint, lines: facets, toneA: tones?[a] ?? default, toneB: tones?[b] ?? default, toneC: tones?[c] ?? default);
                    else if (thin?[a] is { } shown && places![a].X + places[b].X + places[c].X is var painted && !float.IsNaN(painted))
                        DrawTriangle(corners[a], corners[b], corners[c], top, bottom, false, new Vector3(places[a], 0f), new Vector3(places[b], 0f), new Vector3(places[c], 0f), false, shown, part!.Group == "Face" ? 0.4f : 0.8f, fur && light != default ? new Vector3(0.45f) + light * 0.55f : light, tint, tones?[a] ?? default, tones?[b] ?? default, tones?[c] ?? default);
                    else if (tones != null)
                        DrawTriangle(corners[a], corners[b], corners[c], top, bottom, light: light, toneA: tones[a], toneB: tones[b], toneC: tones[c], lines: facets);
                    else if (colors == null)
                        DrawTriangle(corners[a], corners[b], corners[c], top, bottom, light: light, tint: tint, lines: facets);
                    else if (facets && (colors[a] + colors[b] + colors[c]) / 3f is var flat)
                        DrawTriangle(corners[a], corners[b], corners[c], top, bottom, true, flat, flat, flat, lines: true);
                    else
                        DrawTriangle(corners[a], corners[b], corners[c], top, bottom, true, colors[a], colors[b], colors[c]);
                }
            }

            if (_fine > 1)
                Shrink(top / _fine, bottom / _fine);
        });

        if (!fine)
            return;

        // One slow picture says little.
        var took = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var before = Volatile.Read(ref _fineTime);
        Volatile.Write(ref _fineTime, before == 0 ? took : before + (took - before) * 0.3);
        Volatile.Write(ref _fineAt, Environment.TickCount64);
    }

    // Makes one pixel of every four dots. Dots with nothing in them only make it more see-through, not darker.
    private void Shrink(int top, int bottom)
    {
        for (var y = top; y < bottom; y++)
        {
            var from = y * 2 * _wide;
            var to = y * Width;
            for (var x = 0; x < Width; x++, from += 2)
            {
                var (a, b, c, d) = (_pixels[from], _pixels[from + 1], _pixels[from + _wide], _pixels[from + _wide + 1]);
                if (a == b && c == d && a == c)
                {
                    _small[to + x] = a;
                    continue;
                }

                var count = (a >> 24 & 1) + (b >> 24 & 1) + (c >> 24 & 1) + (d >> 24 & 1);
                var odd = (a & 0xFF00FFu) + (b & 0xFF00FFu) + (c & 0xFF00FFu) + (d & 0xFF00FFu);
                var green = (a >> 8 & 0xFFu) + (b >> 8 & 0xFFu) + (c >> 8 & 0xFFu) + (d >> 8 & 0xFFu);
                _small[to + x] = (count * 255u / 4u) << 24 | ((odd >> 16) / count) << 16 | (green / count) << 8 | (odd & 0xFFFFu) / count;
            }
        }
    }

    // For every triangle of every mesh the first and last strip it can be in, so not every worker has to look at all of them.
    private readonly List<(byte First, byte Last)[]> _rows = new();

    /// <summary>Sorts the triangles by the strip of the picture they are in, so every strip can be drawn at the same time as the others.</summary>
    private void FindRows(IReadOnlyList<(Vector3[] Corners, int[] Indices)> meshes, int strips)
    {
        const int block = 8192;
        var blocks = new List<(int Mesh, int Start)>();
        for (var m = 0; m < meshes.Count; m++)
        {
            var count = meshes[m].Indices.Length / 3;
            if (_rows.Count == m)
                _rows.Add([]);
            if (_rows[m].Length < count)
                _rows[m] = new (byte, byte)[count];
            for (var start = 0; start < count; start += block)
                blocks.Add((m, start));
        }

        if (_rows.Count > meshes.Count)
            _rows.RemoveRange(meshes.Count, _rows.Count - meshes.Count);
        var perPixel = strips / (float)_high;
        Parallel.ForEach(blocks, new ParallelOptions { MaxDegreeOfParallelism = 8 }, work =>
        {
            var ((corners, indices), rows) = (meshes[work.Mesh], _rows[work.Mesh]);
            for (var t = work.Start; t < Math.Min(indices.Length / 3, work.Start + block); t++)
            {
                var (a, b, c) = (corners[indices[t * 3]] * _fine, corners[indices[t * 3 + 1]] * _fine, corners[indices[t * 3 + 2]] * _fine);
                var (low, high) = (MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), MathF.Max(a.Y, MathF.Max(b.Y, c.Y)));
                var (left, right) = (MathF.Min(a.X, MathF.Min(b.X, c.X)), MathF.Max(a.X, MathF.Max(b.X, c.X)));
                // Two pixels of room for rounding. Outside of the picture, broken, or so small that it lies between the middles of the pixels,
                // as most are on a whole body: in no strip at all.
                rows[t] = high >= 0f && low <= _high && right >= 0f && left <= _wide
                    && MathF.Ceiling(low - 0.5f) <= MathF.Floor(high - 0.5f) && MathF.Ceiling(left - 0.5f) <= MathF.Floor(right - 0.5f)
                    ? ((byte)Math.Clamp((int)((low - 2f) * perPixel), 0, strips - 1), (byte)Math.Clamp((int)((high + 2f) * perPixel), 0, strips - 1))
                    : (byte.MaxValue, (byte)0);
            }
        });
    }

    /// <summary>The depth of the nearest surface at a pixel, or null if there is nothing there.</summary>
    public float? DepthAt(int x, int y)
        => x >= 0 && y >= 0 && x < Width && y < Height && _depths[y * _fine * _wide + x * _fine] is var depth && float.IsFinite(depth) ? depth / _fine : null;

    private static uint Pack(Vector3 color)
    {
        color = Vector3.Clamp(color, Vector3.Zero, new Vector3(255f));
        return 0xFF000000u | ((uint)color.Z << 16) | ((uint)color.Y << 8) | (uint)color.X;
    }

    /// <summary>The white, iris and pupil, with the sizes they have on the eyes of the game.</summary>
    private static uint PaintEye(Vector3 place, float shade, Vector3 tint)
    {
        var fromMiddle = new Vector2(place.X - 0.5f, place.Y - 0.5f).Length();
        var dark = fromMiddle < 0.08f ? 0.22f : fromMiddle < 0.18f ? 0.62f : fromMiddle < 0.2f ? 0.4f : 1f;
        return Pack(new Vector3(50f + shade * 170f) * dark * (tint == default ? Vector3.One : tint));
    }

    private static uint Grey(float shade, float dark, Vector3 tint)
    {
        var grey = (uint)((50f + shade * 170f) * dark);
        return tint == default ? 0xFF000000u | (Math.Min(255u, grey + 8u) << 16) | (grey << 8) | grey : Pack(tint * grey);
    }

    /// <summary>Leaves out the steps where a value that changes evenly is below zero. One step of room on both sides for rounding.</summary>
    private static void Narrow(float value, float step, ref float first, ref float last)
    {
        if (step > 0f)
            first = MathF.Max(first, MathF.Floor(-value / step) - 1f);
        else if (step < 0f)
            last = MathF.Min(last, MathF.Ceiling(value / -step) + 1f);
        else if (value < 0f)
            last = -1f;
    }

    /// <summary>Draws one triangle, only in the rows from top to bottom. A pixel only changes when this is closer than what is there.</summary>
    private void DrawTriangle(Vector3 a, Vector3 b, Vector3 c, int top, int bottom, bool colored = false, Vector3 colorA = default, Vector3 colorB = default, Vector3 colorC = default, bool eye = false, SeeThrough? thin = null, float dark = 1f, Vector3 light = default, Vector3 tint = default, Vector3 toneA = default, Vector3 toneB = default, Vector3 toneC = default, bool lines = false)
    {
        (a, b, c) = (a * _fine, b * _fine, c * _fine);
        var low = Vector3.Min(a, Vector3.Min(b, c));
        var high = Vector3.Max(a, Vector3.Max(b, c));
        // Written so that broken (NaN) corners are skipped too.
        if (!(high.X >= 0f && low.X <= _wide && high.Y >= top && low.Y <= bottom))
            return;

        var normal = Vector3.Cross(b - a, c - a);
        if (!(MathF.Abs(normal.Z) > 1e-6f))
            return;

        var minX = (int)MathF.Max(0f, MathF.Ceiling(low.X - 0.5f));
        var maxX = (int)MathF.Min(_wide - 1f, MathF.Floor(high.X - 0.5f));
        var minY = (int)MathF.Max(top, MathF.Ceiling(low.Y - 0.5f));
        var maxY = (int)MathF.Min(bottom - 1f, MathF.Floor(high.Y - 0.5f));

        var shade = 0.30f + 0.70f * MathF.Abs(normal.Z) / normal.Length();
        var color = Grey(shade, dark, tint);
        var round = light != default;
        var toned = toneA != default;

        // Edge values are all 0..1 inside the triangle, whichever way round its corners go.
        var inverse = 1f / normal.Z;
        var stepB = (c.Y - a.Y) * inverse;
        var stepC = -(b.Y - a.Y) * inverse;
        var stepDepth = stepB * (b.Z - a.Z) + stepC * (c.Z - a.Z);
        var size = thin?.SizeFor(new Vector2(colorA.X, colorA.Y), new Vector2(colorB.X, colorB.Y), new Vector2(colorC.X, colorC.Y), MathF.Abs(normal.Z)) ?? 0;
        const float edge = -1e-4f;

        // How many pixels it is from each side to the opposite corner. Lines on tiny triangles would only make everything dark.
        var (tallA, tallB, tallC) = (0f, 0f, 0f);
        if (lines)
        {
            tallB = 1f / new Vector2(stepB, (c.X - a.X) * inverse).Length();
            tallC = 1f / new Vector2(stepC, (b.X - a.X) * inverse).Length();
            tallA = 1f / new Vector2(stepB + stepC, (c.X - b.X) * inverse).Length();
            lines = MathF.Min(tallA, MathF.Min(tallB, tallC)) > 5f * _fine;
        }

        for (var y = minY; y <= maxY; y++)
        {
            var dx = minX + 0.5f - a.X;
            var dy = y + 0.5f - a.Y;
            var weightB = (dx * (c.Y - a.Y) - dy * (c.X - a.X)) * inverse;
            var weightC = (dy * (b.X - a.X) - dx * (b.Y - a.Y)) * inverse;
            var depth = a.Z + weightB * (b.Z - a.Z) + weightC * (c.Z - a.Z);

            // Straight to the part of the row that is inside. Most triangles of hair are long and slanted, with much empty room around them.
            var (first, last) = (0f, (float)(maxX - minX));
            Narrow(weightB - edge, stepB, ref first, ref last);
            Narrow(weightC - edge, stepC, ref first, ref last);
            Narrow(1f - edge - weightB - weightC, -(stepB + stepC), ref first, ref last);
            if (!(first <= last))
                continue;

            var (skip, end) = ((int)first, minX + (int)last);
            weightB += stepB * skip;
            weightC += stepC * skip;
            depth += stepDepth * skip;
            var at = y * _wide + minX + skip;
            for (var x = minX + skip; x <= end; x++, at++)
            {
                if (weightB >= edge && weightC >= edge && weightB + weightC <= 1f - edge && depth > _depths[at]
                    && (thin == null || thin.IsShown(size, colorA.X + (colorB.X - colorA.X) * weightB + (colorC.X - colorA.X) * weightC, colorA.Y + (colorB.Y - colorA.Y) * weightB + (colorC.Y - colorA.Y) * weightC)))
                {
                    _depths[at] = depth;
                    if (round)
                    {
                        shade = 0.30f + 0.70f * Math.Clamp(light.X + (light.Y - light.X) * weightB + (light.Z - light.X) * weightC, 0f, 1f);
                        color = Grey(shade, dark, tint);
                    }

                    if (toned)
                    {
                        // As bright as the colored corners of the other meshes, so both fit together.
                        tint = toneA + (toneB - toneA) * weightB + (toneC - toneA) * weightC;
                        color = Pack(tint * (60f + 165f * (shade - 0.30f) / 0.70f) * dark);
                    }

                    if (thin != null)
                    {
                        // Every strand its own light and dark line, as the hair would be one flat piece without them.
                        var line = Math.Clamp(thin.LineAt(size, colorA.X + (colorB.X - colorA.X) * weightB + (colorC.X - colorA.X) * weightC, colorA.Y + (colorB.Y - colorA.Y) * weightB + (colorC.Y - colorA.Y) * weightC), 0.45f, 1.3f);
                        color = toned ? Pack(tint * (60f + 165f * (shade - 0.30f) / 0.70f) * dark * line) : Grey(MathF.Min(shade * line, 1.15f), dark, tint);
                    }

                    _pixels[at] = eye ? PaintEye(colorA + (colorB - colorA) * weightB + (colorC - colorA) * weightC, shade, tint) : colored ? Pack(colorA + (colorB - colorA) * weightB + (colorC - colorA) * weightC) : color;
                    if (lines && MathF.Min(weightB * tallB, MathF.Min(weightC * tallC, (1f - weightB - weightC) * tallA)) < 0.6f * _fine)
                        _pixels[at] = 0xFF000000u | (_pixels[at] >> 1 & 0x7F7F7Fu) + (_pixels[at] >> 2 & 0x3F3F3Fu);
                }

                weightB += stepB;
                weightC += stepC;
                depth += stepDepth;
            }
        }
    }
}
