using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using NeuroStitch.Features;
using NeuroStitch.Features.Posing;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>
/// The pages Edit clothes and Stitch: the body with clothes in 3D, and what can be done with them. The class is cut in files:
/// this one has the brushes and loads the models, .Panel the left side, .Items the pieces, .Picture the 3D view, .Stitch the new mod.
/// </summary>
public sealed partial class ClothesView : IDisposable
{
    // The same groups, names and pictures as in the Neuro Bone Editor.
    private static readonly (string Title, (SculptTool Tool, string Name, FontAwesomeIcon Icon, string Help)[] Tools)[] ToolGroups =
    [
        ("Shape",
        [
            (SculptTool.PullOut, "Pull out", FontAwesomeIcon.ArrowUp, "Hold the mouse on the clothes to pull them outwards."),
            (SculptTool.PushIn, "Push in", FontAwesomeIcon.ArrowDown, "Hold the mouse on the clothes to push them inwards."),
            (SculptTool.Grab, "Grab", FontAwesomeIcon.HandRock, "Take hold of the fabric and drag it where you want it. What is around it follows softly.\nScroll while you drag to take more or less along.\nBlender calls this proportional editing."),
            (SculptTool.Puff, "Puff", FontAwesomeIcon.Cloud, "Blows the fabric up in every direction, such as for puffy sleeves.\nHold Ctrl to make it thinner."),
            (SculptTool.Crease, "Crease", FontAwesomeIcon.PenNib, "Draws a sharp, deep line, such as a fold or a seam. A small brush works best.\nHold Ctrl to draw a raised line."),
            (SculptTool.Pinch, "Pinch", FontAwesomeIcon.CompressArrowsAlt, "Pulls the fabric together, for a sharper line. Draw along the line you want."),
            (SculptTool.Flatten, "Flatten", FontAwesomeIcon.GripLines, "Makes bumps and dips under the brush flat."),
            (SculptTool.Bridge, "Bridge", FontAwesomeIcon.Archway, "Fills dips, so the fabric goes straight across them. What sticks out stays as it is."),
            (SculptTool.Shrinkwrap, "Shrinkwrap", FontAwesomeIcon.Compress, "Lays what you brush snugly onto the skin below.\nGreat for tights and stockings, or where skin pokes through.")
        ]),
        ("Clean up",
        [
            (SculptTool.Smooth, "Smooth", FontAwesomeIcon.Water, "Softens bumps and edges. Small details get softer too."),
            (SculptTool.Relax, "Relax", FontAwesomeIcon.Feather, "Evens out fabric that you stretched, without changing the shape much. Does nothing where you changed nothing."),
            (SculptTool.Restore, "Restore", FontAwesomeIcon.Eraser, "Paints the original shape back.")
        ]),
        ("Protect",
        [
            (SculptTool.Protect, "Protect", FontAwesomeIcon.ShieldAlt, "Paint over fabric that has to stay as it is. It turns dark green, and no brush can change it.\nHold Ctrl to paint it away again.")
        ]),
        ("With arrows",
        [
            (SculptTool.Move, "Move", FontAwesomeIcon.ArrowsAlt, "Click a spot on the clothes, then drag the arrows in the corner to move it."),
            (SculptTool.Rotate, "Rotate", FontAwesomeIcon.SyncAlt, "Click a spot on the clothes, then drag the rings in the corner to turn it."),
            (SculptTool.Scale, "Scale", FontAwesomeIcon.ExpandArrowsAlt, "Click a spot on the clothes, then drag in the corner to make it bigger or smaller. The middle does all directions at once.")
        ])
    ];

    /// <summary>A brush: its picture with the name below it.</summary>
    private static bool ToolTile(string name, FontAwesomeIcon icon, bool selected, Vector2 size, Vector4 color)
    {
        var clicked = NeuroStyle.Button(string.Empty, $"tool{name}", selected ? NeuroStyle.Selected : NeuroStyle.Choice, size);
        var (min, max) = (Im.Item.Bounds.Minimum, Im.Item.Bounds.Maximum);
        var middle = (min.X + max.X) * 0.5f;
        NeuroStyle.Icon(icon, new Vector2(middle, min.Y + size.Y * 0.32f), selected ? NeuroStyle.Selected : color);
        var text = Im.Font.CalculateSize(name);
        var on = NeuroStyle.TextOn(selected ? NeuroStyle.Selected : NeuroStyle.Choice);
        Im.Window.DrawList.Text(new Vector2(middle - text.X * 0.5f, max.Y - text.Y - 4f * ImGuiHelpers.GlobalScale), new Rgba32((byte)(on.X * 255), (byte)(on.Y * 255), (byte)(on.Z * 255), (byte)(255 * Im.Style.Alpha)), $"{name}");
        return clicked;
    }

    /// <summary>Every group of brushes has pictures of its own color.</summary>
    private static Vector4 ColorOf(SculptTool first)
        => first switch
        {
            SculptTool.Protect => NeuroStyle.Peach,
            SculptTool.Move => NeuroStyle.Clipboard,
            SculptTool.PullOut => NeuroStyle.Choice,
            _ => NeuroStyle.View,
        };

    private static bool MovesByDistance(SculptTool tool)
        => tool is SculptTool.PullOut or SculptTool.PushIn or SculptTool.Puff or SculptTool.Crease;

    private static readonly (SculptGroup Group, string Name)[] PartNames =
        [(SculptGroup.Body, "Body"), (SculptGroup.Face, "Face"), (SculptGroup.Ear, "Ears"), (SculptGroup.Tail, "Tail"), (SculptGroup.Hair, "Hair")];

    private readonly PluginConfiguration _configuration;

    private readonly ClothesStore _clothes;
    private readonly SculptLive _live;
    private readonly ITextureProvider _textures;
    private readonly Logger _logger;

    private SculptMesh? _mesh;
    private volatile Tuple<SculptMesh?, string>? _loaded;
    private bool _loading;
    private long _nextTry;
    private string _message = string.Empty;

    private SculptTool _tool = SculptTool.PullOut;
    private SculptGroup _shown = SculptGroup.All;

    /// <summary>What the mouse points at in a list, to light up in the view: a piece of clothing with one of its parts or -1 for all, or a part of the body.</summary>
    private (SculptPiece? Piece, int Part, SculptGroup Body) _lit;
    /// <summary>Pieces of the head and tail that are hidden in the view, by name so they stay hidden when the body is loaded again.</summary>
    private readonly HashSet<(SculptGroup, string)> _hiddenBits = [];
    private int _litBit = -1;
    private static readonly Vector3 LitColor = new(0.95f, 0.60f, 0.80f);
    private const float Dimmed = 0.55f;
    private bool _showChanges = true;

    private float _yaw;
    private float _pitch = 0.1f;
    private float _scale = 400f;
    // Where the view was put when it was framed, and whether the ruler was there then.
    private float _framedScale;
    private Vector2 _framedPan;
    private bool _framedRuler;
    private Vector3 _center;
    private Vector2 _pan;
    private bool _frame = true;
    private Vector2 _lastMouse;
    private bool _turning;

    /// <summary>Where the left button went down on something to click. Letting go there clicks it, dragging on turns the view.</summary>
    private Vector2? _clickFrom;
    private bool _painting;
    private Vector3 _lastHit;
    private Vector3 _grabMove;

    // Move, Rotate and Scale work on a spot that stays picked.
    private readonly PoseGizmo _gizmo = new();
    private int _spot = -1;
    private Vector3 _turned;
    private Vector3 _grown;

    /// <summary>Whether something is picked that the arrows in the corner can move. Without that they are not there.</summary>
    private bool CanMove
        => MovesWhole || _spot >= 0 && (!_partMode || _moveSet.Length > 0);

    private bool UsesGizmo
        => _tool is SculptTool.Move or SculptTool.Rotate or SculptTool.Scale;

    private const float StrokeDetail = 0.6f;
    private bool _drawFailed;

    private readonly Features.Merge.ItemUse _use;

    public ClothesView(PluginConfiguration configuration, ClothesStore clothes, SculptLive live, ITextureProvider textures, Features.Merge.ItemUse use, Logger logger)
    {
        _use = use;
        _configuration = configuration;
        _clothes = clothes;
        _live = live;
        _textures = textures;
        _logger = logger;
    }

    private PluginConfiguration.EditorSettings Settings
        => _configuration.Editor;

    public void Dispose()
    {
        FinishStroke();
        TakeStored(true);
        DisposePictures();
        _real?.Dispose();
        _clothes.FinishSaving();
    }

    /// <param name="stitch">NeuroStitch, where pieces of mods are put together. Else the clothes are edited.</param>
    private void DrawPage(bool stitch)
    {
        if (_stitchPage != stitch && !_moving && !_painting)
        {
            _stitchPage = stitch;
            _hiding = false;
            Pick(null);
            // The hair you wear is only a piece while stitching.
            if (_mesh != null && Settings.OpenClothes.Any(id => _clothes.Find(id)?.Item.Mod.Length == 0))
                LoadItems(true);
        }

        if (_startBlank && !_moving && !_painting && !IsBusy)
            PutAside();

        if (_loaded is { } loaded)
        {
            _loaded = null;
            _loading = false;
            _message = loaded.Item2;
            if (loaded.Item1 != null)
            {
                _mesh = loaded.Item1;
                _mesh.Hide(_hiddenBits);
                _spot = -1;
                _frame |= !_keepView;
                _drawFailed = false;
                // The bones and the head of the character can be others now.
                _still = null;
                LoadItems();
            }
            else
            {
                // Keep the body that is there, and try again in a moment.
                _shownFrom = null;
                _watch.Failed();
            }
        }

        // Right after logging in the body may not be there yet, so keep asking now and then.
        if (_mesh == null && !_loading && Environment.TickCount64 >= _nextTry)
            LoadModels();
        CheckModels();
        TakeStored();
        SaveBrushSize();
        // Hair has no Shrinkwrap.
        if (_tool == SculptTool.Shrinkwrap && !_painting && _piece?.IsHair == true)
            _tool = SculptTool.PullOut;
        if (_clothes.TakeSaveFailed())
            _itemMessage = "Saving the clothes failed, see the log.";

        using var style = Im.Style.Push(ImStyleSingle.FrameRounding, 6f * ImGuiHelpers.GlobalScale)
            .Push(ImStyleDouble.ButtonTextAlign, new Vector2(0.5f, 0.5f));
        var available = Im.ContentRegion.Available;
        var width = MathF.Min(NeuroStyle.RoomFor(38, 300f), available.X * 0.45f);
        using (var tools = Im.Child.Begin("tools"u8, new Vector2(width, available.Y), true))
        {
            if (tools)
            {
                if (_stitchPage)
                    DrawStitchTools();
                else
                    DrawEditTools();
            }
        }

        Im.Line.Same();
        using var view = Im.Child.Begin("view"u8, new Vector2(0, available.Y), true);
        if (view)
            DrawView();
    }

    private static Vector2 WideButton(int perRow)
        => new((Im.ContentRegion.Available.X - Im.Style.ItemSpacing.X * (perRow - 1)) / perRow, 0);

    /// <summary>The brushes, and the sliders of the one that is picked.</summary>
    private void DrawBrush()
    {
        // A piece or part as a whole can only be moved, turned and sized.
        var whole = _partMode || MovesWhole;
        var tile = WideButton(3) with { Y = Im.Font.CalculateSize("X"u8).Y * 2f + 14f * ImGuiHelpers.GlobalScale };
        foreach (var (title, tools) in ToolGroups)
        {
            if (whole && tools[0].Tool != SculptTool.Move)
                continue;

            if (!whole)
                NeuroStyle.Note(title);
            var count = 0;
            foreach (var (tool, name, icon, help) in tools)
            {
                // Not for hair: tests showed it bends strands, as hair is made to sit partly inside the scalp.
                if (tool == SculptTool.Shrinkwrap && (_piece == null || _piece.IsHair))
                    continue;

                if (count++ % 3 != 0)
                    Im.Line.Same();
                if (ToolTile(name, icon, tool == _tool, tile, ColorOf(tools[0].Tool)) && !_painting)
                    _tool = tool;
                CtrlHelper.AddHoverText(whole ? $"{name} what you picked, with the arrows in the corner of the view." : help);
            }

            if (tools[0].Tool == SculptTool.Protect)
                DrawProtectButtons(tile);
        }

        if (_partMode || MovesWhole)
        {
            DrawReset();
            return;
        }

        Im.Line.Spacing();
        Settings.BrushSize = DrawSlider("Size", "##size", Settings.BrushSize, $"{Settings.BrushSize:F0} mm", 5f, 250f, "How big the brush is. The circle in the view shows it.\nHigher: changes a wide area softly.\nLower: only changes a small detail.");
        if (MovesByDistance(_tool))
            Settings.PullSpeed = DrawSlider("Strength", "##speed", Settings.PullSpeed, $"{Settings.PullSpeed:F0} mm per second", 1f, 60f, "How fast the fabric moves while you hold the mouse.\nHigher: big changes quickly.\nLower: slower and easier to control. Start low if you are new to this.");
        else if (_tool != SculptTool.Grab && !UsesGizmo)
            Settings.SmoothStrength = DrawSlider("Strength", "##strength", Settings.SmoothStrength, $"{Settings.SmoothStrength:F0} of 100", 1f, 100f, "How strongly the brush works while you hold the mouse.\nHigher: you see the change right away.\nLower: small steps, easier to stop in time.");
        Settings.Hardness = DrawSlider("Edge", "##edge", Settings.Hardness, Settings.Hardness < 1f ? "soft" : $"{Settings.Hardness:F0} of 100 hard", 0f, 100f, "How the brush fades out.\nSoft: for big round shapes.\nHard: works up to its edge, for small details.");
        if (Target is { AtLimit: true })
        {
            using (Im.Color.Push(ImGuiColor.Text, NeuroStyle.Wrong))
                Im.TextWrapped($"The fabric stops here: the Limit is {Settings.Limit:F0} mm. Make it higher to go further.");
        }

        Settings.Limit = DrawSlider("Limit", "##limit", Settings.Limit, $"{Settings.Limit:F0} mm", 5f, 150f, "A safety stop: the brush can never move fabric further than this from where it started.\nHigher: allows bigger changes, but they can look stretched.");

        CtrlHelper.Checkbox("Color what is changed  NEW", ref _showChanges);

        var mirror = Settings.Mirror;
        if (CtrlHelper.Checkbox("Mirror left and right", ref mirror))
        {
            Settings.Mirror = mirror;
            _configuration.Save();
        }
        CtrlHelper.AddHoverText("On: what you do on one side also happens on the other side, so both stay the same.\nOff: only the side you touch changes.");

        Im.Line.Spacing();
        DrawReset();
    }

    /// <summary>The two buttons next to Protect: the other way round, and nothing protected.</summary>
    private void DrawProtectButtons(Vector2 tile)
    {
        using var busy = Im.Disabled(_loading || _painting || Target == null);
        Im.Line.Same();
        if (ToolTile("Swap", FontAwesomeIcon.ExchangeAlt, false, tile, NeuroStyle.Peach))
            Target?.SwapProtected();
        CtrlHelper.AddHoverText("Protects everything of this piece that is not protected now, and lets the rest go.\nHandy to change only one small area: paint that area, then press this.");
        Im.Line.Same();
        if (ToolTile("Clear", FontAwesomeIcon.Times, false, tile, NeuroStyle.Peach))
            Target?.ProtectNothing();
        CtrlHelper.AddHoverText("Protects nothing any more. What you changed stays as it is.");
    }

    /// <summary>First above the picture, in the same place as in the Neuro Bone Editor.</summary>
    private void DrawUndo()
    {
        var size = new Vector2(30f * ImGuiHelpers.GlobalScale, 0);
        var moves = _stitchPage || MovesWhole;
        foreach (var undo in (ReadOnlySpan<bool>)[true, false])
        {
            var can = moves ? (undo ? _moves : _undoneMoves).Count > 0 : Target is { } shape && (undo ? shape.CanUndo : shape.CanRedo);
            if (NeuroStyle.IconButton(undo ? "undo" : "redo", undo ? FontAwesomeIcon.Undo : FontAwesomeIcon.Redo, size, _loading || _painting || _moving || !moves && _loadingItems || !can))
            {
                if (moves)
                {
                    StepMove(undo ? _moves : _undoneMoves, undo ? _undoneMoves : _moves);
                }
                else
                {
                    if (undo)
                        Target!.Undo();
                    else
                        Target!.Redo();
                    SaveShape();
                }
            }

            CtrlHelper.AddHoverText(undo ? "Undo: takes back the last thing you did.\nPress it again to go back further." : "Redo: brings back what you undid.");
            Im.Line.Same();
        }
    }

    /// <summary>Takes away all brush strokes of the picked piece.</summary>
    private void DrawReset()
    {
        var target = Target;
        // Moving a whole piece has a reset of its own.
        if (MovesWhole)
            return;

        using (Im.Disabled(target is not { IsChanged: true } || _loading || _painting))
        {
            if (NeuroStyle.Button("Reset this piece", "clear", NeuroStyle.Choice, WideButton(1)) && target!.Clear())
                SaveShape();
        }
        CtrlHelper.AddHoverText("Removes what you did to this piece with the brushes and by moving parts, as far as it is not saved in the mod.\nPressed it by accident? Use Undo.");

    }

    private void DrawBodyToggle(int i)
    {
        var shown = (_shown & PartNames[i].Group) != 0;
        if (CtrlHelper.Checkbox($"{PartNames[i].Name}##part{i}", ref shown))
            _shown ^= PartNames[i].Group;
        if (Im.Item.Hovered())
            _lit = (null, -1, PartNames[i].Group);
        CtrlHelper.AddHoverText("Show or hide this part here in the view. Nothing changes in the game.");
    }

    /// <summary>A box for every loose piece of the face, ears or tail, such as horns.</summary>
    private void DrawBits(SculptGroup group)
    {
        if (_mesh is not { } mesh || (_shown & group) == 0 || mesh.Pieces.Count(p => p.Group == group) < 2)
            return;

        using var indent = Im.Indent();
        var used = new Dictionary<string, int>();
        for (var i = 0; i < mesh.Pieces.Count; i++)
        {
            var piece = mesh.Pieces[i];
            if (piece.Group != group)
                continue;

            var name = ViewerPartsMenu.PieceName(piece.Name);
            var number = used[name] = used.GetValueOrDefault(name) + 1;
            var shown = !_hiddenBits.Contains((group, piece.Name));
            if (CtrlHelper.Checkbox($"{(number > 1 ? $"{name} {number}" : name)}##bit{i}", ref shown))
            {
                if (!_hiddenBits.Remove((group, piece.Name)))
                    _hiddenBits.Add((group, piece.Name));
                mesh.Hide(_hiddenBits);
            }

            if (Im.Item.Hovered() && shown)
                _litBit = i;
            CtrlHelper.AddHoverText($"Show or hide this piece here in the view, such as horns or ears.\nNothing changes in the game.\n\nNot sure which one it is? Point at it and look for the pink piece.\nName in the file: {piece.Name}");
        }
    }

    private float DrawSlider(string name, string id, float value, string text, float low, float high, string help)
    {
        Im.Item.SetNextWidth(Im.ContentRegion.Available.X - Im.Font.CalculateSize(name.Length > 8 ? name : "Strength").X - Im.Style.ItemSpacing.X);
        Im.Slider(id, ref value, text, low, high);
        if (Im.Item.DeactivatedAfterEdit)
            _configuration.Save();
        CtrlHelper.AddHoverText(help);
        Im.Line.Same();
        Im.Text(name);
        return Math.Clamp(value, low, high);
    }

    private readonly ModelWatch _watch = new();
    private bool _keepView;

    /// <summary>What the body in the view was loaded from. <see cref="_sources"/> can be newer, as loading clothes asks again.</summary>
    private SculptLive.Sources? _shownFrom;

    /// <summary>
    /// Loads the body again when the character got another one, such as when mods are put on a moment after logging in.
    /// Only if it really is another one, and never while something is being changed here.
    /// </summary>
    private void CheckModels()
    {
        if (_mesh == null || _sources is not { } old || _loading || _painting || _moving || _loadingItems || _gizmo.IsDragging || Im.Mouse.IsDown(MouseButton.Left))
            return;

        try
        {
            // This asks Penumbra too, and that can be off for a moment.
            if (!_watch.ShouldLoad(_live.ModelsKey))
                return;

            _watch.Started();
            if (_live.FindSources(out _) is not { } fresh)
            {
                _watch.Failed();
                return;
            }

            static bool Same(IEnumerable<(string, string)> a, IEnumerable<(string, string)> b)
                => a.ToHashSet().SetEquals(b);
            static IEnumerable<(string, string)> You(SculptLive.Sources sources)
                => sources.Worn.Where(w => w.GamePath.StartsWith("chara/human/", StringComparison.OrdinalIgnoreCase));

            if (_shownFrom is not { } body || fresh.Race != body.Race || !Same(fresh.Body, body.Body) || !Same(You(fresh), You(body)))
            {
                LoadModels(true);
                return;
            }

            _sources = fresh;
            // The view of clothes from a mod follows its options in Penumbra, and What I wear follows what is worn.
            if (fresh.Collection != old.Collection || !Same(fresh.Worn, old.Worn) && OpenClothes.Any(c => c.Item.Mod.Length == 0))
                LoadItems(true);
        }
        catch (Exception ex)
        {
            _watch.Failed();
            _logger.Debug($"Looking for a changed body failed: {ex.Message}");
        }
    }

    /// <param name="keepView">Do not turn and zoom the view back to the start.</param>
    private void LoadModels(bool keepView = false)
    {
        if (_loading || _painting)
            return;

        _keepView = keepView;

        _live.ReadShownParts();

        _nextTry = Environment.TickCount64 + 3000;
        _loading = true;
        _message = "Loading your body...";
        try
        {
            if (_live.FindSources(out var problem) is not { } sources)
            {
                _loading = false;
                _message = problem;
                _watch.Failed();
                return;
            }

            _sources = _shownFrom = sources;
            _watch.ShouldLoad(_live.ModelsKey);
            _watch.Started();

            Task.Run(() =>
            {
                try
                {
                    var (parts, status) = ModelMeshLoader.Load(sources.Worn, sources.Body, _live.ReadFile, sources.Deformer, sources.Race, sources.BoneParents, sources.Files);
                    var mesh = new SculptMesh(parts);
                    mesh.Prepare();
                    _loaded = mesh.Base.Length == 0
                        ? Tuple.Create<SculptMesh?, string>(null, $"No body was found. {status}")
                        : Tuple.Create<SculptMesh?, string>(mesh, string.Empty);
                }
                catch (Exception ex)
                {
                    _logger.Problem($"Loading the body to sculpt failed: {ex}");
                    _loaded = Tuple.Create<SculptMesh?, string>(null, $"Loading your body failed: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            _loading = false;
            _watch.Failed();
            _message = "Could not ask Penumbra for your models. Is it loaded?";
            _logger.Problem($"Finding the body to sculpt failed: {ex}");
        }
    }

    private void SaveShape()
    {
        if (!_shaping || _piece == null)
            return;

        StoreLater(_piece);
        _itemsVersion++;
    }

    private void FinishStroke()
    {
        FinishMove();
        if (!_painting)
            return;

        _painting = false;
        _gizmo.Release();
        if (Target?.EndStroke() == true)
            SaveShape();
    }

    private float _textBelow;

    // When a brush size that was changed with the mouse wheel is saved, or 0. Not on every step of the wheel.
    private long _saveSizeAt;

    private void SaveBrushSize(bool now = false)
    {
        if (_saveSizeAt == 0 || !now && Environment.TickCount64 < _saveSizeAt)
            return;

        _saveSizeAt = 0;
        _configuration.Save();
    }

    private void ResizeBrush(float wheel)
    {
        Settings.BrushSize = Math.Clamp(Settings.BrushSize * MathF.Pow(1.12f, wheel), 5f, 250f);
        _saveSizeAt = Environment.TickCount64 + 1000;
    }

    /// <summary>Puts the character back in the middle. Also tries again when drawing went wrong before.</summary>
    private void Recenter()
    {
        _frame = true;
        if (_drawFailed)
            (_drawFailed, _message) = (false, string.Empty);
    }

    /// <summary>The right side: the buttons above the view, and the view itself.</summary>
    private void DrawView()
    {
        var scale = ImGuiHelpers.GlobalScale;
        DrawUndo();
        if (NeuroStyle.Button("Front", "front", NeuroStyle.View, Vector2.Zero))
            (_yaw, _pitch) = (0f, _viewPose == ViewerPose.Vitruvian ? 0f : 0.1f);
        Im.Line.Same();
        if (NeuroStyle.Button("Side", "side", NeuroStyle.View, Vector2.Zero))
            (_yaw, _pitch) = (MathF.PI * 0.5f, 0.1f);
        Im.Line.Same();
        if (NeuroStyle.Button("Back", "back", NeuroStyle.View, Vector2.Zero))
            (_yaw, _pitch) = (MathF.PI, 0.1f);
        Im.Line.Same();
        if (NeuroStyle.Button("Center", "center", NeuroStyle.View, Vector2.Zero))
            Recenter();
        CtrlHelper.AddHoverText("Lost your character? This puts it back in the middle of the view.");
        Im.Line.Same();
        if (NeuroStyle.Button(_viewPose == null ? "Pose: as made" : $"Pose: {_viewPose.Name}", "stillpose", _viewPose != null ? NeuroStyle.Selected : NeuroStyle.View, Vector2.Zero))
            Im.Popup.Open("##stillpose"u8);
        CtrlHelper.AddHoverText("Shows your character standing still in another pose, such as a T-pose or the two poses of the Vitruvian Man.\nOnly this view changes: the clothes stay as they are.\nBrushes work in the pose as made, so pick that one again to brush.");
        DrawStillPoseMenu();
        Im.Line.Same();
        if (BodyGuide.RulerButton(Settings.ShowRuler, 0f))
        {
            Settings.ShowRuler = !Settings.ShowRuler;
            _configuration.Save();
        }
        Im.Line.Same();
        if (BodyGuide.StudioButton(_configuration.StudioNow, 0f, _configuration.IsDev) is { } studio)
        {
            _configuration.UISettings.Studio = studio;
            _configuration.Save();
        }
        DrawPartsMenu();

        var available = Im.ContentRegion.Available;
        // As high as the text below was the last time: in a narrow window it takes more lines.
        var lines = MathF.Max(2 * Im.Font.CalculateSize("X"u8).Y + 3 * Im.Style.ItemSpacing.Y, _textBelow);
        var size = new Vector2(MathF.Max(160f * scale, available.X), MathF.Max(200f * scale, available.Y - lines));
        Im.InvisibleButton("##sculptView"u8, size);
        var hovered = Im.Item.Hovered();
        var pressed = Im.Item.Activated;
        var bounds = Im.Item.Bounds;
        var (min, max) = (bounds.Minimum, bounds.Maximum);
        var mouse = Im.Mouse.Position;
        var delta = mouse - _lastMouse;
        _lastMouse = mouse;

        var dl = Im.Window.DrawList;
        using (dl.PushClipRect(new global::ImSharp.Rectangle(min, max), true))
        {
            _configuration.DrawStudio(dl, min, max, 4f * scale);
            if (_mesh != null && !_drawFailed)
            {
                try
                {
                    DrawScene(_mesh, min, max, mouse, delta, hovered, pressed);
                    (_lit, _litObject) = (default, -1);
                    _litBit = -1;
                }
                catch (Exception ex)
                {
                    // Stop instead of failing again on every frame.
                    _drawFailed = true;
                    _message = $"Could not draw your body: {ex.Message}";
                    _logger.Problem($"Drawing the sculpt view failed: {ex}");
                }
            }

        }

        if (_message.Length > 0)
            Im.TextWrapped(_message);
        else
            Im.Text(_mesh != null && FrameNow(_mesh) is { } circle ? circle.Hint : _pieces.Count == 0 ? _loadingItems ? "Loading..." : "Start here: pick a mod in the list on the left."
                : MovesWhole ? $"Drag in the corner to move the {_piece!.Label}. Hold Shift for small steps."
                : _stitchPage ? "Point at a piece in the list and it lights up here."
                : _hiding ? "Click a part of the clothes to hide it."
                : _piece == null ? "Click a piece of the clothes to edit it."
                : _partMode ? _moveSet.Length == 0 ? "Click what you want to move. Ctrl+click adds more to it." : "Drag in the corner to move what is lit up. Hold Shift for small steps."
                : ToolGroups.SelectMany(g => g.Tools).First(t => t.Tool == _tool).Help.Split('\n')[0]);
        NeuroStyle.Note(_pieces.Count > 0 && _shaping && !_partMode ? "Look around: drag next to the clothes or hold Alt to turn, right-drag to move, scroll to zoom. Shift smooths, Ctrl does the opposite, Ctrl+scroll sizes the brush." : "Look around: drag to turn, right-drag to move, scroll to zoom.");
        _textBelow = Im.Cursor.ScreenPosition.Y - max.Y;
    }

    /// <summary>The view with everything the mouse does in it: brushing, picking, turning, moving and zooming. It shows the last picture that is done, and asks for the next one.</summary>
    private void DrawScene(SculptMesh mesh, Vector2 min, Vector2 max, Vector2 mouse, Vector2 delta, bool hovered, bool pressed)
    {
        TakePicture();
        var size = max - min;
        var (width, height) = (Math.Clamp((int)MathF.Ceiling(size.X), 1, 4096), Math.Clamp((int)MathF.Ceiling(size.Y), 1, 4096));
        // Also when the ruler comes or goes, unless you moved the view yourself.
        if (_frame || _framedRuler != Settings.ShowRuler && _scale == _framedScale && _pan == _framedPan && !_painting)
            Frame(mesh, size);

        var down = Im.Mouse.IsDown(MouseButton.Left);
        if (!down)
        {
            FinishStroke();
            _gizmo.Release();
            _turning = false;
        }

        var clicked = false;
        if (_clickFrom is { } from)
        {
            var dragged = Vector2.Distance(from, mouse) > 5f * ImGuiHelpers.GlobalScale;
            clicked = !down && !dragged && hovered;
            _turning = down && dragged;
            if (!down || dragged)
                _clickFrom = null;
        }

        var target = Target ?? mesh;
        target.Hardness = Settings.Hardness * 0.01f;
        var groups = target == mesh ? _shown : SculptGroup.All;
        // In a still pose the gizmo would not sit on what it moves, so it waits.
        var gizmo = UsesGizmo && _viewPose == null;
        if (!CanMove)
            gizmo = false;
        if (gizmo)
        {
            _gizmo.Mode = _tool == SculptTool.Move ? PoseGizmoMode.Position : _tool == SculptTool.Rotate ? PoseGizmoMode.Rotation : PoseGizmoMode.Scale;
            _gizmo.Place(min, max, MovesWhole ? _piece!.Place.Turn : Quaternion.Identity, MeshViewMatrix(Vector3.Zero, _yaw, _pitch));
        }

        var overGizmo = gizmo && _gizmo.IsOver(mouse);
        if (pressed && overGizmo)
        {
            pressed = !_gizmo.Press(mouse, CanMove && !_loading);
            _tool = _gizmo.Mode switch { PoseGizmoMode.Position => SculptTool.Move, PoseGizmoMode.Rotation => SculptTool.Rotate, _ => SculptTool.Scale };
            if (_gizmo.IsDragging && MovesWhole)
                StartMove(_piece!);
            else if (_gizmo.IsDragging)
                StartStroke(target, target.Current[_spot], groups);
        }
        else if (_gizmo.IsDragging && delta != Vector2.Zero)
        {
            if (Im.Io.KeyShift)
                delta *= 0.2f;
            if (_moving && _piece != null)
                MovePiece(_piece, delta);
            else if (_painting)
                DragGizmo(target, delta);
        }

        if (_turning)
        {
            _yaw -= delta.X * 0.01f;
            _pitch = Math.Clamp(_pitch + delta.Y * 0.01f, -1.5f, 1.5f);
        }

        // The view stands still during a stroke, so the brush stays on its spot.
        if (_painting && _tool == SculptTool.Grab && Im.Io.MouseWheel is var turned && turned != 0)
        {
            ResizeBrush(turned);
            target.ResizeGrab(_lastHit, Settings.BrushSize * 0.001f, Settings.Mirror, groups, _grabMove, Settings.Limit * 0.001f);
        }

        if (hovered && !_painting && !_moving)
        {
            if (Im.Mouse.IsDown(MouseButton.Right))
                _pan += delta;
            var wheel = Im.Io.MouseWheel;
            if (wheel != 0 && Im.Io.KeyControl && _shaping && _piece != null && !_partMode)
                ResizeBrush(wheel);
            else if (wheel != 0)
                _scale = Math.Clamp(_scale * MathF.Pow(1.12f, wheel), 30f, 30000f);
        }

        // Where the mouse touches the skin, taken from the last picture.
        var place = (mouse - min) * _canvas.Detail;
        var toViewer = ToViewer();
        Vector3? hit = null;
        var clickable = false;
        // How much larger your shape makes the spot under the mouse, for the circle of the brush.
        var zoom = 1f;
        if ((hovered || _painting) && _canvas.Image != null && Matrix4x4.Invert(_canvas.View, out var back))
        {
            // In a still pose the picture does not match the shape that is brushed, so the mouse only turns the view.
            if (_viewPose == null && _canvas.Rasterizer.DepthAt((int)place.X, (int)place.Y) is { } depth)
                hit = Vector3.Transform(new Vector3(place, depth), back);

            // With your body shape on the picture, go back to the spot without it.
            var hereBack = Matrix4x4.Identity;
            if (hit is { } shown && _canvas.Still is { } onPicture)
            {
                hit = Unshape(onPicture, shown, toViewer, out hereBack);
                if (hit != null)
                {
                    toViewer = Vector3.Normalize(Vector3.TransformNormal(toViewer, hereBack));
                    zoom = Math.Clamp(1f / MathF.Cbrt(MathF.Abs(hereBack.GetDeterminant())), 0.05f, 20f);
                }
            }

            // Ctrl+click picks a whole part. With a brush, Ctrl makes it do the opposite.
            if (pressed && Im.Io.KeyControl && UsesGizmo && !_stitchPage && _shaping && _piece != null && !_partMode && !_hiding && !overGizmo && !_painting && hit != null)
            {
                (_partMode, _moveSet, _spot) = (true, [], -1);
            }

            if (!_stitchPage && (_hiding || _piece == null || _partMode) && _pieces.Count > 0 && !_painting)
            {
                clickable = PointAtPart(hovered && !_turning && !overGizmo && !_gizmo.IsDragging ? hit : null, clicked);
                hit = null;
            }

            // A piece is shaped as it was before it was moved, so find the same spot there.
            if (hit is { } seen && _shaping && _piece != null)
                hit = _piece.SpotAt(seen, toViewer, MathF.Max(0.03f, Settings.BrushSize * 0.001f), out var there) >= 0 ? there : null;
            if (_shaping && _piece != null)
                toViewer = Vector3.Normalize(_piece.Place.Back(toViewer));

            // The brushes only shape the picked piece, never the body.
            if ((pressed || clicked) && hit is { } start && !overGizmo && !Im.Io.KeyAlt && !_loading && !_loadingItems && _shaping && _piece != null)
            {
                if (UsesGizmo && clicked)
                    _spot = target.SpotAt(start, toViewer);
                else if (UsesGizmo)
                    clickable = true;
                else if (pressed)
                {
                    _strokeBack = hereBack;
                    StartStroke(target, start, groups);
                    pressed = false;
                }
            }
            else if (_painting && down && !UsesGizmo)
            {
                Paint(target, hit, delta * _canvas.Detail, back, toViewer, groups);
            }
        }

        // A press that nothing else took turns the view, so the left button always does something.
        if (pressed && clickable && !Im.Io.KeyAlt)
            _clickFrom = mouse;
        else if (pressed)
            _turning = true;

        var brush = _painting && _tool == SculptTool.Grab ? _lastHit + _grabMove : hit;
        if (MovesWhole || _partMode || !_shaping || _piece == null)
            brush = null;
        else if (gizmo && _spot >= 0)
            brush = target.Current[_spot];
        else if (_turning || overGizmo)
            brush = null;
        UpdateItems();
        UpdateColors(mesh);
        AskPicture(mesh, width, height, size, brush, ToViewer());
        // The same way as the picture is drawn.
        var onScreen = MeshViewMatrix(_center, _yaw, _pitch) * Matrix4x4.CreateScale(_scale, -_scale, _scale) * Matrix4x4.CreateTranslation(size.X * 0.5f + _pan.X, size.Y * 0.5f + _pan.Y, 0f);
        Vector2 Project(Vector3 point)
        {
            var there = Vector3.Transform(point, onScreen);
            return min + new Vector2(there.X, there.Y);
        }

        if (FrameNow(mesh) is { } circle)
            BodyGuide.DrawFrame(circle, Project);
        if (_canvas.Image is { } image)
            Im.Window.DrawList.Image(image.Id, min, min + new Vector2(_canvas.Rasterizer.Width, _canvas.Rasterizer.Height) / (_canvas.Detail * _canvas.Size));

        if (Settings.ShowRuler)
            Guide.DrawRuler(mesh, StillNow(), min, max, Project, _scale, _live.OwnSize, _pitch, mouse, hovered && !_turning && !_painting && !overGizmo);

        if (gizmo)
            _gizmo.Draw(mouse, hovered, true);
        if (hit != null && !_turning && !overGizmo && !_gizmo.IsDragging && !_partMode && _shaping && _piece != null)
            Im.Window.DrawList.Shape.Circle(mouse, MathF.Max(3f, Settings.BrushSize * 0.001f * _scale * zoom), new Rgba32(245, 184, 217, 220), 1.5f * ImGuiHelpers.GlobalScale);
        if (brush != null && !MovesWhole)
            DrawBrushLegend(min + (Settings.ShowRuler ? new Vector2(BodyGuide.RulerWidth, -BodyGuide.RulerHeight) : Vector2.Zero), height);
    }

    // Away from the blue of what is changed, so the two cannot be mixed up.
    private static readonly Vector3 LeastColor = new(0.35f, 0.65f, 1f);
    private static readonly Vector3 MiddleColor = new(0.70f, 0.45f, 0.95f);
    private static readonly Vector3 MostColor = new(1f, 0.15f, 0.55f);

    /// <param name="strength">How much the brush moves this spot, from 0 to 1.</param>
    private static Vector3 StrengthColor(float strength)
        => strength < 0.5f ? Vector3.Lerp(LeastColor, MiddleColor, strength * 2f) : Vector3.Lerp(MiddleColor, MostColor, strength * 2f - 1f);

    private static Vector3 BrushColor(Vector3 color, float strength)
        => strength <= 0f ? color : Vector3.Lerp(color, StrengthColor(strength), MathF.Min(0.85f, strength * 6f));

    /// <summary>Says what the colors under the brush mean.</summary>
    private static void DrawBrushLegend(Vector2 corner, float height)
    {
        const int steps = 24;
        var scale = ImGuiHelpers.GlobalScale;
        var dl = Im.Window.DrawList;
        var line = Im.Font.CalculateSize("X"u8).Y;
        var bar = new Vector2(120f, 10f) * scale;
        var text = new Rgba32(225, 222, 235, 255);
        var at = corner + new Vector2(12f * scale, height - 12f * scale - line);
        var least = Im.Font.CalculateSize("moves least"u8).X + 8f * scale;
        // Dark behind it, so it can be read on every studio box.
        var edge = new Vector2(6f, 4f) * scale;
        var wide = least + bar.X + 8f * scale + Im.Font.CalculateSize("moves most"u8).X;
        dl.Shape.RectangleFilled(at - edge, at + new Vector2(wide, line) + edge, new Rgba32(22, 18, 28, 215), 4f * scale);
        dl.Text(at, text, $"moves least");
        var start = at + new Vector2(least, (line - bar.Y) * 0.5f);
        for (var i = 0; i < steps; i++)
        {
            var color = StrengthColor((i + 0.5f) / steps) * 255f;
            dl.Shape.RectangleFilled(start + new Vector2(bar.X * i / steps, 0f), start + new Vector2(bar.X * (i + 1) / steps, bar.Y), new Rgba32((byte)color.X, (byte)color.Y, (byte)color.Z, 255), 0f);
        }

        dl.Text(at + new Vector2(least + bar.X + 8f * scale, 0f), text, $"moves most");
    }

    /// <summary>The mouse went down on the body or clothes: everything until it goes up is one step for undo.</summary>
    private void StartStroke(SculptMesh mesh, Vector3 hit, SculptGroup groups)
    {
        _painting = true;
        _lastHit = hit;
        _grabMove = Vector3.Zero;
        if (_tool == SculptTool.Protect)
            mesh.BeginProtect();
        else
            mesh.BeginStroke();
        if (_tool == SculptTool.Grab)
            mesh.BeginGrab(hit, Settings.BrushSize * 0.001f, Settings.Mirror, groups);
        else if (_partMode && _piece != null)
            mesh.BeginPart(_piece.SpotsOf(_moveSet));
        else if (UsesGizmo)
            mesh.BeginTransform(hit, Settings.BrushSize * 0.001f, Settings.Mirror, groups);
        _turned = Vector3.Zero;
        _grown = Vector3.One;
    }

    /// <summary>Moves, turns or sizes with the gizmo. The total since the start of the drag is what counts, so nothing adds up wrongly.</summary>
    private void DragGizmo(SculptMesh mesh, Vector2 delta)
    {
        var to = _gizmo.Drag(new BonePose(_grabMove, Quaternion.Identity, _grown), delta, _scale);
        (_grabMove, _grown) = (to.Position, to.Scale);

        // Only one ring is dragged at a time, so the small turns add up to one big one.
        var axis = new Vector3(to.Rotation.X, to.Rotation.Y, to.Rotation.Z);
        if (axis.Length() is var sine and > 1e-7f)
            _turned += axis * (2f * MathF.Atan2(sine, to.Rotation.W) / sine);
        var (move, turn) = (_grabMove, _turned);
        if (_shaping && _piece != null)
            (move, turn) = (_piece.Place.Back(move), Vector3.Transform(turn, Quaternion.Conjugate(_piece.Place.Turn)));
        // A part may go anywhere, such as a bow from the back to the front.
        mesh.Transform(move, turn, _grown, _partMode ? 2f : Settings.Limit * 0.001f);
    }

    // The still pose shown in the view, or null for the pose the models were made in. Only the view changes.
    private ViewerPose? _viewPose;
    private StillPose? _still;
    private readonly List<BoneNode> _poseNodes = new();
    private static readonly Dictionary<string, ViewerBoneEdit> NoBoneEdits = new();

    /// <summary>Main thread: the still pose to show now, or null to show the pose the models were made in.</summary>
    private StillPose? StillNow()
    {
        // Not during a stroke, or the clothes would move away under the brush.
        if (_painting)
            return _still;

        if (Environment.TickCount64 >= _shapeAgain)
        {
            _shapeAgain = Environment.TickCount64 + 1000;
            _myShape = Settings.ShowUneditedBody ? new Dictionary<string, ViewerBoneEdit>() : _live.ReadShape();
            var hash = new HashCode();
            foreach (var (bone, edit) in _myShape)
            {
                hash.Add(bone);
                hash.Add(edit);
            }

            _shapeKey = hash.ToHashCode();
        }

        var shaped = _myShape.Count > 0;
        if (_viewPose == null && !shaped)
            return _still = null;

        var pose = _viewPose ?? ViewerPose.AsMade;
        var key = shaped ? _shapeKey : 0;
        if (_still?.Pose != pose || _stillKey != key)
            (_still, _stillKey) = (_live.ReadSkeleton(_poseNodes) ? StillPose.Of(_poseNodes, pose, shaped ? _myShape : null) : null, key);
        return _still;
    }

    // Your own bone scaling, asked again now and then.
    private Dictionary<string, ViewerBoneEdit> _myShape = new();
    private long _shapeAgain;
    private int _shapeKey;
    private int _stillKey;

    // Each piece with the shape on it, kept until the shape or the piece changes, so moving the mouse stays cheap.
    private readonly Dictionary<SculptPiece, (StillPose Still, int Revision, Vector3[] Places, Vector3[] Normals)> _posedPieces = new();

    /// <summary>Where the corners of a piece are with the shape on it, and which way they face.</summary>
    private (Vector3[] Places, Vector3[] Normals) Posed(StillPose still, SculptPiece piece)
    {
        if (_posedPieces.TryGetValue(piece, out var known) && known.Still == still && known.Revision == piece.Revision)
            return (known.Places, known.Normals);

        // Pieces that are gone are not kept.
        if (_posedPieces.Count > _pieces.Count)
            _posedPieces.Clear();
        var (places, normals) = (new Vector3[piece.Places.Length], new Vector3[piece.Places.Length]);
        for (var v = 0; v < places.Length; v++)
            (places[v], normals[v]) = still.Move(piece.Part, v, piece.Places[v], piece.Normals[v]);
        _posedPieces[piece] = (still, piece.Revision, places, normals);
        return (places, normals);
    }

    // From the shaped picture back to the clothes as they are stored, for the whole stroke.
    private Matrix4x4 _strokeBack = Matrix4x4.Identity;

    /// <summary>
    /// A spot seen on the picture with your body shape on it, taken back to where it is without. Null if no piece is there.
    /// </summary>
    private Vector3? Unshape(StillPose still, Vector3 seen, Vector3 toViewer, out Matrix4x4 back)
    {
        back = Matrix4x4.Identity;
        var reach = MathF.Max(0.03f, Settings.BrushSize * 0.001f);
        var best = reach * reach;
        (SculptPiece Piece, int Corner)? found = null;
        // While a piece is brushed only that one counts, so what lies around it is not in the way.
        foreach (var piece in _pieces.Where(p => _shaping && _piece != null ? p == _piece : !p.Item.Hidden.Contains(p.Key)))
        {
            if (piece.Part.Positions.Length != piece.Places.Length)
                continue;

            var (places, normals) = Posed(still, piece);
            for (var v = 0; v < places.Length; v++)
            {
                var distance = Vector3.DistanceSquared(places[v], seen);
                if (distance < best && Vector3.Dot(normals[v], toViewer) > 0f)
                    (found, best) = ((piece, v), distance);
            }
        }

        return found is var (on, corner) && still.BackFrom(on.Part, corner, out back) ? Vector3.Transform(seen, back) : null;
    }

    private SculptGuide? _guide;

    private SculptGuide Guide
        => _guide ??= new SculptGuide { Worn = () => _pieces.Where(p => !p.Item.Hidden.Contains(p.Key)) };

    /// <summary>The circle and square to show now, or null.</summary>
    private VitruvianFrame? FrameNow(SculptMesh mesh)
        => _viewPose == ViewerPose.Vitruvian && Settings.ShowPerfectFrame ? Guide.Frame(mesh, StillNow(), _poseNodes, _myShape) : null;

    /// <summary>The poses the view can show the body in.</summary>
    private void DrawStillPoseMenu()
    {
        using var menu = Im.Popup.Begin("##stillpose"u8);
        if (!menu)
            return;

        if (Im.Selectable("As made: for brushing"u8, _viewPose == null))
            _viewPose = null;
        CtrlHelper.AddHoverText("The pose the models were made in. Brushes work in this pose.");
        foreach (var pose in ViewerPose.All)
        {
            if (Im.Selectable(pose.Name, pose == _viewPose))
                _viewPose = pose;
            CtrlHelper.AddHoverText(pose.Help);
        }

        if (Im.Selectable("Vitruvian Man"u8, _viewPose == ViewerPose.Vitruvian))
        {
            // Straight from the front, or the circle would not be round.
            (_viewPose, _yaw, _pitch) = (ViewerPose.Vitruvian, 0f, 0f);
            Recenter();
        }
        CtrlHelper.AddHoverText(ViewerPose.Vitruvian.Help);

        using (Im.Disabled(_viewPose != ViewerPose.Vitruvian))
        {
            var shown = Settings.ShowPerfectFrame;
            if (CtrlHelper.Checkbox("Circle and square", ref shown))
            {
                Settings.ShowPerfectFrame = shown;
                _configuration.Save();
            }
        }
        CtrlHelper.AddHoverText("Untick this to hide them and keep the pose.");

        var unedited = Settings.ShowUneditedBody;
        if (CtrlHelper.Checkbox("Unedited body  NEW", ref unedited))
        {
            Settings.ShowUneditedBody = unedited;
            _shapeAgain = 0;
            _configuration.Save();
        }
    }

    /// <summary>How far above the skin the Shrinkwrap brush lays the clothes, in meters.</summary>
    private const float WrapGap = 0.0015f;

    private (SculptMesh Body, int Version, PointTree Tree, Vector3[] Places, Vector3[] Normals)? _wrapBody;

    /// <summary>Where a spot of this piece lies just above the skin, in the piece's own space.</summary>
    private Func<Vector3, Vector3?>? WrapTo(SculptPiece piece)
    {
        if (_mesh is not { } body)
            return null;

        if (_wrapBody is not { } known || known.Body != body || known.Version != _itemsVersion)
        {
            // Only the skin of the body: not hair, ears or the tail, which can lie over it.
            // What the clothes bring their own skin for, that skin counts, as it is what shows in the game.
            var givers = SkinGivers();
            var replaced = givers.Select(p => ReplacedBy(p.Key)).ToHashSet();
            var spots = body.Parts.Select((part, i) => (part, body.Models[i])).Where(p => p.part.Group == SculptGroup.Body && !replaced.Contains(p.Item2.Slot))
                .SelectMany(p => p.part.Indices).Distinct().ToArray();
            var places = spots.Select(s => body.Current[s]).ToList();
            var normals = spots.Select(s => body.Normals[s]).ToList();
            foreach (var shape in givers.Select(p => p.Shape).Where(s => s.Parts.Count > 1))
            {
                foreach (var s in shape.Parts[1].Indices.Distinct())
                {
                    places.Add(shape.Current[s]);
                    normals.Add(shape.Normals[s]);
                }
            }

            _wrapBody = known = (body, _itemsVersion, new PointTree(places.ToArray()), places.ToArray(), normals.ToArray());
        }

        var (place, gap) = (piece.Place, WrapGap);
        return spot =>
        {
            var world = place.Apply(spot);
            Span<int> near = stackalloc int[1];
            Span<float> square = stackalloc float[1];
            if (known.Tree.Nearest(world, 0.08f, near, square) == 0)
                return null;

            // On the skin's surface at the closest spot, then the gap out from it.
            var (on, normal) = (known.Places[near[0]], known.Normals[near[0]]);
            if (normal.LengthSquared() < 1e-8f)
                return null;

            normal = Vector3.Normalize(normal);
            var height = Vector3.Dot(world - on, normal);

            var goal = world - normal * height + normal * gap;
            return spot + place.Back(goal - world);
        };
    }

    /// <summary>One step of a stroke with the picked brush.</summary>
    private void Paint(SculptMesh mesh, Vector3? hit, Vector2 delta, in Matrix4x4 back, Vector3 toViewer, SculptGroup groups)
    {
        var limit = Settings.Limit * 0.001f;
        if (_tool == SculptTool.Grab)
        {
            if (delta == Vector2.Zero)
                return;

            var step = Vector3.TransformNormal(Vector3.TransformNormal(new Vector3(delta, 0f), back), _strokeBack);
            _grabMove += _shaping && _piece != null ? _piece.Place.Back(step) : step;
            mesh.Grab(_grabMove, limit);
            return;
        }

        if (hit is not { } goal)
            return;

        mesh.WrapTarget = _tool == SculptTool.Shrinkwrap && _shaping && _piece != null ? WrapTo(_piece) : null;

        // Shift smooths with any brush, and letting go goes on with the brush.
        var protect = _tool == SculptTool.Protect;
        var opposite = Im.Io.KeyControl;
        var tool = Im.Io.KeyShift && !protect ? SculptTool.Smooth : _tool switch
        {
            SculptTool.PullOut when opposite => SculptTool.PushIn,
            SculptTool.PushIn when opposite => SculptTool.PullOut,
            _ => _tool
        };

        // A slow frame should not make one big jump.
        var time = Math.Clamp(Im.Io.DeltaTime, 0f, 0.1f);
        var radius = Settings.BrushSize * 0.001f;
        var amount = MovesByDistance(tool) ? Settings.PullSpeed * 0.001f * time : Settings.SmoothStrength * 0.01f * time * 15f;
        // These two change the shape itself, so they go slower.
        if (tool is SculptTool.Pinch or SculptTool.Flatten)
            amount *= tool == SculptTool.Pinch ? opposite ? -0.2f : 0.2f : 0.4f;
        if (opposite && (tool is SculptTool.Puff or SculptTool.Crease))
            amount = -amount;

        // Fill the way since the last frame, so a fast stroke is a line and not a row of dots.
        var steps = Math.Clamp((int)MathF.Ceiling(Vector3.Distance(_lastHit, goal) / (radius * 0.3f)), 1, 6);
        for (var i = 1; i <= steps; i++)
        {
            var spot = Vector3.Lerp(_lastHit, goal, i / (float)steps);
            if (protect)
            {
                mesh.Protect(spot, mesh.FacingAt(spot, toViewer), radius, (opposite ? -amount : amount) / steps, Settings.Mirror, groups);
                continue;
            }

            mesh.Dab(tool, spot, mesh.FacingAt(spot, toViewer), radius, amount / steps, limit, Settings.Mirror, groups);
        }

        _lastHit = goal;
    }

    private Vector3 ToViewer()
    {
        var (sinY, cosY) = MathF.SinCos(_yaw);
        var (sinP, cosP) = MathF.SinCos(_pitch);
        return new Vector3(-sinY * cosP, sinP, cosY * cosP);
    }

    /// <summary>Puts the view so that what was just opened fits in it, or else the whole body.</summary>
    private void Frame(SculptMesh mesh, Vector2 size)
    {
        _frame = false;
        var low = new Vector3(float.MaxValue);
        var high = new Vector3(float.MinValue);
        // Look at what was just opened.
        var gear = _pieces.Where(p => _clothes.Find(_focus)?.Item == p.Item).ToList();
        foreach (var place in gear.SelectMany(p => p.Part.Positions))
            (low, high) = (Vector3.Min(low, place), Vector3.Max(high, place));
        if (gear.Count > 0)
            _focus = Guid.Empty;

        for (var v = 0; gear.Count == 0 && v < mesh.Base.Length; v++)
        {
            if ((mesh.Groups[v] & _shown) == 0)
                continue;

            low = Vector3.Min(low, mesh.Base[v]);
            high = Vector3.Max(high, mesh.Base[v]);
        }

        if (FrameNow(mesh) is { } circle)
        {
            var around = new Vector3(circle.Radius, circle.Radius, 0f);
            low = Vector3.Min(circle.CircleMiddle - around, circle.SquareLow);
            high = Vector3.Max(circle.CircleMiddle + around, circle.SquareLow + new Vector3(circle.Side, circle.Side, 0f));
        }

        if (low.X > high.X)
            return;

        _center = (low + high) * 0.5f;
        var extent = high - low;
        // Beside the ruler and above it, so it covers none of the body or the circle.
        _framedRuler = Settings.ShowRuler;
        var ruler = _framedRuler ? new Vector2(BodyGuide.RulerWidth, BodyGuide.RulerHeight) : Vector2.Zero;
        var room = size - ruler;
        _pan = _framedPan = new Vector2(ruler.X, -ruler.Y) * 0.5f;
        _scale = _framedScale = 0.92f * MathF.Min(room.X / MathF.Max(0.05f, MathF.Max(extent.X, extent.Z)), room.Y / MathF.Max(0.05f, extent.Y));
    }

}
