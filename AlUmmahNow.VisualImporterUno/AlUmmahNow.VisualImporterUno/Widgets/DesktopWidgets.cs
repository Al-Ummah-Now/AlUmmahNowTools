using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AlUmmahNow.ToolsCore.Widgets;
using Serilog;
using SkiaSharp;
using static AlUmmahNow.VisualImporterUno.Widgets.Win32;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// The widgets as windows on the Windows desktop, and the tray icon. Uno's windows are opaque and on the taskbar, so these are
/// the system's own: layered windows whose every pixel has its own transparency. They have a thread and a message loop of their
/// own, so a busy app never holds them up.
/// <para>
/// On the desktop they are the lowest windows: whatever moves them up in the order is refused (<c>WM_WINDOWPOSCHANGING</c>).
/// "Show desktop" (Win+D) lifts the desktop itself above every window; while it is there the widgets are lifted over it, and go
/// back down when another window comes to the front.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DesktopWidgets : IDisposable
{
    private const uint SyncMessage = WM_APP + 1, TrayMessage = WM_APP + 2, QuitMessage = WM_APP + 3, BalloonMessage = WM_APP + 4;
    private const uint TrayId = 1;
    private const nuint DesktopTimer = 1, SightTimer = 2, MinuteTimer = 3, DisplayTimer = 4;
    private const nint PerMonitorV2 = -4;
    private static readonly Guid DisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly IWidgetCommands _commands;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private readonly ConcurrentQueue<(string Title, string Text)> _balloons = new();
    private readonly Dictionary<nint, Piece> _windows = [];
    // Held for as long as the system may call them
    private readonly WindowProc _pieceProc, _hubProc;
    private readonly WinEventProc _foregroundProc;

    private nint _hub;
    private nint _hook;
    private nint _icon;
    private nint _display;
    private uint _taskbarCreated;
    private bool _trayShown;
    private string _tip = "";
    private bool _raised;
    private int _desktopLooks;
    private IReadOnlyList<ScreenArea> _screens = [];
    private WidgetScene _scene;

    public DesktopWidgets(IWidgetCommands commands)
    {
        _commands = commands;
        _scene = commands.Scene;
        _pieceProc = PieceMessage;
        _hubProc = HubMessage;
        _foregroundProc = (_, _, _, _, _, _, _) => LookAtDesktop();
        _thread = new Thread(Run) { IsBackground = true, Name = "desktop-widgets" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(10));
    }

    /// <summary>The scene changed. Any thread.</summary>
    public void Sync() => Post(SyncMessage);

    /// <summary>A short note from the tray icon. Any thread.</summary>
    public void Say(string title, string text)
    {
        _balloons.Enqueue((title, text));
        Post(BalloonMessage);
    }

    /// <summary>Takes the windows and the icon away, and waits for that: an icon left behind stays until the pointer passes over it.</summary>
    public void Dispose()
    {
        Post(QuitMessage);
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(3));
    }

    private void Post(uint message)
    {
        if (_hub != 0) PostMessageW(_hub, message, 0, 0);
    }

    // ---- The thread ----

    private void Run()
    {
        try
        {
            SetThreadDpiAwarenessContext(PerMonitorV2);
            var instance = GetModuleHandleW(null);
            Register("AlUmmahNowToolsWidget", _pieceProc, instance, doubleClicks: true);
            Register("AlUmmahNowToolsWidgets", _hubProc, instance, doubleClicks: false);
            // Never shown. A message-only window would miss what the system tells every top-level one: displays, power, the taskbar's return
            _hub = CreateWindowExW(WS_EX_TOOLWINDOW, "AlUmmahNowToolsWidgets", "", WS_POPUP, 0, 0, 0, 0, 0, 0, instance, 0);
            if (_hub == 0) throw new System.ComponentModel.Win32Exception();
            _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
            const uint outOfContext = 0;
            // Locked, asleep, the screen off or all of them covered: nobody sees the figures, so none are asked for
            const uint thisSession = 0, toWindow = 0;
            if (!WTSRegisterSessionNotification(_hub, thisSession)) Log.Debug("[Widgets] Locking the computer will not be noticed");
            var display = DisplayState;
            _display = RegisterPowerSettingNotification(_hub, ref display, toWindow);
            SetTimer(_hub, SightTimer, 5_000, 0);
            SetTimer(_hub, MinuteTimer, 60_000, 0);
            _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _foregroundProc, 0, 0, outOfContext);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Widgets] The desktop could not be prepared");
            _hub = 0;
            _ready.Set();
            return;
        }
        _ready.Set();
        Guarded("the first scene", Match);
        while (GetMessageW(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
        _hub = 0;
    }

    private static void Register(string name, WindowProc proc, nint instance, bool doubleClicks)
    {
        const uint dblClks = 0x8;
        var c = new WindowClass { Size = Marshal.SizeOf<WindowClass>(), Name = name, Proc = Marshal.GetFunctionPointerForDelegate(proc), Instance = instance, Style = doubleClicks ? dblClks : 0 };
        if (RegisterClassExW(ref c) == 0 && Marshal.GetLastWin32Error() is var error and not 1410) throw new System.ComponentModel.Win32Exception(error);
    }

    /// <summary>An exception must not leave through the system's code that called us: it would end the app.</summary>
    private static void Guarded(string what, Action act)
    {
        try { act(); }
        catch (Exception ex) { Log.Error(ex, "[Widgets] {What} failed", what); }
    }

    private nint HubMessage(nint window, uint message, nint w, nint l)
    {
        switch (message)
        {
            case SyncMessage:
                Guarded("a new scene", Match);
                return 0;
            case BalloonMessage:
                Guarded("a note", Balloons);
                return 0;
            case TrayMessage:
                Guarded("the tray", () => Tray((uint)(l & 0xFFFF)));
                return 0;
            case WM_DISPLAYCHANGE or WM_SETTINGCHANGE:
                // Resolution, scaling, a monitor or the taskbar changed: each goes back to its own corner
                Guarded("new displays", () =>
                {
                    if (!_commands.LookAtScreens() && message == WM_DISPLAYCHANGE) foreach (var piece in Shown) Draw(piece);
                    // Windows itself moves windows off a monitor that goes, and does so after it told of it
                    if (message == WM_DISPLAYCHANGE) SetTimer(_hub, DisplayTimer, 1_500, 0);
                });
                // Windows changed between light and dark, and the app follows it
                Guarded("the theme", () => { if (_commands.Scene.Dark != _scene.Dark) Match(); });
                break;
            case WM_POWERBROADCAST:
                Guarded("power", () => Power(w, l));
                break;
            case WM_WTSSESSION_CHANGE when w is 7 or 8:
                Guarded("a lock", () => Unseen(WidgetAway.Locked, w == 7));
                break;
            case WM_TIMER when (nuint)w == SightTimer:
                Guarded("the view", () => Unseen(WidgetAway.Covered, AllCovered()));
                return 0;
            case WM_TIMER when (nuint)w == MinuteTimer:
                Guarded("the minute", () =>
                {
                    // Not every dock and driver tells when a monitor comes back
                    _commands.LookAtScreens();
                    Ages();
                });
                return 0;
            case WM_TIMER when (nuint)w == DisplayTimer:
                Guarded("settled displays", () =>
                {
                    KillTimer(_hub, DisplayTimer);
                    if (!_commands.LookAtScreens()) foreach (var piece in Shown) Draw(piece);
                });
                return 0;
            case WM_TIMER when (nuint)w == DesktopTimer:
                Guarded("the desktop", LookAgain);
                return 0;
            case QuitMessage:
                Guarded("leaving", Leave);
                PostQuitMessage(0);
                return 0;
            default:
                if (message == _taskbarCreated && _taskbarCreated != 0)
                {
                    _trayShown = false;
                    Guarded("the tray", () => TrayIcon(_scene.Pieces.Count > 0));
                }
                break;
        }
        return DefWindowProcW(window, message, w, l);
    }

    private void Power(nint what, nint setting)
    {
        const nint suspend = 0x4, resume = 0x7, resumeByItself = 0x12, settingChange = 0x8013;
        switch (what)
        {
            case suspend:
                Unseen(WidgetAway.Asleep, true);
                break;
            case resume or resumeByItself:
                Unseen(WidgetAway.Asleep, false);
                _commands.LookAtScreens();
                _commands.Wake();
                break;
            case settingChange when setting != 0 && Marshal.PtrToStructure<PowerSetting>(setting) is var changed && changed.Id == DisplayState:
                // 0 is off, 1 on, 2 dimmed
                Unseen(WidgetAway.ScreenOff, changed.Value == 0);
                break;
        }
    }

    private void Unseen(WidgetAway why, bool away)
    {
        var now = _commands.Away(why, away);
        // Nobody sees this window's name; the checks on a real desktop read it (scripts/widget-desktop.ps1)
        if (Shell.ShellState.Current?.Demo is not null) SetWindowTextW(_hub, now.ToString());
    }

    /// <summary>
    /// Whether an ordinary window lies over every part of every widget that is looked at. One that lets something through (a
    /// layered one) does not count: what is under it may be seen.
    /// </summary>
    private bool AllCovered()
    {
        if (_windows.Count == 0 || _scene.OnTop || _raised) return false;
        const uint root = 2;
        foreach (var piece in Shown)
            for (var row = 0; row < 3; row++)
                for (var column = 0; column < 3; column++)
                {
                    var over = GetAncestor(WindowFromPoint(new Point { X = piece.Box.X + piece.Box.Width * (1 + 2 * column) / 6, Y = piece.Box.Y + piece.Box.Height * (1 + 2 * row) / 6 }), root);
                    if (over == 0 || _windows.ContainsKey(over) || IsDesktop(over) || (GetWindowLongW(over, GWL_EXSTYLE) & WS_EX_LAYERED) != 0) return false;
                }
        return true;
    }

    /// <summary>"On air for 12 minutes" goes on while no new figures come.</summary>
    private void Ages()
    {
        foreach (var piece in Shown)
            if (_scene.Face(piece.Kind, piece.Size, DateTimeOffset.Now).Spoken != piece.Face?.Spoken) Draw(piece);
    }

    private void Leave()
    {
        WTSUnRegisterSessionNotification(_hub);
        if (_display != 0) UnregisterPowerSettingNotification(_display);
        if (_hook != 0) UnhookWinEvent(_hook);
        foreach (var piece in _windows.Values.ToList()) Close(piece);
        TrayIcon(false);
        if (_icon != 0) DestroyIcon(_icon);
        DestroyWindow(_hub);
    }

    // ---- The scene ----

    /// <summary>One widget's window.</summary>
    private sealed class Piece(WidgetKind kind)
    {
        public readonly WidgetKind Kind = kind;
        public nint Window;
        public WidgetSize Size;
        public WidgetSpot? Spot;
        /// <summary>The panel, without the room for its shadow</summary>
        public PixelBox Box;
        public double Scale = 1;
        public WidgetFace? Face;
        public bool Resized;
        /// <summary>No screen has room for it now: it has a window, and that is not shown</summary>
        public bool Waits;
        public bool Hover, Tracking, Pressed, Dragging;
        public WidgetAction Hot;
        public WidgetTarget Down;
        /// <summary>The point or the line whose figures show</summary>
        public WidgetHover Over;
        /// <summary>Where the pointer took hold: on the screen, and of the panel</summary>
        public Point Grip;
        public (double X, double Y) Hold;
    }

    private IEnumerable<Piece> Shown => _windows.Values.Where(p => !p.Waits);

    private void Match()
    {
        var before = _scene;
        _scene = _commands.Scene;
        var wanted = _scene.Hidden ? [] : _scene.Pieces;
        var closing = _windows.Values.Where(p => wanted.All(w => w.Kind != p.Kind)).ToList();
        foreach (var gone in closing) Close(gone);
        // Other screens, or another one chosen: all find their places anew
        var anew = !_scene.Screens.SequenceEqual(_screens) || _scene.Screen != before.Screen;
        _screens = _scene.Screens;
        var moved = new List<Piece>();
        foreach (var want in wanted)
        {
            var piece = _windows.Values.FirstOrDefault(p => p.Kind == want.Kind) ?? Open(want.Kind);
            // A new spot is a new object, and none is a wish for the first free place
            if (!piece.Dragging && (anew || (piece.Face is null && !piece.Waits) || piece.Size != want.Size || !ReferenceEquals(piece.Spot, want.Spot))) moved.Add(piece);
            piece.Resized = (piece.Face is not null || piece.Waits) && piece.Size != want.Size;
            piece.Size = want.Size;
            if (!piece.Dragging) piece.Spot = want.Spot;
        }
        // Room may have come for those that found none on their own screen
        if (moved.Count > 0 || closing.Count > 0) moved.AddRange(_windows.Values.Where(p => !p.Dragging && !moved.Contains(p) && Elsewhere(p)));
        Arrange(moved);
        foreach (var piece in _windows.Values)
        {
            if (piece.Waits)
            {
                ShowWindow(piece.Window, SW_HIDE);
                continue;
            }
            var style = GetWindowLongW(piece.Window, GWL_EXSTYLE);
            var passing = _scene.PassesClicks ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
            if (passing != style) SetWindowLongW(piece.Window, GWL_EXSTYLE, passing);
            if (_scene.PassesClicks) (piece.Hover, piece.Hot, piece.Over) = (false, WidgetAction.None, WidgetHover.None);
            Draw(piece);
            if (!IsWindowVisible(piece.Window)) ShowWindow(piece.Window, SW_SHOWNA);
            Stand(piece);
        }
        TrayIcon(_scene.Pieces.Count > 0);
        LookAtDesktop();
    }

    private Piece Open(WidgetKind kind)
    {
        var piece = new Piece(kind);
        piece.Window = CreateWindowExW(WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "AlUmmahNowToolsWidget", "", WS_POPUP, 0, 0, 1, 1, 0, 0, GetModuleHandleW(null), 0);
        if (piece.Window == 0) throw new System.ComponentModel.Win32Exception();
        _windows[piece.Window] = piece;
        return piece;
    }

    private void Close(Piece piece)
    {
        _windows.Remove(piece.Window);
        DestroyWindow(piece.Window);
    }

    /// <summary>The screen it belongs to, while that is connected: its own, or for one without a place yet the chosen one.</summary>
    private ScreenArea? Home(Piece piece)
    {
        var id = piece.Spot is { } spot ? spot.Screen : _scene.Screen;
        return WidgetScreens.Away(id, _screens) ? null : WidgetScreens.Chosen(id, _screens);
    }

    /// <summary>Its own screen is connected and had no room for it.</summary>
    private bool Elsewhere(Piece piece) => piece.Waits || (Home(piece) is { } home && WidgetPlacer.ScreenOf(piece.Box, _screens) != home);

    /// <summary>
    /// Puts these at their saved places, or at free ones (<see cref="WidgetPlacer.Lay"/>). A new or resized one's place is saved;
    /// one that only gave way on a changed or a full screen is not, so it goes back when it can.
    /// </summary>
    private void Arrange(IReadOnlyCollection<Piece> moved)
    {
        if (_screens.Count == 0 || moved.Count == 0) return;
        // In the order of the board: new ones fill the free places in that order
        var order = _scene.Pieces.Select((p, i) => (p.Kind, i)).ToDictionary(p => p.Kind, p => p.i);
        var pieces = _windows.Values.OrderBy(p => order.GetValueOrDefault(p.Kind, int.MaxValue)).ToList();
        var boxes = WidgetPlacer.Lay(pieces.Select(p => (p.Size, p.Spot, moved.Contains(p) || p.Waits ? (PixelBox?)null : p.Box)).ToList(), _screens, WidgetService.IconsAtRight, WidgetScreens.Chosen(_scene.Screen, _screens));
        foreach (var (piece, place) in pieces.Zip(boxes))
        {
            piece.Waits = place is null;
            if (place is not { } box) continue;
            var screen = WidgetPlacer.ScreenOf(box, _screens);
            (piece.Box, piece.Scale) = (box, screen.Scale);
            if (!moved.Contains(piece) || Home(piece) != screen || (piece.Spot is { } spot && (!piece.Resized || box == WidgetPlacer.Place(spot, piece.Size, _screens)))) continue;
            piece.Spot = WidgetPlacer.SpotOf(box, _screens, followsMain: _scene.Screen is null);
            _commands.Move(piece.Kind, piece.Spot, byHand: false);
        }
    }

    /// <summary>Its place in the order of windows.</summary>
    private void Stand(Piece piece)
    {
        var after = _scene.OnTop || _raised ? HWND_TOPMOST : HWND_NOTOPMOST;
        const uint still = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER;
        SetWindowPos(piece.Window, after, 0, 0, 0, 0, still);
        if (after == HWND_NOTOPMOST) SetWindowPos(piece.Window, HWND_BOTTOM, 0, 0, 0, 0, still);
    }

    // ---- Drawing ----

    private void Draw(Piece piece)
    {
        var face = _scene.Face(piece.Kind, piece.Size, DateTimeOffset.Now);
        // The window's name is all of the widget in words: what a screen reader says of it
        if (face.Spoken != piece.Face?.Spoken) SetWindowTextW(piece.Window, face.Spoken);
        piece.Face = face;
        Paint(piece);
    }

    private void Paint(Piece piece)
    {
        if (piece.Face is not { } face) return;
        var scale = (float)piece.Scale;
        var halo = (int)Math.Round(WidgetPainter.Halo * scale);
        var look = new WidgetLook(_scene.Dark, _scene.Opacity, piece.Hover && !piece.Dragging, piece.Hot, _scene.Snapshot.Refreshing, piece.Dragging ? WidgetHover.None : piece.Over, _scene.Pictures);
        var box = new PixelBox(piece.Box.X - halo, piece.Box.Y - halo, piece.Box.Width + 2 * halo, piece.Box.Height + 2 * halo);
        if (!LayeredPicture.Put(piece.Window, box, canvas => WidgetPainter.Paint(canvas, face, look, scale)))
            Log.Warning("[Widgets] A picture of {Width} x {Height} was not taken: {Error}", box.Width, box.Height, Marshal.GetLastWin32Error());
    }

    // ---- A widget's own messages ----

    private nint PieceMessage(nint window, uint message, nint w, nint l)
    {
        if (!_windows.TryGetValue(window, out var piece)) return DefWindowProcW(window, message, w, l);
        switch (message)
        {
            case WM_WINDOWPOSCHANGING:
                if (!_scene.OnTop && !_raised)
                {
                    var pos = Marshal.PtrToStructure<WindowPos>(l);
                    if ((pos.Flags & SWP_NOZORDER) == 0 && pos.After != HWND_NOTOPMOST)
                    {
                        pos.After = HWND_BOTTOM;
                        Marshal.StructureToPtr(pos, l, false);
                    }
                }
                return 0;
            case WM_MOUSEACTIVATE:
                const nint noActivate = 3;
                return noActivate;
            case WM_SETCURSOR:
                const nint hand = 32649, arrow = 32512;
                SetCursor(LoadCursorW(0, piece.Hot != WidgetAction.None ? hand : arrow));
                return 1;
            case WM_MOUSEMOVE:
                Guarded("the pointer", () => Pointer(piece));
                return 0;
            case WM_MOUSELEAVE:
                Guarded("the pointer", () =>
                {
                    (piece.Tracking, piece.Hover, piece.Hot, piece.Over) = (false, false, WidgetAction.None, WidgetHover.None);
                    Paint(piece);
                });
                return 0;
            case WM_LBUTTONDOWN:
                Guarded("a press", () =>
                {
                    piece.Grip = MessagePoint();
                    piece.Hold = ((piece.Grip.X - piece.Box.X) / (double)piece.Box.Width, (piece.Grip.Y - piece.Box.Y) / (double)piece.Box.Height);
                    (piece.Pressed, piece.Down) = (true, Target(piece));
                    SetCapture(window);
                });
                return 0;
            case WM_LBUTTONUP:
                Guarded("a press", () => Release(piece));
                return 0;
            case WM_CAPTURECHANGED:
                (piece.Pressed, piece.Dragging) = (false, false);
                return 0;
            case WM_LBUTTONDBLCLK:
                Guarded("a double click", () =>
                {
                    if (Target(piece).Action == WidgetAction.None && piece.Face is { HasFigures: true }) _commands.Do(piece.Kind, WidgetAction.OpenInAdmin);
                });
                return 0;
            case WM_RBUTTONUP or WM_CONTEXTMENU:
                Guarded("the menu", () => PieceMenu(piece));
                return 0;
        }
        return DefWindowProcW(window, message, w, l);
    }

    /// <summary>Where the pointer was at the message being answered. When the computer is busy it has moved on since, and a widget would be left behind by as much.</summary>
    private static Point MessagePoint()
    {
        var at = GetMessagePos();
        return new Point { X = (short)(at & 0xFFFF), Y = (short)(at >> 16) };
    }

    /// <summary>The pointer's place on the panel, in effective pixels.</summary>
    private static (float X, float Y)? On(Piece piece) => GetCursorPos(out var at) ? ((float)((at.X - piece.Box.X) / piece.Scale), (float)((at.Y - piece.Box.Y) / piece.Scale)) : null;

    private static WidgetTarget Target(Piece piece) => piece.Face is { } face && On(piece) is var (x, y) ? WidgetPainter.Targets(face, piece.Hover).LastOrDefault(t => t.Area.Contains(x, y)) : default;

    private void Pointer(Piece piece)
    {
        if (!piece.Tracking)
        {
            const uint leave = 2;
            var track = new TrackMouse { Size = Marshal.SizeOf<TrackMouse>(), Flags = leave, Window = piece.Window };
            piece.Tracking = TrackMouseEvent(ref track);
        }
        if (piece.Pressed && !_scene.Locked && GetCursorPos(out var at))
        {
            if (!piece.Dragging && piece.Down.Action is WidgetAction.None or WidgetAction.OpenPage && Math.Abs(at.X - piece.Grip.X) + Math.Abs(at.Y - piece.Grip.Y) > 5 * piece.Scale) piece.Dragging = true;
            if (piece.Dragging)
            {
                Drag(piece, at);
                return;
            }
        }
        var first = !piece.Hover;
        piece.Hover = true;
        var hot = Target(piece).Action;
        var over = piece.Face is { } face && On(piece) is var (x, y) ? new FaceLayout(face).At(face, x, y) : WidgetHover.None;
        if (!first && hot == piece.Hot && over == piece.Over) return;
        (piece.Hot, piece.Over) = (hot, over);
        Paint(piece);
    }

    private void Drag(Piece piece, Point at)
    {
        // The screen under the pointer decides the size: on one with another scaling the widget is redrawn for it
        var screen = WidgetPlacer.ScreenOf(new PixelBox(at.X, at.Y, 1, 1), _screens);
        var (width, height) = WidgetPlacer.PixelsOf(piece.Size, screen.Scale);
        var box = new PixelBox((int)(at.X - piece.Hold.X * width), (int)(at.Y - piece.Hold.Y * height), width, height);
        const int control = 0x11;
        if (GetKeyState(control) >= 0) box = WidgetPlacer.Snap(box, screen, Shown.Where(p => p != piece).Select(p => p.Box).ToList());
        box = WidgetPlacer.Inside(box, screen.Work);
        if (box == piece.Box) return;
        var redraw = screen.Scale != piece.Scale || piece.Hover;
        (piece.Box, piece.Scale, piece.Hover, piece.Hot, piece.Over) = (box, screen.Scale, false, WidgetAction.None, WidgetHover.None);
        if (redraw)
        {
            Paint(piece);
            return;
        }
        var halo = (int)Math.Round(WidgetPainter.Halo * piece.Scale);
        SetWindowPos(piece.Window, 0, box.X - halo, box.Y - halo, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private void Release(Piece piece)
    {
        var (dragged, down) = (piece.Dragging, piece.Down);
        (piece.Pressed, piece.Dragging, piece.Down) = (false, false, default);
        ReleaseCapture();
        if (dragged)
        {
            // Where the button came up, which may be further than the last move that was seen
            Drag(piece, MessagePoint());
            piece.Spot = WidgetPlacer.SpotOf(piece.Box, _screens, followsMain: _scene.Screen is null);
            _commands.Move(piece.Kind, piece.Spot, byHand: true);
            return;
        }
        if (down.Action == WidgetAction.None || Target(piece) != down) return;
        if (down.Action == WidgetAction.Menu) PieceMenu(piece);
        else _commands.Do(piece.Kind, down.Action, down.Page);
    }

    // ---- Menus ----

    /// <summary>The system's own menus: they work with the keyboard and with screen readers, and follow the app's reading direction.</summary>
    private void PieceMenu(Piece piece)
    {
        var menu = new Menu();
        PieceItems(menu, piece.Kind);
        menu.Line();
        PaceItems(menu.Sub(T("Pace")));
        Switches(menu);
        menu.Line();
        menu.Item(T("Settings"), () => _commands.OpenTools(widgetsPage: true));
        Show(menu, piece.Window);
    }

    private void PieceItems(Menu menu, WidgetKind kind)
    {
        if (_scene.Pieces.FirstOrDefault(p => p.Kind == kind) is not { } piece) return;
        menu.Item(Shell.Loc.Get("Widget_OpenAdmin"), () => _commands.Do(kind, WidgetAction.OpenInAdmin));
        menu.Item(T("Refresh"), _commands.Refresh);
        menu.Line();
        // The lines of a widget that open pages of their own, for those who use the keyboard
        if (_windows.Values.FirstOrDefault(p => p.Kind == kind)?.Face is { } face && face.Rows.Where(r => r.Page is not null).ToList() is { Count: > 0 } rows)
        {
            foreach (var row in rows.DistinctBy(r => r.Page)) menu.Item(row.Name + (row.Value.Length > 0 ? " (" + row.Value + ")" : ""), () => _commands.Do(kind, WidgetAction.OpenPage, row.Page));
            menu.Line();
        }
        var sizes = menu.Sub(T("Size"));
        foreach (var one in Enum.GetValues<WidgetSize>()) sizes.Item(T("Size_" + one), () => _commands.Resize(kind, one), one == piece.Size);
        if (WidgetAsk.HasPeriod(kind))
        {
            var periods = menu.Sub(T("Period"));
            foreach (var days in WidgetAsk.Periods) periods.Item(Shell.Loc.Get("Widget_Last_" + days), () => _commands.SetDays(kind, days), days == piece.Days);
        }
        if (_screens.Count > 1)
        {
            var on = _windows.Values.FirstOrDefault(p => p.Kind == kind && !p.Waits) is { } shown ? WidgetPlacer.ScreenOf(shown.Box, _screens) : null;
            var screens = menu.Sub(T("ToScreen"));
            foreach (var screen in _screens) screens.Item(Monitors.Named(screen), () => _commands.SendTo(kind, screen.Id), screen == on);
        }
        menu.Line();
        menu.Item(T("Remove"), () => _commands.Remove(kind));
    }

    /// <summary>Those of the page: the main one, whichever it is, and each by itself.</summary>
    private void ScreenItems(Menu menu)
    {
        menu.Item(Shell.Loc.Get("Widgets_Screen_Main"), () => _commands.ChooseScreen(null), _scene.Screen is null);
        menu.Line();
        var chosen = WidgetScreens.Find(_scene.Screen, _screens);
        foreach (var screen in _screens) menu.Item(Monitors.Named(screen), () => _commands.ChooseScreen(screen.Id), screen == chosen);
    }

    private void PresetItems(Menu menu)
    {
        foreach (var preset in WidgetPresets.Ready) menu.Item(Shell.Loc.Get("WidgetPreset_" + preset), () => _commands.Choose(preset), preset == _scene.Preset);
        menu.Line();
        menu.Item(Shell.Loc.Get("WidgetPreset_Mine"), () => _commands.Choose(WidgetPreset.Mine), _scene is { Preset: WidgetPreset.Mine, HasMine: true }, _scene.HasMine);
    }

    private void PaceItems(Menu menu)
    {
        foreach (var pace in Enum.GetValues<WidgetPace>()) menu.Item(Shell.Loc.Get("Widgets_Pace_" + pace), () => _commands.SetPace(pace), pace == _scene.Pace);
    }

    private void Switches(Menu menu)
    {
        menu.Item(T("Lock"), () => _commands.Set(WidgetSwitch.Locked, !_scene.Locked), _scene.Locked);
        menu.Item(T("ClickThrough"), () => _commands.Set(WidgetSwitch.ClickThrough, !_scene.ClickThrough), _scene.ClickThrough, _scene.Locked);
        menu.Item(T("OnTop"), () => _commands.Set(WidgetSwitch.OnTop, !_scene.OnTop), _scene.OnTop);
    }

    private void TrayMenu()
    {
        var menu = new Menu();
        menu.Item(T("OpenTools"), () => _commands.OpenTools(widgetsPage: false), main: true);
        menu.Line();
        PresetItems(menu.Sub(T("Presets")));
        if (_screens.Count > 1) ScreenItems(menu.Sub(T("AllToScreen")));
        menu.Line();
        foreach (var piece in _scene.Pieces) PieceItems(menu.Sub(Shell.Loc.Get("Widget_Label_" + piece.Kind)), piece.Kind);
        menu.Line();
        menu.Item(T("RefreshAll"), _commands.Refresh);
        PaceItems(menu.Sub(T("Pace")));
        menu.Item(T(_scene.Hidden ? "ShowAll" : "HideAll"), () => _commands.Set(WidgetSwitch.Hidden, !_scene.Hidden));
        menu.Line();
        Switches(menu);
        menu.Line();
        menu.Item(T("Settings"), () => _commands.OpenTools(widgetsPage: true));
        menu.Item(T("Quit"), _commands.Quit);
        Show(menu, _hub);
    }

    private static string T(string key) => Shell.Loc.Get("WidgetMenu_" + key);

    private void Show(Menu menu, nint owner)
    {
        GetCursorPos(out var at);
        MenuTheme();
        var before = GetForegroundWindow();
        // Without the foreground the menu would stay open when the person clicks elsewhere
        SetForegroundWindow(_hub);
        var flags = TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON | (Shell.Loc.IsArabic ? TPM_LAYOUTRTL : 0);
        var chosen = TrackPopupMenuEx(menu.Handle, flags, at.X, at.Y, _hub, 0);
        PostMessageW(owner, WM_NULL, 0, 0);
        var act = menu.Chosen(chosen);
        menu.Destroy();
        // The window that was being typed in gets the keyboard back
        if (before != 0 && GetForegroundWindow() == _hub) SetForegroundWindow(before);
        act?.Invoke();
    }

    /// <summary>Light or dark as Windows is now. An older Windows without it keeps its light menus.</summary>
    private static void MenuTheme()
    {
        // The first Windows that has it by this number
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)) return;
        try
        {
            const int follow = 1;
            _ = SetPreferredAppMode(follow);
            FlushMenuThemes();
        }
        catch (EntryPointNotFoundException)
        {
            // Not documented, so a later Windows may do without: the menus are then light
        }
    }

    private sealed class Menu(List<Action>? acts = null)
    {
        private readonly List<Action> _acts = acts ?? [];
        public nint Handle { get; } = CreatePopupMenu();

        public void Item(string text, Action act, bool ticked = false, bool enabled = true, bool main = false)
        {
            _acts.Add(act);
            AppendMenuW(Handle, (ticked ? MF_CHECKED : 0) | (enabled ? 0 : MF_GRAYED), _acts.Count, text.Replace("&", "&&"));
            if (main) SetMenuDefaultItem(Handle, (uint)_acts.Count, 0);
        }

        public void Line() => AppendMenuW(Handle, MF_SEPARATOR, 0, null);

        public Menu Sub(string text)
        {
            var sub = new Menu(_acts);
            AppendMenuW(Handle, MF_POPUP, sub.Handle, text.Replace("&", "&&"));
            return sub;
        }

        public Action? Chosen(int id) => id > 0 && id <= _acts.Count ? _acts[id - 1] : null;

        /// <summary>The menus under it go with it.</summary>
        public void Destroy() => DestroyMenu(Handle);
    }

    // ---- The tray icon ----

    private void TrayIcon(bool show)
    {
        var icon = Tip();
        if (show && _trayShown && icon.Tip != _tip) Shell_NotifyIconW(NIM_MODIFY, ref icon);
        _tip = icon.Tip;
        if (show == _trayShown) return;
        if (!show)
        {
            Shell_NotifyIconW(NIM_DELETE, ref icon);
            _trayShown = false;
            return;
        }
        if (_icon == 0 && Environment.ProcessPath is { } program)
        {
            ExtractIconExW(program, 0, out var large, out _icon, 1);
            if (large != 0) DestroyIcon(large);
        }
        const nint systemIcon = 32512;
        icon.Icon = _icon != 0 ? _icon : LoadIconW(0, systemIcon);
        _trayShown = Shell_NotifyIconW(NIM_ADD, ref icon);
        icon.Version = 4;
        if (_trayShown) Shell_NotifyIconW(NIM_SETVERSION, ref icon);
        else Log.Warning("[Widgets] There is no tray to put the icon in");
    }

    private TrayIcon Tip() => new()
    {
        Size = Marshal.SizeOf<TrayIcon>(), Window = _hub, Id = TrayId, Flags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP, Callback = TrayMessage,
        Icon = _icon, Tip = Shell.Loc.Get("Shell_WindowTitle"), Info = "", InfoTitle = "",
    };

    private void Tray(uint e)
    {
        const uint select = 0x400, keySelect = 0x401;
        switch (e)
        {
            // Enter and Space send the first and the second; the pointer sends the first
            case select or keySelect:
                _commands.OpenTools(widgetsPage: false);
                break;
            case WM_CONTEXTMENU:
                TrayMenu();
                break;
        }
    }

    private void Balloons()
    {
        while (_balloons.TryDequeue(out var note))
        {
            if (!_trayShown) continue;
            var icon = Tip();
            icon.Flags |= NIF_INFO;
            (icon.InfoTitle, icon.Info) = (note.Title, note.Text);
            const uint withIcon = 0x4;
            icon.InfoFlags = withIcon;
            Shell_NotifyIconW(NIM_MODIFY, ref icon);
        }
    }

    // ---- Show desktop ----

    /// <summary>Another window came to the front. The order is settled a moment later, so it is looked at a few times.</summary>
    private void LookAtDesktop()
    {
        if (_scene.OnTop || _windows.Count == 0) return;
        _desktopLooks = 0;
        LookAgain();
    }

    private void LookAgain()
    {
        int[] waits = [60, 200, 500];
        if (_desktopLooks < waits.Length) SetTimer(_hub, DesktopTimer, (uint)waits[_desktopLooks++], 0);
        else KillTimer(_hub, DesktopTimer);
        var front = GetForegroundWindow();
        if (IsDesktop(front))
        {
            // The desktop is also "in front" after a click on the wallpaper, with the other windows still over it: only one that covers a widget counts
            if (_raised || !Shown.Any(p => CoveredByDesktop(p.Window))) return;
            _raised = true;
        }
        else
        {
            // The taskbar and Start are topmost windows: using them leaves the desktop on show
            if (!_raised || front == 0 || front == _hub || (GetWindowLongW(front, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0) return;
            _raised = false;
        }
        foreach (var piece in _windows.Values) Stand(piece);
    }

    private static bool CoveredByDesktop(nint window)
    {
        for (var above = GetWindow(window, GW_HWNDPREV); above != 0; above = GetWindow(above, GW_HWNDPREV))
            if (IsDesktop(above) && IsWindowVisible(above)) return true;
        return false;
    }

    private static bool IsDesktop(nint window) => window != 0 && ClassOf(window) is "WorkerW" or "Progman";
}
