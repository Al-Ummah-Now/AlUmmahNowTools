namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>
/// Reads something again as it changes, however often that is: at most twice a second and away from the window's thread, and
/// shows the last of it.
/// </summary>
/// <param name="post">Shows it on the window's thread; null (tests): everything happens at once</param>
internal sealed class Follower<T>(Func<T> read, Action<T> show, Action<Action>? post)
{
    private readonly object _gate = new();
    private bool _reading;
    private bool _again;

    public void Changed()
    {
        if (post is null)
        {
            show(read());
            return;
        }
        lock (_gate)
        {
            if (_reading) { _again = true; return; }
            _reading = true;
        }
        _ = ReadAsync();
    }

    private async Task ReadAsync()
    {
        while (true)
        {
            await Task.Delay(100).ConfigureAwait(false);
            try
            {
                var now = read();
                post!(() => show(now));
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "[Folders] What changed could not be read");
            }
            await Task.Delay(400).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_again) { _reading = false; return; }
                _again = false;
            }
        }
    }
}
