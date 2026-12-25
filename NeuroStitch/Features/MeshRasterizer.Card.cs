using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace NeuroStitch.Features;

public sealed unsafe partial class MeshRasterizer
{
    private bool _onCard;
    private float[] _cardDepths = [];

    /// <summary>Sorted triangles and what they were sorted from. As long as that is the same, they do not have to be sorted again.</summary>
    private sealed record Order(List<Sorted> From, GpuRasterizer.Plan Plan);

    private Order? _order;
    private readonly List<Sorted> _sortedNow = [];

    // For pictures of models whose triangles can change at any time.
    private readonly GpuRasterizer.Plan _loose = new();

    // The last one anybody made. A view has two pictures to draw into, sometimes with a faint one behind, all of the same models.
    private static readonly WeakReference<Order?> LastOrder = new(null);

    /// <summary>Everything of a mesh that decides which triangles are drawn in which way.</summary>
    private readonly record struct Sorted(int Corners, int[] Indices, ViewerModelPart? Part, Paint?[]? Paints, SeeThrough?[]? Thin, Vector2[]? Places, Vector2[]? Eyes,
        Vector3 Tint, bool HasShades, bool HasTones, bool HasMarks, bool HasColors, bool Facets);

    /// <summary>Whether the graphics card drew the last picture.</summary>
    public bool OnCard
        => _onCard;

    private float? CardDepthAt(int x, int y)
        => x >= 0 && y >= 0 && x < Width && y < Height && y * Width + x < _cardDepths.Length && _cardDepths[y * Width + x] is var depth && depth > -1e37f ? depth / _dots : null;

    /// <summary>
    /// Hands everything to the graphics card: the corners of all models, and which triangles are drawn in which way. Which way is
    /// chosen exactly as in <see cref="Render"/>, so change them together. The card always draws the fine picture, as that costs
    /// it little. False if it can not, and then the processor draws.
    /// </summary>
    private bool DrawOnCard(int width, int height, IReadOnlyList<(Vector3[] Corners, int[] Indices)> meshes, Vector3[]? colors,
        IReadOnlyList<ViewerModelPart?>? parts, IReadOnlyList<Vector3>? tints, bool facets, bool onlySeen)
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

        _sortedNow.Clear();
        _paints = new Paint?[]?[meshes.Count];
        var baseCorner = 0;
        var writers = new List<Action<nint>>(meshes.Count);
        for (var m = 0; m < meshes.Count; m++)
        {
            var (corners, indices) = meshes[m];
            var part = parts?[m];
            var eye = part?.Eyes;
            var tint = tints?[m] ?? default;
            var tones = part != null && part.Tones.Length == corners.Length ? part.Tones : null;
            var (thin, places) = (facets ? null : part?.SeeThrough, part?.Texture);
            // What marks a selection: a color for each corner.
            var marks = part?.Marks is { } marked && marked.Length == corners.Length ? marked : null;
            var paints = !facets && part?.Paints is { } all && all.Length == corners.Length && part.Facing.Length == corners.Length ? all : null;
            var facing = paints != null ? part!.Facing : null;
            var shades = !facets && part != null && part.Shades.Length == corners.Length ? part.Shades : null;
            var texture = places != null && places.Length == corners.Length ? places : null;

            var first = baseCorner;
            writers.Add(place => Parallel.For(0, (corners.Length + 4095) / 4096, new ParallelOptions { MaxDegreeOfParallelism = Paint.Workers }, block =>
            {
                var to = (GpuRasterizer.Corner*)place + first;
                for (var v = block * 4096; v < Math.Min(corners.Length, (block + 1) * 4096); v++)
                {
                    to[v] = new GpuRasterizer.Corner
                    {
                        Position = corners[v] * fine,
                        Place = eye != null && !float.IsNaN(eye[v].X) ? eye[v] : texture != null ? texture[v] : default,
                        Extra = facing != null ? facing[v] : colors != null && colors.Length >= corners.Length ? colors[v] : default,
                        Tone = tones != null ? tones[v] : default,
                        Light = shades != null ? shades[v] : 0f,
                        Mark = marks != null ? marks[v] : default,
                    };
                }
            }));

            _sortedNow.Add(new Sorted(corners.Length, indices, part, paints, thin, places, eye, tint, shades != null, tones != null, marks != null, colors != null, facets));
            baseCorner += corners.Length;
        }

        var plan = PlanFor(onlySeen, indexCount);
        var size = width * height;
        if (_small.Length < size)
            _small = new uint[size];
        if (!onlySeen && _cardDepths.Length < size)
            _cardDepths = new float[size];
        if (!GpuRasterizer.Draw(width, height, fine, cornerCount, place => writers.ForEach(w => w(place)), plan, _small, onlySeen ? null : _cardDepths))
            return false;

        (Width, Height, _fine, _dots, _wide, _high, _onCard) = (width, height, fine, fine, width * fine, height * fine, true);
        var took = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var before = Volatile.Read(ref _fineTime);
        Volatile.Write(ref _fineTime, before == 0 ? took : before + (took - before) * 0.3);
        Volatile.Write(ref _fineAt, Environment.TickCount64);
        return true;
    }

    /// <summary>The triangles of the meshes in the order to draw them. The last ones are taken again if nothing changed.</summary>
    private GpuRasterizer.Plan PlanFor(bool onlySeen, int indexCount)
    {
        if (onlySeen)
        {
            if (_order != null && _sortedNow.SequenceEqual(_order.From))
                return _order.Plan;

            if (LastOrder.TryGetTarget(out var last) && _sortedNow.SequenceEqual(last.From))
                return (_order = last).Plan;
        }

        // Others may be drawing with the last one, so that is never written to again.
        var plan = onlySeen ? new GpuRasterizer.Plan() : _loose;
        plan.Version++;
        plan.Runs.Clear();
        if (plan.Indices.Length < indexCount)
            plan.Indices = new int[onlySeen ? indexCount : indexCount + indexCount / 8];
        var (first, used) = (0, 0);
        foreach (var mesh in _sortedNow)
        {
            Sort(mesh, plan, first, ref used);
            first += mesh.Corners;
        }

        plan.Count = used;
        if (onlySeen)
            LastOrder.SetTarget(_order = new Order([.. _sortedNow], plan));
        return plan;
    }

    /// <summary>Sorts the triangles of a mesh into runs that are drawn the same way.</summary>
    /// <param name="first">Where the corners of this mesh start.</param>
    /// <param name="used">How many corners of triangles are written already.</param>
    private static void Sort(Sorted mesh, GpuRasterizer.Plan plan, int first, ref int used)
    {
        var (indices, tint, paints, thin, places, eye) = (mesh.Indices, mesh.Tint, mesh.Paints, mesh.Thin, mesh.Places, mesh.Eyes);
        var fur = mesh.Part?.Kind is "Ear" or "Tail";
        var (order, runs) = (plan.Indices, plan.Runs);
        var run = default(GpuRasterizer.Run);
        for (var t = 0; t + 2 < indices.Length; t += 3)
        {
            var (a, b, c) = (indices[t], indices[t + 1], indices[t + 2]);
            var next = new GpuRasterizer.Run(GpuRasterizer.Kind.Grey, used, 0, first, null, null, tint, 1f, mesh.HasShades, false, mesh.Facets, mesh.HasTones);
            if (paints?[a] is { } paint && float.IsFinite(places![a].X + places[b].X + places[c].X))
                next = next with { Kind = GpuRasterizer.Kind.Painted, Paint = paint, Lines = false, Toned = false, Marked = mesh.HasMarks };
            else if (eye != null && !float.IsNaN(eye[a].X + eye[b].X + eye[c].X))
                next = next with { Kind = GpuRasterizer.Kind.Eye };
            else if (thin?[a] is { } shown && !float.IsNaN(places![a].X + places[b].X + places[c].X))
                next = next with { Kind = GpuRasterizer.Kind.Thin, Thin = shown, Dark = mesh.Part!.Group == "Face" ? 0.4f : 0.8f, Fur = fur, Lines = false };
            else if (mesh.HasTones)
                next = next with { Kind = GpuRasterizer.Kind.Toned };
            else if (mesh.HasColors)
                next = next with { Kind = GpuRasterizer.Kind.Colored, Round = false };

            if (run.Count > 0 && next.Kind == run.Kind && next.Paint == run.Paint && next.Thin == run.Thin)
                run.Count += 3;
            else
            {
                if (run.Count > 0)
                    runs.Add(run);
                run = next with { Count = 3 };
            }

            (order[used], order[used + 1], order[used + 2]) = (a, b, c);
            used += 3;
        }

        if (run.Count > 0)
            runs.Add(run);
    }
}
