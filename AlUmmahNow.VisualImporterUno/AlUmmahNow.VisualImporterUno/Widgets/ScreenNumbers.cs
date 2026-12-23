using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using Serilog;
using SkiaSharp;
using static AlUmmahNow.VisualImporterUno.Widgets.Win32;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// A large number on each monitor for three seconds, to see which is which. Windows of its own on a thread of its own, so it also
/// works before the first widget; clicks go through them, and nothing loses the keyboard.
/// </summary>
internal static class ScreenNumbers
{
    private const int Side = 280;
    private const uint Shown = 3_000;
    private static readonly object Gate = new();
    /// <summary>The thread that shows them now; a second press ends the first showing</summary>
    private static uint _thread;

    [SupportedOSPlatform("windows")]
    public static void Show(IReadOnlyList<ScreenArea> screens)
    {
        var thread = new Thread(() =>
        {
            try { Run(screens); }
            catch (Exception ex) { Log.Error(ex, "[Widgets] The screens' numbers could not be shown"); }
        }) { IsBackground = true, Name = "screen-numbers" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>In the middle of the screen, as large on each whatever its scaling.</summary>
    public static PixelBox Place(ScreenArea screen)
    {
        var side = Math.Min((int)Math.Round(Side * screen.Scale), Math.Min(screen.Whole.Width, screen.Whole.Height));
        return new PixelBox(screen.Whole.X + (screen.Whole.Width - side) / 2, screen.Whole.Y + (screen.Whole.Height - side) / 2, side, side);
    }

    public static void Paint(SKCanvas canvas, int number, int side)
    {
        var palette = WidgetPalette.Night;
        var inset = side * 0.04f;
        var panel = new SKRoundRect(SKRect.Create(inset, inset, side - 2 * inset, side - 2 * inset), side * 0.12f);
        using var fill = new SKPaint { Color = palette.Surface, IsAntialias = true };
        using var edge = new SKPaint { Color = palette.Primary, IsAntialias = true, IsStroke = true, StrokeWidth = side * 0.012f };
        canvas.DrawRoundRect(panel, fill);
        canvas.DrawRoundRect(panel, edge);
        var line = WidgetText.Shape(Loc.Number(number), side * 0.56f, TextWeight.SemiBold, false);
        using var ink = new SKPaint { Color = palette.Text, IsAntialias = true };
        line.Draw(canvas, (side - line.Width) / 2, side * 0.7f, ink);
    }

    [SupportedOSPlatform("windows")]
    private static void Run(IReadOnlyList<ScreenArea> screens)
    {
        const nint perMonitorV2 = -4;
        SetThreadDpiAwarenessContext(perMonitorV2);
        // A thread has a queue once it asks for one, and another press may end this showing at once
        PeekMessageW(out _, 0, 0, 0, 0);
        lock (Gate)
        {
            if (_thread != 0) PostThreadMessageW(_thread, WM_QUIT, 0, 0);
            _thread = GetCurrentThreadId();
        }

        var windows = new List<nint>();
        try
        {
            foreach (var screen in screens)
            {
                var box = Place(screen);
                var window = CreateWindowExW(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST, "Static", Monitors.Numbered(screen), WS_POPUP, box.X, box.Y, 1, 1, 0, 0, GetModuleHandleW(null), 0);
                if (window == 0) throw new System.ComponentModel.Win32Exception();
                windows.Add(window);
                if (!LayeredPicture.Put(window, box, canvas => Paint(canvas, screen.Number, box.Width))) Log.Warning("[Widgets] A screen's number was not taken: {Error}", Marshal.GetLastWin32Error());
                ShowWindow(window, SW_SHOWNA);
            }
            var timer = SetTimer(0, 0, Shown, 0);
            while (GetMessageW(out var message, 0, 0, 0) > 0)
            {
                if (message.Id == WM_TIMER && (nuint)message.W == timer) break;
                DispatchMessageW(ref message);
            }
            KillTimer(0, timer);
        }
        finally
        {
            foreach (var window in windows) DestroyWindow(window);
            lock (Gate) if (_thread == GetCurrentThreadId()) _thread = 0;
        }
    }
}
