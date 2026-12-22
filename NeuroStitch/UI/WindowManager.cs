using Dalamud.Game.Command;
using Dalamud.Interface;
using Dalamud.Plugin.Services;

namespace NeuroStitch.UI;

public sealed class WindowManager : IDisposable
{
    private const string Command = "/neurostitch";

    private readonly IUiBuilder _ui;
    private readonly ICommandManager _commands;
    private readonly MainWindow _window;

    public WindowManager(WindowSystem windows, IUiBuilder ui, ICommandManager commands, MainWindow window)
    {
        (_ui, _commands, _window) = (ui, commands, window);
        windows.AddWindow(window);
        ui.OpenMainUi += window.Toggle;
        ui.OpenConfigUi += window.OpenSettings;
        commands.AddHandler(Command, new CommandInfo((_, _) => window.Toggle()) { HelpMessage = "Opens or closes Neuro Stitch." });
    }

    public void Dispose()
    {
        _commands.RemoveHandler(Command);
        _ui.OpenMainUi -= _window.Toggle;
        _ui.OpenConfigUi -= _window.OpenSettings;
    }
}
