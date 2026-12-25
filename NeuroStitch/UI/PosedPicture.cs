using System.Diagnostics;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using NeuroStitch.Features;

namespace NeuroStitch.UI;

/// <summary>
/// A picture of a character in a pose, for Idles & dances. It is drawn in the background, because the game waits
/// for everything a window does itself. The window shows the last picture until the next one is done.
/// </summary>
/// <typeparam name="TMarks">What belongs to a picture, such as where its dots are. They have to be drawn with the picture they were made for, or they slide over it.</typeparam>
public sealed class PosedPicture<TMarks>(string name) : IDisposable where TMarks : class
{
    /// <summary>Everything a picture is made of. Nothing in here may change afterwards.</summary>
    /// <param name="Skins">How far each bone moved the skin on it.</param>
    /// <param name="View">Turns places on the character into pixels.</param>
    /// <param name="Behind">The same in another pose, to see faintly behind the character. Null for nothing.</param>
    public sealed record Scene(List<ViewerModelPart> Parts, Dictionary<string, Matrix4x4> Skins, Matrix4x4 View, int Width, int Height, ViewerPartsMenu.Choice Choice, int Look, TMarks Marks, Dictionary<string, Matrix4x4>? Behind = null);

    private sealed class Canvas
    {
        public readonly MeshRasterizer Rasterizer = new();
        public IDalamudTextureWrap? Image;

        // Only made when it is asked for.
        public MeshRasterizer? BehindRasterizer;
        public IDalamudTextureWrap? Behind;
        public TMarks? Marks;

        // How large it is shown. The picture itself can be smaller.
        public Vector2 Size;
    }

    /// <summary>One picture for every frame up to this many a second. More are not seen, and only take power from the game.</summary>
    private const int MaxPictures = 100;

    // The window only touches the first one, the background only the second.
    private Canvas _shown = new();
    private Canvas _next = new();
    private Task? _drawing;
    private bool _forget;
    private int _askedKey;
    private bool _askedFine;
    private Matrix4x4 _askedView;
    private long _askedAt;
    private long _usedAt;
    private int _usedFrame = -10;

    // Used in the background only.
    private readonly List<(Vector3[], int[])> _drawn = new();
    private readonly List<ViewerModelPart> _looks = new();
    private readonly List<Vector3> _tints = new();
    private readonly ViewerSeams _seams = new();

    /// <summary>What belongs to the picture that is shown now. Null while there is none.</summary>
    public TMarks? Marks
        => _shown.Image == null ? null : _shown.Marks;

    /// <summary>Takes over the new picture if it is done, and starts the next one if something changed. Call it on every frame. Throws what went wrong while drawing.</summary>
    /// <param name="key">Changes with everything in the scene.</param>
    /// <param name="scene">Only called when a new picture is started.</param>
    public void Update(ITextureProvider textures, int key, Func<Scene> scene)
    {
        // Not looked at for a while: the old picture would flash up for a moment.
        // One slow frame of the game takes long too, but then no frame was skipped.
        var (now, frame) = (Environment.TickCount64, Im.State.FrameCount);
        if (now - _usedAt > 500 && frame - _usedFrame > 1)
            Forget();
        (_usedAt, _usedFrame) = (now, frame);

        if (_drawing is { IsCompleted: true } done)
        {
            _drawing = null;
            done.GetAwaiter().GetResult();
            (_shown, _next) = (_next, _shown);
            Clear(_next);
            if (_forget)
                Clear(_shown);
            _forget = false;
            // The graphics card always draws the nice picture, so it is not drawn a second time.
            _askedFine |= _shown.Rasterizer.OnCard;
        }

        if (_drawing != null || _shown.Image != null && key == _askedKey && _askedFine || _askedAt != 0 && Stopwatch.GetElapsedTime(_askedAt).TotalSeconds < 1d / MaxPictures)
            return;

        var (wanted, canvas) = (scene(), _next);
        // Turning the view has to feel quick. When only the character moves, or nothing at all, there is more time.
        // Real colors have a quicker way that looks nearly the same, and get a little softer if that is still too slow. So those are never rough.
        var quick = key != _askedKey && wanted.Look == 0 && wanted.Parts.Any(p => p.Paints != null);
        var fine = quick || key == _askedKey || MeshRasterizer.FineFits(wanted.View == _askedView ? 60 : 18);
        _askedFine = fine && !quick;
        _askedView = wanted.View;
        (_askedKey, _askedAt) = (key, Stopwatch.GetTimestamp());
        _drawing = Task.Run(() => Draw(textures, wanted, canvas, fine, quick));
    }

    public void Show(Vector2 min)
    {
        if (_shown.Behind is { } behind)
            Im.Window.DrawList.Image(behind.Id, min, min + _shown.Size, Vector2.Zero, Vector2.One, new Rgba32(255, 255, 255, 80));
        if (_shown.Image is { } image)
            Im.Window.DrawList.Image(image.Id, min, min + _shown.Size);
    }

    /// <summary>Lets go of everything, for when nobody looks at it.</summary>
    /// <returns>False while a picture is still being drawn.</returns>
    public bool Release()
    {
        if (_drawing is { IsCompleted: false })
            return false;

        _drawing = null;
        Clear(_shown);
        Clear(_next);
        (_shown, _next, _forget) = (new Canvas(), new Canvas(), false);
        _drawn.Clear();
        _looks.Clear();
        _tints.Clear();
        return true;
    }

    private void Forget()
    {
        Clear(_shown);
        _forget = _drawing != null;
    }

    private static void Clear(Canvas canvas)
    {
        canvas.Image?.Dispose();
        canvas.Image = null;
        canvas.Behind?.Dispose();
        canvas.Behind = null;
    }

    /// <summary>Poses and draws all models. Runs in the background, so it only uses the copies in the scene.</summary>
    private void Draw(ITextureProvider textures, Scene scene, Canvas canvas, bool fine, bool quick)
    {
        var size = quick ? MeshRasterizer.QuickSize(scene.Width, scene.Height, 40) : 1f;
        // First, as both use the same models.
        if (scene.Behind is { } behind)
        {
            Pose(scene, behind);
            canvas.BehindRasterizer ??= new MeshRasterizer();
            // So faint that nobody sees it is a little rougher while it turns.
            canvas.Behind = Paint(canvas.BehindRasterizer, fine && !quick);
        }

        Pose(scene, scene.Skins);
        canvas.Image = Paint(canvas.Rasterizer, fine);
        canvas.Marks = scene.Marks;
        canvas.Size = new Vector2(scene.Width, scene.Height);

        IDalamudTextureWrap Paint(MeshRasterizer rasterizer, bool smooth)
        {
            rasterizer.Render(scene.Width, scene.Height, _drawn, null, _looks, _tints, scene.Look > 0, smooth, quick, size, true);
            return textures.CreateFromRaw(RawImageSpecification.Rgba32(rasterizer.Width, rasterizer.Height), rasterizer.Pixels, name);
        }
    }

    /// <summary>Poses all models and draws them. Runs in the background, so it only uses the copies in the scene.</summary>
    private void Pose(Scene scene, Dictionary<string, Matrix4x4> skins)
    {
        _drawn.Clear();
        _looks.Clear();
        _tints.Clear();
        foreach (var part in scene.Parts)
        {
            var palette = new Matrix4x4[part.BoneNames.Length];
            var available = new bool[palette.Length];
            for (var i = 0; i < palette.Length; i++)
            {
                available[i] = skins.TryGetValue(part.BoneNames[i], out var skin);
                palette[i] = skin * scene.View;
            }

            var fallback = (skins.TryGetValue(part.Group is "Face" or "Hair" or "Ear" ? "j_kao" : "j_kosi", out var main) ? main : Matrix4x4.Identity) * scene.View;
            if (part.Screen.Length != part.Positions.Length)
                part.Screen = new Vector3[part.Positions.Length];
            var turns = part.Paints != null && part.Normals.Length == part.Positions.Length;
            if (turns && part.Facing.Length != part.Positions.Length)
                part.Facing = new Vector3[part.Positions.Length];
            Parallel.For(0, (part.Positions.Length + 2047) / 2048, block =>
            {
                for (var v = block * 2048; v < Math.Min(part.Positions.Length, (block + 1) * 2048); v++)
                {
                    part.Screen[v] = part.Skin(v, palette, available, fallback);
                    if (turns)
                        part.Turn(v, palette, available, fallback);
                }
            });
            scene.Choice.AddTo(part, _drawn, _looks, _tints, scene.Look);
        }

        var parts = _looks.Distinct().ToList();
        // Those are for grey models. With real colors everywhere they are not looked at.
        Parallel.ForEach(parts, part =>
        {
            if (scene.Look > 0 || part.Paints is not { } paints || part.Normals.Length != part.Positions.Length || Array.IndexOf(paints, null) >= 0)
                part.UpdateShades();
        });
        _seams.Join(parts);
    }

    /// <summary>Waits until the picture that is being drawn is done, before its memory is given back.</summary>
    public void Dispose()
    {
        try
        {
            _drawing?.Wait(3000);
        }
        catch (Exception)
        {
            // It does not matter any more.
        }

        Clear(_shown);
        Clear(_next);
    }
}
