using Dalamud.Plugin;
using NeuroStitch.Features.Sculpt;
using NeuroStitch.UI;

namespace NeuroStitch;

public sealed class Plugin : IDalamudPlugin
{
    private readonly ServiceManager? _services;

    public static readonly MainLogger Logger = new("NeuroStitch");

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        try
        {
            _services = new ServiceManager(Logger, "Neuro Stitch")
                .AddExistingService(Logger)
                .AddSingleton<PluginConfiguration>()
                .AddSingleton<ClothesStore>()
                .AddSingleton<SculptLive>()
                .AddSingleton<ClothesView>()
                .AddSingleton<Features.Merge.MergeLive>()
                .AddSingleton<MergeView>()
                .AddSingleton<Features.Merge.ItemUse>()
                .AddSingleton<ChangeView>()
                .AddSingleton<MotionView>()
                .AddSingleton<EmoteView>()
                .AddSingleton<UndoView>()
                .AddSingleton<MainWindow>()
                .AddSingleton<WindowManager>();
            _services.AddDalamudServices(pluginInterface);
            _services.AddIServices(typeof(MessageService).Assembly);
            _services.BuildProvider();
            _ = _services.GetService<ImSharpDalamudContext>();
            _services.EnsureRequiredServices();
            _services.GetService<WindowManager>();
            Logger.Information($"Neuro Stitch {MainWindow.Version} started");
        }
        catch (Exception ex)
        {
            Logger.Problem($"Neuro Stitch could not start: {ex}");
            Dispose();
            throw;
        }
    }

    public void Dispose()
        => _services?.Dispose();
}
