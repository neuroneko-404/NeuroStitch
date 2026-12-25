using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace NeuroStitch.Features;

/// <summary>
/// Draws grey triangles into an image and remembers the depth of every pixel, so the nearest surface always wins.
/// Both sides of every triangle are drawn.
/// </summary>
public sealed partial class MeshRasterizer
{
    private uint[] _pixels = Array.Empty<uint>();
    private float[] _depths = Array.Empty<float>();
    private uint[] _small = Array.Empty<uint>();

    // Which triangle is at every dot, for a quick picture: the number of its mesh and its own. 0 for none, or one that has its color already.
    private uint[] _owners = Array.Empty<uint>();

    // The colors of every mesh as they were at the start of the picture. They can be taken away or replaced while it is drawn.
    private Paint?[]?[] _paints = [];

    // How many dots are drawn next to each other for every pixel, and the size of the picture in those dots.
    private int _fine = 1;

    // How many dots a pixel of the asked picture is wide. Not the same as the last one if the picture is made smaller.
    private float _dots = 1f;
    private bool _quick;
    private int _wide;
    private int _high;

    private static double _fineTime;
    private static long _fineAt;

    /// <summary>Whether this computer draws a fine picture in this time, in ms. A view that stands still always gets a fine one, however long it takes.</summary>
    public static bool FineFits(double most)
        => Volatile.Read(ref _fineTime) < most || Environment.TickCount64 - Volatile.Read(ref _fineAt) > 15000;

    // For every pixel, as a quick picture is not always equally large.
    private static double _quickTime;

    /// <summary>
    /// How large a quick picture can be to be done in this time, in ms: 1 for its full size, down to 0.6.
    /// Shown as large as before it is only a little softer. With fewer dots for every pixel, hair would get steps, and that is seen much more.
    /// </summary>
    public static float QuickSize(int width, int height, double most)
        => Volatile.Read(ref _quickTime) * width * height is > 0 and var time && Math.Sqrt(most / time) is < 0.95 and var size ? (float)Math.Max(size, 0.6) : 1f;

    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>The finished image: 4 bytes per pixel (red, green, blue, alpha).</summary>
    public ReadOnlySpan<byte> Pixels => MemoryMarshal.AsBytes((_fine > 1 ? _small : _pixels).AsSpan(0, Width * Height));

    /// <param name="meshes">Corners in pixels (Z is also in pixels, larger is nearer) and three indices per triangle.</param>
    /// <param name="colors">A color (0 to 255) for every corner, blended across the triangles. Without it, everything is flat grey.</param>
    /// <param name="parts">The model of every mesh or null, to paint its eyes and leave out what is see-through on its textures.</param>
    /// <param name="tints">A color (0 to 1) to mix into every mesh, or zero to leave it grey.</param>
    /// <param name="fine">Four dots for every pixel, so thin hair and the edges have no steps. Takes longer.</param>
    /// <param name="quick">Dots of the same triangle in one pixel share their color. For real colors, while the view is turned.</param>
    /// <param name="size">Makes the picture itself smaller than asked, to be quicker: see <see cref="QuickSize"/>. <see cref="Width"/> and <see cref="Height"/> say how large it got.</param>
    /// <param name="onlySeen">Nobody asks for <see cref="DepthAt"/> afterwards, and models keep their lists of triangles. That saves the graphics card work.</param>
    /// <param name="facets">Show every triangle flat and with its edges, and without what is see-through.</param>
    public void Render(int width, int height, IReadOnlyList<(Vector3[] Corners, int[] Indices)> meshes, Vector3[]? colors = null, IReadOnlyList<ViewerModelPart?>? parts = null, IReadOnlyList<Vector3>? tints = null, bool facets = false, bool fine = true, bool quick = false, float size = 1f, bool onlySeen = false)
    {
        _onCard = false;
        if (GpuRasterizer.Usable && DrawOnCard(width, height, meshes, colors, parts, tints, facets, onlySeen))
            return;

        (width, height) = (Math.Max(1, (int)MathF.Round(width * size)), Math.Max(1, (int)MathF.Round(height * size)));
        Width = width;
        Height = height;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        _fine = fine ? 2 : 1;
        _dots = _fine * size;
        (_wide, _high) = (width * _fine, height * _fine);
        (width, height) = (_wide, _high);
        if (_pixels.Length < width * height)
        {
            _pixels = new uint[width * height];
            _depths = new float[width * height];
        }

        // The numbers of the meshes and triangles have to fit.
        quick = quick && !facets && parts != null && meshes.Count < 255 && meshes.All(m => m.Indices.Length / 3 < 1 << 24);
        if (quick && _owners.Length < width * height)
            _owners = new uint[width * height];
        _quick = quick;

        if (_fine > 1 && _small.Length < Width * Height)
            _small = new uint[Width * Height];

        // Each strip of the image belongs to one worker, so they never touch the same pixel.
        // There are more strips than workers, as the character fills some strips more than others.
        var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, fine ? 14 : 8);
        var strips = Math.Clamp(Height / (fine ? 16 : 32), 1, workers * 5);
        FindRows(meshes, strips);
        _paints = parts?.Select(p => p?.Paints).ToArray() ?? [];
        // One strip at a time: in fixed blocks, a worker with the full strips of the body is still busy while the others are done.
        var inTurn = Partitioner.Create(Enumerable.Range(0, strips), EnumerablePartitionerOptions.NoBuffering);
        Parallel.ForEach(inTurn, new ParallelOptions { MaxDegreeOfParallelism = workers }, strip =>
        {
            var top = Height * strip / strips * _fine;
            var bottom = Height * (strip + 1) / strips * _fine;
            Array.Clear(_pixels, top * width, (bottom - top) * width);
            Array.Fill(_depths, float.NegativeInfinity, top * width, (bottom - top) * width);
            if (quick)
                Array.Clear(_owners, top * width, (bottom - top) * width);
            foreach (var bin in _bins)
            {
                var (from, to) = (bin.Starts[strip], bin.Starts[strip + 1]);
                if (from == to)
                    continue;

                var m = bin.Mesh;
                var (corners, indices) = meshes[m];
                var part = parts?[m];
                var eye = part?.Eyes;
                var tint = tints?[m] ?? default;
                var tones = part != null && part.Tones.Length == corners.Length ? part.Tones : null;
                var (thin, places) = (facets ? null : part?.SeeThrough, part?.Texture);
                // Strands of fur stand every way, also sideways to the view. Full light and shadow would turn short fur into dark speckles.
                var fur = part?.Kind is "Ear" or "Tail";
                var paints = !facets && part != null && _paints[m] is { } all && all.Length == corners.Length && part.Facing.Length == corners.Length ? all : null;
                var shades = !facets && part != null && part.Shades.Length == corners.Length ? part.Shades : null;
                for (var n = from; n < to; n++)
                {
                    var t = bin.Triangles[n] * 3;
                    var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
                    if (paints?[a] is { } paint && places![a].X + places[b].X + places[c].X is var spot && float.IsFinite(spot))
                    {
                        DrawPainted(corners[a], corners[b], corners[c], (places[a], places[b], places[c]), (part!.Facing[a], part.Facing[b], part.Facing[c]), paint, MarkOf(part, a, b, c, tint), top, bottom, quick ? (uint)(m + 1) << 24 | (uint)(t / 3) : 0);
                        continue;
                    }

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

            if (quick)
                ColorOwners(meshes, parts!, tints, top, bottom);
            if (_fine > 1)
                Shrink(top / _fine, bottom / _fine);
        });

        if (!fine)
            return;

        // One slow picture says little.
        var took = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (quick)
        {
            var last = Volatile.Read(ref _quickTime);
            took /= Width * Height;
            Volatile.Write(ref _quickTime, last == 0 ? took : last + (took - last) * 0.3);
            return;
        }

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

    /// <summary>Some triangles that follow each other in a mesh, sorted by the strips they are in.</summary>
    private sealed class Bin
    {
        public int Mesh;
        public int From;
        public int To;
        public (byte First, byte Last)[] Rows = [];

        /// <summary>Where every strip starts in <see cref="Triangles"/>, and one more for the end of the last.</summary>
        public int[] Starts = [];
        public int[] Triangles = [];
    }

    // In the order the triangles are drawn in, so a strip only has to look at its own ones.
    private readonly List<Bin> _bins = new();

    /// <summary>Sorts the triangles by the strip of the picture they are in, so every strip can be drawn at the same time as the others.</summary>
    private void FindRows(IReadOnlyList<(Vector3[] Corners, int[] Indices)> meshes, int strips)
    {
        const int block = 8192;
        var used = 0;
        for (var m = 0; m < meshes.Count; m++)
        {
            var count = meshes[m].Indices.Length / 3;
            for (var start = 0; start < count; start += block, used++)
            {
                if (_bins.Count == used)
                    _bins.Add(new Bin());
                (_bins[used].Mesh, _bins[used].From, _bins[used].To) = (m, start, Math.Min(count, start + block));
            }
        }

        _bins.RemoveRange(used, _bins.Count - used);
        var perPixel = strips / (float)_high;
        Parallel.ForEach(_bins, new ParallelOptions { MaxDegreeOfParallelism = 8 }, bin =>
        {
            var (corners, indices) = meshes[bin.Mesh];
            var count = bin.To - bin.From;
            if (bin.Rows.Length < count)
                bin.Rows = new (byte, byte)[count];
            if (bin.Starts.Length != strips + 1)
                bin.Starts = new int[strips + 1];
            var (rows, starts) = (bin.Rows, bin.Starts);
            Array.Clear(starts);
            for (var n = 0; n < count; n++)
            {
                var t = (bin.From + n) * 3;
                var (a, b, c) = (corners[indices[t]] * _dots, corners[indices[t + 1]] * _dots, corners[indices[t + 2]] * _dots);
                var (low, high) = (MathF.Min(a.Y, MathF.Min(b.Y, c.Y)), MathF.Max(a.Y, MathF.Max(b.Y, c.Y)));
                var (left, right) = (MathF.Min(a.X, MathF.Min(b.X, c.X)), MathF.Max(a.X, MathF.Max(b.X, c.X)));
                // Two pixels of room for rounding. Outside of the picture, broken, or so small that it lies between the middles of the pixels,
                // as most are on a whole body: in no strip at all.
                var (first, last) = rows[n] = high >= 0f && low <= _high && right >= 0f && left <= _wide
                    && MathF.Ceiling(low - 0.5f) <= MathF.Floor(high - 0.5f) && MathF.Ceiling(left - 0.5f) <= MathF.Floor(right - 0.5f)
                    ? ((byte)Math.Clamp((int)((low - 2f) * perPixel), 0, strips - 1), (byte)Math.Clamp((int)((high + 2f) * perPixel), 0, strips - 1))
                    : (byte.MaxValue, (byte)0);
                for (int strip = first; strip <= last; strip++)
                    starts[strip + 1]++;
            }

            for (var strip = 0; strip < strips; strip++)
                starts[strip + 1] += starts[strip];
            if (bin.Triangles.Length < starts[strips])
                bin.Triangles = new int[starts[strips] + block / 4];
            // Filling them moves every start to the end of its strip, which is the start of the next. So move them back afterwards.
            for (var n = 0; n < count; n++)
            {
                for (int strip = rows[n].First; strip <= rows[n].Last; strip++)
                    bin.Triangles[starts[strip]++] = bin.From + n;
            }

            for (var strip = strips; strip > 0; strip--)
                starts[strip] = starts[strip - 1];
            starts[0] = 0;
        });
    }

    /// <summary>The depth of the nearest surface at a pixel, or null if there is nothing there.</summary>
    public float? DepthAt(int x, int y)
        => _onCard ? CardDepthAt(x, y) : x >= 0 && y >= 0 && (int)(x * _dots) < _wide && (int)(y * _dots) < _high && _depths[(int)(y * _dots) * _wide + (int)(x * _dots)] is var depth && float.IsFinite(depth) ? depth / _dots : null;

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

    // How much there has to be of something see-through for each of the four dots of a pixel, so thin things look half there.
    private static readonly float[] LeastSeen = [0.2f, 0.6f, 0.8f, 0.4f];

    // Where the light comes from: from the viewer, and a little from above and the left.
    private static readonly Vector3 LightFrom = Vector3.Normalize(new Vector3(-0.35f, -0.55f, 1f));

    /// <summary>The light in the game is mostly a little pink. In pure white light skin looks yellow next to it.</summary>
    private static readonly Vector3 LightColor = new(1f, 0.96f, 1.05f);
    private static readonly Vector3 HalfWay = Vector3.Normalize(LightFrom + Vector3.UnitZ);

    /// <summary>
    /// One triangle with the real surface on it: color, small bumps, shine and glow. What is the same for all of its dots is worked out once.
    /// </summary>
    private readonly struct Surface
    {
        private readonly Vector3 _a, _b, _c, _facing, _alongB, _alongC, _sideways, _down, _tint;
        private readonly Vector2 _place, _placeB, _placeC;
        private readonly Paint _paint;
        private readonly float _inverse;
        private readonly int _size;

        /// <param name="larger">How many dots share one color, so the texture can be that much smaller.</param>
        public Surface(Vector3 a, Vector3 b, Vector3 c, (Vector2 A, Vector2 B, Vector2 C) place, (Vector3 A, Vector3 B, Vector3 C) facing, Paint paint, Vector3 tint, float larger)
        {
            (_a, _b, _c, _paint, _tint) = (a, b, c, paint, tint);
            var normal = Vector3.Cross(b - a, c - a);
            _inverse = 1f / normal.Z;
            (_place, _placeB, _placeC) = (place.A, place.B - place.A, place.C - place.A);
            _size = paint.SizeFor(place.A, place.B, place.C, MathF.Abs(normal.Z) / larger);

            // The back of cloth and hair gets light like the front.
            if (Vector3.Dot(facing.A + facing.B + facing.C, normal) * normal.Z < 0f)
                facing = (-facing.A, -facing.B, -facing.C);
            (_facing, _alongB, _alongC) = (facing.A, facing.B - facing.A, facing.C - facing.A);

            // Which way the texture runs over the picture, to know where its bumps face.
            (_sideways, _down) = (Vector3.Zero, Vector3.Zero);
            var turn = _placeB.X * _placeC.Y - _placeB.Y * _placeC.X;
            if (MathF.Abs(turn) > 1e-12f)
            {
                var sign = MathF.Sign(turn);
                var sideways = (_placeC.Y * (b - a) - _placeB.Y * (c - a)) * sign;
                var down = (_placeB.X * (c - a) - _placeC.X * (b - a)) * sign;
                _sideways = sideways.Length() is > 1e-9f and var across ? sideways / across : Vector3.Zero;
                _down = down.Length() is > 1e-9f and var far ? down / far : Vector3.Zero;
            }
        }

        /// <summary>What the texture has at a place in the triangle.</summary>
        public Vector4 SeenAt(float weightB, float weightC)
        {
            var spot = _place + _placeB * weightB + _placeC * weightC;
            return _paint.ColorAt(_size, spot.X, spot.Y);
        }

        /// <summary>The finished color at a place in the picture.</summary>
        public uint ColorAt(float x, float y)
        {
            var (dx, dy) = (x - _a.X, y - _a.Y);
            var weightB = (dx * (_c.Y - _a.Y) - dy * (_c.X - _a.X)) * _inverse;
            var weightC = (dy * (_b.X - _a.X) - dx * (_b.Y - _a.Y)) * _inverse;
            return ColorAt(weightB, weightC, SeenAt(weightB, weightC));
        }

        /// <summary>The finished color, from what the texture has there.</summary>
        public uint ColorAt(float weightB, float weightC, Vector4 seen)
        {
            var spot = _place + _placeB * weightB + _placeC * weightC;
            var detail = _paint.DetailAt(_size, spot.X, spot.Y);
            var face = _facing + _alongB * weightB + _alongC * weightC + _sideways * detail.Bump.X + _down * detail.Bump.Y;
            face = face.Length() is > 1e-6f and var length ? face / length : Vector3.UnitZ;

            // Soft light, so nothing gets black. Shine is a small bright spot on smooth things, and a wide faint one on others.
            var lit = 0.58f + 0.6f * MathF.Max(0f, (Vector3.Dot(face, LightFrom) + 0.4f) / 1.4f);
            var sharp = 4f + 120f * detail.Smooth * detail.Smooth;
            var shine = detail.Shine <= 0f ? 0f : MathF.Pow(MathF.Max(0f, Vector3.Dot(face, HalfWay)), sharp) * detail.Shine * (0.06f + 0.55f * detail.Smooth * detail.Smooth);
            var color = new Vector3(seen.X, seen.Y, seen.Z);
            var result = color * (lit * (1f - 0.35f * detail.Metal)) + Vector3.Lerp(Vector3.One, color * 1.6f, detail.Metal) * (shine * (1f + detail.Metal));
            // Never quite white, so white clothes keep their folds. Then a little darker, dark things the most, as the game does:
            // this is the color times its fourth root.
            result = result * LightColor / (Vector3.One + 0.16f * result);
            result = result * Vector3.SquareRoot(Vector3.SquareRoot(result)) + detail.Glow;
            // Up to 1 a tint darkens that color of the surface. What is over 1 is added on top, so a mark shows on black cloth too.
            return Pack((_tint == default ? result : result * Vector3.Min(_tint, Vector3.One) + Vector3.Max(_tint - Vector3.One, Vector3.Zero)) * 255f);
        }
    }

    /// <summary>The color to mix into a triangle with a real surface: that of its corners if those have one, or else that of the whole model.</summary>
    private static Vector3 MarkOf(ViewerModelPart part, int a, int b, int c, Vector3 tint)
        => part.Marks is { } marks && marks.Length == part.Facing.Length ? (marks[a] + marks[b] + marks[c]) / 3f : tint;

    /// <summary>Draws one triangle with the real surface on it.</summary>
    /// <param name="owner">Only remember that this triangle is there, by this number, and leave its color for <see cref="ColorOwners"/>. 0 to color it right away.</param>
    private void DrawPainted(Vector3 a, Vector3 b, Vector3 c, (Vector2 A, Vector2 B, Vector2 C) place, (Vector3 A, Vector3 B, Vector3 C) facing, Paint paint, Vector3 tint, int top, int bottom, uint owner)
    {
        (a, b, c) = (a * _dots, b * _dots, c * _dots);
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
        if (minX > maxX || minY > maxY)
            return;

        var inverse = 1f / normal.Z;
        var stepB = (c.Y - a.Y) * inverse;
        var stepC = -(b.Y - a.Y) * inverse;
        var stepDepth = stepB * (b.Z - a.Z) + stepC * (c.Z - a.Z);
        // Nothing has to be looked up of something solid that gets its color later.
        var solid = owner != 0 && paint.IsSolid;
        var surface = owner != 0 ? default : new Surface(a, b, c, place, facing, paint, tint, 1f);
        var size = owner == 0 || solid ? 0 : paint.SizeFor(place.A, place.B, place.C, MathF.Abs(normal.Z));
        var (alongB, alongC) = (place.B - place.A, place.C - place.A);

        const float edge = -1e-4f;
        for (var y = minY; y <= maxY; y++)
        {
            var dx = minX + 0.5f - a.X;
            var dy = y + 0.5f - a.Y;
            var weightB = (dx * (c.Y - a.Y) - dy * (c.X - a.X)) * inverse;
            var weightC = (dy * (b.X - a.X) - dx * (b.Y - a.Y)) * inverse;
            var depth = a.Z + weightB * (b.Z - a.Z) + weightC * (c.Z - a.Z);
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
            for (var x = minX + skip; x <= end; x++, at++, weightB += stepB, weightC += stepC, depth += stepDepth)
            {
                if (!(weightB >= edge && weightC >= edge && weightB + weightC <= 1f - edge && depth > _depths[at]))
                    continue;

                if (owner != 0)
                {
                    var spot = place.A + alongB * weightB + alongC * weightC;
                    if (solid || paint.AlphaAt(size, spot.X, spot.Y) >= (_fine > 1 ? LeastSeen[(y & 1) * 2 + (x & 1)] : 0.5f))
                        (_depths[at], _owners[at]) = (depth, owner);
                    continue;
                }

                var seen = surface.SeenAt(weightB, weightC);
                if (seen.W < (_fine > 1 ? LeastSeen[(y & 1) * 2 + (x & 1)] : 0.5f))
                    continue;

                _depths[at] = depth;
                _pixels[at] = surface.ColorAt(weightB, weightC, seen);
            }
        }
    }

    /// <summary>
    /// Colors what can be seen, after everything is drawn, so nothing is worked out for what lies behind something else.
    /// Dots of the same triangle in one pixel share their color. The edges stay as smooth, as those only need to know which triangle is where.
    /// </summary>
    private void ColorOwners(IReadOnlyList<(Vector3[] Corners, int[] Indices)> meshes, IReadOnlyList<ViewerModelPart?> parts, IReadOnlyList<Vector3>? tints, int top, int bottom)
    {
        var (known, surface) = (0u, default(Surface));
        for (var y = top; y < bottom; y += _fine)
        for (var x = 0; x < _wide; x += _fine)
        {
            for (var dot = 0; dot < _fine * _fine; dot++)
            {
                var at = (y + dot / _fine) * _wide + x + dot % _fine;
                var owner = _owners[at];
                if (owner == 0)
                    continue;

                // The middle of all its dots in this pixel, which is always inside the triangle.
                var (sumX, sumY, count) = (0, 0, 0);
                for (var other = dot; other < _fine * _fine; other++)
                {
                    if (_owners[(y + other / _fine) * _wide + x + other % _fine] == owner)
                        (sumX, sumY, count) = (sumX + other % _fine, sumY + other / _fine, count + 1);
                }

                if (owner != known)
                    (known, surface) = (owner, SurfaceOf(owner));
                var color = surface.ColorAt(x + 0.5f + sumX / (float)count, y + 0.5f + sumY / (float)count);
                for (var other = dot; other < _fine * _fine; other++)
                {
                    var here = (y + other / _fine) * _wide + x + other % _fine;
                    if (_owners[here] == owner)
                        (_pixels[here], _owners[here]) = (color, 0);
                }
            }
        }

        Surface SurfaceOf(uint owner)
        {
            var (mesh, start) = ((int)(owner >> 24) - 1, (int)(owner & 0xFFFFFF) * 3);
            var ((corners, indices), part) = (meshes[mesh], parts[mesh]!);
            var (a, b, c) = (indices[start], indices[start + 1], indices[start + 2]);
            return new Surface(corners[a] * _dots, corners[b] * _dots, corners[c] * _dots, (part.Texture[a], part.Texture[b], part.Texture[c]),
                (part.Facing[a], part.Facing[b], part.Facing[c]), _paints[mesh]![a]!, MarkOf(part, a, b, c, tints?[mesh] ?? default), _fine * _fine * 0.6f);
        }
    }

    /// <summary>Draws one triangle, only in the rows from top to bottom. A pixel only changes when this is closer than what is there.</summary>
    private void DrawTriangle(Vector3 a, Vector3 b, Vector3 c, int top, int bottom, bool colored = false, Vector3 colorA = default, Vector3 colorB = default, Vector3 colorC = default, bool eye = false, SeeThrough? thin = null, float dark = 1f, Vector3 light = default, Vector3 tint = default, Vector3 toneA = default, Vector3 toneB = default, Vector3 toneC = default, bool lines = false)
    {
        (a, b, c) = (a * _dots, b * _dots, c * _dots);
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
                    if (_quick)
                        _owners[at] = 0;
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
