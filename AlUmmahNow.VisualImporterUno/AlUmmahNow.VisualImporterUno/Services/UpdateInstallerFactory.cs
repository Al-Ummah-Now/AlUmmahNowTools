#if !WINDOWS
using AlUmmahNow.ToolsCore.Updates;
using Serilog;

namespace AlUmmahNow.VisualImporterUno.Services;

/// <summary>
/// Selects the appropriate <see cref="IUpdateInstaller"/> for how Tools was installed:
/// Velopack (<c>Setup.exe</c> / macOS <c>.dmg</c>), Windows <c>.msi</c>, Windows portable <c>.zip</c>,
/// Linux portable <c>.tar.gz</c>, or <see cref="NoSelfUpdate"/> when self-update is unsafe or unsupported.
/// </summary>
public static class UpdateInstallerFactory
{
    public static IUpdateInstaller Create(string installedVersion)
    {
        VelopackInstaller? velopack = null;
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            velopack = new VelopackInstaller();
        }

        var isVelopack = velopack?.IsVelopackInstall == true;
        var velopackCanSelfUpdate = velopack?.CanSelfUpdate == true;

        var exePath = Environment.ProcessPath;
        var installDir = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetDirectoryName(exePath);
        var stagingDir = UpdateService.DefaultStagingDir;

        var stagingPrivate = false;
        if (!isVelopack)
        {
            try
            {
                PrivateFolder.Ensure(stagingDir, PrivateFolder.UserRoot);
                stagingPrivate = true;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Update] Private staging folder unavailable at {StagingDir}", stagingDir);
            }
        }

        var programFilesDir = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
            : null;
        var hasMsiMarker = OperatingSystem.IsWindows() && InstallModeDetector.ReadWindowsMsiRegistryMarker();
        var msiInstallDir = OperatingSystem.IsWindows() ? InstallModeDetector.ReadWindowsMsiInstallDir() : null;
        var isInstallDirWritable = !isVelopack && installDir is not null && InstallModeDetector.ProbeDirectoryWritable(installDir);

#if UPDATE_TEST
        const bool isUpdateTest = true;
        Action<string>? handOverLog = Shell.UpdateTestHandler.Log;
#else
        const bool isUpdateTest = false;
        Action<string>? handOverLog = null;
#endif

        var env = new InstallEnvironment(
            IsWindows: OperatingSystem.IsWindows(),
            IsMacOS: OperatingSystem.IsMacOS(),
            IsLinux: OperatingSystem.IsLinux(),
            InstalledVersion: installedVersion,
            IsUpdateTest: isUpdateTest,
            IsVelopackInstall: isVelopack,
            VelopackCanSelfUpdate: velopackCanSelfUpdate,
            ExePath: exePath,
            ProgramFilesDir: programFilesDir,
            HasMsiRegistryMarker: hasMsiMarker,
            IsInstallDirWritable: isInstallDirWritable,
            StagingFolderPrivate: stagingPrivate,
            MsiInstallDir: msiInstallDir);

        var detected = InstallModeDetector.Detect(env);
        switch (detected.Mode)
        {
            case InstallMode.Velopack:
                Log.Information("[Update] Installer mode: velopack ({Reason})", detected.Reason);
                return velopack!;

            case InstallMode.WindowsMsi:
                Log.Information("[Update] Installer mode: msi ({Reason})", detected.Reason);
                return new WindowsMsiInstaller(stagingDir, installDir!, Path.GetFileName(exePath!), Shell.AppUpdates.Arch, onHandOverLog: handOverLog);

            case InstallMode.WindowsPortableZip:
                Log.Information("[Update] Installer mode: portable-zip ({Reason})", detected.Reason);
                return new PortableZipInstaller(stagingDir, installDir!, Path.GetFileName(exePath!), Shell.AppUpdates.Arch, onHandOverLog: handOverLog);

            case InstallMode.LinuxPortableTar:
                Log.Information("[Update] Installer mode: linux-tar ({Reason})", detected.Reason);
                return new LinuxTarInstaller(stagingDir, installDir!, Path.GetFileName(exePath!), Shell.AppUpdates.Arch, onHandOverLog: handOverLog);

            default:
                Log.Information("[Update] Installer mode: none ({Reason})", detected.Reason);
                return new NoSelfUpdate();
        }
    }
}
#endif
