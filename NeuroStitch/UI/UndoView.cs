using Dalamud.Interface.Utility;
using NeuroStitch.Features.Sculpt;

namespace NeuroStitch.UI;

/// <summary>The page with everything that was saved in mods, to take it back.</summary>
public sealed class UndoView(SculptLive live, ClothesView clothes, Logger logger)
{
    private List<ModHistory.Entry> _saves = [];
    private (string Place, long Until) _sure;
    private string _message = string.Empty;
    private bool _wrong;

    public void Refresh()
    {
        (_message, _sure) = (string.Empty, default);
        Load();
    }

    /// <summary>Reads the list of saves.</summary>
    private void Load()
    {
        try
        {
            _saves = live.Saves();
        }
        catch (Exception ex)
        {
            _saves = [];
            (_message, _wrong) = ("The list could not be read.", true);
            logger.Problem($"Listing the saves failed: {ex}");
        }
    }

    /// <summary>The list with an undo button for each save.</summary>
    public void Draw()
    {
        NeuroStyle.Section("Undo saves", "What Neuro Stitch saved in your mods, the newest first.", NeuroStyle.Choice);
        NeuroStyle.Note($"Undo puts the mod back to how it was just before that save. You can undo the undo too. The last {ModHistory.Most} saves of every mod are kept.");
        if (_message.Length > 0)
        {
            if (_wrong)
                NeuroStyle.Problem(_message);
            else
                Im.TextWrapped(_message);
        }

        if (_saves.Count == 0)
        {
            NeuroStyle.Note("Nothing here yet. From now on, everything you save in a mod is listed here.");
            return;
        }

        using var list = Im.Child.Begin("saves"u8, new Vector2(0, 0), true);
        if (!list)
            return;

        foreach (var save in _saves)
        {
            using var id = Im.Id.Push(save.Place);
            var sure = _sure.Place == save.Place && Environment.TickCount64 < _sure.Until;
            using (Im.Disabled(clothes.IsBusy))
            {
                if (NeuroStyle.Button(sure ? "Sure?" : "Undo", "undo", sure ? NeuroStyle.Selected : NeuroStyle.Choice, new Vector2(80f * ImGuiHelpers.GlobalScale, 0)))
                {
                    if (Undo(save, sure))
                        break;
                }
            }
            CtrlHelper.AddHoverText("Puts this mod back to how it was before this save.\nSaves that came after it go too.");
            Im.Line.Same();
            Im.Text(save.Name);
            using (Im.Indent())
                NeuroStyle.Note($"{save.What}, {When(save.Time)}");
        }
    }

    private static string When(DateTime time)
        => time.Date == DateTime.Today ? $"today {time:HH:mm}" : time.Date == DateTime.Today.AddDays(-1) ? $"yesterday {time:HH:mm}" : $"{time:yyyy-MM-dd HH:mm}";

    /// <returns>Whether the list is new now.</returns>
    private bool Undo(ModHistory.Entry save, bool sure)
    {
        try
        {
            if (live.FindSources(out var problem) is not { } sources)
            {
                (_message, _wrong) = (problem, true);
                return false;
            }

            // Only the last save can be taken back without losing anything else.
            if (!sure && !SculptLive.IsNewest(sources, save) && Directory.Exists(Path.Combine(sources.ModFolder, save.Mod)))
            {
                _sure = (save.Place, Environment.TickCount64 + 6000);
                (_message, _wrong) = ($"\"{save.Name}\" was changed after this save, here or in Penumbra. Those changes go too. Click again if that is fine.", false);
                return false;
            }

            _sure = default;
            (var done, _message) = live.UndoSave(sources, save);
            _wrong = !done;
            if (done)
                clothes.ModChanged(save.Mod);
        }
        catch (Exception ex)
        {
            (_message, _wrong) = ("Undo did not work.", true);
            logger.Problem($"Taking back a save of {save.Mod} failed: {ex}");
        }

        Load();
        return true;
    }
}
