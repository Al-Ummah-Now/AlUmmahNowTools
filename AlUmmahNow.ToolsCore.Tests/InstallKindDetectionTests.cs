using AlUmmahNow.ToolsCore.Updates;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>Pure install-mode detection across Velopack, Windows MSI, Windows portable ZIP, and Linux portable tar.gz.</summary>
public sealed class InstallKindDetectionTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("tools-detect-").FullName;

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    private static InstallEnvironment BaseWindows(
        string? exePath = @"C:\Tools\AlUmmahNow.VisualImporterUno.exe",
        string installedVersion = "2026.12.11",
        bool isUpdateTest = false,
        bool isVelopack = false,
        bool velopackCanSelfUpdate = false,
        string? programFilesDir = @"C:\Program Files",
        bool hasMsiMarker = false,
        bool isWritable = true,
        bool stagingPrivate = true,
        string? msiInstallDir = null) => new(
            IsWindows: true,
            IsMacOS: false,
            IsLinux: false,
            InstalledVersion: installedVersion,
            IsUpdateTest: isUpdateTest,
            IsVelopackInstall: isVelopack,
            VelopackCanSelfUpdate: velopackCanSelfUpdate,
            ExePath: exePath,
            ProgramFilesDir: programFilesDir,
            HasMsiRegistryMarker: hasMsiMarker,
            IsInstallDirWritable: isWritable,
            StagingFolderPrivate: stagingPrivate,
            MsiInstallDir: msiInstallDir);

    private static InstallEnvironment BaseLinux(
        string? exePath = "/home/user/apps/tools/AlUmmahNow.VisualImporterUno",
        string installedVersion = "2026.12.11",
        bool isUpdateTest = false,
        bool isWritable = true,
        bool stagingPrivate = true) => new(
            IsWindows: false,
            IsMacOS: false,
            IsLinux: true,
            InstalledVersion: installedVersion,
            IsUpdateTest: isUpdateTest,
            IsVelopackInstall: false,
            VelopackCanSelfUpdate: false,
            ExePath: exePath,
            ProgramFilesDir: null,
            HasMsiRegistryMarker: false,
            IsInstallDirWritable: isWritable,
            StagingFolderPrivate: stagingPrivate);

    [Fact]
    public void Velopack_install_uses_velopack_when_private_and_fails_closed_when_not()
    {
        var ok = InstallModeDetector.Detect(BaseWindows(
            exePath: @"C:\Users\me\AppData\Local\AlUmmahNow.Tools\current\AlUmmahNow.VisualImporterUno.exe",
            isVelopack: true,
            velopackCanSelfUpdate: true));
        Assert.Equal(InstallMode.Velopack, ok.Mode);

        // Must fail closed rather than falling back to PortableZip and overwriting Velopack's current\ directory
        var refused = InstallModeDetector.Detect(BaseWindows(
            exePath: @"C:\Users\me\AppData\Local\AlUmmahNow.Tools\current\AlUmmahNow.VisualImporterUno.exe",
            isVelopack: true,
            velopackCanSelfUpdate: false,
            isWritable: true,
            stagingPrivate: true));
        Assert.Equal(InstallMode.None, refused.Mode);
        Assert.Equal("velopack-staging-not-private", refused.Reason);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Al Ummah Now Tools\AlUmmahNow.VisualImporterUno.exe", true, false, null)]
    [InlineData(@"C:\Program Files\Al Ummah Now Tools\AlUmmahNow.VisualImporterUno.exe", true, true, null)]
    [InlineData(@"C:\Program Files\Al Ummah Now Tools\AlUmmahNow.VisualImporterUno.exe", false, false, null)]
    [InlineData(@"D:\Apps\Tools\AlUmmahNow.VisualImporterUno.exe", true, true, @"D:\Apps\Tools\")]
    [InlineData(@"D:\Apps\Tools\AlUmmahNow.VisualImporterUno.exe", true, false, @"D:\Apps\Tools")]
    public void Windows_msi_is_detected_by_msi_install_dir_or_legacy_program_files_path(string exePath, bool hasMarker, bool writable, string? msiInstallDir)
    {
        var result = InstallModeDetector.Detect(BaseWindows(
            exePath: exePath,
            hasMsiMarker: hasMarker,
            isWritable: writable,
            msiInstallDir: msiInstallDir));
        Assert.Equal(InstallMode.WindowsMsi, result.Mode);
    }

    [Fact]
    public void Windows_portable_zip_in_writable_folder_is_detected_even_if_msi_is_also_installed()
    {
        var result = InstallModeDetector.Detect(BaseWindows(
            exePath: @"D:\Portable\AlUmmahNowTools\AlUmmahNow.VisualImporterUno.exe",
            hasMsiMarker: true,
            isWritable: true,
            msiInstallDir: @"C:\Program Files\Al Ummah Now Tools\"));
        Assert.Equal(InstallMode.WindowsPortableZip, result.Mode);
    }

    [Theory]
    [InlineData(@"C:\Program Files\Al Ummah Now Tools\")]
    [InlineData(null)]
    public void Read_only_portable_copy_outside_msi_dir_is_not_treated_as_msi(string? msiInstallDir)
    {
        var result = InstallModeDetector.Detect(BaseWindows(
            exePath: @"D:\ReadOnlyPortable\AlUmmahNow.VisualImporterUno.exe",
            hasMsiMarker: true,
            isWritable: false,
            msiInstallDir: msiInstallDir));
        Assert.Equal(InstallMode.None, result.Mode);
        Assert.Equal("install-dir-not-writable", result.Reason);
    }

    [Theory]
    [InlineData(@"C:\AlUmmahNow.VisualImporterUno.exe")]
    [InlineData(@"\\server\share\AlUmmahNow.VisualImporterUno.exe")]
    public void Drive_root_and_unc_share_root_are_refused(string exePath)
    {
        var result = InstallModeDetector.Detect(BaseWindows(exePath: exePath, isWritable: true));
        Assert.Equal(InstallMode.None, result.Mode);
        Assert.Equal("unsafe-install-root", result.Reason);
    }

    [Fact]
    public void Read_only_non_msi_windows_folder_is_refused()
    {
        var result = InstallModeDetector.Detect(BaseWindows(
            exePath: @"D:\LockedTools\AlUmmahNow.VisualImporterUno.exe",
            hasMsiMarker: false,
            isWritable: false));
        Assert.Equal(InstallMode.None, result.Mode);
        Assert.Equal("install-dir-not-writable", result.Reason);
    }

    [Fact]
    public void Dev_build_0_0_0_is_refused_unless_update_test_is_enabled()
    {
        var devWin = InstallModeDetector.Detect(BaseWindows(installedVersion: "0.0.0", isUpdateTest: false));
        Assert.Equal(InstallMode.None, devWin.Mode);
        Assert.Equal("dev-build", devWin.Reason);

        var testWin = InstallModeDetector.Detect(BaseWindows(installedVersion: "0.0.0", isUpdateTest: true));
        Assert.Equal(InstallMode.WindowsPortableZip, testWin.Mode);

        var devLinux = InstallModeDetector.Detect(BaseLinux(installedVersion: "0.0.0", isUpdateTest: false));
        Assert.Equal(InstallMode.None, devLinux.Mode);
    }

    [Fact]
    public void Non_private_staging_folder_disables_all_non_velopack_installers()
    {
        Assert.Equal(InstallMode.None, InstallModeDetector.Detect(BaseWindows(
            exePath: @"C:\Program Files\Al Ummah Now Tools\AlUmmahNow.VisualImporterUno.exe",
            hasMsiMarker: true,
            stagingPrivate: false)).Mode);
        Assert.Equal(InstallMode.None, InstallModeDetector.Detect(BaseWindows(stagingPrivate: false)).Mode);
        Assert.Equal(InstallMode.None, InstallModeDetector.Detect(BaseLinux(stagingPrivate: false)).Mode);
    }

    [Theory]
    [InlineData("/opt/alummahnow-tools/AlUmmahNow.VisualImporterUno")]
    [InlineData("/usr/bin/AlUmmahNow.VisualImporterUno")]
    [InlineData("/usr/local/lib/tools/AlUmmahNow.VisualImporterUno")]
    [InlineData("/bin/AlUmmahNow.VisualImporterUno")]
    [InlineData("/sbin/AlUmmahNow.VisualImporterUno")]
    [InlineData("/lib/tools/AlUmmahNow.VisualImporterUno")]
    [InlineData("/lib64/tools/AlUmmahNow.VisualImporterUno")]
    public void Linux_system_installs_including_deb_in_opt_are_refused(string exePath)
    {
        var result = InstallModeDetector.Detect(BaseLinux(exePath: exePath, isWritable: true));
        Assert.Equal(InstallMode.None, result.Mode);
        Assert.Equal("linux-system-install", result.Reason);
    }

    [Fact]
    public void Linux_root_directory_and_read_only_user_dir_are_refused()
    {
        Assert.Equal(InstallMode.None, InstallModeDetector.Detect(BaseLinux(exePath: "/AlUmmahNow.VisualImporterUno")).Mode);
        var ro = InstallModeDetector.Detect(BaseLinux(isWritable: false));
        Assert.Equal(InstallMode.None, ro.Mode);
        Assert.Equal("install-dir-not-writable", ro.Reason);
    }

    [Fact]
    public void Linux_writable_user_directory_uses_linux_tar()
    {
        var result = InstallModeDetector.Detect(BaseLinux());
        Assert.Equal(InstallMode.LinuxPortableTar, result.Mode);
    }

    [Fact]
    public void Macos_non_velopack_install_returns_none()
    {
        var result = InstallModeDetector.Detect(new InstallEnvironment(
            IsWindows: false, IsMacOS: true, IsLinux: false,
            InstalledVersion: "2026.12.11", IsUpdateTest: false,
            IsVelopackInstall: false, VelopackCanSelfUpdate: false,
            ExePath: "/Applications/Al Ummah Now Tools.app/Contents/MacOS/AlUmmahNow.VisualImporterUno",
            ProgramFilesDir: null, HasMsiRegistryMarker: false,
            IsInstallDirWritable: true, StagingFolderPrivate: true));
        Assert.Equal(InstallMode.None, result.Mode);
        Assert.Equal("macos-not-velopack", result.Reason);
    }

    [Fact]
    public void ProbeDirectoryWritable_succeeds_on_writable_dir_and_cleans_up_probe_file()
    {
        Assert.True(InstallModeDetector.ProbeDirectoryWritable(_tempDir));
        Assert.Empty(Directory.GetFiles(_tempDir));
        Assert.False(InstallModeDetector.ProbeDirectoryWritable(Path.Combine(_tempDir, "does-not-exist")));
    }
}
