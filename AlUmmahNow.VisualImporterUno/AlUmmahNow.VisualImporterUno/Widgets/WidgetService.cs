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
    /// <summary>The preset that was changed by hand, the My layout which that replaced, and the screen chosen for it then</summary>
    private (WidgetPreset Preset, List<WidgetEntry> Kept, string? Screen)? _undo;
    private IReadOnlyList<ScreenArea> _screens;
    /// <summary>This computer has never had a board: the first preset comes once somebody is signed in</summary>
    private bool _first;
    private readonly Timer _watch;
    private LocalImports _imports = LocalImports.None;
    private int _picturesCome;
    private WidgetAway _away;
    private bool _pageOpen;
    private bool _told;
    private bool _ended;

    private WidgetService(ShellState shell, WidgetBoard board, IReadOnlyList<ScreenArea> screens, string? path)
    {
        _screens = screens;
        _shell = shell;
        _board = board;
        _path = path;
        Feed = new WidgetFeed(log: message => Log.Information("[Widgets] {Message}", message));
        Feed.Use(shell.Session);
        Feed.Changed += (_, _) => Tell();
        shell.Changed += (_, _) =>
        {
            Feed.Use(shell.Session);
            if (!StartFirst()) Tell();
        };
        shell.ThemeChanged += (_, _) => Tell();
        shell.LanguageChanged += (_, _) => Tell();
        _pictures.Came += () =>
        {
            Interlocked.Increment(ref _picturesCome);
            Tell();
        };
        // The import queue says every percent of every file; the widget shows only how many there are
        _watch = new Timer(_ => Look(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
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
        var first = !string.IsNullOrEmpty(path) && !File.Exists(path);
        var screens = Monitors.Now() is { Count: > 0 } found ? found : [WidgetScreenPicture.Usual];
        if (demo && !first && Environment.GetEnvironmentVariable("TOOLS_DEMO_WIDGETS_ON") is { Length: > 0 } on && board.Widgets.Count == 0)
        {
            // A preset, or some or all of them at one size: "all", "critical", "large", "medium:users,visits,costs"
            var (what, named) = (on.Split(':')[0], on.Contains(':') ? on.Split(':')[1].Split(',') : Enum.GetNames<WidgetKind>());
            if (Enum.TryParse<WidgetPreset>(what, ignoreCase: true, out var preset)) board.Choose(preset, WidgetScreens.Chosen(board.Screen, screens), IconsAtRight);
            else
                foreach (var name in named)
                    if (Enum.TryParse<WidgetKind>(name, ignoreCase: true, out var kind))
                        board.Widgets.Add(new WidgetEntry { Kind = kind, Size = Enum.TryParse<WidgetSize>(what, ignoreCase: true, out var asked) ? asked : WidgetSize.Medium });
        }
        // The screen may be another one than when the app was last open
        board.Adopt(screens);
        board.Fit(WidgetScreens.Chosen(board.Screen, screens), IconsAtRight);
        // A screen chosen already, for the pictures of it
        if (demo && Environment.GetEnvironmentVariable("TOOLS_DEMO_WIDGETS_SCREEN") is { Length: > 0 } chosen) board.ChooseScreen(chosen, screens, IconsAtRight);
        var service = Current = new WidgetService(shell, board, screens, string.IsNullOrEmpty(path) ? null : path) { _window = window, _first = Supported && first };
        if (!service.StartFirst()) service.Tell();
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
            _first = false;
            change(_board);
            Save();
        }
        Tell();
    }

    private void Save()
    {
        if (_path is null) return;
        try { _board.Save(_path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warning(ex, "[Widgets] Could not save the widgets' places"); }
    }

    /// <summary>
    /// The first start: this computer gets <see cref="WidgetPresets.First"/> when an admin is signed in, not before, as every widget
    /// would only ask to sign in. Said once by the tray icon. Somebody who takes them away is never given them again.
    /// </summary>
    private bool StartFirst()
    {
        lock (_gate)
        {
            if (!_first || _shell.Session.State != SessionState.Staff) return false;
            _first = false;
        }
        Choose(WidgetPresets.First);
        if (OperatingSystem.IsWindows()) _desktop?.Say(Loc.Get("WidgetTray_First_Title"), Loc.Get("WidgetTray_First_Body"));
        return true;
    }

    public void Add(WidgetKind kind, WidgetSize size = WidgetSize.Medium) => Change(b =>
    {
        if (b.Find(kind) is null)
        {
            ByHand(b);
            b.Widgets.Add(new WidgetEntry { Kind = kind, Size = size, Days = b.DaysOf(kind) });
        }
        // Adding one is asking to see it
        b.Hidden = false;
    });

    public void Remove(WidgetKind kind) => Change(b =>
    {
        if (b.Find(kind) is not { } w) return;
        ByHand(b);
        b.Widgets.Remove(w);
    });

    public void Resize(WidgetKind kind, WidgetSize size)
    {
        var fits = true;
        Change(b =>
        {
            if (b.Find(kind) is not { } w || w.Size == size || !(fits = Fits(b, w, size))) return;
            ByHand(b);
            w.Size = size;
        });
        if (!fits) Say("Widgets_Full_Title", Loc.Format("Widgets_Full_Size", Loc.Get("Widget_Label_" + kind)));
    }

    /// <summary>Whether its screen has room for it at another size, with the others where they are. One that waits for room may always try.</summary>
    private bool Fits(WidgetBoard board, WidgetEntry widget, WidgetSize size)
    {
        var boxes = board.Boxes(board.Widgets, _screens, IconsAtRight);
        if (boxes[board.Widgets.IndexOf(widget)] is not { } now) return true;
        var own = WidgetPlacer.ScreenOf(now, _screens);
        var spot = widget.Spot is { } saved && WidgetScreens.Chosen(saved.Screen, _screens) == own ? saved : WidgetPlacer.SpotOf(now, [own]);
        return WidgetPlacer.Lay(board.Widgets.Zip(boxes, (w, box) => w == widget ? (size, spot, null) : (w.Size, w.Spot, box)).ToList(), [own], IconsAtRight, own)[board.Widgets.IndexOf(widget)] is not null;
    }

    /// <summary>From the tray icon, when there is one.</summary>
    private void Say(string title, string text)
    {
        if (OperatingSystem.IsWindows()) _desktop?.Say(Loc.Get(title), text);
    }

    /// <summary>A person changes the arrangement: a preset becomes My layout. If that replaces an earlier one, <see cref="Undo"/> brings it back.</summary>
    private void ByHand(WidgetBoard board)
    {
        if (board.Preset == WidgetPreset.Mine) return;
        _undo = board.Kept is { } kept ? (board.Preset, kept, board.Screen) : null;
        board.MakeMine();
    }

    /// <summary>The period of its figures, also for one that is only looked at on the page.</summary>
    public void SetDays(WidgetKind kind, int days) => Change(b => b.SetDays(kind, days));

    public int DaysOf(WidgetKind kind)
    {
        lock (_gate) return _board.DaysOf(kind) ?? WidgetAsk.UsualDays(kind);
    }

    public void Move(WidgetKind kind, WidgetSpot spot, bool byHand) => Change(b =>
    {
        if (b.Find(kind) is not { } w || WidgetSpot.Same(w.Spot, spot)) return;
        // Only a person makes a preset their own: where the system has to put one elsewhere for now, the preset stays
        if (byHand) ByHand(b);
        w.Spot = spot;
    });

    /// <summary>How often all of them are brought up to date. It applies at once.</summary>
    public void SetPace(WidgetPace pace) => Change(b => b.Pace = pace);

    /// <summary>A preset, or My layout again, in place of what is on the desktop.</summary>
    public void Choose(WidgetPreset preset)
    {
        Change(b =>
        {
            b.Choose(preset, Target, IconsAtRight);
            b.Hidden = false;
            _undo = null;
        });
    }

    /// <summary>What a preset puts on this screen, or what My layout has: for the page's pictures.</summary>
    public IReadOnlyList<WidgetEntry> Layout(WidgetPreset preset, ScreenArea screen)
    {
        if (preset != WidgetPreset.Mine) return WidgetPresets.On(preset, screen, IconsAtRight);
        lock (_gate) return ((_board.Preset == WidgetPreset.Mine ? _board.Widgets : _board.Kept) ?? []).ConvertAll(w => w.Copy());
    }

    /// <summary>A change by hand took the place of an earlier My layout.</summary>
    public bool CanUndo { get { lock (_gate) return _undo is not null; } }

    /// <summary>The preset as it was before that change, and the earlier My layout kept beside it again.</summary>
    public void Undo()
    {
        Change(b =>
        {
            if (_undo is not { } before) return;
            _undo = null;
            b.Widgets = before.Kept;
            b.Adopt(_screens);
            // Another screen was chosen since: that layout goes there too
            if (before.Screen != b.Screen) b.ChooseScreen(b.Screen, _screens, IconsAtRight);
            b.Choose(before.Preset, Target, IconsAtRight);
        });
    }

    // ---- The screen ----

    /// <summary>The monitors there are now, numbered.</summary>
    public IReadOnlyList<ScreenArea> Screens { get { lock (_gate) return _screens; } }

    /// <summary>Where the widgets go now: the chosen screen, or the main one while that is not connected.</summary>
    public ScreenArea Target { get { lock (_gate) return WidgetScreens.Chosen(_board.Screen, _screens); } }

    /// <summary>
    /// The resolution, the scaling or the monitors may have changed. The preset stays and is laid out for what is there now; what
    /// was chosen and saved stays too, so all go back when the screen does.
    /// </summary>
    /// <returns>Whether anything changed</returns>
    public bool LookAtScreens()
    {
        var now = Monitors.Now();
        lock (_gate)
        {
            if (now.Count == 0 || now.SequenceEqual(_screens)) return false;
            _screens = now;
            if (_board.Adopt(now)) Save();
            _board.Fit(Target, IconsAtRight);
        }
        Tell();
        return true;
    }

    public void ChooseScreen(string? id)
    {
        Change(b => b.ChooseScreen(id, _screens, IconsAtRight));
        // The page says it itself
        if (!_pageOpen && ScreenNote() is { } note) Say("Widgets_Full_Title", note);
    }

    public void SendTo(WidgetKind kind, string id)
    {
        ScreenArea? to = null;
        var fits = true;
        Change(b =>
        {
            to = WidgetScreens.Find(id, _screens);
            if (to is null || b.Find(kind) is not { } w) return;
            // It is at home there already: nothing changes, so a preset stays a preset
            if (w.Spot is { } spot && !WidgetScreens.Away(spot.Screen, _screens) && WidgetScreens.Chosen(spot.Screen, _screens) == to
                && b.Boxes(b.Widgets, _screens, IconsAtRight)[b.Widgets.IndexOf(w)] is { } box && WidgetPlacer.ScreenOf(box, _screens) == to) return;
            if (fits = b.SendTo(kind, to, _screens, IconsAtRight)) ByHand(b);
        });
        if (!fits) Say("Widgets_Full_Title", Loc.Format("Widgets_Full_Move", Monitors.Numbered(to!), Loc.Get("Widget_Label_" + kind)));
    }

    /// <summary>Not all are on the chosen screen: what a person should know about it. Null when there is nothing to say.</summary>
    public string? ScreenNote()
    {
        lock (_gate)
        {
            if (_screens.Count > 1 && WidgetScreens.Away(_board.Screen, _screens))
                return _board.ScreenName is { Length: > 0 } name ? Loc.Format("Widgets_Screen_AwayNamed", name) : Loc.Get("Widgets_Screen_Away");
            if (_board.Preset != WidgetPreset.Mine)
                return WidgetPresets.Of(_board.Preset).Count is var all && _board.Widgets.Count < all ? Loc.Format("Widgets_Presets_Room", _board.Widgets.Count, all) : null;
            var boxes = _board.Boxes(_board.Widgets, _screens, IconsAtRight);
            var waiting = boxes.Count(box => box is null);
            var elsewhere = _board.Widgets.Zip(boxes).Count(p => p.Second is { } box && !(p.First.Spot is { } spot && WidgetScreens.Away(spot.Screen, _screens))
                && WidgetPlacer.ScreenOf(box, _screens) != (p.First.Spot is { } own ? WidgetScreens.Chosen(own.Screen, _screens) : Target));
            return waiting > 0 ? Loc.Format("Widgets_Screen_Waiting", waiting) : elsewhere > 0 ? Loc.Format("Widgets_Screen_Elsewhere", elsewhere) : null;
        }
    }

    /// <summary>A large number on each screen for a moment.</summary>
    public void ShowNumbers()
    {
        if (OperatingSystem.IsWindows()) ScreenNumbers.Show(Screens);
    }

    /// <summary>A Windows that is itself in a right to left language keeps its icons on the right, whatever language this app is in.</summary>
    internal static bool IconsAtRight { get; } = OperatingSystem.IsWindows() && System.Globalization.CultureInfo.GetCultureInfo(GetUserDefaultUILanguage()).TextInfo.IsRightToLeft;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();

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
                    Pace = _board.Pace, Preset = _board.Preset, HasMine = _board.HasMine, Screens = _screens, Screen = _board.Screen, Imports = _imports, Pictures = PictureOf, PicturesCome = _picturesCome,
                    Waiting = _board.Widgets.Zip(_board.Boxes(_board.Widgets, _screens, IconsAtRight)).Where(p => p.Second is null).Select(p => p.First.Kind).ToList(),
                };
        }
    }

    private SKImage? PictureOf(string id) => _shell.Demo is not null ? WidgetDemo.Picture(id) : _pictures.Get(_shell.Session.Environment.VideosSite, id);

    private void Look()
    {
        // The page shows the monitors also before there is a widget whose window would hear of a change
        if (_pageOpen && !_ended) LookAtScreens();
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
    public WidgetAway Away(WidgetAway why, bool away)
    {
        WidgetAway next;
        lock (_gate)
        {
            next = away ? _away | why : _away & ~why;
            if (next == _away) return next;
            _away = next;
        }
        Tell();
        return next;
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
        else main.Open(new AppLink("Settings", "WidgetsCard"));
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
