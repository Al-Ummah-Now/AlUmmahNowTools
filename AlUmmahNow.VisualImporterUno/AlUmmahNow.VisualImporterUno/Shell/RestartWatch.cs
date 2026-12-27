using Microsoft.UI.Dispatching;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>What a restart for an update depends on.</summary>
/// <param name="Busy">An import step is running (<see cref="AppUpdates.IsBusy"/>)</param>
/// <param name="OtherCopy">Another copy of the app is open</param>
/// <param name="Working">A restart is under way (<see cref="AppUpdates.IsRestarting"/>)</param>
internal readonly record struct RestartConditions(bool Busy, bool OtherCopy, bool Working);

/// <summary>
/// Follows <see cref="RestartConditions"/> while a screen offers a restart. It looks twice a second and does not subscribe to the
/// queue: the queue may start after the screen, is another one after a change of environment, and tells of every percent of every file.
/// </summary>
internal sealed class RestartWatch(Func<bool> busy, Func<bool> otherCopy, Func<bool> working)
{
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(500);
    /// <summary>Looking for another copy goes through the computer's processes: less often, and not on the window's thread.</summary>
    private const int LooksPerCopyLook = 10;

    private DispatcherQueueTimer? _timer;
    private Action? _changed;
    private volatile bool _otherCopy;
    private bool _wasIdle;
    private int _looks;

    public static RestartWatch ForApp() => new(AppUpdates.IsBusy, () => AppUpdates.Service?.OtherCopyRunning == true, () => AppUpdates.IsRestarting);

    public RestartConditions Now { get; private set; }

    /// <summary>Looks once now, then until <see cref="Stop"/>; <paramref name="changed"/> is called on the window's thread. Nothing when it runs already.</summary>
    public void Start(DispatcherQueue dispatcher, Action changed)
    {
        if (_timer?.IsRunning == true) return;
        Begin();
        _changed = changed;
        if (_timer is null)
        {
            _timer = dispatcher.CreateTimer();
            _timer.Interval = Every;
            _timer.Tick += (_, _) =>
            {
                if (++_looks % LooksPerCopyLook == 0) _ = Task.Run(LookForCopy);
                if (Look()) _changed?.Invoke();
            };
        }
        _timer.Start();
    }

    public void Stop() => _timer?.Stop();

    /// <summary>The first look: as it is.</summary>
    internal void Begin()
    {
        LookForCopy();
        var isBusy = busy();
        _wasIdle = !isBusy;
        Now = new(isBusy, _otherCopy, working());
    }

    internal void LookForCopy() => _otherCopy = otherCopy();

    /// <returns>Something changed since the last look</returns>
    internal bool Look()
    {
        var isBusy = busy();
        // Between two steps nothing runs for a moment: idle is what two looks in a row have seen
        var seen = new RestartConditions(isBusy || (Now.Busy && !_wasIdle), _otherCopy, working());
        _wasIdle = !isBusy;
        if (seen == Now) return false;
        Now = seen;
        return true;
    }
}
