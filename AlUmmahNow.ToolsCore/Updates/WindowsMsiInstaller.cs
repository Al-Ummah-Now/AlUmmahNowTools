using System.Diagnostics;
using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Instance;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// Self-updater for Windows per-machine <c>.msi</c> installs (<c>packaging/windows/tools.wxs</c>).
/// Stages the verified <c>.msi</c> inside <see cref="PrivateFolder"/>, then launches an elevated PowerShell
/// <c>-EncodedCommand</c> that copies the MSI into a fresh admin-only directory under <c>%SystemRoot%\Temp</c>,
/// re-verifies exact byte size and SHA-256 on that admin-only copy, runs absolute <c>msiexec.exe</c> with
/// <c>INSTALLFOLDER</c>, and relaunches the app unelevated when requested.
/// </summary>
public sealed class WindowsMsiInstaller : IUpdateInstaller
{
    private readonly string _stagingDir;
    private readonly string _targetDir;
    private readonly string _exeName;
    private readonly string _arch;
    private readonly string _privateRoot;
    private readonly Action<string>? _onHandOverLog;
    private readonly bool _ready;
    private StagedPackage? _package;
    private CoreArtifact? _artifact;

    public WindowsMsiInstaller(
        string stagingDir,
        string targetDir,
        string exeName,
        string arch,
        string? privateRoot = null,
        Action<string>? onHandOverLog = null)
    {
        _stagingDir = stagingDir;
        _targetDir = targetDir;
        _exeName = exeName;
        _arch = arch;
        _privateRoot = privateRoot ?? PrivateFolder.UserRoot;
        _onHandOverLog = onHandOverLog;
        try
        {
            PrivateFolder.Ensure(_stagingDir, _privateRoot);
            StagedPackage.Clear(_stagingDir);
            _ready = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ready = false;
        }
    }

    public string ArtifactKind => "msi";
    public bool CanSelfUpdate => _ready;

    public Task StageAsync(string packagePath, CoreRelease release, CoreArtifact artifact, CancellationToken cancel)
    {
        if (!_ready) throw new InvalidOperationException("not a self-updating install");
        cancel.ThrowIfCancellationRequested();
        var fileName = $"tools-{release.Version}-{_arch}.msi";
        var package = StagedPackage.Prepare(_stagingDir, fileName, artifact, _privateRoot);
        File.Copy(packagePath, package.Path, overwrite: true);
        package.Verify();
        _package = package;
        _artifact = artifact;
        return Task.CompletedTask;
    }

    public void VerifyStaged()
    {
        if (_package is null || _artifact is null) throw new UpdateVerificationException("hash");
        _package.Verify();
    }

    public void Discard()
    {
        _package?.Discard();
        _package = null;
        _artifact = null;
    }

    public void ApplyOnExit() => Apply(restart: false);
    public void ApplyAndRestart() => Apply(restart: true);

    private void Apply(bool restart)
    {
        if (!_ready || _package is null || _artifact is null) return;
#if UPDATE_TEST
        if (restart && Environment.GetEnvironmentVariable("TOOLS_UPDATE_TEST_NO_UPDATER") == "1")
            throw new IOException("update test: the updater does not start");
        _onHandOverLog?.Invoke($"handed over {DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
#endif
        PrivateFolder.Ensure(_stagingDir, _privateRoot);
        var scriptPath = Path.Combine(_stagingDir, $"apply-update-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(scriptPath, BuildApplyScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var startInfo = BuildProcessStartInfo(scriptPath, restart);
        using var process = Process.Start(startInfo) ?? throw new IOException("failed to start MSI update helper");
    }

    internal ProcessStartInfo BuildProcessStartInfo(string scriptPath, bool restart)
    {
        if (_package is null || _artifact is null)
            throw new InvalidOperationException("no staged package");

        var systemPowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var powerShell = File.Exists(systemPowerShell) ? systemPowerShell : "powershell.exe";

        var psi = new ProcessStartInfo(powerShell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _stagingDir,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);

        psi.Environment["AUN_UPD_PID"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        psi.Environment["AUN_UPD_LOCK"] = Path.Combine(_stagingDir, InstallGuard.UpdaterLockFileName);
        psi.Environment["AUN_UPD_PKG"] = _package.Path;
        psi.Environment["AUN_UPD_SIZE"] = _artifact.Size.ToString(CultureInfo.InvariantCulture);
        psi.Environment["AUN_UPD_SHA256"] = _artifact.Sha256.ToLowerInvariant();
        psi.Environment["AUN_UPD_TARGET_DIR"] = _targetDir;
        psi.Environment["AUN_UPD_EXE_NAME"] = _exeName;
        psi.Environment["AUN_UPD_SCRIPT"] = scriptPath;
        psi.Environment["AUN_UPD_RESTART"] = restart ? "1" : "0";
        return psi;
    }

    /// <summary>
    /// Pure-ASCII PowerShell script with zero interpolated raw paths: every parameter comes from <c>AUN_UPD_*</c>
    /// environment variables. The elevated step runs via <c>-EncodedCommand</c> using absolute system binaries,
    /// copies the staged MSI into a fresh admin-only directory under <c>%SystemRoot%\Temp</c>, re-verifies exact size
    /// and SHA-256 on that admin-only copy to prevent UAC-window TOCTOU swaps, and invokes absolute <c>msiexec.exe</c>.
    /// </summary>
    internal static string BuildApplyScript() => """
$ErrorActionPreference = 'Stop'

$parentPid = [int]$env:AUN_UPD_PID
$lockPath = $env:AUN_UPD_LOCK
$pkgPath = $env:AUN_UPD_PKG
$expectedSize = [long]$env:AUN_UPD_SIZE
$expectedSha = $env:AUN_UPD_SHA256.ToLowerInvariant()
$targetDir = $env:AUN_UPD_TARGET_DIR
$exeName = $env:AUN_UPD_EXE_NAME
$scriptPath = $env:AUN_UPD_SCRIPT
$restart = $env:AUN_UPD_RESTART

$lockStream = $null
try {
    $lockStream = [System.IO.File]::Open(
        $lockPath,
        [System.IO.FileMode]::OpenOrCreate,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
} catch {
    exit 0
}

$shouldRelaunch = $false
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while ($parentPid -gt 0 -and [DateTime]::UtcNow -lt $deadline) {
        $parent = Get-Process -Id $parentPid -ErrorAction SilentlyContinue
        if (-not $parent) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($parentPid -gt 0 -and (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) {
        throw "Parent process did not exit in time"
    }

    if ($expectedSha -notmatch '^[0-9a-f]{64}$') {
        throw "Invalid expected SHA-256"
    }
    if ($expectedSize -le 0) {
        throw "Invalid expected size"
    }
    $targetTrim = $targetDir.TrimEnd('\', '/')
    if ([string]::IsNullOrWhiteSpace($targetTrim) -or $targetTrim.Contains('"') -or ($targetTrim -match '[\x00-\x1f]')) {
        throw "Invalid target directory"
    }
    if ([string]::IsNullOrWhiteSpace($pkgPath) -or $pkgPath.Contains('"') -or ($pkgPath -match '[\x00-\x1f]')) {
        throw "Invalid package path"
    }

    if (-not (Test-Path -LiteralPath $pkgPath -PathType Leaf)) {
        throw "Staged MSI missing"
    }
    $pkgInfo = [System.IO.FileInfo]::new($pkgPath)
    if (($pkgInfo.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Staged MSI is a reparse point"
    }
    if ($pkgInfo.Length -ne $expectedSize) {
        throw "Staged MSI size mismatch"
    }

    $pkgB64 = [System.Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($pkgPath))
    $tgtB64 = [System.Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($targetTrim))
    $sysPs = Join-Path ([System.Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'

    # Compact elevated command: creates an admin-only dir under %SystemRoot%\Temp, copies the MSI there,
    # re-verifies exact byte size and SHA-256 on the admin-only copy, then invokes absolute msiexec.exe.
    $elevated = @(
        '$ErrorActionPreference=''Stop''',
        ('$p=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(''' + $pkgB64 + '''))'),
        ('$t=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(''' + $tgtB64 + '''))'),
        '$rp=[IO.FileAttributes]::ReparsePoint',
        '$d=Join-Path (Join-Path $env:SystemRoot ''Temp'') (''aun-msi-''+[Guid]::NewGuid().ToString(''N''))',
        '$ec=1',
        'try{',
        '$di=[IO.Directory]::CreateDirectory($d)',
        '$acl=New-Object Security.AccessControl.DirectorySecurity',
        '$acl.SetAccessRuleProtection($true,$false)',
        'foreach($s in ''S-1-5-18'',''S-1-5-32-544''){$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($s)),''FullControl'',''ContainerInherit,ObjectInherit'',''None'',''Allow'')))}',
        '$di.SetAccessControl($acl)',
        'if(([IO.File]::GetAttributes($d) -band $rp) -ne 0){throw ''rp''}',
        'if(!(Test-Path -LiteralPath $p -PathType Leaf) -or (([IO.File]::GetAttributes($p) -band $rp) -ne 0)){throw ''src''}',
        '$m=Join-Path $d ''u.msi''',
        '[IO.File]::Copy($p,$m,$true)',
        '$fi=[IO.FileInfo]::new($m)',
        ('if(($fi.Attributes -band $rp) -ne 0 -or $fi.Length -ne ' + $expectedSize + '){throw ''sz''}'),
        '$sh=[Security.Cryptography.SHA256]::Create()',
        '$fs=[IO.File]::OpenRead($m)',
        'try{$h=([BitConverter]::ToString($sh.ComputeHash($fs)) -replace ''-'','''').ToLowerInvariant()}finally{$fs.Dispose();$sh.Dispose()}',
        ('if($h -ne ''' + $expectedSha + '''){throw ''sha''}'),
        '$mx=Join-Path ([Environment]::SystemDirectory) ''msiexec.exe''',
        '$pr=Start-Process -FilePath $mx -ArgumentList (''/i "''+$m+''" INSTALLFOLDER="''+$t+''" /passive /norestart'') -Wait -PassThru',
        '$ec=$pr.ExitCode',
        '}finally{Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction SilentlyContinue}',
        'exit $ec'
    ) -join "`n"

    $encodedCmd = [System.Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($elevated))
    try {
        $proc = Start-Process -FilePath $sysPs -ArgumentList @('-NoProfile', '-NonInteractive', '-WindowStyle', 'Hidden', '-EncodedCommand', $encodedCmd) -Verb RunAs -Wait -PassThru
        if ($proc -and ($proc.ExitCode -eq 0 -or $proc.ExitCode -eq 3010 -or $proc.ExitCode -eq 1602)) {
            $shouldRelaunch = $true
        }
    } catch [System.ComponentModel.Win32Exception] {
        # ERROR_CANCELLED (1223): user cancelled UAC prompt; relaunch existing version so user is not stranded
        if ($_.Exception.NativeErrorCode -eq 1223) {
            $shouldRelaunch = $true
        }
    } catch [System.InvalidOperationException] {
        # Windows PowerShell 5.1 can surface a cancelled UAC prompt as InvalidOperationException
        $shouldRelaunch = $true
    }
} finally {
    Remove-Item -LiteralPath $pkgPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
    if ($lockStream) {
        $lockStream.Dispose()
    }
    if ($restart -eq '1' -and $shouldRelaunch) {
        foreach ($entry in @(Get-ChildItem env:AUN_UPD_* -ErrorAction SilentlyContinue)) {
            Remove-Item ("env:" + $entry.Name) -ErrorAction SilentlyContinue
        }
        $exePath = Join-Path $targetDir $exeName
        if (Test-Path -LiteralPath $exePath -PathType Leaf) {
            Start-Process -FilePath $exePath -WorkingDirectory $targetDir
        }
    }
}
""";
}
