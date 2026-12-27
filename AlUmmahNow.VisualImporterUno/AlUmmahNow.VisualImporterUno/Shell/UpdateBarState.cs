using AlUmmahNow.ToolsCore.Updates;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>What the update notice says and offers (<see cref="UpdateBar"/> shows it).</summary>
/// <param name="Action">The button's words; null when there is nothing to press</param>
/// <param name="Pauses">The button pauses the imports before it restarts</param>
internal sealed record UpdateBarState(string Text, string? Action = null, bool ActionEnabled = true, bool Pauses = false)
{
    /// <param name="now">What a restart depends on, as last seen</param>
    /// <param name="last">How the last restart asked for here went</param>
    public static UpdateBarState From(UpdateView view, RestartConditions now, PausedRestartResult? last) => view.Stage switch
    {
        UpdateStage.Available => new(Loc.Get("Update_AvailableLabel"), Loc.Get(view.DownloadOnly ? "Update_Download" : "Update_Update")),
        UpdateStage.Downloading => new(Loc.Format("Update_Downloading", Loc.Percent((view.Progress ?? 0) * 100))),
        UpdateStage.Ready when now.Working => now.Busy
            ? new(Loc.Get("Update_ForcedPausing"), Loc.Get("Update_ForcedPausingAction"), ActionEnabled: false)
            : new(Loc.Get("Update_ForcedRestarting"), Loc.Get("Update_ForcedRestarting"), ActionEnabled: false),
        UpdateStage.Ready => new(
            Loc.Get(now.OtherCopy ? "Update_ReadyOtherCopy"
                : last == PausedRestartResult.StillRunning && now.Busy ? "Update_ForcedStillRunning"
                : last == PausedRestartResult.Refused ? "Update_ForcedRefused"
                : now.Busy ? "Update_ReadyBusy" : "Update_Ready"),
            Loc.Get(now.Busy ? "Update_SettingsPauseRestart" : "Update_RestartNow"),
            Pauses: now.Busy),
        UpdateStage.RequiredSoon => new(Loc.Get("Update_RequiredSoon")),
        _ => new(string.Empty),
    };
}
