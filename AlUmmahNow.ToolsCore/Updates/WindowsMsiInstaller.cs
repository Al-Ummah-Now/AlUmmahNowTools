using System.Diagnostics;
using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Instance;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// Self-updater for Windows per-machine <c>.msi</c> installs (<c>packaging/windows/tools.wxs</c>).
/// Stages the verified <c>.msi</c> inside <see cref="PrivateFolder"/>, then launches an elevated PowerShell
/// <c>-Command</c> (compact, &lt; 2080 chars) that atomically creates an admin-only directory under
/// <c>%SystemRoot%\Temp</c> with a protected <c>DirectorySecurity</c> descriptor, streams and hashes the MSI into an
/// exclusive <c>CreateNew</c> file, invokes absolute <c>msiexec.exe</c> with <c>INSTALLFOLDER</c>, and relaunches
/// unelevated when requested.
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
        StagedPackage.WaitForHelperLock(process, _stagingDir, TimeSpan.FromSeconds(3));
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
    /// Template for the compact elevated PowerShell <c>-Command</c> string (contains zero double-quote characters
    /// so outer <c>-Command "..."</c> quoting cannot break; dynamic values are pure Base64, digits, and 64-hex).
    /// </summary>
    internal const string ElevatedCommandTemplate =
        "$ErrorActionPreference='Stop';"
        + "$u=[Text.Encoding]::UTF8;$p=$u.GetString([Convert]::FromBase64String('__PKG__'));$t=$u.GetString([Convert]::FromBase64String('__TGT__'));"
        + "$f=[IO.File];$d=$env:SystemRoot+'\\Temp\\aun-'+[Guid]::NewGuid().ToString('N');"
        + "if(Test-Path -LiteralPath $d){exit 2};"
        + "$sec=New-Object Security.AccessControl.DirectorySecurity;"
        + "$sec.SetSecurityDescriptorSddlForm('D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)');"
        + "$ec=1;"
        + "try{"
        + "[void][IO.Directory]::CreateDirectory($d,$sec);"
        + "if(($f::GetAttributes($d) -band 1024) -ne 0){throw 'rp'};"
        + "if(!(Test-Path -LiteralPath $p -PathType Leaf) -or (($f::GetAttributes($p) -band 1024) -ne 0)){throw 'src'};"
        + "$m=$d+'\\u.msi';"
        + "$sh=[Security.Cryptography.SHA256]::Create();"
        + "$n=[long]0;$b=New-Object byte[] 65536;"
        + "$in=$f::Open($p,[IO.FileMode]::Open,1,1);"
        + "try{$out=$f::Open($m,[IO.FileMode]::CreateNew,2,[IO.FileShare]::None);"
        + "try{while(($r=$in.Read($b,0,$b.Length)) -gt 0){$n+=$r;if($n -gt __SIZE__){throw 'sz'};$out.Write($b,0,$r);[void]$sh.TransformBlock($b,0,$r,$b,0)};[void]$sh.TransformFinalBlock($b,0,0)}finally{$out.Dispose()}}finally{$in.Dispose()};"
        + "$h=([BitConverter]::ToString($sh.Hash) -replace '-','').ToLowerInvariant();$sh.Dispose();"
        + "if($n -ne __SIZE__ -or $h -ne '__SHA__'){throw 'sha'};"
        + "$q=[char]34;$mx=[Environment]::SystemDirectory+'\\msiexec.exe';"
        + "$ec=(Start-Process -FilePath $mx -ArgumentList ('/i '+$q+$m+$q+' INSTALLFOLDER='+$q+$t+$q+' /passive /norestart') -Wait -PassThru).ExitCode"
        + "}finally{try{[IO.Directory]::Delete($d,$true)}catch{}};"
        + "exit $ec";

    /// <summary>Formats the exact elevated <c>-ArgumentList</c> string for unit-testing length and quoting invariants.</summary>
    internal static string FormatElevatedArguments(string pkgPath, string targetDirTrimmed, long expectedSize, string expectedSha)
    {
        var pkgB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(pkgPath));
        var tgtB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(targetDirTrimmed));
        var cmd = ElevatedCommandTemplate
            .Replace("__PKG__", pkgB64, StringComparison.Ordinal)
            .Replace("__TGT__", tgtB64, StringComparison.Ordinal)
            .Replace("__SIZE__", expectedSize.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__SHA__", expectedSha.ToLowerInvariant(), StringComparison.Ordinal);
        return "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + cmd + "\"";
    }

    /// <summary>
    /// Pure-ASCII PowerShell script with zero interpolated raw paths: every parameter comes from <c>AUN_UPD_*</c>
    /// environment variables. The elevated step runs via a compact <c>-Command</c> (&lt; 2080 chars) using absolute
    /// system binaries, creates an admin-only directory atomically with <c>DirectorySecurity</c>, streams and hashes
    /// the MSI into a <c>CreateNew</c>/<c>FileShare.None</c> file, and invokes absolute <c>msiexec.exe</c>.
    /// </summary>
    internal static string BuildApplyScript()
    {
        var psSingleQuotedTemplate = ElevatedCommandTemplate.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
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

    $elevatedCmd = '{{psSingleQuotedTemplate}}'
    $elevatedCmd = $elevatedCmd.Replace('__PKG__', $pkgB64).Replace('__TGT__', $tgtB64).Replace('__SIZE__', $expectedSize.ToString([System.Globalization.CultureInfo]::InvariantCulture)).Replace('__SHA__', $expectedSha)
    if ($elevatedCmd.Contains('"')) {
        throw "Unexpected quote in elevated command"
    }
    $psArgs = '-NoProfile -NonInteractive -WindowStyle Hidden -Command "' + $elevatedCmd + '"'
    try {
        $proc = Start-Process -FilePath $sysPs -ArgumentList $psArgs -Verb RunAs -Wait -PassThru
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
}
