using Dalamud.Interface.Utility;

namespace NeuroStitch.Features.Posing;

/// <summary>What dragging the gizmo does.</summary>
public enum PoseGizmoMode
{
    Position,
    Rotation,
    Scale
}

/// <summary>The gizmo of the sculpt view, in the top right corner. Looks and works like the one of the bone editor.</summary>
public sealed class PoseGizmo
{
    private const int None = -1;
    private const int Center = 3;
    private const int RingSteps = 48;
    private static readonly string[] ModeNames = ["Position", "Rotation", "Scale"];

    private readonly Vector3[] _world = new Vector3[3];
    private readonly Vector3[] _seen = new Vector3[3];
    private Vector2 _middle;
    private Vector2 _tangent;
    private float _radius;
    private float _rowHeight;
    private int _dragging = None;

    public PoseGizmoMode Mode { get; set; } = PoseGizmoMode.Rotation;

    public bool IsDragging
        => _dragging != None;

    /// <param name="bone">How the picked bone is turned.</param>
    public void Place(Vector2 min, Vector2 max, Quaternion bone, in Matrix4x4 view)
    {
        var scale = ImGuiHelpers.GlobalScale;
        _radius = 44f * scale;
        _middle = new Vector2(max.X - 62f * scale, min.Y + 62f * scale);
        _rowHeight = Im.Font.CalculateSize("Position"u8).Y + 6f * scale;
        for (var i = 0; i < 3; i++)
        {
            _world[i] = Vector3.Transform(i == 0 ? Vector3.UnitX : i == 1 ? Vector3.UnitY : Vector3.UnitZ, bone);
            _seen[i] = Vector3.TransformNormal(_world[i], view);
        }
    }

    /// <summary>Handles a press. Returns true if something on the gizmo took it, so the view should leave it alone.</summary>
    public bool Press(Vector2 mouse, bool usable)
    {
        if (!IsOver(mouse))
            return false;

        if (ModeAt(mouse) is var mode and >= 0)
        {
            Mode = (PoseGizmoMode)mode;
            return true;
        }

        if (usable)
            _dragging = HandleAt(mouse, out _tangent);
        return IsDragging;
    }

    public void Release()
        => _dragging = None;

    public bool IsOver(Vector2 mouse)
        => Vector2.Distance(mouse, _middle) <= _radius + 12f * ImGuiHelpers.GlobalScale || ModeAt(mouse) >= 0;

    /// <summary>The bone after dragging the mouse a bit further.</summary>
    /// <param name="zoom">Pixels per meter in the view.</param>
    public BonePose Drag(BonePose bone, Vector2 delta, float zoom)
    {
        var axis = _dragging;
        switch (Mode)
        {
            case PoseGizmoMode.Position:
            {
                var move = Vector3.Zero;
                for (var i = 0; i < 3; i++)
                {
                    if (axis == Center)
                        move += _world[i] * Vector3.Dot(new Vector3(delta.X, -delta.Y, 0f), _seen[i]);
                    else if (axis == i)
                        move += _world[i] * GizmoMath.AlongAxis(delta, new Vector2(_seen[i].X, -_seen[i].Y));
                }

                return bone with { Position = bone.Position + move / zoom };
            }
            case PoseGizmoMode.Rotation:
            {
                if (axis == Center)
                    return bone;

                var angle = GizmoMath.AlongAxis(delta, _tangent) / _radius;
                var own = axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
                return bone with { Rotation = Quaternion.Normalize(bone.Rotation * Quaternion.CreateFromAxisAngle(own, angle)) };
            }
            default:
            {
                var pixels = axis == Center ? delta.X - delta.Y : GizmoMath.AlongAxis(delta, new Vector2(_seen[axis].X, -_seen[axis].Y));
                var factor = MathF.Exp(pixels / (150f * ImGuiHelpers.GlobalScale));
                var size = bone.Scale;
                for (var i = 0; i < 3; i++)
                {
                    if (axis == Center || axis == i)
                        size[i] = Math.Clamp(size[i] * factor, 0.05f, 10f);
                }

                return bone with { Scale = size };
            }
        }
    }

    private Vector2 OnScreen(Vector3 direction)
        => _middle + new Vector2(direction.X, -direction.Y) * _radius;

    private Vector3 Ring(int axis, int step)
    {
        var (sin, cos) = MathF.SinCos(step * MathF.Tau / RingSteps);
        return _seen[(axis + 1) % 3] * cos + _seen[(axis + 2) % 3] * sin;
    }

    private (Vector2 Min, Vector2 Max) ModeBox(int index)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var half = _radius + 4f * scale;
        var top = _middle.Y + _radius + 14f * scale + index * (_rowHeight + 3f * scale);
        return (new Vector2(_middle.X - half, top), new Vector2(_middle.X + half, top + _rowHeight));
    }

    private int ModeAt(Vector2 mouse)
    {
        for (var i = 0; i < ModeNames.Length; i++)
        {
            var (low, high) = ModeBox(i);
            if (mouse.X >= low.X && mouse.X <= high.X && mouse.Y >= low.Y && mouse.Y <= high.Y)
                return i;
        }

        return -1;
    }

    /// <summary>Which handle of the gizmo is under the mouse, and along which line on the screen it is dragged.</summary>
    private int HandleAt(Vector2 mouse, out Vector2 tangent)
    {
        var scale = ImGuiHelpers.GlobalScale;
        tangent = Vector2.Zero;
        if (Mode != PoseGizmoMode.Rotation && Vector2.Distance(mouse, _middle) <= (Mode == PoseGizmoMode.Scale ? 13f : 9f) * scale)
            return Center;

        var best = None;
        var bestDistance = 9f * scale;
        for (var axis = 0; axis < 3; axis++)
        {
            if (Mode != PoseGizmoMode.Rotation)
            {
                var distance = GizmoMath.DistanceToLine(mouse, _middle, OnScreen(_seen[axis]));
                if (distance < bestDistance)
                    (best, bestDistance) = (axis, distance);
                continue;
            }

            for (var step = 0; step < RingSteps; step++)
            {
                var (from, to) = (Ring(axis, step), Ring(axis, step + 1));
                // Where rings cross, take the one in front.
                var distance = GizmoMath.DistanceToLine(mouse, OnScreen(from), OnScreen(to)) + (from.Z < -0.05f ? 5f * scale : 0f);
                if (distance >= bestDistance)
                    continue;

                (best, bestDistance) = (axis, distance);
                var along = (to - from) * (RingSteps / MathF.Tau);
                tangent = new Vector2(along.X, -along.Y);
            }
        }

        return best;
    }

    /// <summary>Draws the gizmo over the picture, with the handle under the mouse lit up.</summary>
    public void Draw(Vector2 mouse, bool hovered, bool usable)
    {
        var dl = Im.Window.DrawList;
        var scale = ImGuiHelpers.GlobalScale;
        var active = IsDragging ? _dragging : usable && hovered ? HandleAt(mouse, out _) : None;
        dl.Shape.CircleFilled(_middle, _radius + 12f * scale, new Rgba32(12, 10, 18, 170));

        // Furthest first, so the nearest handle ends up on top.
        Span<int> order = [0, 1, 2];
        order.Sort((a, b) => _seen[a].Z.CompareTo(_seen[b].Z));
        foreach (var axis in order)
        {
            var lit = active == axis;
            var width = (lit ? 4f : 2.5f) * scale;
            if (Mode == PoseGizmoMode.Rotation)
            {
                for (var step = 0; step < RingSteps; step++)
                {
                    var from = Ring(axis, step);
                    dl.Shape.Line(OnScreen(from), OnScreen(Ring(axis, step + 1)), Color(axis, lit, usable, from.Z < -0.05f), width);
                }

                continue;
            }

            var color = Color(axis, lit, usable, false);
            var tip = OnScreen(_seen[axis]);
            dl.Shape.Line(_middle, tip, color, width);
            if (Mode == PoseGizmoMode.Scale)
            {
                var half = new Vector2((lit ? 6f : 5f) * scale);
                dl.Shape.RectangleFilled(tip - half, tip + half, color);
                continue;
            }

            var length = Vector2.Distance(tip, _middle);
            if (length < 8f * scale)
            {
                // The arrow points straight at or away from the viewer.
                dl.Shape.CircleFilled(tip, 5f * scale, color);
                continue;
            }

            var forward = (tip - _middle) / length * ((lit ? 11f : 9f) * scale);
            var side = new Vector2(-forward.Y, forward.X) * 0.55f;
            dl.Shape.TriangleFilled(tip + forward * 0.5f, tip - forward * 0.5f + side, tip - forward * 0.5f - side, color);
        }

        if (Mode == PoseGizmoMode.Scale)
        {
            // Bigger than the ends of the lines, as this is the one most people want.
            var half = new Vector2((active == Center ? 11f : 9f) * scale);
            dl.Shape.RectangleFilled(_middle - half, _middle + half, Color(Center, active == Center, usable, false), 2f * scale);
            if (active == Center && !IsDragging)
                Im.Tooltip.Set("Drag this to scale all sides at once.\nThe colored ends scale only one side.");
        }
        else if (Mode != PoseGizmoMode.Rotation)
            dl.Shape.CircleFilled(_middle, (active == Center ? 7f : 5.5f) * scale, Color(Center, active == Center, usable, false));

        var pointed = hovered ? ModeAt(mouse) : -1;
        for (var i = 0; i < ModeNames.Length; i++)
        {
            var (low, high) = ModeBox(i);
            var on = (int)Mode == i;
            dl.Shape.RectangleFilled(low, high, on ? new Rgba32(92, 84, 168, 240) : pointed == i ? new Rgba32(62, 58, 84, 235) : new Rgba32(34, 31, 46, 225), 4f * scale);
            var size = Im.Font.CalculateSize($"{ModeNames[i]}");
            dl.Text(low + (high - low - size) * 0.5f, new Rgba32(235, 235, 245, (byte)(on ? 255 : 190)), $"{ModeNames[i]}");
        }
    }

    // The same colors as in the bone editor, where the red ring turns around Y and the green one around X.
    private Rgba32 Color(int axis, bool lit, bool usable, bool behind)
    {
        var color = (Mode == PoseGizmoMode.Rotation && axis < 2 ? 1 - axis : axis) switch
        {
            0 => new Vector3(230f, 85f, 85f),
            1 => new Vector3(100f, 205f, 100f),
            2 => new Vector3(95f, 145f, 255f),
            _ => new Vector3(215f, 215f, 225f)
        };
        if (!usable)
            color = new Vector3(105f);
        else if (lit)
            color = Vector3.Lerp(color, new Vector3(255f), 0.45f);
        return new Rgba32((byte)color.X, (byte)color.Y, (byte)color.Z, (byte)(behind ? 70 : usable ? 255 : 150));
    }
}
