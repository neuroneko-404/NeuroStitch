using System.Threading.Tasks;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using NeuroStitch.Features;
using NeuroStitch.Features.Merge;
using NeuroStitch.Features.Sculpt;
using Penumbra.GameData.Enums;

namespace NeuroStitch.UI;

/// <summary>Your character in a window, that does an animation of a mod. The character in the game does not move.</summary>
public sealed class MotionView(SculptLive live, ITextureProvider textures, PluginConfiguration configuration, Logger logger) : IDisposable
{
    private readonly PosedPicture<object> _picture = new("NeuroStitch motion");
    private readonly ViewerPartsMenu _menu = new() { ClothesShown = true };
    private readonly List<BoneNode> _nodes = [];
    private readonly BodyColors _colors = live.NewColors();

    private List<ViewerModelPart> _parts = [];
    private List<(HeldWeapon Held, ViewerModelPart Part)> _weapons = [];
    private bool _weaponShown;
    // Your bone scaling, asked again every second, and a number that changes with it.
    private Dictionary<string, ViewerBoneEdit> _shape = new();
    private long _shapeAgain;
    private int _shapeKey;
    private Task<(List<ViewerModelPart> Parts, List<(HeldWeapon, ViewerModelPart)> Weapons)>? _loading;
    private int _models;
    private int _body;
    private long _bodyAgain;

    private string _shown = string.Empty;
    private PapMotion? _motion;
    private string _problem = string.Empty;
    private float _time;
    private long _last;
    private bool _paused;
    private long _again;

    private float _yaw = 0.35f;
    private float _pitch;
    private float _zoom = 1f;
    private Vector2 _pan;
    private Vector2 _mouse;

    /// <summary>Nothing is loaded before the user asks for it.</summary>
    public bool On { get; private set; }

    public void Toggle()
    {
        On = !On;
        (_shown, _motion, _problem) = (string.Empty, null, string.Empty);
        if (!On)
            Clear();
    }

    /// <summary>Lets go of all models. They are loaded again when they are needed.</summary>
    /// <returns>False while a picture is still being drawn.</returns>
    public bool Clear()
    {
        (_shown, _motion) = (string.Empty, null);
        if (!_picture.Release())
            return false;

        (_parts, _weapons, _models, _loading) = ([], [], 0, null);
        return true;
    }

    /// <summary>The view with its buttons. Loads the body and the animation when they are not the right ones yet.</summary>
    public void Draw(EmoteMover.Animation animation, string mod, Func<string, string> nameOf)
    {
        var scale = ImGuiHelpers.GlobalScale;
        LoadBody();
        if (Environment.TickCount64 >= _shapeAgain)
        {
            _shapeAgain = Environment.TickCount64 + 1000;
            _shape = live.ReadShape();
            var hash = new HashCode();
            foreach (var (bone, edit) in _shape)
            {
                hash.Add(bone);
                hash.Add(edit);
            }

            _shapeKey = hash.ToHashCode();
        }

        _colors.Update(() => _parts.Concat(_weapons.Select(w => w.Part)).Select(p => new BodyColors.Piece(p)), live.OwnAddress, configuration.ColorNow, configuration.UISettings.LookInFullDetail);
        var key = $"{mod}|{animation.Number}|{_models}";
        // Too early, such as right after a teleport: look again in a moment.
        if (_problem == PapMotion.NotLoaded && Environment.TickCount64 > _again)
            _shown = string.Empty;
        if (_parts.Count > 0 && _shown != key)
        {
            _shown = key;
            LoadMotion(animation, nameOf);
        }

        // In the dev build the small button for the background comes after the three.
        var taken = configuration.IsDev ? 30f * scale + Im.Style.ItemSpacing.X : 0f;
        var third = new Vector2(MathF.Max(1f, MathF.Floor((Im.ContentRegion.Available.X - 2f * Im.Style.ItemSpacing.X - taken) / 3f)), 0);
        if (NeuroStyle.Button(_paused ? "Play" : "Pause", "motionplay", NeuroStyle.Choice, third))
            _paused = !_paused;
        Im.Line.Same();
        if (NeuroStyle.Button("Clothes", "motionclothes", _menu.ClothesShown ? NeuroStyle.Selected : NeuroStyle.Choice, third))
            _menu.ClothesShown = !_menu.ClothesShown;
        Im.Line.Same();
        using (Im.Disabled(_weapons.Count == 0))
        {
            if (NeuroStyle.Button("Weapon", "motionweapon", _weaponShown ? NeuroStyle.Selected : NeuroStyle.Choice, third))
                _weaponShown = !_weaponShown;
        }
        CtrlHelper.AddHoverText(_weapons.Count == 0 ? "You have no weapon in the game now." : "Shows the weapon you have now, drawn. For idles and moves with a weapon in the hand.");
        if (configuration.IsDev)
        {
            Im.Line.Same();
            if (BodyGuide.StudioButton(configuration.UISettings.Studio, 0f) is { } studio)
            {
                configuration.UISettings.Studio = studio;
                configuration.Save();
            }
        }

        var text = 3f * Im.Style.TextHeight + 3f * Im.Style.ItemSpacing.Y;
        var size = new Vector2(MathF.Max(80f * scale, Im.ContentRegion.Available.X), MathF.Max(120f * scale, Im.ContentRegion.Available.Y - text));
        Im.InvisibleButton("##motion"u8, size);
        var (min, max) = (Im.Item.Bounds.Minimum, Im.Item.Bounds.Maximum);
        Turn(Im.Item.Hovered(), Im.Item.Active);
        var dl = Im.Window.DrawList;
        using (dl.PushClipRect(new global::ImSharp.Rectangle(min, max), true))
        {
            configuration.DrawStudio(dl, min, max, 4f * scale);
            if (_motion != null)
                DrawPicture(_motion, min, size);
        }

        NeuroStyle.Note(_problem.Length > 0 ? _problem : _motion == null ? "Loading..." : "Drag turns, right-drag moves, scroll zooms.");
    }

    /// <summary>Turns the view with the mouse.</summary>
    private void Turn(bool hovered, bool held)
    {
        var mouse = Im.Mouse.Position;
        var delta = mouse - _mouse;
        _mouse = mouse;
        if (held)
        {
            _yaw -= delta.X * 0.01f;
            _pitch = Math.Clamp(_pitch + delta.Y * 0.01f, -1.5f, 1.5f);
        }

        if (!hovered)
            return;

        if (Im.Mouse.IsDown(MouseButton.Right))
            _pan += delta;
        if (Im.Io.MouseWheel is var wheel && wheel != 0)
            _zoom = Math.Clamp(_zoom * MathF.Pow(1.12f, wheel), 0.3f, 12f);
    }

    private (Vector3 Low, Vector3 High) _room;

    /// <summary>Goes on in the animation by the time that passed, and shows the body at that moment.</summary>
    private void DrawPicture(PapMotion motion, Vector2 min, Vector2 size)
    {
        var now = Environment.TickCount64;
        if (!_paused && _last != 0 && motion.Duration > 0)
            _time = (_time + Math.Min(now - _last, 200) * 0.001f) % motion.Duration;
        _last = now;

        try
        {
            var room = _room.High - _room.Low;
            var fit = MathF.Min(size.X / MathF.Max(0.3f, MathF.Sqrt(room.X * room.X + room.Z * room.Z)), size.Y / MathF.Max(0.3f, room.Y)) * _zoom;
            var view = ClothesView.MeshViewMatrix((_room.Low + _room.High) * 0.5f, _yaw, _pitch) * Matrix4x4.CreateScale(fit, -fit, fit)
                * Matrix4x4.CreateTranslation(size.X * 0.5f + _pan.X, size.Y * 0.5f + _pan.Y, 0f);
            var (width, height) = (Math.Clamp((int)MathF.Ceiling(size.X), 1, 4096), Math.Clamp((int)MathF.Ceiling(size.Y), 1, 4096));
            var key = HashCode.Combine(_time, _shown, view, width, height, _menu.Key, HashCode.Combine(_body, _weaponShown, _colors.Version, _shapeKey));
            _picture.Update(textures, key, () =>
            {
                var weapons = _weaponShown ? _weapons : [];
                var skins = motion.SkinsAt(_time, _nodes, weapons.Select(w => w.Held).ToList(), _shape);
                // Without its bone a weapon would stand in the middle.
                var parts = _parts.Where(p => _menu.IsShown(p, _parts)).Concat(weapons.Where(w => skins.ContainsKey(w.Held.Key)).Select(w => w.Part)).ToList();
                return new PosedPicture<object>.Scene(parts, skins, view, width, height, _menu.Now(), 0, this);
            });
            _picture.Show(min);
        }
        catch (Exception ex)
        {
            (_motion, _problem) = (null, "Your character could not be drawn.");
            logger.Problem($"Drawing an animation failed: {ex}");
        }
    }

    /// <summary>The models of the character, and again when it wears something else.</summary>
    private void LoadBody()
    {
        if (_loading is { IsCompleted: true } done)
        {
            _loading = null;
            if (done.Exception is { } ex)
            {
                _problem = "Your character could not be loaded.";
                logger.Problem($"Loading the body for an animation failed: {ex}");
            }
            else
            {
                (_parts, _weapons, _shown) = (done.Result.Parts, done.Result.Weapons, string.Empty);
                _body++;
            }
        }

        var models = live.ModelsKey();
        if (_loading != null || models == 0 || models == _models || Environment.TickCount64 < _bodyAgain)
            return;

        // When it does not work now, it is tried again in a moment.
        _bodyAgain = Environment.TickCount64 + 2000;
        try
        {
            live.ReadShownParts();
            if (live.FindSources(out _problem) is not { } sources)
                return;

            _models = models;
            // Weapons and tools are not worn but held, so they go to the hands.
            var worn = sources.Worn.Where(w => ((string[])["chara/human/", "chara/equipment/", "chara/accessory/"]).Any(f => w.GamePath.StartsWith(f, StringComparison.OrdinalIgnoreCase))).ToList();
            var list = $"chara/xls/attachOffset/c{sources.Race:D4}.atch";
            var table = live.InGame(list) ? live.ReadFile(live.Resolve(list), list) : null;
            _loading = Task.Run(() => ModelMeshLoader.Load(worn, sources.Body, live.ReadFile, sources.Deformer, sources.Race, sources.BoneParents, sources.Files).Parts is var parts
                ? (parts, LoadWeapons(sources.Worn.Where(w => HeldWeapon.IsWeapon(w.GamePath)), table)) : default);
        }
        catch (Exception ex)
        {
            _problem = "Could not ask Penumbra for your models. Is it loaded?";
            logger.Problem($"Finding the body for an animation failed: {ex}");
        }
    }

    /// <summary>The weapons the character has, and how they are held.</summary>
    private List<(HeldWeapon, ViewerModelPart)> LoadWeapons(IEnumerable<(string Resolved, string GamePath)> files, byte[]? table)
    {
        var found = new List<(HeldWeapon, ViewerModelPart)>();
        try
        {
            var places = table == null ? null : new Penumbra.GameData.Files.AtchFile(table);
            foreach (var (resolved, gamePath) in files)
            {
                if (HeldWeapon.Of(gamePath, places) is not { } held || live.ReadFile(resolved, gamePath) is not { Length: > 0 } bytes || ModelMeshLoader.ReadModel(bytes, gamePath, shown: ModelMeshLoader.ShownNow(resolved)) is not { } part)
                    continue;

                held.Hang(part);
                part.PrepareShades();
                found.Add((held, part));
            }
        }
        catch (Exception ex)
        {
            // The character can be shown without it.
            logger.Problem($"Loading the weapon for an animation failed: {ex}");
        }

        return found;
    }

    /// <summary>Reads the animation from the mod and lets the game unpack it.</summary>
    private void LoadMotion(EmoteMover.Animation animation, Func<string, string> nameOf)
    {
        (_motion, _problem, _time, _last) = (null, string.Empty, 0, 0);
        try
        {
            var race = live.OwnRace;
            // The file the game would take: of the race itself, or else of the one its animations come from.
            var from = ((GenderRace)race).Dependencies().Select(r => (ushort)r).FirstOrDefault(animation.Files.ContainsKey);
            if (from == 0)
                from = animation.Files.Keys.FirstOrDefault();
            if (from == 0 || !live.ReadSkeleton(_nodes))
            {
                (_problem, _again) = (from == 0 ? "This animation can not be shown." : PapMotion.NotLoaded, Environment.TickCount64 + 1000);
                return;
            }

            var pap = File.ReadAllBytes(animation.Files[from]);
            var names = PapNames.Of(pap) ?? [];
            logger.Debug($"Showing {Path.GetFileName(animation.Files[from])}");
            (_motion, _problem) = live.ReadMotion(pap, Math.Max(0, names.IndexOf(nameOf(animation.On.Key))));
            _again = Environment.TickCount64 + 1000;
            if (_motion == null)
                return;

            _room = _motion.Room();
            (_zoom, _pan) = (1f, Vector2.Zero);
        }
        catch (Exception ex)
        {
            (_motion, _problem) = (null, "This animation can not be shown.");
            logger.Problem($"Reading an animation to show failed: {ex}");
        }
    }

    public void Dispose()
    {
        _picture.Dispose();
        _colors.Dispose();
    }
}
