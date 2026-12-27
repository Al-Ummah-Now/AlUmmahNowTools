using System.Diagnostics;
using AlUmmahNow.ToolsCore.Import;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>How a restart that was asked for went.</summary>
public enum PausedRestartResult
{
    /// <summary>The app quits, and opens again on the new version.</summary>
    Restarting,
    /// <summary>Another copy of the app is open. Nothing was paused.</summary>
    OtherCopy,
    /// <summary>A step has not stopped in the time it has: the app goes on, and it can be tried again.</summary>
    StillRunning,
    /// <summary>The updater did not take it (<see cref="UpdateService.RestartNowAsync"/>).</summary>
    Refused,
}

/// <summary>
/// Restart now, and Pause all and restart, for every screen that offers them (the update notice, Settings, the forced update screen). Pausing is
/// the queue's own Pause all: running steps stop, what is done stays done, and each file keeps its step and how far its upload
/// came. The queue is saved like that before the app quits, and stays paused after the restart until it is resumed.
/// </summary>
public sealed class PausedRestart(Func<ImportQueue?> queue, Func<bool> busy, Func<bool> otherCopy, Func<Task<bool>> restart, TimeSpan? grace = null)
{
    private int _working;

    /// <summary>One is under way: every screen waits for it, also one built meanwhile (the language was changed).</summary>
    public bool Working => Volatile.Read(ref _working) == 1;

    /// <summary><see cref="Working"/> changed (on any thread).</summary>
    public event Action? Changed;

    /// <returns>null when one is already under way</returns>
    public async Task<PausedRestartResult?> RunAsync(bool pause)
    {
        if (Interlocked.CompareExchange(ref _working, 1, 0) != 0) return null;
        try
        {
            Changed?.Invoke();
            // Refused in any case: then nothing is paused for it
            if (otherCopy()) return PausedRestartResult.OtherCopy;
            if (pause && queue() is { } imports)
            {
                // It saves the whole queue
                await Task.Run(() => imports.PauseAll()).ConfigureAwait(false);
                var until = Stopwatch.StartNew();
                while (busy() && until.Elapsed < (grace ?? ImportQueue.StepStopGrace)) await Task.Delay(100).ConfigureAwait(false);
            }
            // It looks again by itself whether anything runs, and then refuses
            if (await restart().ConfigureAwait(false)) return PausedRestartResult.Restarting;
            return otherCopy() ? PausedRestartResult.OtherCopy : busy() ? PausedRestartResult.StillRunning : PausedRestartResult.Refused;
        }
        finally
        {
            Volatile.Write(ref _working, 0);
            Changed?.Invoke();
        }
    }
}
