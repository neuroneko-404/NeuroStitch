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
        Settings,
    }

    private static readonly Vector2 MinimumSize = new(700, 675);

    private readonly PluginConfiguration _configuration;
    private readonly ClothesView _view;
    private readonly MergeView _merge;
    private readonly Dalamud.Plugin.Services.IFramework _framework;
    private Page _page;
    private int _closed;
    private bool _disposed;

    public static string Version
        => Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? string.Empty;

    public MainWindow(PluginConfiguration configuration, ClothesView view, MergeView merge, Dalamud.Plugin.Services.IFramework framework)
        : base($"Neuro Stitch {Version}###NeuroStitchMain")
    {
        (_configuration, _view, _merge, _framework) = (configuration, view, merge, framework);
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
        DrawPageButton(Page.Edit, "Edit clothes", "Brush, move and hide parts of clothes, and make toggles.");
        Im.Line.Same();
        DrawPageButton(Page.Stitch, "Stitch", "Put pieces of different mods together into one new mod.");
        Im.Line.Same();
        DrawPageButton(Page.Merge, "Merge mods", "Put a mod and its upscales together into one mod with options for all bodies.");
        Im.Line.Same();
        DrawPageButton(Page.Settings, "Settings", "Settings of Neuro Stitch.");
        Im.Separator();
        switch (_page)
        {
            case Page.Edit: _view.DrawEditPage(); break;
            case Page.Stitch: _view.DrawStitchPage(); break;
            case Page.Merge: _merge.Draw(); break;
            default: DrawSettings(); break;
        }
    }

    private void DrawPageButton(Page page, string name, string help)
    {
        if (NeuroStyle.Button(name, $"page{page}", _page == page ? NeuroStyle.Selected : NeuroStyle.Choice, new Vector2(130f * ImGuiHelpers.GlobalScale, NeuroStyle.TallButton)))
            _page = page;
        CtrlHelper.AddHoverText(help);
    }

    private void DrawSettings()
    {
        var ui = _configuration.UISettings;
        var open = ui.OpenWindowAtStart;
        if (CtrlHelper.Checkbox("Open this window when the game starts", ref open))
        {
            ui.OpenWindowAtStart = open;
            _configuration.Save();
        }

        var delete = ui.DeleteWithoutAsking;
        if (CtrlHelper.Checkbox("Delete without asking", ref delete))
        {
            ui.DeleteWithoutAsking = delete;
            _configuration.Save();
        }
        CtrlHelper.AddHoverText("On: delete buttons work on the first click.\nOff: they ask once more.");

        var again = _configuration.Editor.ShowAfterRestart;
        if (CtrlHelper.Checkbox("Try on again after a restart", ref again))
        {
            _configuration.Editor.ShowAfterRestart = again;
            _configuration.Save();
        }
        CtrlHelper.AddHoverText("On: clothes you are trying on are put on again the next time you start the game.");
        Im.Line.Spacing();
        NeuroStyle.Note("Open this window with /neurostitch.");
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
