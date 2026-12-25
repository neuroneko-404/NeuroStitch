using System.Diagnostics;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using NeuroStitch.Features;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>
/// The picture of the body and clothes. It is drawn in the background, because the game waits for everything a window does itself.
/// The window copies what is to be drawn into a <see cref="Scene"/>, goes on with the last picture, and takes the new one once it is done.
/// </summary>
public sealed partial class ClothesView
{
    /// <summary>A finished picture, with the depth of every pixel to find what the mouse points at.</summary>
    private sealed class Canvas
    {
        public readonly MeshRasterizer Rasterizer = new();
        public IDalamudTextureWrap? Image;
        public Matrix4x4 View;

        /// <summary>How many pixels the picture has for each one on the screen. Fewer during a stroke, so the skin keeps up with the mouse.</summary>
        public float Detail = 1f;

        /// <summary>The pose or body shape the picture was drawn with, or null.</summary>
        public StillPose? Still;

        /// <summary>How much smaller it was made to be quick enough while the view turns in full color.</summary>
        public float Size = 1f;
    }

    /// <summary>A copy of places that change while brushes are used. Only copied again when they did.</summary>
    private sealed class Copied
    {
        public Vector3[] Places = [];
        public Vector3[] Normals = [];
        public Vector3[] Offsets = [];
        private (object? Of, int Version) _state;

        public Copied Take(SculptMesh mesh)
        {
            if (IsNew(mesh, mesh.Version, mesh.Base.Length))
            {
                if (Offsets.Length != Places.Length)
                    Offsets = new Vector3[Places.Length];
                mesh.CopyTo(Places, Normals, Offsets);
            }

            return this;
        }

        public Copied Take(SculptPiece piece)
        {
            if (IsNew(piece, piece.Revision, piece.Places.Length))
            {
                piece.Places.CopyTo(Places, 0);
                piece.Normals.CopyTo(Normals, 0);
            }

            return this;
        }

        private bool IsNew(object of, int version, int count)
        {
            if (_state == (of, version))
                return false;

            _state = (of, version);
            if (Places.Length != count)
                (Places, Normals) = (new Vector3[count], new Vector3[count]);
            return true;
        }
    }

    /// <summary>One piece of clothing in a <see cref="Scene"/>.</summary>
    private sealed record ScenePiece(SculptPiece Piece, Copied Places, int[] Indices, int[] Shown, bool Hidden, bool Shaping, bool Picked, bool[]? Lit)
    {
        /// <summary>The feet of shoes or hands of gloves, which are shown instead of the bare ones. Null for all others.</summary>
        public Copied? Skin { get; init; }
        public SculptPlace? Place { get; init; }
    }

    /// <summary>Everything a picture is made of. Nothing in here changes while it is drawn.</summary>
    private sealed record Scene(SculptMesh Mesh, Copied Body, int Width, int Height, float Detail, Matrix4x4 View, Vector3 ToViewer)
    {
        public required List<ScenePiece> Pieces { get; init; }

        /// <summary>What the brush is used on, and a copy of it.</summary>
        public required SculptMesh Target { get; init; }
        public Copied? TargetPlaces { get; init; }
        public Vector3? Brush { get; init; }
        public Vector3? BrushFacing { get; init; }
        public float Radius { get; init; }
        public bool Mirror { get; init; }
        public bool Protecting { get; init; }
        public SculptGroup Shown { get; init; }
        public SculptGroup OwnHidden { get; init; }
        public required HashSet<string?> Replaced { get; init; }
        public required HashSet<(SculptGroup, string)> HiddenBits { get; init; }
        public bool ShowChanges { get; init; }
        public bool AnyLit { get; init; }
        public SculptGroup LitBody { get; init; }
        public int LitBit { get; init; }
        public int Look { get; init; }

        /// <summary>With the real colors and textures, for every model that has them.</summary>
        public bool InColor { get; init; }
        public StillPose? Still { get; init; }
    }

    // The picture that is shown, and the one that is drawn next. The window only touches the first one, the background only the second.
    private Canvas _canvas = new();
    private Canvas _nextCanvas = new();
    private Task? _drawing;
    private int _askedKey;
    private long _askedAt;

    /// <summary>One picture for every frame up to this many a second. More are not seen, and only take power from the game.</summary>
    private const int MaxPictures = 100;

    // Used by the window, and only while nothing is being drawn.
    private Copied _bodyCopy = new();
    private readonly Dictionary<object, Copied> _copies = new();

    // Used in the background only.
    private Vector3[] _corners = [];
    private Vector3[] _colors = [];
    private float[] _glow = [];
    private float[] _glowMirror = [];
    private readonly List<(Vector3[], int[])> _drawn = new();

    // Lashes, eyes and fur are drawn with their textures. For each model which triangles those are, and all others.
    private readonly List<ViewerModelPart?> _looks = new();
    private (SculptMesh?, int) _splitFor;
    private (int[] Own, int[] Joined, int[] Whole)[] _split = [];
    private readonly ViewerSeams _seams = new();
    private Vector3[] _posedPlaces = [];
    private Vector3[] _posedNormals = [];

    /// <summary>Shows the picture that was drawn in the background, if it is done.</summary>
    private void TakePicture()
    {
        if (_drawing is not { IsCompleted: true } done)
            return;

        _drawing = null;
        // Throws what went wrong while drawing, so the view can tell it.
        done.GetAwaiter().GetResult();
        (_canvas, _nextCanvas) = (_nextCanvas, _canvas);
        _nextCanvas.Image?.Dispose();
        _nextCanvas.Image = null;
    }

    /// <summary>
    /// The window is closed: saves what is left and lets go of the body, the clothes and the pictures. Only the saves stay.
    /// Everything is loaded again when the window opens.
    /// </summary>
    /// <returns>False if it is still busy, so try again later.</returns>
    public bool Rest()
    {
        FinishStroke();
        SaveBrushSize(true);
        TakeStored(true);
        // What was loaded but not looked at is just loaded again.
        if (_loaded != null)
            (_loaded, _loading) = (null, false);
        if (_loadedItems is { } items && items.Run == _itemRun)
            (_loadedItems, _loadingItems) = (null, false);

        if (_loading || _loadingItems || _drawing is { IsCompleted: false })
            return false;

        DisposePictures();
        (_canvas, _nextCanvas, _drawing, _bodyCopy) = (new Canvas(), new Canvas(), null, new Copied());
        _copies.Clear();
        _drawn.Clear();
        _looks.Clear();
        (_corners, _colors, _glow, _glowMirror, _posedPlaces, _posedNormals) = ([], [], [], [], [], []);
        (_split, _splitFor) = ([], default);

        (_mesh, _still, _wrapBody, _shownFrom, _sources) = (null, null, null, null, null);
        _posedPieces.Clear();
        (_pieces, _pieceIndices, _pieceStart, _mods) = ([], [], -1, new Dictionary<string, ModModels>());
        (_piece, _ontoPiece, _shaping, _spot, _litBit) = (null, null, false, -1, -1);
        (_lit, _pointed) = (default, default);
        (_partMode, _moveSet) = (false, []);
        _moves.Clear();
        _undoneMoves.Clear();
        (_nextTry, _drawFailed) = (0, false);
        _watch.Reset();
        return true;
    }

    /// <summary>The turn and tilt of the view as a matrix. Z is the distance towards the viewer.</summary>
    internal static Matrix4x4 MeshViewMatrix(Vector3 center, float yaw, float pitch)
    {
        var (sinY, cosY) = MathF.SinCos(yaw);
        var (sinP, cosP) = MathF.SinCos(pitch);
        return Matrix4x4.CreateTranslation(-center) * new Matrix4x4(
            cosY, sinY * sinP, -sinY * cosP, 0f,
            0f, cosP, sinP, 0f,
            sinY, -cosY * sinP, cosY * cosP, 0f,
            0f, 0f, 0f, 1f);
    }

    /// <summary>Waits until the picture that is being drawn is done, before its memory is given back.</summary>
    private void DisposePictures()
    {
        try
        {
            _drawing?.Wait(3000);
        }
        catch (Exception)
        {
            // It does not matter any more.
        }

        _canvas.Image?.Dispose();
        _nextCanvas.Image?.Dispose();
        (_canvas.Image, _nextCanvas.Image) = (null, null);
    }

    /// <summary>Starts a new picture when something in it changed, unless one is still being drawn. The next frame asks again.</summary>
    private bool _askedFine;

    /// <summary>Asks for a new picture if anything in the view changed. While brushing it is a bit coarser, so it keeps up.</summary>
    private void AskPicture(SculptMesh mesh, int width, int height, Vector2 size, Vector3? brush, Vector3 toViewer, Vector3 brushFrom)
    {
        var detail = _painting ? StrokeDetail : 1f;
        (width, height) = (Math.Max(1, (int)MathF.Ceiling(width * detail)), Math.Max(1, (int)MathF.Ceiling(height * detail)));
        var target = Target ?? mesh;
        var hash = new HashCode();
        hash.Add(mesh);
        hash.Add(mesh.Version);
        hash.Add(_yaw);
        hash.Add(_pitch);
        hash.Add(_scale);
        hash.Add(_pan);
        hash.Add(_center);
        hash.Add(width);
        hash.Add(height);
        hash.Add(_shown);
        hash.Add(_showChanges);
        hash.Add(brush);
        hash.Add(Settings.BrushSize);
        hash.Add(Settings.Mirror);
        hash.Add(_tool);
        hash.Add(_itemsVersion);
        hash.Add(_piece);
        hash.Add(_shaping);
        hash.Add(_partMode);
        foreach (var one in _moveSet)
            hash.Add(one);
        hash.Add(_litObject);
        hash.Add(target.Version);
        hash.Add(target.Hardness);
        hash.Add(_lit);
        hash.Add(_litBit);
        hash.Add(_configuration.UISettings.PolygonLook);
        hash.Add(_real?.Version);
        hash.Add(InColor);
        var still = StillNow();
        hash.Add(still);
        foreach (var bit in _hiddenBits)
            hash.Add(bit);
        var key = hash.ToHashCode();
        if (_drawing != null || _canvas.Image != null && key == _askedKey && _askedFine || _askedAt != 0 && Stopwatch.GetElapsedTime(_askedAt).TotalSeconds < 1d / MaxPictures)
            return;

        var view = MeshViewMatrix(_center, _yaw, _pitch)
            * Matrix4x4.CreateScale(_scale, -_scale, _scale)
            * Matrix4x4.CreateTranslation(size.X * 0.5f + _pan.X, size.Y * 0.5f + _pan.Y, 0f)
            * Matrix4x4.CreateScale(detail);
        var scene = MakeScene(mesh, target, width, height, detail, view, brush, toViewer, brushFrom, still);
        var canvas = _nextCanvas;
        // A stroke has to keep up with the mouse. When nothing moved since the last picture, there is time for a fine one.
        // Real colors have a quicker way that looks nearly the same, and get a little softer if that is still too slow.
        var quick = scene.InColor && key != _askedKey;
        var fine = !_painting && (quick || key == _askedKey || MeshRasterizer.FineFits(18));
        _askedFine = fine && !quick || _painting;
        (_askedKey, _askedAt) = (key, Stopwatch.GetTimestamp());
        _drawing = Task.Run(() => Draw(scene, canvas, fine, quick));
    }

    /// <summary>Copies everything the picture needs. The drawing is in the background, while the brushes go on with the real one.</summary>
    private Scene MakeScene(SculptMesh mesh, SculptMesh target, int width, int height, float detail, Matrix4x4 view, Vector3? brush, Vector3 toViewer, Vector3 brushFrom, StillPose? still)
    {
        // Copies of clothes that are gone are not needed any more.
        var used = _pieces.Cast<object>().Concat(_pieces.Select(p => p.Shape)).ToHashSet();
        foreach (var gone in _copies.Keys.Where(k => !used.Contains(k)).ToList())
            _copies.Remove(gone);
        Copied CopyOf(object of)
            => _copies.TryGetValue(of, out var known) ? known : _copies[of] = new Copied();

        var worn = _pieces;
        if (worn.Count > 0 && _pieceStart != mesh.Base.Length)
        {
            _pieceStart = mesh.Base.Length;
            _pieceIndices = new List<int[]>();
            var first = _pieceStart;
            foreach (var piece in worn)
            {
                var offset = first;
                _pieceIndices.Add(piece.Shown.Select(i => i + offset).ToArray());
                first += piece.Places.Length;
            }
        }

        var pieces = new List<ScenePiece>();
        var givers = SkinGivers();
        for (var i = 0; i < worn.Count; i++)
        {
            var piece = worn[i];
            var replaces = givers.Contains(piece);
            pieces.Add(new ScenePiece(piece, CopyOf(piece).Take(piece), _pieceIndices[i], piece.Shown, piece.Item.Hidden.Contains(piece.Key), piece == _piece && _shaping, piece == _piece,
                piece == _lit.Piece ? _partMode && !_hiding && _lit.Part >= 0 ? piece.PlacesOf([(_lit.Part, _litObject)]) : piece.PlacesOf(_lit.Part) : _lit == default && _partMode && _moveSet.Length > 0 && piece == _piece ? piece.PlacesOf(_moveSet) : null)
            {
                Skin = replaces ? CopyOf(piece.Shape).Take(piece.Shape) : null,
                // Moved shoes and gloves take their feet and hands along. A chest or hips stay where the body is.
                Place = !replaces ? null : ReplacedBy(piece.Key) is "sho" or "glv" ? piece.Place : SculptPlace.At(piece.Middle),
            });
        }

        var skin = target == mesh;
        var body = _bodyCopy.Take(mesh);
        return new Scene(mesh, body, width, height, detail, view, toViewer)
        {
            Pieces = pieces,
            Target = target,
            TargetPlaces = brush == null ? null : skin ? body : CopyOf(target).Take(target),
            Brush = brush,
            BrushFacing = _tool == SculptTool.Grab || UsesGizmo ? null : skin ? brushFrom : Vector3.Normalize(_piece!.Place.Back(brushFrom)),
            Radius = Settings.BrushSize * 0.001f,
            Protecting = _tool == SculptTool.Protect,
            Mirror = Settings.Mirror,
            Shown = _shown,
            Replaced = givers.Select(p => ReplacedBy(p.Key)).ToHashSet(),
            // Hair, a tail or ears from a mod are shown instead of your own, so they are not there twice.
            OwnHidden = worn.Where(p => !p.Item.Hidden.Contains(p.Key)).Aggregate(SculptGroup.None, (all, p) => all | p.Replaces),
            HiddenBits = _hiddenBits.ToHashSet(),
            ShowChanges = _showChanges,
            AnyLit = _lit != default || _partMode && _moveSet.Length > 0,
            LitBody = _lit.Body,
            LitBit = _litBit,
            Look = _configuration.UISettings.PolygonLook,
            InColor = InColor && _real?.Version > 0,
            Still = still,
        };
    }

    /// <summary>In the background: may not touch anything of the window but what is only for this.</summary>
    private void Draw(Scene scene, Canvas canvas, bool fine, bool quick)
    {
        var (mesh, view, toViewer, look) = (scene.Mesh, scene.View, scene.ToViewer, scene.Look);
        var count = mesh.Base.Length;
        var total = count + scene.Pieces.Sum(p => p.Places.Places.Length + (p.Skin?.Places.Length ?? 0));
        if (_corners.Length != total)
            (_corners, _colors) = (new Vector3[total], new Vector3[total]);
        var target = scene.Target;
        if (_glow.Length != target.Base.Length)
            (_glow, _glowMirror) = (new float[target.Base.Length], new float[target.Base.Length]);
        var skin = target == mesh;
        var groups = skin ? scene.Shown : SculptGroup.All;

        Array.Clear(_glow);
        Array.Clear(_glowMirror);
        if (scene is { Brush: { } spot, TargetPlaces: { } there })
        {
            Vector3? facing = scene.BrushFacing is { } way ? SculptMesh.FacingAt(spot, way, there.Places, there.Normals) : null;
            target.Weigh(_glow, spot, scene.Radius, facing, groups, there.Places, there.Normals, scene.Protecting);
            if (scene.Mirror)
                target.Weigh(_glowMirror, spot with { X = -spot.X }, scene.Radius, facing is { } f ? f with { X = -f.X } : null, groups, there.Places, there.Normals, scene.Protecting);
        }

        var lit = scene.LitBit >= 0 && scene.LitBit < mesh.Pieces.Count ? mesh.Pieces[scene.LitBit].Indices.ToHashSet() : null;
        var (current, normals, offsets) = (scene.Body.Places, scene.Body.Normals, scene.Body.Offsets);
        if (scene.Still is { } still)
        {
            if (_posedPlaces.Length != count)
                (_posedPlaces, _posedNormals) = (new Vector3[count], new Vector3[count]);
            still.Move(mesh, current, normals, _posedPlaces, _posedNormals);
            (current, normals) = (_posedPlaces, _posedNormals);
        }

        Parallel.For(0, (count + 4095) / 4096, block =>
        {
            for (var v = block * 4096; v < Math.Min(count, (block + 1) * 4096); v++)
            {
                _corners[v] = Vector3.Transform(current[v], view);
                var color = new Vector3(0.95f, 0.95f, 1f);
                if (scene.ShowChanges)
                    color = Vector3.Lerp(color, new Vector3(0.45f, 0.75f, 1f), MathF.Min(0.75f, offsets[v].Length() * 60f));
                if (scene.AnyLit || lit != null)
                    color = (lit?.Contains(v) ?? (mesh.Groups[v] & scene.LitBody) != 0) ? LitColor : color * Dimmed;
                if (skin)
                    color = BrushColor(color, MathF.Max(_glow[v], _glowMirror[v]));
                _colors[v] = color * (60f + 165f * MathF.Abs(Vector3.Dot(normals[v], toViewer)));
            }
        });

        _drawn.Clear();
        _looks.Clear();
        var hiddenNow = scene.HiddenBits.Aggregate(scene.HiddenBits.Count, (sum, bit) => sum ^ bit.GetHashCode());
        if (_splitFor != (mesh, hiddenNow))
        {
            _split = mesh.Models.Select((m, i) => SculptMesh.GroupOf(m.Group) is var of && of == SculptGroup.Body ? ([], [], m.Indices)
                : WithWhole(m, mesh.Joined[i], t => t >= m.TriangleParts.Length || !scene.HiddenBits.Contains((of, m.PartNames[m.TriangleParts[t]].Name)))).ToArray();
            _splitFor = (mesh, hiddenNow);
        }

        for (var i = 0; i < mesh.Parts.Count; i++)
        {
            var (group, indices) = mesh.Parts[i];
            if (group == SculptGroup.Body && scene.Replaced.Contains(mesh.Models[i].Slot) || (group & scene.Shown) == 0 || (group & scene.OwnHidden) != 0)
                continue;

            if (IsColored(mesh.Models[i], scene))
            {
                var (body, spots) = (mesh.Models[i], mesh.Joined[i]);
                AddColored(scene, body, _split[i].Whole, v => _corners[spots[v]], v => scene.AnyLit || lit != null ? _colors[spots[v]] / (60f + 165f * MathF.Abs(Vector3.Dot(normals[spots[v]], toViewer))) / Plain
                        : skin ? BrushMark(MathF.Max(_glow[spots[v]], _glowMirror[spots[v]]), 0f, 0f) : Vector3.One,
                    v => scene.Still?.Move(body, v, body.Positions[v], body.Normals[v]).Normal ?? body.Normals[v]);
                continue;
            }

            if (group != SculptGroup.Body)
                indices = _split[i].Joined;
            if (_split[i].Own.Length > 0)
            {
                var (model, joined) = (mesh.Models[i], mesh.Joined[i]);
                if (model.Screen.Length != joined.Length)
                    (model.Screen, model.Tones) = (new Vector3[joined.Length], new Vector3[joined.Length]);
                for (var v = 0; v < joined.Length; v++)
                {
                    // The color without its light, as the light on fur comes from the cards themselves.
                    var place = joined[v];
                    model.Screen[v] = _corners[place];
                    model.Tones[v] = _colors[place] / (60f + 165f * MathF.Abs(Vector3.Dot(normals[place], toViewer)));
                }

                model.UpdateShades();
                _drawn.Add((model.Screen, PolygonLook.Simplify(_split[i].Own, v => model.Positions[v], look, group == SculptGroup.Face)));
                _looks.Add(model);
            }

            _drawn.Add((_corners, PolygonLook.Simplify(indices, v => mesh.Base[v], look, group == SculptGroup.Face)));
            _looks.Add(null);
        }

        DrawPieces(scene, count);
        while (_looks.Count < _drawn.Count)
            _looks.Add(null);
        if (scene.InColor)
            _seams.Join(_looks.OfType<ViewerModelPart>().Distinct().ToList());
        canvas.Size = quick ? MeshRasterizer.QuickSize(scene.Width, scene.Height, 40) : 1f;
        canvas.Rasterizer.Render(scene.Width, scene.Height, _drawn, _colors, _looks, facets: look > 0, fine: fine, quick: quick, size: canvas.Size);
        // The graphics card never makes the picture smaller, so it is not stretched back then.
        if (canvas.Rasterizer.OnCard)
            canvas.Size = 1f;
        canvas.Image = _textures.CreateFromRaw(RawImageSpecification.Rgba32(canvas.Rasterizer.Width, canvas.Rasterizer.Height), canvas.Rasterizer.Pixels, "SculptViewer");
        (canvas.View, canvas.Detail, canvas.Still) = (view, scene.Detail, scene.Still);
    }

    // What the Protect brush keeps as it is.
    private static readonly Vector3 SafeColor = new(0.20f, 0.42f, 0.36f);

    // The body without colors.
    private static readonly Vector3 Plain = new(0.95f, 0.95f, 1f);

    // Made when it is first needed.
    private BodyColors? _real;

    /// <summary>Whether the view is in full color now.</summary>
    private bool InColor
        => _configuration.ColorNow;

    /// <summary>
    /// The tint on a corner of a colored model that says what the brush does there, and what the Protect brush keeps. A part of a tint over 1
    /// is added to the surface, and under 1 darkens it, so the color of the brush shows on black cloth as well as on white.
    /// </summary>
    private static Vector3 BrushMark(float strength, float safe, float moved)
    {
        var mark = Vector3.One;
        if (moved > 0f)
            mark = Over(mark, ChangedColor, ChangedAmount(moved));
        if (safe > 0f)
            mark = Over(mark, SafeMark, 0.85f * safe);
        return strength <= 0f ? mark : Over(mark, StrengthColor(strength), MathF.Min(0.85f, strength * 6f));
    }

    private static readonly Vector3 SafeMark = new(0.20f, 0.75f, 0.60f);

    // The blue of what was changed, as in NeuroSculpt.
    private static readonly Vector3 ChangedColor = new(0.45f, 0.75f, 1f);

    /// <summary>How strong that blue is for a spot moved this far. A few millimeters already show, also on black cloth.</summary>
    private static float ChangedAmount(float moved)
        => MathF.Min(0.65f, moved * 150f);

    /// <summary>Lays a color over a tint: what is strong in it is added, what is weak in it is taken away.</summary>
    private static Vector3 Over(Vector3 mark, Vector3 color, float amount)
    {
        static float One(float mark, float color, float amount)
            => color > 0.5f ? mark + amount * color * 0.8f : mark * (1f - amount * (1f - color));

        return new Vector3(One(mark.X, color.X, amount), One(mark.Y, color.Y, amount), One(mark.Z, color.Z, amount));
    }

    /// <summary>Asks for the real colors of the body and all clothes that are open.</summary>
    private void UpdateColors(SculptMesh mesh)
    {
        if (_real == null && !InColor)
            return;

        _real ??= _live.NewColors();
        _real.Update(() => mesh.Models.Select(m => new BodyColors.Piece(m)).Concat(_pieces.SelectMany(p => p.Shape.Models.Prepend(p.Part).Distinct().Select(m =>
            new BodyColors.Piece(m, p.Source.GamePath, p.Files, BodyColors.VersionOf(p.Source.GamePath, p.Changes))))), _live.OwnAddress, InColor, _configuration.UISettings.LookInFullDetail);
    }

    private static bool IsColored(ViewerModelPart part, Scene scene)
        => scene.InColor && scene.Look == 0 && part.Paints?.Length == part.Positions.Length && part.Normals.Length == part.Positions.Length;

    /// <summary>What <see cref="SeeThrough.Split"/> gives, and all triangles together for when the model is drawn in color.</summary>
    private static (int[], int[], int[]) WithWhole(ViewerModelPart model, int[] joined, Func<int, bool> shown)
    {
        var (own, rest) = SeeThrough.Split(model, joined, shown);
        return (own, rest, Enumerable.Range(0, model.Indices.Length / 3).Where(shown).SelectMany(t => new[] { model.Indices[t * 3], model.Indices[t * 3 + 1], model.Indices[t * 3 + 2] }).ToArray());
    }

    /// <summary>Adds a model with its real surface to the picture.</summary>
    /// <param name="place">Where a corner is in the picture.</param>
    /// <param name="mark">The color to mix in, for what is pointed at. White for none.</param>
    /// <param name="way">Which way the surface faces there.</param>
    private void AddColored(Scene scene, ViewerModelPart model, int[] indices, Func<int, Vector3> place, Func<int, Vector3> mark, Func<int, Vector3> way)
    {
        var count = model.Positions.Length;
        if (model.Screen.Length != count)
            model.Screen = new Vector3[count];
        if (model.Facing.Length != count)
            model.Facing = new Vector3[count];
        if (model.Tones.Length != count)
            model.Tones = new Vector3[count];
        if (model.Marks?.Length != count)
            model.Marks = new Vector3[count];
        var marks = model.Marks!;
        // The first one alone, as a pose works out the bones of a model only once.
        Set(0, Math.Min(1, count));
        Parallel.For(0, (count + 4095) / 4096, block => Set(block * 4096, Math.Min(count, (block + 1) * 4096)));
        // For what has no colors, such as when a file of the mod is missing.
        if (model.Paints is not { } paints || Array.IndexOf(paints, null) >= 0)
            model.UpdateShades();
        while (_looks.Count < _drawn.Count)
            _looks.Add(null);
        _drawn.Add((model.Screen, indices));
        _looks.Add(model);

        void Set(int from, int to)
        {
            for (var v = from; v < to; v++)
            {
                model.Screen[v] = place(v);
                marks[v] = mark(v);
                model.Tones[v] = Plain * marks[v];
                var facing = Vector3.TransformNormal(way(v), scene.View);
                model.Facing[v] = facing.Length() is > 1e-9f and var length && float.IsFinite(length) ? facing / length : Vector3.UnitZ;
            }
        }
    }

    /// <summary>Draws the clothes. Runs in the background and only uses the scene.</summary>
    private void DrawPieces(Scene scene, int start)
    {
        var (view, toViewer, look) = (scene.View, scene.ToViewer, scene.Look);
        var at = start;
        foreach (var (piece, copy, indices, shown, hidden, shaping, picked, lit) in scene.Pieces)
        {
            var (from, count) = (at, copy.Places.Length);
            at += count;
            if (hidden)
                continue;

            var color = picked && !shaping ? new Vector3(0.96f, 0.72f, 0.85f) : new Vector3(0.95f, 0.82f, 0.6f);
            var safe = piece.Shape.Safe;
            // In a still pose, the piece moves with the bones it was made for.
            var (places, ways) = (copy.Places, copy.Normals);
            if (scene.Still is { } still && piece.Part.Positions.Length == count)
            {
                var (posed, turned) = (new Vector3[count], new Vector3[count]);
                for (var v = 0; v < posed.Length; v++)
                    (posed[v], turned[v]) = still.Move(piece.Part, v, copy.Places[v], copy.Normals[v]);
                (places, ways) = (posed, turned);
            }

            if (IsColored(piece.Part, scene))
            {
                var model = piece.Part;
                // As the maker smoothed it, unless you shaped or moved it.
                var ownWay = !piece.Shape.IsChanged && piece.Place == SculptPlace.At(piece.Middle);
                var changed = shaping && scene.ShowChanges ? piece.Shape : null;
                AddColored(scene, model, shown, v => Vector3.Transform(places[v], view),
                    v => scene.AnyLit ? lit?[v] == true ? LitColor : new Vector3(Dimmed)
                        : shaping ? BrushMark(MathF.Max(_glow[piece.Spots[v]], _glowMirror[piece.Spots[v]]), safe[piece.Spots[v]], changed?.Offsets[piece.Spots[v]].Length() ?? 0f) : Vector3.One,
                    v => !ownWay ? ways[v] : scene.Still?.Move(model, v, model.Positions[v], model.Normals[v]).Normal ?? model.Normals[v]);
                continue;
            }

            // On the piece's own corners, so its see-through parts can be left out. Not while it is brushed, as only the other way shows the brush.
            var part = piece.Part.SeeThrough != null && !shaping ? piece.Part : null;
            if (part != null && part.Screen.Length != count)
                part.Screen = new Vector3[count];
            if (part != null && part.Tones.Length != count)
                part.Tones = new Vector3[count];
            Parallel.For(0, (count + 4095) / 4096, block =>
            {
                for (var v = block * 4096; v < Math.Min(count, (block + 1) * 4096); v++)
                {
                    _corners[from + v] = Vector3.Transform(places[v], view);
                    var plain = shaping && scene.ShowChanges
                        ? Vector3.Lerp(color, ChangedColor, ChangedAmount(piece.Shape.Offsets[piece.Spots[v]].Length()))
                        : color;
                    plain = shaping ? Vector3.Lerp(plain, SafeColor, 0.85f * safe[piece.Spots[v]]) : plain;
                    var own = shaping ? BrushColor(plain, MathF.Max(_glow[piece.Spots[v]], _glowMirror[piece.Spots[v]])) : color;
                    if (scene.AnyLit)
                        own = lit?[v] == true ? LitColor : own * Dimmed;
                    _colors[from + v] = own * (60f + 165f * MathF.Abs(Vector3.Dot(ways[v], toViewer)));
                    if (part != null)
                        (part.Screen[v], part.Tones[v]) = (_corners[from + v], own);
                }
            });
            if (part != null)
            {
                part.UpdateShades();
                while (_looks.Count < _drawn.Count)
                    _looks.Add(null);
                _drawn.Add((part.Screen, PolygonLook.Simplify(shown, v => copy.Places[v], look, false)));
                _looks.Add(part);
                continue;
            }

            _drawn.Add((_corners, PolygonLook.Simplify(indices, v => copy.Places[v - from], look, false)));
        }

        // Shoes bring feet of their own, such as bent ones for high heels, and gloves bring hands.
        foreach (var worn in scene.Pieces)
        {
            if (worn is not { Skin: { } bare, Place: { } place })
                continue;

            var (from, shape) = (at, worn.Piece.Shape);
            at += bare.Places.Length;
            // No skin of its own, or the body is switched off under Show / hide.
            if (shape.Parts.Count < 2 || (scene.Shown & SculptGroup.Body) == 0)
                continue;

            var shade = scene.AnyLit || scene.LitBit >= 0 ? Dimmed : 1f;
            var (placed, normals) = (bare.Places.Select(place.Apply).ToArray(), bare.Normals);
            if (scene.Still is { } still)
            {
                // The feet of shoes and hands of gloves move along with the legs and arms.
                var turned = new Vector3[placed.Length];
                still.Move(shape, placed, normals, placed, turned);
                normals = turned;
            }

            if (shape.Models.Count > 1 && IsColored(shape.Models[1], scene))
            {
                var (model, spots) = (shape.Models[1], shape.Joined[1]);
                AddColored(scene, model, model.Indices, v => Vector3.Transform(placed[spots[v]], view), _ => new Vector3(shade), v => normals[spots[v]]);
                continue;
            }

            for (var v = 0; v < placed.Length; v++)
            {
                _corners[from + v] = Vector3.Transform(placed[v], view);
                _colors[from + v] = new Vector3(0.95f, 0.95f, 1f) * shade * (60f + 165f * MathF.Abs(Vector3.Dot(normals[v], toViewer)));
            }

            _drawn.Add((_corners, PolygonLook.Simplify(shape.Parts[1].Indices, v => shape.Base[v], look, false).Select(s => s + from).ToArray()));
        }
    }
}
