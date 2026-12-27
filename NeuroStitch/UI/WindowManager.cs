using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Plugin.Services;

namespace NeuroStitch.UI;

/// <summary>Opens the window: from the plugin list, and with the commands in the chat.</summary>
public sealed class WindowManager : IDisposable
{
    private static readonly string[] Commands = ["/neurostitch", "/nst"];

    /// <summary>What can be typed behind the command to open a page.</summary>
    private static readonly (string Word, MainWindow.Page Page)[] Pages =
    [
        ("edit", MainWindow.Page.Edit),
        ("stitch", MainWindow.Page.Stitch),
        ("merge", MainWindow.Page.Merge),
        ("item", MainWindow.Page.Change),
        ("idles", MainWindow.Page.Emotes),
        ("undo", MainWindow.Page.Undo),
        ("settings", MainWindow.Page.Settings),
    ];

    private readonly IUiBuilder _ui;
    private readonly WindowSystem _windows;
    private readonly ICommandManager _commands;
    private readonly MainWindow _window;

    /// <summary>Adds the window and the commands. Dispose has to take all of it away again.</summary>
    public WindowManager(WindowSystem windows, IUiBuilder ui, ICommandManager commands, MainWindow window)
    {
        (_ui, _commands, _window) = (ui, commands, window);
        windows.AddWindow(window);
        // Draw the windows from here, so the own colors can go around them.
        _windows = windows;
        windows.Dispose();
        ui.Draw += Draw;
        ui.OpenMainUi += window.Toggle;
        ui.OpenConfigUi += window.OpenSettings;
        commands.AddHandler(Commands[0], new CommandInfo(OnCommand)
        {
            HelpMessage = "Opens or closes Neuro Stitch. /nst edit, stitch, merge, item, idles, undo or settings opens that page.",
        });
        commands.AddHandler(Commands[1], new CommandInfo(OnCommand) { HelpMessage = $"The same as {Commands[0]}." });
    }

    /// <summary>With the name of a page it opens that page, with anything else the window opens or closes.</summary>
    private void OnCommand(string command, string arguments)
    {
        var word = arguments.Trim();
        foreach (var (name, page) in Pages)
        {
            if (!string.Equals(word, name, StringComparison.OrdinalIgnoreCase))
                continue;

            _window.OpenPage(page);
            return;
        }

        _window.Toggle();
    }

    private void Draw()
    {
        if (!ImSharpConfiguration.IsInitialized)
            return;

        using var colors = NeuroTheme.Push();
        ((Dalamud.Interface.Windowing.WindowSystem)_windows).Draw();
    }

    public void Dispose()
    {
        _ui.Draw -= Draw;
        foreach (var command in Commands)
            _commands.RemoveHandler(command);
        _ui.OpenMainUi -= _window.Toggle;
        _ui.OpenConfigUi -= _window.OpenSettings;
    }
}
