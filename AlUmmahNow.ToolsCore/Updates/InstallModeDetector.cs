using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AlUmmahNow.ToolsCore.Instance;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>Which self-update mechanism (if any) applies to the current installation.</summary>
public enum InstallMode
{
    None,
    Velopack,
    WindowsMsi,
    WindowsPortableZip,
    LinuxPortableTar,
}

/// <summary>Snapshot of the host environment used to decide the self-update installer cleanly and deterministically.</summary>
public sealed record InstallEnvironment(
    bool IsWindows,
    bool IsMacOS,
    bool IsLinux,
    string InstalledVersion,
    bool IsUpdateTest,
    bool IsVelopackInstall,
    bool VelopackCanSelfUpdate,
    string? ExePath,
    string? ProgramFilesDir,
    bool HasMsiRegistryMarker,
    bool IsInstallDirWritable,
    bool StagingFolderPrivate,
    string? MsiInstallDir = null);

public sealed record InstallDetectionResult(InstallMode Mode, string Reason);

/// <summary>
/// Pure install-mode detection across Velopack, Windows MSI, Windows portable ZIP, and Linux portable tar.gz.
/// Fails closed whenever a Velopack install's staging folder is unsafe, the build is a dev build (0.0.0),
/// the executable sits directly in a drive/share/filesystem root, or the staging folder cannot be made private.
/// </summary>
public static class InstallModeDetector
{
    public const string WindowsMsiFolderName = "Al Ummah Now Tools";
    public const string WindowsMsiRegistrySubKey = @"Software\Al Ummah Now\Al Ummah Now Tools";
    public const string WindowsMsiRegistryValueName = "installed";
    public const string WindowsMsiInstallDirValueName = "InstallDir";
    private const string WindowsUninstallSubKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    private static readonly string[] LinuxSystemPrefixes = ["/usr", "/opt", "/bin", "/sbin", "/lib", "/lib64"];

    public static InstallDetectionResult Detect(InstallEnvironment env)
    {
        if (env.IsVelopackInstall)
        {
            return env.VelopackCanSelfUpdate
                ? new(InstallMode.Velopack, "velopack")
                // Never fall back to portable zip on a Velopack install whose packages folder was refused.
                : new(InstallMode.None, "velopack-staging-not-private");
        }

        if (!env.IsUpdateTest && (string.IsNullOrWhiteSpace(env.InstalledVersion) || env.InstalledVersion == "0.0.0"))
            return new(InstallMode.None, "dev-build");

        if (string.IsNullOrWhiteSpace(env.ExePath))
            return new(InstallMode.None, "no-exe-path");

        var installDir = DirectoryOf(env.ExePath, env.IsWindows);
        if (string.IsNullOrWhiteSpace(installDir))
            return new(InstallMode.None, "no-install-dir");

        if (env.IsWindows)
        {
            var normalizedDir = NormalizeWindowsDir(installDir);
            if (!string.IsNullOrWhiteSpace(env.MsiInstallDir))
            {
                var normalizedMsiDir = NormalizeWindowsDir(env.MsiInstallDir);
                if (string.Equals(normalizedDir, normalizedMsiDir, StringComparison.OrdinalIgnoreCase))
                {
                    if (!env.StagingFolderPrivate)
                        return new(InstallMode.None, "staging-not-private");
                    return new(InstallMode.WindowsMsi, "msi-install-dir");
                }
                // Running exe is NOT in the registered MSI InstallDir: do not treat it as MSI even if read-only.
            }
            else
            {
                // Legacy MSI installs (v2026.12.11 and earlier) wrote installed=1 without InstallDir.
                var normalizedPf = string.IsNullOrWhiteSpace(env.ProgramFilesDir) ? null : NormalizeWindowsDir(env.ProgramFilesDir);
                var expectedMsiDir = normalizedPf is null ? null : normalizedPf + "\\" + WindowsMsiFolderName;
                var matchesDefaultMsiDir = expectedMsiDir is not null
                    && string.Equals(normalizedDir, expectedMsiDir, StringComparison.OrdinalIgnoreCase);

                if (matchesDefaultMsiDir && (env.HasMsiRegistryMarker || !env.IsInstallDirWritable))
                {
                    if (!env.StagingFolderPrivate)
                        return new(InstallMode.None, "staging-not-private");
                    return new(InstallMode.WindowsMsi, "msi-program-files");
                }
            }

            if (InstallGuard.RootOf(env.ExePath, mac: false) is null)
                return new(InstallMode.None, "unsafe-install-root");

            if (!env.IsInstallDirWritable)
                return new(InstallMode.None, "install-dir-not-writable");

            if (!env.StagingFolderPrivate)
                return new(InstallMode.None, "staging-not-private");

            return new(InstallMode.WindowsPortableZip, "portable-zip");
        }

        if (env.IsMacOS)
            return new(InstallMode.None, "macos-not-velopack");

        if (env.IsLinux)
        {
            if (InstallGuard.RootOf(env.ExePath, mac: false) is null)
                return new(InstallMode.None, "unsafe-install-root");

            if (IsLinuxSystemPath(installDir))
                return new(InstallMode.None, "linux-system-install");

            if (!env.IsInstallDirWritable)
                return new(InstallMode.None, "install-dir-not-writable");

            if (!env.StagingFolderPrivate)
                return new(InstallMode.None, "staging-not-private");

            return new(InstallMode.LinuxPortableTar, "linux-tar");
        }

        return new(InstallMode.None, "unsupported-platform");
    }

    /// <summary>Verifies write access to <paramref name="directory"/> by creating and immediately deleting a temporary probe file.</summary>
    public static bool ProbeDirectoryWritable(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;
        var probe = Path.Combine(directory, $".aun-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort probe cleanup
            }
        }
    }

    /// <summary>Reads <c>HKLM\Software\Al Ummah Now\Al Ummah Now Tools\installed == 1</c> set by <c>packaging/windows/tools.wxs</c>.</summary>
    [SupportedOSPlatform("windows")]
    public static bool ReadWindowsMsiRegistryMarker()
    {
        const uint keyRead64 = 0x20019 | 0x0100; // KEY_READ | KEY_WOW64_64KEY
        const uint keyRead = 0x20019;
        return ReadHklmDword(WindowsMsiRegistrySubKey, WindowsMsiRegistryValueName, keyRead64) == 1
            || ReadHklmDword(WindowsMsiRegistrySubKey, WindowsMsiRegistryValueName, keyRead) == 1;
    }

    /// <summary>
    /// Reads the MSI install directory from <c>HKLM\Software\Al Ummah Now\Al Ummah Now Tools\InstallDir</c>,
    /// falling back to the Windows Installer Uninstall entry's <c>InstallLocation</c>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? ReadWindowsMsiInstallDir()
    {
        const uint keyRead64 = 0x20019 | 0x0100; // KEY_READ | KEY_WOW64_64KEY
        const uint keyRead = 0x20019;

        var direct = ReadHklmString(WindowsMsiRegistrySubKey, WindowsMsiInstallDirValueName, keyRead64)
            ?? ReadHklmString(WindowsMsiRegistrySubKey, WindowsMsiInstallDirValueName, keyRead);
        if (!string.IsNullOrWhiteSpace(direct)) return direct;

        return FindUninstallInstallLocation(keyRead64) ?? FindUninstallInstallLocation(keyRead);
    }

    internal static bool IsLinuxSystemPath(string directory)
    {
        var normalized = directory.Replace('\\', '/').TrimEnd('/');
        if (normalized.Length == 0) return true;
        foreach (var prefix in LinuxSystemPrefixes)
        {
            if (string.Equals(normalized, prefix, StringComparison.Ordinal)
                || normalized.StartsWith(prefix + "/", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string? DirectoryOf(string exePath, bool windows)
    {
        var last = windows ? exePath.LastIndexOfAny(['\\', '/']) : exePath.LastIndexOf('/');
        if (last < 0) return null;
        if (last == 0) return windows ? null : "/";
        return exePath[..last];
    }

    private static string NormalizeWindowsDir(string dir) => dir.Replace('/', '\\').TrimEnd('\\');

    [SupportedOSPlatform("windows")]
    private static string? FindUninstallInstallLocation(uint access)
    {
        try
        {
            var hklm = new IntPtr(unchecked((int)0x80000002));
            if (RegOpenKeyExW(hklm, WindowsUninstallSubKey, 0, access, out var rootKey) != 0) return null;
            try
            {
                var nameBuf = new char[256];
                for (uint idx = 0; ; idx++)
                {
                    uint nameLen = (uint)nameBuf.Length;
                    var rc = RegEnumKeyExW(rootKey, idx, nameBuf, ref nameLen, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (rc != 0) break;
                    var subName = new string(nameBuf, 0, (int)nameLen);
                    var subPath = WindowsUninstallSubKey + "\\" + subName;
                    if (ReadHklmDword(subPath, "WindowsInstaller", access) != 1) continue;
                    if (!string.Equals(ReadHklmString(subPath, "DisplayName", access), WindowsMsiFolderName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(ReadHklmString(subPath, "Publisher", access), "Al Ummah Now", StringComparison.OrdinalIgnoreCase)) continue;
                    var loc = ReadHklmString(subPath, "InstallLocation", access);
                    if (!string.IsNullOrWhiteSpace(loc)) return loc;
                }
                return null;
            }
            finally
            {
                RegCloseKey(rootKey);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static uint? ReadHklmDword(string subKey, string valueName, uint access)
    {
        try
        {
            var hklm = new IntPtr(unchecked((int)0x80000002));
            if (RegOpenKeyExW(hklm, subKey, 0, access, out var hKey) != 0) return null;
            try
            {
                uint size = sizeof(uint);
                const uint regDword = 4;
                if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out var type, out var data, ref size) == 0 && type == regDword)
                    return data;
                return null;
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? ReadHklmString(string subKey, string valueName, uint access)
    {
        try
        {
            var hklm = new IntPtr(unchecked((int)0x80000002));
            if (RegOpenKeyExW(hklm, subKey, 0, access, out var hKey) != 0) return null;
            try
            {
                uint size = 0;
                const uint regSz = 1;
                const uint regExpandSz = 2;
                if (RegQueryValueExWString(hKey, valueName, IntPtr.Zero, out var type, null, ref size) != 0
                    || (type != regSz && type != regExpandSz)
                    || size < 2 || size > 65536)
                    return null;

                var buffer = new char[(size + 1) / 2];
                if (RegQueryValueExWString(hKey, valueName, IntPtr.Zero, out _, buffer, ref size) != 0)
                    return null;

                var len = (int)(size / 2);
                while (len > 0 && buffer[len - 1] == '\0') len--;
                return len > 0 ? new string(buffer, 0, len) : null;
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, out uint lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", EntryPoint = "RegQueryValueExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegQueryValueExWString(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, [Out] char[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegEnumKeyExW(IntPtr hKey, uint dwIndex, [Out] char[] lpName, ref uint lpcchName, IntPtr lpReserved, IntPtr lpClass, IntPtr lpcchClass, IntPtr lpftLastWriteTime);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(IntPtr hKey);
}
