#if !WINDOWS
using Microsoft.UI.Xaml;
using Uno.UI.Hosting;

namespace AlUmmahNow.VisualImporterUno;

public class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Velopack's install, update and uninstall hooks run first and may exit (wiki AUN-APP-UPDATES §5.2)
        // and never install a package by themselves: UpdateService checks its signature and hash again first
        Velopack.VelopackApp.Build().SetAutoApplyOnStartup(false)
            .OnBeforeUninstallFastCallback(_ => { if (OperatingSystem.IsWindows()) Widgets.StartWithWindows.Forget(); })
            .Run();
        // Started with Windows for the widgets, and there are none any more: nothing to show, so nothing opens by itself
        if (args.Contains(Widgets.StartWithWindows.Argument) && Environment.GetEnvironmentVariable("TOOLS_DEMO") != "1" && AlUmmahNow.ToolsCore.Widgets.WidgetBoard.Load(AlUmmahNow.ToolsCore.Widgets.WidgetBoard.DefaultPath).Widgets.Count == 0) return;
        // Review frames in another time zone than the runner's UTC: TOOLS_DEMO_TZ=America.Halifax (a zone id, "." for "/")
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO") == "1" && Environment.GetEnvironmentVariable("TOOLS_DEMO_TZ") is { Length: > 0 } zone)
        {
            Environment.SetEnvironmentVariable("TZ", zone.Replace('.', '/'));
            TimeZoneInfo.ClearCachedData();
        }
        // One copy per queue folder (Tools #89): the copy that is open came forward, and this one ends
        if (!Shell.AppInstance.Start(args)) return;
        var host = UnoPlatformHostBuilder.Create()
            // One app for the three desktops (wiki TOOLS-ADMIN): AppKit on macOS, Win32 on Windows, X11 on Linux
            .UseMacOS()
            .UseWin32()
            .UseX11()
            .UseLinuxFrameBuffer()
            .App(() => new App())
            .Build();

        host.Run();
        // Run returns once the last window is gone, which a close that cannot be cancelled does before the work has stopped: the
        // end is joined, or begun, here (Shell/AppQuit.cs)
        Shell.AppQuit.FinishBeforeExit();
        // Uno's dispatcher can keep the process alive after the window closes. The exit
        // path waits for X11's native cleanup before ending the process on Linux.
        Serilog.Log.Information("[Quit] The host stopped; ending the process");
        Shell.ExitBackstop.ExitProcess();
    }
}
#endif
