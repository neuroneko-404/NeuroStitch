using System.Reflection;
using Dalamud.Interface.Utility;
using LunaWindow = Luna.Window;
using WindowSizeConstraints = Dalamud.Interface.Windowing.WindowSizeConstraints;

namespace NeuroStitch.UI;

public sealed class MainWindow : LunaWindow, IDisposable
{
    private enum Page
    {
        Edit,
        Stitch,
        Merge,
        Change,
        Undo,
        Settings,
    }

    private static readonly Vector2 MinimumSize = new(700, 675);

    private readonly PluginConfiguration _configuration;
    private readonly ClothesView _view;
    private readonly MergeView _merge;
    private readonly ChangeView _change;
    private readonly UndoView _undo;
    private readonly Dalamud.Plugin.Services.IFramework _framework;
    private Page _page;
    private int _closed;
    private bool _disposed;
    private bool _notes;

    public static string Version
        => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? string.Empty;

    public MainWindow(PluginConfiguration configuration, ClothesView view, MergeView merge, ChangeView change, UndoView undo, Dalamud.Plugin.Services.IFramework framework)
        : base($"Neuro Stitch {Version}###NeuroStitchMain")
    {
        (_configuration, _view, _merge, _change, _undo, _framework) = (configuration, view, merge, change, undo, framework);
        IsOpen = configuration.UISettings.OpenWindowAtStart;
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

    public override void Draw()
    {
        _notes |= PatchNotes.TakeUnread(_configuration, PatchNotes.Version);
        if (_notes)
        {
            DrawNotes();
            return;
        }

        DrawPageButton(Page.Edit, "Edit clothes", "Brush, move and hide parts of clothes, and make toggles.");
        Im.Line.Same();
        DrawPageButton(Page.Stitch, "Stitch", "Put pieces of different mods together into one new mod.");
        Im.Line.Same();
        DrawPageButton(Page.Merge, "Merge mods", "Put a mod and its upscales together into one mod with options for all bodies.");
        Im.Line.Same();
        DrawPageButton(Page.Change, "Item & race", "Put a whole mod on another item of the game, or make it work for more races.");
        Im.Line.Same();
        DrawPageButton(Page.Undo, "Undo saves", "What Neuro Stitch saved in your mods. Put a mod back to how it was.");
        Im.Line.Same();
        DrawPageButton(Page.Settings, "Settings", "Settings of Neuro Stitch.");
        DrawProblem();
        Im.Separator();
        switch (_page)
        {
            case Page.Edit: _view.DrawEditPage(); break;
            case Page.Stitch: _view.DrawStitchPage(); break;
            case Page.Merge: _merge.Draw(); break;
            case Page.Change: _change.Draw(); break;
            case Page.Undo: _undo.Draw(); break;
            default: DrawSettings(); break;
        }
    }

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

        if (NeuroStyle.Button("Got it", "notesread", NeuroStyle.Selected, new Vector2(MathF.Max(Im.ContentRegion.Available.X, 1f), NeuroStyle.TallButton)))
            _notes = false;
    }

    /// <summary>All of them fit next to each other, also in a small window.</summary>
    private static float PageButton
        => MathF.Max(1f, MathF.Min(130f * ImGuiHelpers.GlobalScale, MathF.Floor((Im.Window.Size.X - 2f * Im.Style.WindowPadding.X - 5f * Im.Style.ItemSpacing.X) / 6f)));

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

    private void DrawPageButton(Page page, string name, string help)
    {
        if (NeuroStyle.Button(name, $"page{page}", _page == page ? NeuroStyle.Selected : NeuroStyle.Choice, new Vector2(PageButton, NeuroStyle.TallButton)))
        {
            if (page == Page.Undo && _page != page)
                _undo.Refresh();
            _page = page;
        }

        CtrlHelper.AddHoverText(help);
    }

    private void DrawSettings()
    {
        var ui = _configuration.UISettings;
        Setting("Open this window when the game starts", "You can always open it with /neurostitch.", ui.OpenWindowAtStart, on => ui.OpenWindowAtStart = on);
        Setting("Try on again after a restart", "What you were trying on is put on again the next time you start the game.", _configuration.Editor.ShowAfterRestart, on => _configuration.Editor.ShowAfterRestart = on);
        Setting("Delete without asking", "Delete buttons work on the first click. Off: they ask once more, which is safer.", ui.DeleteWithoutAsking, on => ui.DeleteWithoutAsking = on);

        if (PatchNotes.Version.Length > 0 && NeuroStyle.Button($"What is new in {PatchNotes.Version}", "notes", NeuroStyle.Choice, new Vector2(260f * ImGuiHelpers.GlobalScale, 0)))
            _notes = true;

        NeuroStyle.Section("Something not working?", "Send this to the maker, with a few words about what you did.", NeuroStyle.Choice);
        using (Im.Id.Push("settings"u8))
            CopyProblem();

        NeuroStyle.Section("Good to know", string.Empty, NeuroStyle.Choice);
        NeuroStyle.Note("Neuro Stitch is experimental, so keep a backup of your mods.");
        NeuroStyle.Note("Only trying it on? Press Take it off again in Edit clothes and your normal clothes are back.");
        NeuroStyle.Note($"Saved in a mod? Then it stays, also without this plugin. To get the original back, press Undo saves, or open that mod in Penumbra and pick {Features.Sculpt.ModOptionWriter.Off} under \"{Features.Sculpt.ModOptionWriter.GroupName}\".");
    }

    private void Setting(string name, string explanation, bool on, Action<bool> set)
    {
        if (CtrlHelper.Checkbox(name, ref on))
        {
            set(on);
            _configuration.Save();
        }

        using (Im.Indent())
            NeuroStyle.Note(explanation);
        Im.Line.Spacing();
    }

    public void OpenSettings()
        => (IsOpen, _page) = (true, Page.Settings);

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
            if (!_disposed && !IsOpen && closed == _closed && !_view.Rest())
                RestLater(closed);
        }, TimeSpan.FromSeconds(10));
}
