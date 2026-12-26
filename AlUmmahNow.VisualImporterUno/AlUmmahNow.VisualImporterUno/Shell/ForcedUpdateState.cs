using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Updates;
using AlUmmahNow.VisualImporterUno.ViewModels;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>What the forced update screen says and offers, from the update and the import queue (<see cref="ForcedUpdateView"/> shows it).</summary>
/// <param name="Action">The first button's words</param>
/// <param name="Pauses">The first button pauses the imports before it restarts</param>
/// <param name="Working">The imports are being paused, or the app is about to restart</param>
/// <param name="Heading">How many are being imported now; empty when none is</param>
/// <param name="Files">The first of them (<see cref="Shown"/>), with what is done to each</param>
/// <param name="More">How many more there are; empty when all are shown</param>
internal sealed record ForcedUpdateState(string Action, bool ActionEnabled, bool Pauses, bool Working, string Status, string Heading, IReadOnlyList<(string Title, string Status)> Files, string More)
{
    /// <summary>More would push Quit out of a small window.</summary>
    public const int Shown = 3;

    /// <param name="items">The queue's files; none when nobody has opened the importer</param>
    /// <param name="busy">A step is running (<see cref="AppUpdates.IsBusy"/>)</param>
    /// <param name="allPaused">Pause all is on</param>
    /// <param name="working">A restart is under way (<see cref="PausedRestart.Working"/>)</param>
    /// <param name="last">How the last one asked for here went</param>
    public static ForcedUpdateState From(UpdateView view, IReadOnlyList<QueueItem> items, bool busy, bool allPaused, bool working, PausedRestartResult? last)
    {
        var ready = view.Stage == UpdateStage.Ready;
        // Also the ones being paused: each is here until its step has stopped
        var running = busy ? items.Where(i => i.CurrentStep?.Status == StepStatus.Running).ToList() : [];
        var status =
            working ? Loc.Get(busy ? "Update_ForcedPausing" : "Update_ForcedRestarting")
            : last == PausedRestartResult.OtherCopy ? Loc.Get("Update_ReadyOtherCopy")
            : last == PausedRestartResult.StillRunning && busy ? Loc.Get("Update_ForcedStillRunning")
            : last == PausedRestartResult.Refused ? Loc.Get("Update_ForcedRefused")
            : ready ? Loc.Get(busy ? "Update_ForcedPauseHint" : allPaused ? "Update_ForcedPaused" : "Update_ForcedReady")
            : busy && !view.DownloadOnly ? Loc.Get("Update_ForcedGoOn")
            : "";
        return new ForcedUpdateState(
            Loc.Get(working ? busy ? "Update_ForcedPausingAction" : "Update_ForcedRestarting"
                : ready ? busy ? "Update_SettingsPauseRestart" : "Update_RestartNow"
                : view.DownloadOnly ? "Update_Download" : "Update_Update"),
            !working && view.Stage != UpdateStage.Downloading,
            ready && busy,
            working,
            status,
            running.Count > 0 ? Loc.Plural("Update_ForcedRunning", running.Count) : "",
            running.Take(Shown).Select(i => (Loc.RightToLeftLine(BulkImportViewModel.TitleFor(i.Video.Metadata)), QueueRow.RunningStatus(i, i.CurrentStep!.Kind))).ToList(),
            running.Count > Shown ? Loc.Plural("Update_ForcedMore", running.Count - Shown) : "");
    }
}
