using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Penumbra.Api.Enums;
using Penumbra.Api.IpcSubscribers;

namespace NeuroStitch.Features.Merge;

/// <summary>What merging needs from Penumbra. Everything here has to run on the main thread of the game.</summary>
public sealed class MergeLive(IDalamudPluginInterface pi, IObjectTable objects, Logger logger)
{
    public string ModRoot
        => new GetModDirectory(pi).Invoke();

    /// <summary>The folder and name of every mod.</summary>
    public Dictionary<string, string> Mods()
        => new GetModList(pi).Invoke();

    /// <summary>The collection of the character, or the one that is open in Penumbra when there is no character.</summary>
    private Guid Collection()
    {
        if (objects.LocalPlayer is { } player && new GetCollectionForObject(pi).Invoke(player.ObjectIndex) is (true, _, var own))
            return own.Id;

        return new GetCollection(pi).Invoke(ApiCollectionType.Current)?.Id ?? Guid.Empty;
    }

    /// <summary>The mods that are turned on for the character, with the options that are picked in them.</summary>
    public Dictionary<string, Dictionary<string, List<string>>> TurnedOn()
        => new GetAllModSettings(pi).Invoke(Collection()) is (PenumbraApiEc.Success, { } all)
            ? all.Where(m => m.Value.Item1).ToDictionary(m => m.Key, m => m.Value.Item3)
            : [];

    /// <summary>A mod with what is chosen in it now.</summary>
    public ModMerger.Source SourceOf(string modRoot, string folder, string name)
    {
        var (answer, settings) = new GetCurrentModSettings(pi).Invoke(Collection(), folder);
        return answer == PenumbraApiEc.Success && settings is { } found
            ? new ModMerger.Source(Path.Combine(modRoot, folder), name, found.Item1, found.Item3.ToDictionary(o => o.Key, o => o.Value.ToList()))
            : new ModMerger.Source(Path.Combine(modRoot, folder), name);
    }

    /// <summary>Gives the new mod to Penumbra. It is turned on if one of the mods it was made from is on, and goes above them.</summary>
    /// <returns>Whether it is on now, and what to tell the user if something went wrong.</returns>
    public (bool On, string Problem) Add(string folder, IReadOnlyList<string> from)
    {
        var added = new AddMod(pi).Invoke(folder);
        if (added != PenumbraApiEc.Success)
        {
            logger.Problem($"Penumbra did not add {folder}: {added}");
            return (false, $"The mod was written, but Penumbra did not add it ({added}). Press Rediscover in Penumbra to find it.");
        }

        var collection = Collection();
        var (on, priority) = (false, 0);
        foreach (var mod in from)
        {
            if (new GetCurrentModSettings(pi).Invoke(collection, mod).Item2 is not { } settings)
                continue;

            on |= settings.Item1;
            priority = Math.Max(priority, settings.Item2 + 1);
        }

        if (!on)
            return (false, string.Empty);

        var enabled = new TrySetMod(pi).Invoke(collection, folder, true);
        new TrySetModPriority(pi).Invoke(collection, folder, priority);
        if (enabled is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged))
        {
            logger.Problem($"Penumbra did not turn {folder} on: {enabled}");
            return (false, $"The mod is in Penumbra, but it could not be turned on ({enabled}). Turn it on in Penumbra.");
        }

        Redraw();
        return (true, string.Empty);
    }

    /// <summary>Turns mods off. They stay in Penumbra.</summary>
    /// <returns>The folders that could not be turned off.</returns>
    public List<string> TurnOff(IEnumerable<string> folders)
    {
        var collection = Collection();
        var failed = folders.Where(f => new TrySetMod(pi).Invoke(collection, f, false) is not (PenumbraApiEc.Success or PenumbraApiEc.NothingChanged)).ToList();
        Redraw();
        return failed;
    }

    private void Redraw()
    {
        if (objects.LocalPlayer is { } player)
            new RedrawObject(pi).Invoke(player.ObjectIndex);
    }
}
