using System.Runtime.InteropServices;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Serilog;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Closing the app (Tools #78). The importer is a one-window app: closing its window quits it, on Windows, macOS and
/// Linux. Uno does nothing when the last window goes (the app kept running with no window on macOS), and nothing stopped
/// the FileScan service or the host, so every way of leaving comes here:
/// <list type="bullet">
/// <item>the window's close button (<c>AppWindow.Closing</c>: cancelled, asked about, then the quit closes it); on Windows, while
/// there are desktop widgets, it only hides the window, and the tray icon quits;</item>
/// <item>a close the platform could not cancel (<c>Window.Closed</c>: nothing left to ask, so it quits);</item>
/// <item>Cmd+Q, the Quit menu item and Dock > Quit on macOS (the native "can exit" answer, taken over below).</item>
/// </list>
/// When files are being imported the question "Imports are still running" comes first (Esc is Keep running). Quitting
/// then stops the queue (ffmpeg and the others die with their steps, the queue is saved so the files carry on at the
/// next start), stops the FileScan service and the host, and asks the app to exit. See <see cref="QuitCoordinator"/>.
/// </summary>
internal sealed class AppQuit
{
    private readonly Window _window;
    private readonly QuitCoordinator _coordinator;
    private bool _windowClosed;
    private readonly System.Diagnostics.Stopwatch _since = new();

    private AppQuit(Window window, Func<FlowDirection> flow)
    {
        _window = window;
        _flow = flow;
        _coordinator = new QuitCoordinator(
            () => ImportWorkspace.ActiveFiles,
            ConfirmAsync,
            StopAsync,
            ExitApp,
            log: message => Log.Information("[Quit] {Message}", message),
            handOver: AppUpdates.InstallOnQuit);
    }

    private readonly Func<FlowDirection> _flow;
    private static AppQuit? _current;

    public static QuitCoordinator? Coordinator => _current?._coordinator;

    /// <summary>Takes over the window's close and (on macOS) the application's terminate. Call once, when the window is made.</summary>
    public static void Attach(Window window, Func<FlowDirection> flow)
    {
        var quit = _current = new AppQuit(window, flow);
        window.AppWindow.Closing += (sender, e) =>
        {
            // The close button: keep the window until the question is answered; the quit closes it
            if (quit._coordinator.IsQuitting) return;
            e.Cancel = true;
            // With widgets on the desktop the app stays, behind its tray icon, where it can also be quit
            if (Widgets.WidgetService.Current is { KeepsRunning: true } widgets && WindowFront.Hide(window))
            {
                Log.Information("[Quit] The window closed; the desktop widgets stay");
                widgets.MainWindowClosed();
                return;
            }
            _ = quit.RequestAsync("window close");
        };
        window.Closed += (_, _) =>
        {
            quit._windowClosed = true;
            // A close that could not be cancelled, or Window.Close() from code: the window is gone, so there is no one to ask
            // (a question that is open went with it)
            if (!quit._coordinator.IsQuitting) _ = quit.RequestAsync("window closed", ask: false);
        };
        // Review frames of the question (TOOLS_DEMO=1 TOOLS_SCREENSHOT=out.png TOOLS_SCREENSHOT_QUIT=1)
        if (Environment.GetEnvironmentVariable("TOOLS_SCREENSHOT_QUIT") == "1") _ = quit.ShowForScreenshotAsync();
        // However the process is asked to end (SIGTERM, a log-out, the system's terminate): what runs stops and is saved first
        AppDomain.CurrentDomain.ProcessExit += (_, _) => quit.End("the process is ending", handOver: false);
        MacTerminateHook.Install(window.DispatcherQueue, () => quit._coordinator.IsExiting, () => _ = quit.RequestAsync("Cmd+Q / Dock Quit"), () => quit.End("the session is ending", handOver: false, refuse: true));
    }

    /// <summary>The host has returned: whatever closed the window, the work ends (and a staged update is handed over) before the process does.</summary>
    public static void FinishBeforeExit() => _current?.End("the host has stopped", handOver: true);

    /// <summary>Restart now: quits without a question, since nothing is running; the hand-over then starts the app again.</summary>
    public static Task<bool> QuitNowAsync(string why) => _current is { } quit ? quit.RequestAsync(why, ask: false) : RequestQuitAsync(why);

    /// <summary>For the launch check (<c>TOOLS_SMOKE_CLOSE</c>) and anywhere else the app quits by itself.</summary>
    public static Task<bool> RequestQuitAsync(string why)
    {
        if (_current is { } quit) return quit.RequestAsync(why);
        // No window was made yet (the app is starting or failed to): nothing to stop, nobody to ask
        Application.Current.Exit();
        return Task.FromResult(true);
    }

    private async Task<bool> RequestAsync(string why, bool ask = true)
    {
        try
        {
            if (!_since.IsRunning) _since.Restart();
            Log.Information("[Quit] Requested: {Why}", why);
            return await (ask ? _coordinator.RequestQuitAsync() : _coordinator.QuitNowAsync()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Quit] The quit failed ({Why})", why);
            return false;
        }
    }

    private Task<bool> ConfirmAsync(int files)
    {
        // The window is gone: there is nothing to ask, and the queue is saved either way
        if (_windowClosed) return Task.FromResult(true);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_window.DispatcherQueue.TryEnqueue(async () =>
        {
            try { done.TrySetResult(await ShowQuestionAsync(files)); }
            catch (Exception ex) { done.TrySetException(ex); }
        })) done.TrySetResult(true);
        return done.Task;
    }

    /// <summary>"Imports are still running": Quit and stop, or Keep running (Esc, or closing the box, keeps running).</summary>
    private async Task<bool> ShowQuestionAsync(int files)
    {
        // A dialog already open (remove a file, cancel a sync) gives way: a close must never be ignored
        var answer = await AppDialogs.ShowAsync(root => BuildQuestion(files, root, _flow()), DialogKind.Quit, _window.Content?.XamlRoot);
        return (answer ?? throw new InvalidOperationException("The window has no content to show the question in")) == ContentDialogResult.Primary;
    }

    private async Task ShowForScreenshotAsync()
    {
        await Task.Delay(1500).ConfigureAwait(false);
        _window.DispatcherQueue.TryEnqueue(async () =>
        {
            try { await ShowQuestionAsync(Math.Max(ImportWorkspace.ActiveFiles, 1)); }
            catch (Exception ex) { Log.Warning(ex, "[Quit] Could not show the question for the screenshot"); }
        });
    }

    internal static ContentDialog BuildQuestion(int files, XamlRoot xamlRoot, FlowDirection flow)
    {
        var panel = new StackPanel { Spacing = 6 };
        // Each line is short enough for one line: a popup's Arabic order only holds on one
        foreach (var line in new[] { Loc.Format("Quit_Files", files), Loc.Get("Quit_Resume") })
            panel.Children.Add(new TextBlock { Text = Loc.PopupLine(Loc.KeepLastWords(line)), TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            Title = Loc.Get("Quit_Title"),
            Content = panel,
            PrimaryButtonText = Loc.Get("Quit_Confirm"),
            CloseButtonText = Loc.Get("Quit_Keep"),
            DefaultButton = ContentDialogButton.Close,
            FlowDirection = flow,
            XamlRoot = xamlRoot,
        };
        DialogLook.Apply(dialog, danger: true);
        return dialog;
    }

    /// <summary>
    /// Stops what the app started: the queue (running steps, so ffmpeg and the others, the queue saved), then the FileScan
    /// service, SignalR, the host and the log. Each step has its own limit inside; the coordinator's budget covers all.
    /// </summary>
    private async Task StopAsync(CancellationToken ct)
    {
        Log.Information("[Quit] Stopping the work ({Ms} ms after the request)", _since.ElapsedMilliseconds);
        var ended = false;
        // First, so nothing stays on the desktop or in the tray of an app that is leaving
        Widgets.WidgetService.Current?.End();
        try
        {
            ended = await ImportWorkspace.StopForQuitAsync().ConfigureAwait(false);
        }
        finally
        {
            ended &= await App.Current.ShutdownServicesAsync().ConfigureAwait(false);
        }
        // Saved all the same; but nothing is installed over what still runs
        if (!ended) throw new InvalidOperationException("something is still running");
        Log.Information("[Quit] Work stopped and saved ({Ms} ms after the request)", _since.ElapsedMilliseconds);
#if UPDATE_TEST
        UpdateTestHandler.Log("stopped");
#endif
    }

    /// <summary>
    /// The process, its host or the session is ending by itself (a signal, a log-out, the last window gone): the same end as a
    /// quit's, waited for here. One that already began is joined, not repeated and not ignored: the process must not end half way
    /// through it. The process's own end is the last resort and starts no updater of its own.
    /// </summary>
    private void End(string why, bool handOver, bool refuse = false)
    {
        try
        {
            if (!_since.IsRunning) _since.Restart();
            if (!_coordinator.IsExiting) Log.Information("[Quit] {Why}: the work is stopped first", why);
            _coordinator.EndAsync(handOver, refuse).Wait(EndLimits.Total + EndLimits.HandOver + TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Quit] Stopping on the way out failed");
        }
    }

    private void ExitApp()
    {
        // The stop is done and saved. Exit goes through the host (macOS: NSApp terminate, answered below; Windows and Linux:
        // the host's loop ends and Main returns), on the UI thread
        void Exit()
        {
            Log.Information("[Quit] Exiting ({Ms} ms after the request)", _since.ElapsedMilliseconds);
            // Windows and Linux end when the last window is gone, and Windows' Exit alone closes nothing: close it, then exit
            if (!_windowClosed)
            {
                try { _window.Close(); Log.Information("[Quit] Window closed"); }
                catch (Exception ex) { Log.Warning(ex, "[Quit] Could not close the window"); }
            }
            // The system ends the process from here on
            if (OperatingSystem.IsMacOS()) Log.CloseAndFlush();
            try { Application.Current.Exit(); Log.Information("[Quit] Application.Exit returned"); }
            catch (Exception ex) { Log.Warning(ex, "[Quit] Application.Exit failed"); }
            // macOS: Exit asked the system to terminate, which ends the process. Windows and Linux: Uno's host does not end the
            // process by itself once the last window is gone (its event-loop threads are not background threads, and on Windows
            // Run does not return), and everything is stopped and saved by now: the process ends here, off the UI thread
            if (OperatingSystem.IsMacOS()) ExitBackstop.Arm();
            else ExitBackstop.EndSoon();
        }
        if (_window.DispatcherQueue.HasThreadAccess) Exit();
        else if (!_window.DispatcherQueue.TryEnqueue(Exit)) Exit();
    }
}

/// <summary>
/// After the quit has stopped and saved everything the process ends: on macOS the system's terminate does it (this is only the last
/// resort if it does not), on Windows and Linux the quit ends it itself (Uno's host does not). If something the app does not own
/// (a host's own thread) still holds it ten seconds later, it is logged and the process ends then. This runs only after
/// the work is saved, never in the middle of it.
/// </summary>
internal static class ExitBackstop
{
    private static readonly object ExitGate = new();

    /// <summary>The last resort: the process is still here <paramref name="after"/> the quit stopped and saved everything.</summary>
    public static void Arm(TimeSpan? after = null)
    {
        var wait = after ?? TimeSpan.FromSeconds(10);
        Start(wait, () => Log.Warning("[Quit] The process was still running {Seconds} s after the quit; ending it", wait.TotalSeconds));
    }

    /// <summary>The quit is done and saved: give the host a moment to close its window, then end the process, off the UI thread.</summary>
    public static void EndSoon() => Start(TimeSpan.FromMilliseconds(300), () => Log.Information("[Quit] Work stopped and saved; ending the process"));

    private static void Start(TimeSpan wait, Action log)
    {
        var thread = new Thread(() =>
        {
            Thread.Sleep(wait);
            try { log(); }
            catch (Exception) { }
            ExitProcess();
        })
        { IsBackground = true, Name = "quit-exit" };
        thread.Start();
    }

    internal static void ExitProcess()
    {
        lock (ExitGate)
        {
            var exitCode = 0;
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    // Uno returns from its X11 host when the last window leaves its registry.
                    // The native event threads still have to synchronize and destroy the windows.
                    var waiting = System.Diagnostics.Stopwatch.StartNew();
                    while (HasX11EventThreads())
                    {
                        if (waiting.Elapsed >= TimeSpan.FromSeconds(5))
                            throw new TimeoutException("Uno's X11 event threads did not stop");
                        Thread.Sleep(25);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
                {
                    Log.Error(ex, "[Quit] Could not finish X11 shutdown");
                    exitCode = 1;
                }
            }
            try { Log.CloseAndFlush(); }
            finally { Environment.Exit(exitCode); }
        }
    }

    private static bool HasX11EventThreads()
    {
        foreach (var thread in Directory.EnumerateDirectories("/proc/self/task"))
        {
            try
            {
                if (File.ReadAllText(Path.Combine(thread, "comm")).StartsWith("Uno XEvents ", StringComparison.Ordinal))
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A task can disappear after its comm file is opened, not just before.
            }
        }
        return false;
    }
}

/// <summary>
/// macOS only. Uno answers the system's "may the app terminate?" with a fixed yes, so Cmd+Q, the Quit menu item and
/// Dock > Quit ended the process at once, without the question and without stopping anything. This answers it
/// ourselves: no, and the quit goes through <see cref="QuitCoordinator"/>, which exits (and then this answers yes).
/// Two kinds of terminate are answered yes at once, because they must never wait for a person: the one the coordinator
/// made itself, and the one the system makes when the session ends (log out, restart, shut down). The second one is
/// not asked about; the work is stopped and saved first, a few seconds at most.
/// </summary>
internal static class MacTerminateHook
{
    private delegate int CanExit();
    private static CanExit? _keep;

    [DllImport("libUnoNativeMac.dylib", EntryPoint = "uno_set_application_can_exit_callback", ExactSpelling = true)]
    private static extern void SetCanExitCallback(IntPtr callback);

    /// <param name="sessionEnding">Stops and saves the work, a few seconds at most: the system's exit does not raise ProcessExit</param>
    public static void Install(DispatcherQueue ui, Func<bool> exiting, Action request, Action sessionEnding)
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            _keep = () =>
            {
                if (exiting()) return 1;
                if (SessionEnding())
                {
                    Log.Information("[Quit] The session is ending (log out, restart or shut down): no question, the work is saved first");
                    sessionEnding();
                    return 1;
                }
                ui.TryEnqueue(() => request());
                return 0;
            };
            SetCanExitCallback(Marshal.GetFunctionPointerForDelegate(_keep));
            Log.Information("[Quit] Cmd+Q and Dock > Quit go through the quit question");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warning(ex, "[Quit] Could not take over Cmd+Q; the system's quit applies");
        }
    }

    // The quit Apple event the system sends carries its reason ('why?'): log out, restart or shut down, with or without their dialog.
    // Cmd+Q and Dock > Quit carry none. Read from the event being handled (this runs inside it, on the main thread).
    private const uint KeyReason = 0x7768793F;     // 'why?' (kAEQuitReason)
    private static readonly uint[] SessionReasons = { 0x6C6F676F, 0x726C676F, 0x72657374, 0x73687574, 0x72727374, 0x7273646E }; // 'logo' 'rlgo' 'rest' 'shut' 'rrst' 'rsdn'

    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
    [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr receiver, IntPtr selector, uint argument);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern uint SendForUInt(IntPtr receiver, IntPtr selector);

    internal static bool SessionEnding()
    {
        try
        {
            var manager = Send(objc_getClass("NSAppleEventManager"), sel_registerName("sharedAppleEventManager"));
            if (manager == IntPtr.Zero) return false;
            var current = Send(manager, sel_registerName("currentAppleEvent"));
            if (current == IntPtr.Zero) return false;
            var reason = Send(current, sel_registerName("attributeDescriptorForKeyword:"), KeyReason);
            if (reason == IntPtr.Zero) return false;
            return Array.IndexOf(SessionReasons, SendForUInt(reason, sel_registerName("enumCodeValue"))) >= 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>
/// The launch check's way of closing the app (docs/RELEASE.md): <c>TOOLS_SMOKE_CLOSE=close|quit|terminate</c> with
/// <c>TOOLS_SMOKE_CLOSE_DELAY_MS</c> (default 8000). The check then asserts the process ends within seconds and leaves no
/// child process behind.
/// <list type="bullet">
/// <item><c>close</c>: <c>Window.Close()</c>, as a close the platform cannot cancel (the <c>Closed</c> path);</item>
/// <item><c>quit</c>: the same request the close button, Cmd+Q and Dock > Quit make;</item>
/// <item><c>terminate</c>: the host's own exit, as the system asks it (macOS: <c>NSApp terminate:</c>, through the hook).</item>
/// </list>
/// </summary>
internal static class QuitSmoke
{
    public static async Task RunAsync(Window window, string mode)
    {
        var delay = int.TryParse(Environment.GetEnvironmentVariable("TOOLS_SMOKE_CLOSE_DELAY_MS"), out var ms) ? ms : 8000;
        // The check looks at the app's child processes once this file is there, and times the end from the "closing" file
        var ready = Environment.GetEnvironmentVariable("TOOLS_SMOKE_READY");
        Mark(ready, Environment.ProcessId.ToString());
        await Task.Delay(delay).ConfigureAwait(false);
        Log.Information("[Quit] Launch check: closing the app ({Mode})", mode);
        Mark(ready is null ? null : ready + ".closing", mode);
        var done = new TaskCompletionSource();
        window.DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                switch (mode)
                {
                    case "quit": _ = AppQuit.RequestQuitAsync("launch check"); break;
                    case "terminate": Application.Current.Exit(); break;
                    default: window.Close(); break;
                }
            }
            finally { done.TrySetResult(); }
        });
        await done.Task.ConfigureAwait(false);
    }

    private static void Mark(string? path, string text)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { File.WriteAllText(path, text); }
        catch (Exception ex) { Log.Warning(ex, "[Quit] Launch check: could not write {Path}", path); }
    }
}
