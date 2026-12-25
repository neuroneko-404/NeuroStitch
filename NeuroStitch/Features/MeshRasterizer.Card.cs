using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace NeuroStitch.Features;

public sealed partial class MeshRasterizer
{
    private bool _onCard;
    private GpuRasterizer.Corner[] _cardCorners = [];
    private int[] _cardIndices = [];
    private float[] _cardDepths = [];
    private readonly List<GpuRasterizer.Run> _runs = [];

    /// <summary>Whether the graphics card drew the last picture.</summary>
    public bool OnCard
        => _onCard;

    private float? CardDepthAt(int x, int y)
        => x >= 0 && y >= 0 && x < Width && y < Height && _cardDepths[y * Width + x] is var depth && depth > -1e37f ? depth / _dots : null;

    /// <summary>
    /// Hands everything to the graphics card: the corners of all models, and which triangles are drawn in which way. Which way is
    /// chosen exactly as in <see cref="Render"/>, so change them together. The card always draws the fine picture, as that costs
    /// it little. False if it can not, and then the processor draws.
    /// </summary>
    private bool DrawOnCard(int width, int height, IReadOnlyList<(Vector3[] Corners, int[] Indices)> meshes, Vector3[]? colors,
        IReadOnlyList<ViewerModelPart?>? parts, IReadOnlyList<Vector3>? tints, bool facets)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        const int fine = 2;
        var (cornerCount, indexCount) = (0, 0);
        foreach (var (corners, indices) in meshes)
        {
            cornerCount += corners.Length;
            indexCount += indices.Length;
        }

        if (width < 1 || height < 1 || width > 4096 || height > 4096 || indexCount == 0)
            return false;

        if (_cardCorners.Length < cornerCount)
            _cardCorners = new GpuRasterizer.Corner[cornerCount + cornerCount / 8];
        if (_cardIndices.Length < indexCount)
            _cardIndices = new int[indexCount + indexCount / 8];
        _runs.Clear();
        _paints = new Paint?[]?[meshes.Count];
        var (baseCorner, used) = (0, 0);
        for (var m = 0; m < meshes.Count; m++)
        {
            var (corners, indices) = meshes[m];
            var part = parts?[m];
            var eye = part?.Eyes;
            var tint = tints?[m] ?? default;
            var tones = part != null && part.Tones.Length == corners.Length ? part.Tones : null;
            var (thin, places) = (facets ? null : part?.SeeThrough, part?.Texture);
            var fur = part?.Kind is "Ear" or "Tail";
            // What marks a selection: a color for each corner.
            var marks = part?.Marks is { } marked && marked.Length == corners.Length ? marked : null;
            var paints = !facets && part?.Paints is { } all && all.Length == corners.Length && part.Facing.Length == corners.Length ? all : null;
            var facing = paints != null ? part!.Facing : null;
            var shades = !facets && part != null && part.Shades.Length == corners.Length ? part.Shades : null;
            var texture = places != null && places.Length == corners.Length ? places : null;

            var first = baseCorner;
            Parallel.For(0, (corners.Length + 4095) / 4096, new ParallelOptions { MaxDegreeOfParallelism = Paint.Workers }, block =>
            {
                for (var v = block * 4096; v < Math.Min(corners.Length, (block + 1) * 4096); v++)
                {
                    _cardCorners[first + v] = new GpuRasterizer.Corner
                    {
                        Position = corners[v] * fine,
                        Place = eye != null && !float.IsNaN(eye[v].X) ? eye[v] : texture != null ? texture[v] : default,
                        Extra = facing != null ? facing[v] : colors != null && colors.Length >= corners.Length ? colors[v] : default,
                        Tone = tones != null ? tones[v] : default,
                        Light = shades != null ? shades[v] : 0f,
                        Mark = marks != null ? marks[v] : default,
                    };
                }
            });

            var run = default(GpuRasterizer.Run);
            for (var t = 0; t + 2 < indices.Length; t += 3)
            {
                var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
                var next = new GpuRasterizer.Run(GpuRasterizer.Kind.Grey, used, 0, first, null, null, tint, 1f, shades != null, false, facets, tones != null);
                if (paints?[a] is { } paint && float.IsFinite(places![a].X + places[b].X + places[c].X))
                    next = next with { Kind = GpuRasterizer.Kind.Painted, Paint = paint, Lines = false, Toned = false, Marked = marks != null };
                else if (eye != null && !float.IsNaN(eye[a].X + eye[b].X + eye[c].X))
                    next = next with { Kind = GpuRasterizer.Kind.Eye };
                else if (thin?[a] is { } shown && !float.IsNaN(places![a].X + places[b].X + places[c].X))
                    next = next with { Kind = GpuRasterizer.Kind.Thin, Thin = shown, Dark = part!.Group == "Face" ? 0.4f : 0.8f, Fur = fur, Lines = false };
                else if (tones != null)
                    next = next with { Kind = GpuRasterizer.Kind.Toned };
                else if (colors != null)
                    next = next with { Kind = GpuRasterizer.Kind.Colored, Round = false };

                if (run.Count > 0 && next.Kind == run.Kind && next.Paint == run.Paint && next.Thin == run.Thin)
                    run.Count += 3;
                else
                {
                    if (run.Count > 0)
                        _runs.Add(run);
                    run = next with { Count = 3 };
                }

                (_cardIndices[used], _cardIndices[used + 1], _cardIndices[used + 2]) = (a, b, c);
                used += 3;
            }

            if (run.Count > 0)
                _runs.Add(run);
            baseCorner += corners.Length;
        }

        var size = width * height;
        if (_small.Length < size)
            _small = new uint[size];
        if (_cardDepths.Length < size)
            _cardDepths = new float[size];
        if (!GpuRasterizer.Draw(width, height, fine, _cardCorners, cornerCount, _cardIndices, used, _runs, _small, _cardDepths))
            return false;

        (Width, Height, _fine, _dots, _wide, _high, _onCard) = (width, height, fine, fine, width * fine, height * fine, true);
        var took = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var before = Volatile.Read(ref _fineTime);
        Volatile.Write(ref _fineTime, before == 0 ? took : before + (took - before) * 0.3);
        Volatile.Write(ref _fineAt, Environment.TickCount64);
        return true;
    }
}
