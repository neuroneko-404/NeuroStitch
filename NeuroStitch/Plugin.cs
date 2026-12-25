using Dalamud.Plugin;
using NeuroStitch.Features.Sculpt;
using NeuroStitch.UI;

namespace NeuroStitch;

/// <summary>
/// The start of the plugin. Every service and page is made here, once, and gets what it needs through its constructor.
/// A new page has to be added to the list below, and to <see cref="MainWindow"/>.
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    private readonly ServiceManager? _services;

    public static readonly MainLogger Logger = new("NeuroStitch");

    /// <summary>If anything here fails, all that was made is cleaned up and Dalamud shows that the plugin could not load.</summary>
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
            // Drawing on the graphics card is still only in the dev build.
            var configuration = _services.GetService<PluginConfiguration>();
            Features.GpuRasterizer.Failed = e => Logger.Problem($"Drawing on the graphics card stopped, the processor draws again: {e}");
            Features.GpuRasterizer.Wanted = configuration.IsDev && configuration.UISettings.DrawOnCard;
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
    {
        _services?.Dispose();
        Features.GpuRasterizer.Wanted = false; // So a picture still being drawn does not open the card again.
        Features.GpuRasterizer.Stop();
    }
}
