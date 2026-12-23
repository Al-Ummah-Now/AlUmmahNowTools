using System.Net.NetworkInformation;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using Microsoft.UI.Xaml;
using Serilog;
using SkiaSharp;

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
    private readonly WidgetPictures _pictures = new();
    /// <summary>The periods chosen on the Widgets page for widgets that are not on the desktop yet</summary>
    private readonly Dictionary<WidgetKind, int> _previewDays = [];
    /// <summary>What was on the desktop before the last ready layout</summary>
    private List<WidgetEntry>? _undo;
    private readonly Timer _watch;
    private LocalImports _imports = LocalImports.None;
    private int _picturesCome;
    private WidgetAway _away;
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
        _pictures.Came += () =>
        {
            Interlocked.Increment(ref _picturesCome);
            Tell();
        };
        // The import queue says every percent of every file; the widget shows only how many there are
        _watch = new Timer(_ => LookAtImports(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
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
            // A ready layout, or some or all of them at one size: "calm", "everything", "large", "medium:users,visits,costs"
            var (first, named) = (on.Split(':')[0], on.Contains(':') ? on.Split(':')[1].Split(',') : Enum.GetNames<WidgetKind>());
            if (Enum.TryParse<WidgetLayout>(first, ignoreCase: true, out var layout)) board.Widgets.AddRange(WidgetLayouts.Of(layout, MainScreen(), IconsAtRight));
            else
                foreach (var name in named)
                    if (Enum.TryParse<WidgetKind>(name, ignoreCase: true, out var kind))
                        board.Widgets.Add(new WidgetEntry { Kind = kind, Size = Enum.TryParse<WidgetSize>(first, ignoreCase: true, out var asked) ? asked : WidgetSize.Medium });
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
        if (b.Find(kind) is null) b.Widgets.Add(new WidgetEntry { Kind = kind, Size = size, Days = _previewDays.TryGetValue(kind, out var days) ? days : null });
        // Adding one is asking to see it
        b.Hidden = false;
        _undo = null;
    });

    public void Remove(WidgetKind kind) => Change(b =>
    {
        b.Widgets.RemoveAll(w => w.Kind == kind);
        _undo = null;
    });

    public void Resize(WidgetKind kind, WidgetSize size) => Change(b => { if (b.Find(kind) is { } w) w.Size = size; });

    /// <summary>The period of its figures, also for one that is only looked at on the page.</summary>
    public void SetDays(WidgetKind kind, int days) => Change(b =>
    {
        _previewDays[kind] = days;
        if (b.Find(kind) is { } w) w.Days = days;
    });

    public int DaysOf(WidgetKind kind)
    {
        lock (_gate) return _board.Find(kind)?.Ask.Days ?? (_previewDays.TryGetValue(kind, out var days) ? days : WidgetAsk.UsualDays(kind));
    }

    public void Move(WidgetKind kind, WidgetSpot spot) => Change(b => { if (b.Find(kind) is { } w) w.Spot = spot; });

    /// <summary>How often all of them are brought up to date. It applies at once.</summary>
    public void SetPace(WidgetPace pace) => Change(b => b.Pace = pace);

    /// <summary>A ready layout in place of what is on the desktop; <see cref="Undo"/> brings that back.</summary>
    public void Apply(WidgetLayout layout)
    {
        var entries = WidgetLayouts.Of(layout, MainScreen(), IconsAtRight);
        Change(b =>
        {
            // Two layouts one after the other: Undo leads back to what the person had made
            _undo ??= b.Widgets.ConvertAll(w => w.Copy());
            foreach (var entry in entries) entry.Days = b.Find(entry.Kind)?.Days;
            b.Widgets = [.. entries];
            b.Hidden = false;
        });
    }

    public bool CanUndo { get { lock (_gate) return _undo is not null; } }

    public void Undo() => Change(b =>
    {
        if (_undo is null) return;
        (b.Widgets, _undo) = (_undo, null);
    });

    /// <summary>A right to left Windows keeps its icons on the right.</summary>
    internal static bool IconsAtRight => System.Globalization.CultureInfo.InstalledUICulture.TextInfo.IsRightToLeft;

    private static ScreenArea MainScreen()
    {
        if (OperatingSystem.IsWindows() && DesktopWidgets.Screens() is { Count: > 0 } screens) return WidgetPlacer.Main(screens);
        return new ScreenArea("", new PixelBox(0, 0, 2560, 1392), 1, true);
    }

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
                    _board.Widgets.Select(w => new ScenePiece(w.Kind, w.Size, w.Ask.Days, w.Spot)).ToList(),
                    Feed.Current, _shell.Session.Environment.Kind, _shell.Preferences.EffectiveTheme(DeviceIsDark()) == ToolsTheme.Dark, _board.Opacity / 100f,
                    _board.Hidden, _board.Locked, _board.ClickThrough, _board.OnTop)
                {
                    Pace = _board.Pace, Imports = _imports, Pictures = PictureOf, PicturesCome = _picturesCome,
                };
        }
    }

    private SKImage? PictureOf(string id) => _shell.Demo is not null ? WidgetDemo.Picture(id) : _pictures.Get(_shell.Session.Environment.VideosSite, id);

    private void LookAtImports()
    {
        if (_ended || (!_pageOpen && Read(b => b.Hidden || b.Find(WidgetKind.Jobs) is null))) return;
        LocalImports seen;
        try
        {
            seen = _shell.Demo is not null ? WidgetDemo.Imports(WidgetDemo.State)
                : ImportWorkspace.IfStarted is { } workspace ? new LocalImports(ImportWorkspace.ActiveFiles, workspace.Queue.Items.Count(i => i.Phase == ItemPhase.Failed)) : LocalImports.None;
        }
        catch (InvalidOperationException)
        {
            // The list changed while it was read: it is looked at again in a moment
            return;
        }
        if (seen == _imports) return;
        _imports = seen;
        Tell();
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
        var (any, hidden, pace, asks) = Read(b => (b.Widgets.Count > 0, b.Hidden, b.Pace, b.Widgets.ConvertAll(w => w.Ask)));
        if (_pageOpen)
            foreach (var kind in Enum.GetValues<WidgetKind>())
                if (asks.All(a => a.Kind != kind)) asks.Add(new WidgetAsk(kind, DaysOf(kind)) { Preview = true });
        Feed.Pace = pace;
        Feed.Want(asks);
        Feed.Run(_pageOpen || (any && !hidden && _away == WidgetAway.None));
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
        _watch.Dispose();
        Feed.Dispose();
        if (OperatingSystem.IsWindows()) _desktop?.Dispose();
        _pictures.Dispose();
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

    /// <summary>Nobody can see them, or somebody can again: then what fell due meanwhile is asked for at once.</summary>
    public void Away(WidgetAway why, bool away)
    {
        lock (_gate)
        {
            var next = away ? _away | why : _away & ~why;
            if (next == _away) return;
            _away = next;
        }
        Log.Information("[Widgets] Kept from sight by: {Why}", _away);
        Tell();
    }

    public void Do(WidgetKind kind, WidgetAction action, string? page = null)
    {
        switch (action)
        {
            case WidgetAction.Refresh:
                Refresh();
                break;
            case WidgetAction.OpenInAdmin:
                OpenInAdmin(PageOf(kind));
                break;
            case WidgetAction.OpenPage when page is not null:
                OpenInAdmin(page);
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

    private static string PageOf(WidgetKind kind) => kind switch
    {
        WidgetKind.Users => "/users",
        WidgetKind.Visits => "/analytics",
        WidgetKind.Attention => "/dashboard",
        WidgetKind.Health => "/status",
        WidgetKind.Live => "/live-streaming/sessions",
        WidgetKind.Playback => "/analytics/playback",
        WidgetKind.Videos or WidgetKind.Content => "/videos",
        WidgetKind.Jobs => "/operations/jobs",
        WidgetKind.Newsletter => "/newsletter/subscribers",
        _ => "/costs",
    };

    private void OpenInAdmin(string page)
    {
        if (_shell.Session.Environment.AdminSite is not { } site) return;
        try
        {
            if (_shell.Demo is null) new ShellBrowserLauncher().Open(new Uri(site, page));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warning("[Widgets] The browser did not open: {Why}", ex.Message);
        }
    }

    /// <summary>From one page of the app to the other, for the links between them.</summary>
    public void OpenPage(bool widgets) => OnWindow(window =>
    {
        if (window is not MainWindow main) return;
        if (widgets) main.NavigateToWidgets();
        else main.NavigateToSettingsView();
    });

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
