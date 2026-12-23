using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using Serilog;
using static AlUmmahNow.VisualImporterUno.Widgets.Win32;

namespace AlUmmahNow.VisualImporterUno.Widgets;

/// <summary>
/// The monitors of this computer, and what each is called. A monitor is known by the path Windows gives the device itself, which
/// stays the same when it is unplugged and comes back and when others come and go; the display's name (<c>\\.\DISPLAY1</c>) does not.
/// <para>
/// Demo runs can have others than there are: <c>TOOLS_DEMO_SCREENS=two</c> or <c>three</c>, or a file with a line for each,
/// <c>id|name|x|y|width|height|scale|main</c>, that may change while the app runs.
/// </para>
/// </summary>
internal static class Monitors
{
    private const nint PerMonitorV2 = -4;

    /// <summary>Numbered (<see cref="WidgetScreens.Numbered"/>). Empty for a moment while Windows changes them.</summary>
    public static IReadOnlyList<ScreenArea> Now() => WidgetScreens.Numbered(Demo() ?? (OperatingSystem.IsWindows() ? Read() : [WidgetScreenPicture.Usual]));

    // ---- What they are called ----

    /// <summary>"Screen 2, DELL U2720Q, main"</summary>
    public static string Named(ScreenArea screen) => Words(Numbered(screen), NameOf(screen), screen.Primary ? Loc.Get("Widgets_Screen_IsMain") : "");

    /// <summary>"Screen 2"</summary>
    public static string Numbered(ScreenArea screen) => Loc.Format("Widgets_Screen_Number", screen.Number);

    /// <summary>"DELL U2720Q, 2560 × 1440, main"</summary>
    public static string About(ScreenArea screen) =>
        Words(NameOf(screen), Loc.Format("Widgets_Screen_Pixels", Plain(screen.Whole.Width), Plain(screen.Whole.Height)), screen.Primary ? Loc.Get("Widgets_Screen_IsMain") : "");

    public static string NameOf(ScreenArea screen) => screen.BuiltIn ? Loc.Get("Widgets_Screen_BuiltIn") : screen.Name;

    private static string Words(params string[] parts) => string.Join(WidgetFaces.Comma, parts.Where(p => p.Length > 0));

    /// <summary>A resolution has no comma between its thousands.</summary>
    private static string Plain(int pixels) => Loc.IsArabic ? Loc.Number(pixels) : pixels.ToString(CultureInfo.InvariantCulture);

    // ---- Windows ----

    /// <summary>In real pixels, whatever the calling thread's own scaling is.</summary>
    [SupportedOSPlatform("windows")]
    private static List<ScreenArea> Read()
    {
        var before = SetThreadDpiAwarenessContext(PerMonitorV2);
        try
        {
            var names = Names();
            var screens = new List<ScreenArea>();
            EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref Rect _, nint _) =>
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfoW(monitor, ref info)) return true;
                var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96d : 1;
                var (name, builtIn) = names.GetValueOrDefault(info.Device, ("", false));
                screens.Add(new ScreenArea(LastingId(info.Device), Box(info.Work), scale, (info.Flags & 1) != 0) { Whole = Box(info.Whole), Device = info.Device, Name = name, BuiltIn = builtIn });
                return true;
            }, 0);
            return screens;
        }
        finally
        {
            if (before != 0) SetThreadDpiAwarenessContext(before);
        }
    }

    private static PixelBox Box(Rect rect) => new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

    /// <summary>The path of the monitor at this display; the display's own name where there is none, as over a remote connection.</summary>
    [SupportedOSPlatform("windows")]
    private static string LastingId(string device)
    {
        const uint asPath = 1, active = 1;
        var first = "";
        for (uint i = 0; ; i++)
        {
            var found = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevicesW(device, i, ref found, asPath)) break;
            if (string.IsNullOrEmpty(found.Id)) continue;
            if ((found.State & active) != 0) return found.Id;
            if (first.Length == 0) first = found.Id;
        }
        return first.Length > 0 ? first : device;
    }

    /// <summary>What the makers call them, by the display's name. Without an answer they only have their numbers.</summary>
    [SupportedOSPlatform("windows")]
    private static Dictionary<string, (string Name, bool BuiltIn)> Names()
    {
        const uint active = 2, builtIn = 0x80000000, displayPortInside = 11, udiInside = 13;
        const int sourceName = 1, targetName = 2, changedMeanwhile = 122;
        var names = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(active, out var pathCount, out var modeCount) != 0) return names;
            var paths = new DisplayPath[pathCount];
            var answer = QueryDisplayConfig(active, ref pathCount, paths, ref modeCount, new DisplayMode[modeCount], 0);
            if (answer == changedMeanwhile) continue;
            if (answer != 0) return names;
            foreach (var path in paths.Take((int)pathCount))
            {
                var source = new DisplaySource { Ask = new DisplayAsk { Type = sourceName, Size = Marshal.SizeOf<DisplaySource>(), Adapter = path.SourceAdapter, Id = path.SourceId } };
                var target = new DisplayTarget { Ask = new DisplayAsk { Type = targetName, Size = Marshal.SizeOf<DisplayTarget>(), Adapter = path.TargetAdapter, Id = path.TargetId } };
                if (DisplayConfigGetDeviceInfo(ref source) != 0 || DisplayConfigGetDeviceInfo(ref target) != 0) continue;
                // Two that show the same picture are one screen: the first of them names it
                names.TryAdd(source.Device, (target.Name?.Trim() ?? "", target.Technology is builtIn or displayPortInside or udiInside));
            }
            return names;
        }
        return names;
    }

    // ---- Demo runs ----

    private static IReadOnlyList<ScreenArea>? Demo()
    {
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO") != "1" || Environment.GetEnvironmentVariable("TOOLS_DEMO_SCREENS") is not { Length: > 0 } asked) return null;
        ScreenArea main = One("demo-main", "Desk 27", 0, 0, 2560, 1440, 1, main: true), left = One("demo-left", "", -1536, 480, 1536, 960, 1.5) with { BuiltIn = true };
        switch (asked)
        {
            case "two": return [main, left];
            case "three": return [main, left, One("demo-tall", "Tall 24", 2560, -240, 1080, 1920, 1)];
        }
        try
        {
            return File.ReadAllLines(asked).Select(line => line.Split('|')).Where(p => p.Length == 8)
                .Select(p => One(p[0], p[1], Whole(p[2]), Whole(p[3]), Whole(p[4]), Whole(p[5]), double.Parse(p[6], CultureInfo.InvariantCulture), p[7] == "1")).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            // Being written just now: it is read again
            Log.Debug("[Widgets] The demo's screens could not be read: {Why}", ex.Message);
            return [];
        }

        static int Whole(string text) => int.Parse(text, CultureInfo.InvariantCulture);
        static ScreenArea One(string id, string name, int x, int y, int width, int height, double scale, bool main = false) =>
            new(id, new PixelBox(x, y, width, height - (int)Math.Round(48 * scale)), scale, main) { Whole = new PixelBox(x, y, width, height), Name = name };
    }
}
