using System.Reflection;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using LunaWindow = Luna.Window;
using WindowSizeConstraints = Dalamud.Interface.Windowing.WindowSizeConstraints;

namespace NeuroStitch.UI;

/// <summary>The window: the menu on the left, the page that is open, the settings and the patch notes. The pages themselves are the other files in this folder.</summary>
public sealed class MainWindow : LunaWindow, IDisposable
{
    public enum Page
    {
        Edit,
        Stitch,
        Merge,
        Change,
        Emotes,
        Undo,
        Settings,
    }

    private static readonly Vector2 MinimumSize = new(700, 675);

    private readonly PluginConfiguration _configuration;
    private readonly ClothesView _view;
    private readonly MergeView _merge;
    private readonly ChangeView _change;
    private readonly EmoteView _emotes;
    private readonly UndoView _undo;
    private readonly MotionView _motion;
    private readonly Dalamud.Plugin.Services.IFramework _framework;
    private Page _page;
    private int _closed;
    private bool _disposed;
    private bool _notes;

    public static string Version
        => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? string.Empty;

    public MainWindow(PluginConfiguration configuration, ClothesView view, MergeView merge, ChangeView change, EmoteView emotes, MotionView motion, UndoView undo, Dalamud.Plugin.Services.IFramework framework)
        : base($"Neuro Stitch {Version}###NeuroStitchMain")
    {
        (_configuration, _view, _merge, _change, _emotes, _motion, _undo, _framework) = (configuration, view, merge, change, emotes, motion, undo, framework);
        IsOpen = configuration.UISettings.OpenWindowAtStart;
        BodyGuide.Imperial = configuration.Editor.RulerInInches;
    }

    public void Dispose()
        => _disposed = true;

    /// <summary>As big as the game is now. At the start of the game its window is often still small, and it can move to another screen later.</summary>
    public override void PreOpenCheck()
    {
        base.PreOpenCheck();
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = MinimumSize,
            MaximumSize = Vector2.Max(MinimumSize, Im.Viewport.Main.Size),
        };
    }

    /// <summary>The patch notes if there are new ones, else the menu and the open page.</summary>
    public override void Draw()
    {
        _notes |= PatchNotes.TakeUnread(_configuration, PatchNotes.Version);
        if (_notes)
        {
            DrawNotes();
            return;
        }

        DrawProblem();
        var scale = ImGuiHelpers.GlobalScale;
        var room = Im.ContentRegion.Available;
        // In a narrow window only the pictures, so the 3D view keeps its room.
        var tight = room.X < 1050f * scale;
        var narrow = tight || _configuration.UISettings.SmallMenu;
        var names = 0f;
        foreach (var name in (ReadOnlySpan<string>)["Edit clothes", "Merge mods", "Item & race", "Idles & dances", "Undo saves"])
            names = MathF.Max(names, Im.Font.CalculateSize(name).X);
        using (var menu = Im.Child.Begin("menu"u8, new Vector2(narrow ? 40f * scale : names + 58f * scale, room.Y), false))
        {
            if (menu)
                DrawMenu(narrow, !tight);
        }

        Im.Line.Same();
        using var content = Im.Child.Begin("page"u8, new Vector2(0, room.Y), false);
        if (!content)
            return;

        switch (_page)
        {
            case Page.Edit: _view.DrawEditPage(); break;
            case Page.Stitch: _view.DrawStitchPage(); break;
            case Page.Merge: _merge.Draw(); break;
            case Page.Change: _change.Draw(); break;
            case Page.Emotes:
                NeuroNews.Seen(_configuration, Page.Emotes);
                _emotes.Draw();
                break;
            case Page.Undo: _undo.Draw(); break;
            default: DrawSettings(); break;
        }
    }

    /// <summary>The patch notes, shown once after an update.</summary>
    private void DrawNotes()
    {
        NeuroStyle.Section($"New in {PatchNotes.Version}", "You see this only once.", NeuroStyle.Selected);
        var height = MathF.Max(1f, Im.ContentRegion.Available.Y - NeuroStyle.TallButton - 2 * Im.Style.ItemSpacing.Y);
        using (var list = Im.Child.Begin("patchnotes"u8, new Vector2(0, height), true))
        {
            if (list)
            {
                foreach (var line in PatchNotes.Lines)
                    Im.TextWrapped($"- {line}");
            }
        }

        if (NeuroStyle.Button("Got it", "notesread", NeuroStyle.Action, new Vector2(MathF.Max(Im.ContentRegion.Available.X, 1f), NeuroStyle.TallButton)))
            _notes = false;
    }

    /// <summary>The menu on the left. A new page needs a row here.</summary>
    private void DrawMenu(bool narrow, bool canChange)
    {
        DrawPageButton(Page.Edit, FontAwesomeIcon.PaintBrush, NeuroStyle.Selected, "Edit clothes", "Brush, move and hide parts of clothes, and make toggles.", narrow);
        DrawPageButton(Page.Stitch, FontAwesomeIcon.Cut, NeuroStyle.Clipboard, "Stitch", "Put pieces of different mods together into one new mod.", narrow);
        DrawPageButton(Page.Merge, FontAwesomeIcon.LayerGroup, NeuroStyle.Choice, "Merge mods", "Put a mod and its upscales together into one mod with options for all bodies.", narrow);
        DrawPageButton(Page.Change, FontAwesomeIcon.ExchangeAlt, NeuroStyle.View, "Item & race", "Put a whole mod on another item of the game, or make it work for more races.", narrow);
        DrawPageButton(Page.Emotes, FontAwesomeIcon.Music, NeuroStyle.Selected, "Idles & dances", "Pick in Penumbra which idle or dance of the game an animation mod plays on.", narrow);
        DrawPageButton(Page.Undo, FontAwesomeIcon.History, NeuroStyle.Peach, "Undo saves", "What Neuro Stitch saved in your mods. Put a mod back to how it was.", narrow);

        // At the bottom, away from the pages you work in.
        var bottom = Im.Cursor.Y + Im.ContentRegion.Available.Y - MenuRow - (canChange ? MenuRow + Im.Style.ItemSpacing.Y : 0f);
        if (bottom > Im.Cursor.Y)
            Im.Cursor.Y = bottom;
        DrawPageButton(Page.Settings, FontAwesomeIcon.Cog, new Vector4(0.74f, 0.72f, 0.81f, 1f), "Settings", "Settings of Neuro Stitch.", narrow);
        if (canChange)
            DrawMenuSize(narrow);
    }

    /// <summary>The last row: only the pictures, or the names too. Not in a narrow window, where the names never fit.</summary>
    private void DrawMenuSize(bool narrow)
    {
        var (icon, name, help) = narrow
            ? (FontAwesomeIcon.AngleDoubleRight, "Show names", "Makes this menu wide again.")
            : (FontAwesomeIcon.AngleDoubleLeft, "Hide names", "Makes this menu small, so there is more room for the rest.");
        if (!DrawMenuRow("menusize", icon, new Vector4(0.74f, 0.72f, 0.81f, 1f), name, help, false, narrow))
            return;

        _configuration.UISettings.SmallMenu = !narrow;
        _configuration.Save();
    }

    private static float MenuRow
        => MathF.Round(Im.Style.FrameHeight * 1.5f);

    /// <summary>A bar that tells something went wrong, until it was copied or put away.</summary>
    private static void DrawProblem()
    {
        if (!Problems.Unread)
            return;

        NeuroStyle.Problem("Something went wrong. Copy the problem and send it to the maker, then it can be fixed.");
        CopyProblem();
        Im.Line.Same();
        if (NeuroStyle.Button("Hide", "hideproblem", NeuroStyle.View, new Vector2(80f * ImGuiHelpers.GlobalScale, 0)))
            Problems.Unread = false;
    }

    private static void CopyProblem()
    {
        if (NeuroStyle.Button("Copy problem", "copyproblem", NeuroStyle.Clipboard, new Vector2(150f * ImGuiHelpers.GlobalScale, 0)))
        {
            Im.Clipboard.Set($"{Problems.Report(Version)}");
            Problems.Unread = false;
        }
        CtrlHelper.AddHoverText("Copies what went wrong, so you can paste it in a message.\nFolders and the name of your computer's user are left out. Names of mods can be in it.");
    }

    /// <summary>A row of the menu that opens a page.</summary>
    private void DrawPageButton(Page page, FontAwesomeIcon icon, Vector4 color, string name, string help, bool narrow)
    {
        if (!DrawMenuRow($"page{page}", icon, color, name, help, _page == page, narrow, NeuroNews.HasDot(_configuration, page)))
            return;

        if (page != _page)
            TurnTo(page);
    }

    /// <summary>Every way to another page goes through here: the menu and the commands.</summary>
    private void TurnTo(Page page)
    {
        // The other pages do not need these models.
        if (_page == Page.Emotes && page != _page)
            _motion.Clear();
        // Something can have been saved since the last time.
        if (page == Page.Undo)
            _undo.Refresh();
        _page = page;
    }

    /// <summary>One row of the menu. True if it was clicked.</summary>
    private static bool DrawMenuRow(string id, FontAwesomeIcon icon, Vector4 color, string name, string help, bool open, bool narrow, bool dot = false)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var start = Im.Cursor.ScreenPosition;
        var size = new Vector2(MathF.Max(1f, Im.ContentRegion.Available.X), MenuRow);
        var clicked = Im.InvisibleButton($"###{id}", size);
        var hovered = Im.Item.Hovered();
        CtrlHelper.AddHoverText(narrow ? $"{name}\n{help}" : help);
        var dl = Im.Window.DrawList;
        Rgba32 Paint(Vector4 c, float alpha)
            => new((byte)(c.X * 255), (byte)(c.Y * 255), (byte)(c.Z * 255), (byte)(alpha * 255));
        if (open || hovered)
            dl.Shape.RectangleFilled(start, start + size, open ? new Rgba32(0, 0, 0, 90) : Paint(Vector4.One, 0.06f), 6f * scale);
        if (open)
            dl.Shape.RectangleFilled(start + new Vector2(0f, 6f * scale), start + new Vector2(3f * scale, size.Y - 6f * scale), Paint(color, 1f), 2f * scale);
        NeuroStyle.Icon(icon, start + new Vector2(narrow ? size.X * 0.5f : 22f * scale, size.Y * 0.5f), color);
        if (dot)
            dl.Shape.CircleFilled(start + new Vector2(size.X - (narrow ? 8f : 12f) * scale, narrow ? 9f * scale : size.Y * 0.5f), 3.5f * scale, Paint(NeuroStyle.Selected, 1f));
        if (!narrow)
            dl.Text(start + new Vector2(42f * scale, MathF.Round((size.Y - Im.Style.TextHeight) * 0.5f)), Paint(open ? NeuroStyle.Bright : new Vector4(0.74f, 0.72f, 0.81f, 1f), 1f), name);
        return clicked;
    }

    /// <summary>The settings page.</summary>
    private void DrawSettings()
    {
        var ui = _configuration.UISettings;
        Setting("Open this window when the game starts", "You can always open it with /neurostitch or /nst.", ui.OpenWindowAtStart, on => ui.OpenWindowAtStart = on);
        Setting("Try on again after a restart", "What you were trying on is put on again the next time you start the game.", _configuration.Editor.ShowAfterRestart, on => _configuration.Editor.ShowAfterRestart = on);
        Setting("Delete without asking", "Delete buttons work on the first click. Off: they ask once more, which is safer.", ui.DeleteWithoutAsking, on => ui.DeleteWithoutAsking = on);
        DrawRulerUnit();
        Im.Line.Spacing();
        NeuroStyle.Section("3D views", "Stitch, Edit clothes and Idles & dances.", NeuroStyle.View);
        Setting("Show it in full color", "The real textures of your mods, with your skin, hair, eyes and dyes. Off: a grey body, which loads quicker.", ui.LookInColor, on => ui.LookInColor = on, true);
        Setting("Full detail", "Small prints and skin stay sharp when you zoom in. Needs full color. Loads slower, and can take 2 GB of memory while you look at it.",
            ui.LookInFullDetail, on => ui.LookInFullDetail = on, true);
        Setting("Draw on the graphics card", "A faster 3D view, also in Edit clothes. Takes a little of the card while the view moves. Turn it off if anything looks wrong.",
            ui.DrawOnCard, on =>
            {
                ui.DrawOnCard = on;
                Features.GpuRasterizer.Failure = null;
                Features.GpuRasterizer.Wanted = on;
                if (!on)
                    Features.GpuRasterizer.Stop();
            }, true);
        if (ui.DrawOnCard && Features.GpuRasterizer.Failure is { } failure)
            NeuroStyle.Note($"It did not work, so the processor draws: {failure}");
        DrawStudio();
        Setting("Show the unedited body", "Changes Edit clothes and Stitch only, not Idles & dances. Off: the body has your shape. On: the body as the models were made. You change your shape in the Neuro Bone Editor (NeuroTemplates) or Customize+.", _configuration.Editor.ShowUneditedBody, on => _configuration.Editor.ShowUneditedBody = on, true);
        Im.Line.Spacing();

        if (PatchNotes.Version.Length > 0 && NeuroStyle.Button($"What is new in {PatchNotes.Version}", "notes", NeuroStyle.Choice, new Vector2(260f * ImGuiHelpers.GlobalScale, 0)))
            _notes = true;

        NeuroStyle.Section("Something not working?", "Send this to the maker, with a few words about what you did.", NeuroStyle.Choice);
        using (Im.Id.Push("settings"u8))
            CopyProblem();

        NeuroStyle.Section("Good to know", string.Empty, NeuroStyle.Choice);
        NeuroStyle.Note("Only trying it on? Press Take it off again in Edit clothes and your normal clothes are back.");
        NeuroStyle.Note($"Saved in a mod? Then it stays, also without this plugin. To get the original back, press Undo saves, or open that mod in Penumbra and pick {Features.Sculpt.ModOptionWriter.Off} under \"{Features.Sculpt.ModOptionWriter.GroupName}\".");
    }

    /// <summary>The color of the box behind the body.</summary>
    private void DrawStudio()
    {
        // Cotton candy is for the dev build only.
        (int Studio, string Name)[] studios = _configuration.IsDev
            ? [(0, "Dark"), (5, "Grey gradient"), (6, "Purple night"), (7, "Cotton candy")]
            : [(0, "Dark"), (5, "Grey gradient"), (6, "Purple night")];
        var ui = _configuration.UISettings;
        NeuroStyle.Note("Studio behind the body.  NEW");
        Im.Item.SetNextWidth(220f * ImGuiHelpers.GlobalScale);
        // One that is not offered any more shows as the first one, which is also how it is drawn.
        using var combo = Im.Combo.Begin("##studio"u8, studios.FirstOrDefault(s => s.Studio == ui.Studio).Name ?? studios[0].Name);
        if (!combo)
            return;

        foreach (var (studio, name) in studios)
        {
            if (!Im.Selectable(name, studio == ui.Studio))
                continue;

            ui.Studio = studio;
            _configuration.Save();
        }
    }

    /// <summary>Centimeters, or feet and inches.</summary>
    private void DrawRulerUnit()
    {
        const string Cm = "Centimeters";
        const string Inches = "Feet and inches";
        var editor = _configuration.Editor;
        NeuroStyle.Note("The ruler next to the body counts in");
        Im.Item.SetNextWidth(220f * ImGuiHelpers.GlobalScale);
        using var combo = Im.Combo.Begin("##rulerUnit"u8, editor.RulerInInches ? Inches : Cm);
        if (!combo)
            return;

        foreach (var inches in new[] { false, true })
        {
            if (!Im.Selectable(inches ? Inches : Cm, inches == editor.RulerInInches))
                continue;

            BodyGuide.Imperial = editor.RulerInInches = inches;
            _configuration.Save();
        }
    }

    private void Setting(string name, string explanation, bool on, Action<bool> set, bool isNew = false, bool isDev = false)
    {
        if (NeuroStyle.Switch(name, explanation, ref on, isNew, isDev))
        {
            set(on);
            _configuration.Save();
        }
    }

    public void OpenSettings()
        => OpenPage(Page.Settings);

    public void OpenPage(Page page)
    {
        IsOpen = true;
        TurnTo(page);
    }

    /// <summary>Only opening the window starts blank. Going to another tab and back keeps everything.</summary>
    public override void OnOpen()
    {
        base.OnOpen();
        _view.StartBlank();
    }

    /// <summary>Closed for a moment: the 3D view lets go of all models.</summary>
    public override void OnClose()
    {
        base.OnClose();
        _notes = false;
        RestLater(++_closed);
    }

    private void RestLater(int closed)
        => _framework.RunOnTick(() =>
        {
            // Opened again meanwhile, so everything is needed.
            if (!_disposed && !IsOpen && closed == _closed && !(_motion.Clear() & _view.Rest()))
                RestLater(closed);
        }, TimeSpan.FromSeconds(10));
}
