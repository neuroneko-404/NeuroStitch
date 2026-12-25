using NeuroStitch.Features;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>Finds where the ground and the top of the head are of a body in a sculpt view, for the ruler and the circle and square.</summary>
public sealed class SculptGuide
{
    private IReadOnlyList<ViewerModelPart>? _of;
    private SolePoints _soles = new(Array.Empty<ViewerModelPart>());
    private float? _crown;
    private float _headDepth;
    private StillPose? _frameOf;
    private VitruvianFrame? _frame;

    private int _wornKey;

    /// <summary>The clothes that are shown on the body. It stands on their soles.</summary>
    public Func<IEnumerable<SculptPiece>> Worn { get; set; } = () => [];

    /// <summary>Looks for the ground and the top of the head again, but only if the body or what it wears changed.</summary>
    private void Read(SculptMesh mesh)
    {
        var worn = Worn().ToList();
        var hash = new HashCode();
        foreach (var piece in worn)
        {
            hash.Add(piece);
            hash.Add(piece.Revision);
        }

        var key = hash.ToHashCode();
        if (_of == mesh.Models && key == _wornKey)
            return;

        var parts = mesh.Models.Select(m => (m, m.Indices, m.Positions)).Concat(worn.Select(p => (p.Part, p.Shown, p.Places)));
        (_of, _wornKey, _soles, _frameOf) = (mesh.Models, key, new SolePoints(parts), null);
        _crown = null;
        foreach (var place in mesh.Models.Where(m => m.Group == "Face").SelectMany(m => m.Positions))
        {
            if (MathF.Abs(place.X) < 0.03f && place.Y > (_crown ?? 0f))
                (_crown, _headDepth) = (place.Y, place.Z);
        }
    }

    /// <summary>The circle and square, for a body in the pose of the Vitruvian Man.</summary>
    /// <param name="nodes">The skeleton the pose was made with.</param>
    /// <param name="edits">The bone edits that are on it.</param>
    public VitruvianFrame? Frame(SculptMesh mesh, StillPose? still, IReadOnlyList<BoneNode> nodes, IReadOnlyDictionary<string, ViewerBoneEdit> edits)
    {
        Read(mesh);
        if (still?.Pose != ViewerPose.Vitruvian)
            return null;
        if (_frameOf != still)
            (_frameOf, _frame) = (still, VitruvianFrame.Of(nodes, edits, _crown, true, _soles));
        return _frame;
    }

    /// <summary>Draws the ruler over the view.</summary>
    /// <param name="project">Where a point is on the screen.</param>
    /// <param name="scale">How many pixels a meter of the models is.</param>
    /// <param name="own">How large the game shows them.</param>
    public void DrawRuler(SculptMesh mesh, StillPose? still, Vector2 min, Vector2 max, Func<Vector3, Vector2> project, float scale, float own, float pitch, Vector2 mouse, bool atMouse)
    {
        Read(mesh);
        var ground = new Vector3(0f, _soles.Lowest(still?.Skins) ?? 0f, 0f);
        (float, float)? tall = null;
        if (_crown is { } crown)
        {
            var top = new Vector3(0f, crown, _headDepth);
            if (still != null && still.Skins.TryGetValue("j_kao", out var head))
                top = Vector3.Transform(top, head);
            tall = (project(ground with { Y = top.Y }).Y, (top.Y - ground.Y) * 100f * own);
        }

        BodyGuide.DrawRuler(min, max, project(ground), scale * 0.01f / own, pitch, tall, mouse, atMouse);
    }
}
