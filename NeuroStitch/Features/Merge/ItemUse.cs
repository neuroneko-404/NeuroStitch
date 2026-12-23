using System.Threading.Tasks;
using NeuroStitch.UI;

namespace NeuroStitch.Features.Merge;

/// <summary>Knows which items of the game are used by a mod already, so a list can show only the free ones.</summary>
public sealed class ItemUse(MergeLive live, Logger logger)
{
    private Task<Dictionary<string, List<string>>?>? _looking;
    private Dictionary<string, List<string>> _used = [];
    private Dictionary<string, string> _names = [];
    private bool _onlyFree = true;

    /// <summary>Whether all mods were looked through at least once.</summary>
    public bool Known { get; private set; }

    public bool OnlyFree
        => _onlyFree;

    /// <summary>Looks through all mods again, in the background. Main thread only.</summary>
    public void Look()
    {
        if (_looking != null)
            return;

        try
        {
            var (root, mods) = (live.ModRoot, live.Mods());
            _names = mods;
            _looking = Task.Run(() =>
            {
                try
                {
                    return ModMover.UsedItems(root, mods.Keys);
                }
                catch (Exception ex)
                {
                    logger.Problem($"Looking which items are free failed: {ex}");
                    return null;
                }
            });
        }
        catch (Exception ex)
        {
            logger.Problem($"Asking for the mods to find free items failed: {ex}");
        }
    }

    private void Take()
    {
        if (_looking is not { IsCompleted: true } looking)
            return;

        _looking = null;
        if (looking.Result is { } used)
            (_used, Known) = (used, true);
    }

    /// <summary>The names of the mods that change an item already.</summary>
    /// <param name="slot">As in the names of models, or "gls" for glasses.</param>
    public List<string> By(string id, string slot)
    {
        Take();
        return _used.GetValueOrDefault($"{id}_{(slot == "gls" ? "met" : slot)}")?.Select(f => _names.GetValueOrDefault(f, f)).ToList() ?? [];
    }

    public void DrawTick()
    {
        Take();
        CtrlHelper.Checkbox("Only free items", ref _onlyFree);
        CtrlHelper.AddHoverText("Shows only items that none of your mods change yet, so nothing gets in the way.\nMods that are off count too.");
    }
}
