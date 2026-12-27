using System.Reflection;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Updates;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// The app's one update service (wiki AUN-APP-UPDATES §5): created at launch, read by every shell the window builds
/// (the shell is rebuilt on a language change). Demo runs (TOOLS_DEMO_UPDATE) show a fixed state for screenshots and
/// never call the network.
/// </summary>
public static class AppUpdates
{
    public static UpdateService? Service { get; private set; }

    /// <summary>Restart now, and Pause all and restart, for every screen; there when <see cref="Service"/> is.</summary>
    public static PausedRestart? Restart { get; private set; }

    /// <summary>The imports are being paused for a restart, or it is about to come.</summary>
    public static bool IsRestarting => Restart?.Working == true || Environment.GetEnvironmentVariable("TOOLS_DEMO_UPDATE") is "forced-pausing" or "ready-pausing";

    /// <summary>An import step is running: never restart for an update then. Only asking the server how far it is does not count.</summary>
    public static bool IsBusy() =>
        Environment.GetEnvironmentVariable("TOOLS_DEMO_UPDATE") is "ready-busy" or "ready-pausing" ||
        ImportWorkspace.IfStarted is { } workspace && (workspace.IsDemo
            // Its steps never run, so none stops when it is paused
            ? workspace.Queue.Items.Any(i => i.CurrentStep?.Status == StepStatus.Running && !i.Paused)
            : workspace.Queue.HasRunningWork);

    /// <summary>This build's version (2026.11.22[.N]); "0.0.0" for a development build without one.</summary>
    public static string InstalledVersion =>
        typeof(AppUpdates).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] is { Length: > 0 } v && AlUmmahNow.Core.AunCoreMethods.CompareAppVersions(v, "0.0.0") is not null
            ? v
            : "0.0.0";

    public static string Platform => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";

    public static string Arch => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

    public static void Start(ShellState state, IUpdateInstaller installer)
    {
        var demo = Environment.GetEnvironmentVariable("TOOLS_DEMO_UPDATE");
        var core = demo is { Length: > 0 } ? (IUpdateCore)new DemoUpdateCore { AutoInstall = demo != "auto-off" } : CoreUpdateChecker.Load(InstalledVersion, UpdateService.DefaultStatePath);
        Service = new UpdateService(
#if UPDATE_TEST
            new UpdateTestHandler(),
#else
            UpdateService.CreateHandler(),
#endif
            // The app's own updates, whichever brand is open: one app serves them all
            () => ToolsEnvironment.For(state.Preferences.Environment).VideosApi,
            core,
            demo is { Length: > 0 } ? new DemoInstaller() : installer,
            UpdateService.DefaultStatePath,
            UpdateService.DefaultDownloadDir,
            demo is { Length: > 0 } ? "2026.11.22" : InstalledVersion,
            Platform,
            Arch,
            IsBusy,
            ToolsUpdateKeys.RootKeys.Length > 0,
            // Velopack's updater ends every process of the install folder: never while another copy runs from it (Tools #89)
            quit: () => AppQuit.QuitNowAsync("restart now"),
            otherCopy: () => demo is { Length: > 0 } ? demo == "ready-other" : AppInstance.Install?.OtherCopyRunning() == true);
        Restart = new PausedRestart(() => ImportWorkspace.IfStarted?.Queue, IsBusy, () => Service.OtherCopyRunning, () => Service.RestartNowAsync());
#if UPDATE_TEST
        UpdateTestHandler.Watch(Service);
#endif
        if (demo is { Length: > 0 }) Service.Preview(DemoView(demo), demo == "error" ? UpdateFailure.Verification : null);
        else Service.Start();
    }

    /// <summary>The work has ended (<see cref="AppQuit"/> alone calls this): hands a staged update to the updater, once.</summary>
    public static void InstallOnQuit()
    {
        var handedOver = false;
        var suppressRelaunch = false;
        try
        {
            handedOver = Service?.OnExit() == true;
        }
        catch (HelperHandoffIndeterminateException ex)
        {
            // Helper could not be confirmed exited: do not relaunch alongside a potentially live updater
            suppressRelaunch = true;
            Serilog.Log.Warning(ex, "[Update] Update helper handoff indeterminate; suppressing fallback relaunch");
        }
        catch (Exception ex)
        {
            // Not handed over: staged again at the next start
            Serilog.Log.Warning(ex, "[Update] The staged update was not handed over");
        }
        // The updater would have started the app again: without it, the app does
        if (!handedOver && !suppressRelaunch && Service?.RestartAsked == true) AppInstance.Relaunch();
    }

    private static UpdateView DemoView(string state)
    {
        const string notesEn = "Imports resume faster after a restart.\nThe folder list shows each file's size.";
        const string notesAr = "تُستأنف عمليات الاستيراد أسرع بعد إعادة التشغيل.\nتعرض قائمة المجلدات حجم كل ملف.";
        return state switch
        {
            "available" or "auto-off" => new UpdateView(UpdateStage.Available, "2026.11.23", notesEn, notesAr),
            "download" => new UpdateView(UpdateStage.Available, "2026.11.23", notesEn, notesAr, DownloadOnly: true),
            // A build with no root key (wiki §5.5): the version, no notes, the fixed page
            "notice" => new UpdateView(UpdateStage.Available, "2026.11.23", DownloadOnly: true),
            "downloading" => new UpdateView(UpdateStage.Downloading, "2026.11.23", notesEn, notesAr, Progress: 0.42),
            "ready" or "ready-other" or "ready-busy" or "ready-pausing" => new UpdateView(UpdateStage.Ready, "2026.11.23", notesEn, notesAr),
            "required-soon" => new UpdateView(UpdateStage.RequiredSoon),
            "forced" => new UpdateView(UpdateStage.Forced, "2026.11.23", notesEn, notesAr, "Sign-in changed. This version can no longer reach the server.", "تغيّر تسجيل الدخول. لم يعد هذا الإصدار يصل إلى الخادم.", Required: true),
            // Downloaded: Restart now, or Pause all and restart while TOOLS_DEMO_IMPORT has files running; and its press
            "forced-ready" or "forced-pausing" => DemoView("forced") with { Stage = UpdateStage.Ready },
            "forced-notice" => new UpdateView(UpdateStage.Forced, "2026.11.23", DownloadOnly: true, Required: true),
            _ => UpdateView.None,
        };
    }

    private sealed class DemoUpdateCore : IUpdateCore
    {
        public CorePrompt ApplyAnswer(string updateJson, bool? deviceHasUpdate) => new("None", null, null, null, null, null, "none", null, null, null, 6);
        public CoreRelease VerifyManifest(byte[] manifest, string signature, string tag) => throw new UpdateVerificationException("demo");
        public bool AllowedDownloadUrl(string url) => false;
        public void Dismiss(string version) { }
        public bool? AutoInstall { get; set; } = true;
        public void MarkChecked(long atMs) { }
        public long? LastCheckMs => DateTimeOffset.Parse("2026-11-23T15:04:00Z").ToUnixTimeMilliseconds();
        public string OfflinePromptKind() => "None";
        public string StateJson() => "{}";
    }

    private sealed class DemoInstaller : IUpdateInstaller
    {
        // The notice states are builds that can't install an update: Settings has no automatic switch
        public bool CanSelfUpdate => Environment.GetEnvironmentVariable("TOOLS_DEMO_UPDATE") is not ("notice" or "forced-notice" or "download");
        public Task StageAsync(string packagePath, CoreRelease release, CoreArtifact artifact, CancellationToken cancel) => Task.CompletedTask;
        public void VerifyStaged() { }
        public void Discard() { }
        public void ApplyOnExit() { }
        public void ApplyAndRestart() { }
    }
}
