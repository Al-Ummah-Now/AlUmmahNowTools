using System.Net.NetworkInformation;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using Microsoft.UI.Xaml;
using Serilog;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// The app's desktop widgets: what was chosen (<see cref="WidgetBoard"/>), the one feed they all read, and, on Windows, their
/// windows and tray icon. The Widgets page and the widgets' own menus change the board here; whatever changes it, both show it.
/// </summary>
internal sealed class WidgetService : IWidgetCommands
{
    private readonly ShellState _shell;
    private readonly string? _path;
    private readonly object _gate = new();
    private readonly WidgetBoard _board;
    private DesktopWidgets? _desktop;
    private Window? _window;
    private bool _pageOpen;
    private bool _told;
    private bool _ended;

    private WidgetService(ShellState shell, WidgetBoard board, string? path)
    {
        _shell = shell;
        _board = board;
        _path = path;
        Feed = new WidgetFeed(log: message => Log.Information("[Widgets] {Message}", message));
        Feed.Use(shell.Session);
        Feed.Changed += (_, _) => Tell();
        shell.Changed += (_, _) =>
        {
            Feed.Use(shell.Session);
            Tell();
        };
        shell.ThemeChanged += (_, _) => Tell();
        shell.LanguageChanged += (_, _) => Tell();
        NetworkChange.NetworkAddressChanged += (_, _) => { if (Feed.Current.Problem == WidgetProblem.Offline) Wake(); };
    }

    public static WidgetService? Current { get; private set; }

    /// <summary>Only Windows has a desktop these windows can live on. Elsewhere the page is not in the menu.</summary>
    public static bool Supported => OperatingSystem.IsWindows();

    /// <summary>The page is also in review frames taken on other systems.</summary>
    public static bool PageShown => Supported || Environment.GetEnvironmentVariable("TOOLS_DEMO") == "1";

    public WidgetFeed Feed { get; }

    /// <summary>The board or the figures changed. Any thread.</summary>
    public event EventHandler? Changed;

    /// <param name="window">Closing it leaves the widgets on; the tray icon brings it back</param>
    public static WidgetService Start(ShellState shell, Window window)
    {
        var demo = shell.Demo is not null;
        // A demo run never touches this computer's own widgets: it has a file of its own, or none
        var path = demo ? Environment.GetEnvironmentVariable("TOOLS_DEMO_WIDGET_BOARD") : WidgetBoard.DefaultPath;
        var board = string.IsNullOrEmpty(path) ? new WidgetBoard() : WidgetBoard.Load(path);
        if (demo && Environment.GetEnvironmentVariable("TOOLS_DEMO_WIDGETS_ON") is { Length: > 0 } on && board.Widgets.Count == 0)
        {
            var size = Enum.TryParse<WidgetSize>(on, ignoreCase: true, out var asked) ? asked : WidgetSize.Medium;
            foreach (var kind in Enum.GetValues<WidgetKind>())
                board.Widgets.Add(new WidgetEntry { Kind = kind, Size = WidgetBoard.SizesOf(kind).Contains(size) ? size : WidgetSize.Medium });
        }
        var service = Current = new WidgetService(shell, board, string.IsNullOrEmpty(path) ? null : path) { _window = window };
        service.Tell();
        return service;
    }

    public T Read<T>(Func<WidgetBoard, T> read)
    {
        lock (_gate) return read(_board);
    }

    /// <summary>The main window may close and leave the app running: there are widgets, and a tray icon to come back by.</summary>
    public bool KeepsRunning => !_ended && _desktop is not null && Read(b => b.Widgets.Count > 0);

    // ---- The board ----

    private void Change(Action<WidgetBoard> change)
    {
        lock (_gate)
        {
            change(_board);
            if (_path is not null)
            {
                try { _board.Save(_path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warning(ex, "[Widgets] Could not save the widgets' places"); }
            }
        }
        Tell();
    }

    public void Add(WidgetKind kind, WidgetSize size = WidgetSize.Medium) => Change(b =>
    {
        if (b.Find(kind) is null) b.Widgets.Add(new WidgetEntry { Kind = kind, Size = size });
        // Adding one is asking to see it
        b.Hidden = false;
    });

    public void Remove(WidgetKind kind) => Change(b => b.Widgets.RemoveAll(w => w.Kind == kind));

    public void Resize(WidgetKind kind, WidgetSize size) => Change(b => { if (b.Find(kind) is { } w) w.Size = size; });

    public void Move(WidgetKind kind, WidgetSpot spot) => Change(b => { if (b.Find(kind) is { } w) w.Spot = spot; });

    public void SetOpacity(int percent) => Change(b => b.Opacity = Math.Clamp(percent, WidgetBoard.LeastOpacity, 100));

    /// <summary>Every widget goes back to the first free place, in order.</summary>
    public void PlaceAgain() => Change(b => b.Widgets.ForEach(w => w.Spot = null));

    public void Set(WidgetSwitch which, bool on) => Change(b =>
    {
        switch (which)
        {
            case WidgetSwitch.Hidden: b.Hidden = on; break;
            case WidgetSwitch.Locked: b.Locked = on; break;
            case WidgetSwitch.ClickThrough: b.ClickThrough = on; break;
            case WidgetSwitch.OnTop: b.OnTop = on; break;
        }
    });

    // ---- The desktop ----

    public WidgetScene Scene
    {
        get
        {
            lock (_gate)
                return new WidgetScene(
                    _board.Widgets.OrderBy(w => w.Kind).Select(w => new ScenePiece(w.Kind, w.Size, w.Spot)).ToList(),
                    Feed.Current, _shell.Session.Environment.Kind, _shell.Preferences.EffectiveTheme(DeviceIsDark()) == ToolsTheme.Dark, _board.Opacity / 100f,
                    _board.Hidden, _board.Locked, _board.ClickThrough, _board.OnTop);
        }
    }

    private static bool DeviceIsDark()
    {
        if (!OperatingSystem.IsWindows()) return true;
        // Read here and not from the app's resources: this also runs on the widgets' thread
        return Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
    }

    /// <summary>The page is open: it shows live figures, also before the first widget is on the desktop.</summary>
    public void PageOpen(bool open)
    {
        _pageOpen = open;
        Tell();
    }

    private void Tell()
    {
        if (_ended) return;
        var (any, hidden) = Read(b => (b.Widgets.Count > 0, b.Hidden));
        Feed.Run((any && !hidden) || _pageOpen);
        if (OperatingSystem.IsWindows())
        {
            lock (_gate)
            {
                if (any && _desktop is null) _desktop = new DesktopWidgets(this);
            }
            _desktop?.Sync();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The app is ending: the windows and the tray icon go first.</summary>
    public void End()
    {
        if (_ended) return;
        _ended = true;
        Feed.Dispose();
        if (OperatingSystem.IsWindows()) _desktop?.Dispose();
    }

    /// <summary>The main window was closed and the widgets stay: said once, so nobody thinks the app is gone or cannot be ended.</summary>
    public void MainWindowClosed()
    {
        if (_told || !OperatingSystem.IsWindows()) return;
        _told = true;
        _desktop?.Say(Loc.Get("WidgetTray_StillOn_Title"), Loc.Get("WidgetTray_StillOn_Body"));
    }

    // ---- What the widgets ask for ----

    public void Refresh() => _ = Feed.RefreshAsync();

    public void Wake() => _ = Feed.WakeAsync();

    public void Do(WidgetKind kind, WidgetAction action)
    {
        switch (action)
        {
            case WidgetAction.Refresh:
                Refresh();
                break;
            case WidgetAction.OpenInAdmin:
                OpenInAdmin(kind);
                break;
            case WidgetAction.SignIn:
                OpenTools(widgetsPage: false);
                // The browser opens at once; the window shows that it is waited for
                if (_shell.Session.State == SessionState.SignedOut) _ = _shell.Session.SignInAsync();
                // Signed in as far as the app knew, and refused: the check ends that sign-in, and the window asks for a new one
                else if (_shell.Session.State == SessionState.Staff) _ = _shell.Session.CheckAsync();
                break;
        }
    }

    private void OpenInAdmin(WidgetKind kind)
    {
        if (_shell.Session.Environment.AdminSite is not { } site) return;
        var page = new Uri(site, kind switch { WidgetKind.Users => "/users", WidgetKind.Visits => "/analytics", _ => "/costs" });
        try
        {
            if (_shell.Demo is null) new ShellBrowserLauncher().Open(page);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warning("[Widgets] The browser did not open: {Why}", ex.Message);
        }
    }

    public void OpenTools(bool widgetsPage) => OnWindow(window =>
    {
        WindowFront.Show(window);
        if (widgetsPage) (window as MainWindow)?.NavigateToWidgets();
    });

    public void Quit() => OnWindow(window =>
    {
        // The question about running imports is asked in the window
        if (ImportWorkspace.ActiveFiles > 0) WindowFront.Show(window);
        _ = AppQuit.RequestQuitAsync("the tray icon");
    });

    private void OnWindow(Action<Window> act)
    {
        if (_window is not { } window) return;
        window.DispatcherQueue.TryEnqueue(() =>
        {
            try { act(window); }
            catch (Exception ex) { Log.Error(ex, "[Widgets] The window could not be shown"); }
        });
    }
}
