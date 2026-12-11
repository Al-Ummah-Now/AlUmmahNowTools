using System.Diagnostics;
using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Instance;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// Self-updater for Windows portable <c>.zip</c> installs.
/// Stages and validates the verified <c>.zip</c> in <see cref="PrivateFolder"/> (including zip-slip and main exe checks),
/// then applies on exit via a detached PowerShell helper with transactional backup/rollback that preserves unrelated user files.
/// </summary>
public sealed class PortableZipInstaller : IUpdateInstaller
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

    public PortableZipInstaller(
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

    public string ArtifactKind => "zip";
    public bool CanSelfUpdate => _ready;

    public Task StageAsync(string packagePath, CoreRelease release, CoreArtifact artifact, CancellationToken cancel)
    {
        if (!_ready) throw new InvalidOperationException("not a self-updating install");
        cancel.ThrowIfCancellationRequested();
        var fileName = $"tools-{release.Version}-{_arch}.zip";
        var package = StagedPackage.Prepare(_stagingDir, fileName, artifact, _privateRoot);
        try
        {
            File.Copy(packagePath, package.Path, overwrite: true);
            package.Verify();
            PortableArchiveValidator.ValidateZip(package.Path, _exeName);
            _package = package;
            _artifact = artifact;
            return Task.CompletedTask;
        }
        catch
        {
            package.Discard();
            throw;
        }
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
        var runId = Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(_stagingDir, $"apply-update-{runId}.ps1");
        File.WriteAllText(scriptPath, BuildApplyScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var startInfo = BuildProcessStartInfo(scriptPath, restart, runId);
        using var process = Process.Start(startInfo) ?? throw new IOException("failed to start portable ZIP update helper");
    }

    internal ProcessStartInfo BuildProcessStartInfo(string scriptPath, bool restart, string runId)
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
        psi.Environment["AUN_UPD_STAGING_DIR"] = _stagingDir;
        psi.Environment["AUN_UPD_SCRIPT"] = scriptPath;
        psi.Environment["AUN_UPD_RESTART"] = restart ? "1" : "0";
        psi.Environment["AUN_UPD_RUN_ID"] = runId;
        return psi;
    }

    /// <summary>
    /// Pure-ASCII PowerShell script with zero interpolated paths: every parameter comes from <c>AUN_UPD_*</c>
    /// environment variables. Performs full verification, zip-slip-checked extraction, and transactional swap with rollback.
    /// </summary>
    internal static string BuildApplyScript() => """
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$parentPid = [int]$env:AUN_UPD_PID
$lockPath = $env:AUN_UPD_LOCK
$pkgPath = $env:AUN_UPD_PKG
$expectedSize = [long]$env:AUN_UPD_SIZE
$expectedSha = $env:AUN_UPD_SHA256.ToLowerInvariant()
$targetDir = $env:AUN_UPD_TARGET_DIR
$exeName = $env:AUN_UPD_EXE_NAME
$stagingDir = $env:AUN_UPD_STAGING_DIR
$scriptPath = $env:AUN_UPD_SCRIPT
$restart = $env:AUN_UPD_RESTART
$runId = $env:AUN_UPD_RUN_ID

function Copy-WithRetry([string]$src, [string]$dst) {
    $parent = [System.IO.Path]::GetDirectoryName($dst)
    if ($parent -and -not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    for ($attempt = 0; $attempt -lt 15; $attempt++) {
        try {
            [System.IO.File]::Copy($src, $dst, $true)
            return
        } catch {
            if ($attempt -ge 14) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
}

function Remove-FileWithRetry([string]$path) {
    for ($attempt = 0; $attempt -lt 15; $attempt++) {
        try {
            if (Test-Path -LiteralPath $path -PathType Leaf) {
                [System.IO.File]::Delete($path)
            }
            return
        } catch {
            if ($attempt -ge 14) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
}

function Remove-EmptyParents([string]$dir, [string]$stopAt) {
    $cur = [System.IO.Path]::GetFullPath($dir).TrimEnd('\', '/')
    $stop = [System.IO.Path]::GetFullPath($stopAt).TrimEnd('\', '/')
    while (-not [string]::Equals($cur, $stop, [System.StringComparison]::OrdinalIgnoreCase) -and $cur.Length -gt $stop.Length) {
        try {
            if (-not (Test-Path -LiteralPath $cur -PathType Container)) { break }
            if (@(Get-ChildItem -LiteralPath $cur -Force).Count -gt 0) { break }
            [System.IO.Directory]::Delete($cur)
            $next = [System.IO.Path]::GetDirectoryName($cur)
            if (-not $next) { break }
            $cur = $next.TrimEnd('\', '/')
        } catch {
            break
        }
    }
}

function Test-SafeRelativePath([string]$raw, [bool]$allowTrailing) {
    if ([string]::IsNullOrEmpty($raw)) { return $null }
    if ($raw.IndexOfAny([char[]]@([char]0, [char]13, [char]10)) -ge 0) { return $null }
    if ($raw.StartsWith('/') -or $raw.StartsWith('\')) { return $null }
    $u = $raw.Replace('\', '/')
    if ($allowTrailing) { $u = $u.TrimEnd('/') }
    if ($u.Length -eq 0) { return '' }
    if ($u.StartsWith('/') -or [System.IO.Path]::IsPathRooted($u)) { return $null }
    $parts = $u.Split('/')
    foreach ($seg in $parts) {
        if ($seg.Length -eq 0 -or $seg -eq '.' -or $seg -eq '..' -or $seg.Contains(':')) { return $null }
    }
    return ($parts -join '/')
}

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

$targetFull = [System.IO.Path]::GetFullPath($targetDir).TrimEnd('\', '/')
$targetRootSep = $targetFull + '\'
$exeFull = [System.IO.Path]::GetFullPath((Join-Path $targetFull $exeName))
$extractDir = Join-Path $stagingDir ("extract-" + $runId)
$backupDir = Join-Path $targetFull (".aun-update-backup-" + $runId)
$manifestPath = Join-Path $targetFull ".aun-portable-files.txt"

$swapStarted = $false
$committed = $false
$abortNoRelaunch = $false
$backedUp = New-Object 'System.Collections.Generic.List[string]'
$backedUpSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$added = New-Object 'System.Collections.Generic.List[string]'

try {
    # 1. Wait up to 60s for parent PID to exit
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while ($parentPid -gt 0 -and [DateTime]::UtcNow -lt $deadline) {
        $parent = Get-Process -Id $parentPid -ErrorAction SilentlyContinue
        if (-not $parent) { break }
        Start-Sleep -Milliseconds 250
    }
    if ($parentPid -gt 0 -and (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) {
        $abortNoRelaunch = $true
        throw "Parent process did not exit in time"
    }

    # 2. Refuse and abort cleanly if another copy is still running from targetDir
    $procName = [System.IO.Path]::GetFileNameWithoutExtension($exeName)
    for ($check = 0; $check -lt 8; $check++) {
        $otherRunning = $false
        foreach ($p in @(Get-Process -Name $procName -ErrorAction SilentlyContinue)) {
            try {
                $pPath = $p.MainModule.FileName
                if ($pPath -and [string]::Equals([System.IO.Path]::GetFullPath($pPath), $exeFull, [System.StringComparison]::OrdinalIgnoreCase)) {
                    $otherRunning = $true
                    break
                }
            } catch {
                # Another user's process or exited while inspecting
            }
        }
        if (-not $otherRunning) { break }
        if ($check -eq 7) {
            $abortNoRelaunch = $true
            throw "Another copy is running from $targetFull"
        }
        Start-Sleep -Milliseconds 250
    }

    # 3. Re-verify staged ZIP is not a reparse point and matches exact size and SHA-256
    if (-not (Test-Path -LiteralPath $pkgPath -PathType Leaf)) { throw "Staged ZIP missing" }
    $pkgInfo = [System.IO.FileInfo]::new($pkgPath)
    if (($pkgInfo.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Staged ZIP is a reparse point" }
    if ($pkgInfo.Length -ne $expectedSize) { throw "Staged ZIP size mismatch" }
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fs = [System.IO.File]::Open($pkgPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
        try {
            $actualSha = ([System.BitConverter]::ToString($sha256.ComputeHash($fs)) -replace '-', '').ToLowerInvariant()
        } finally {
            $fs.Dispose()
        }
    } finally {
        $sha256.Dispose()
    }
    if ($actualSha -ne $expectedSha) { throw "Staged ZIP SHA-256 mismatch" }

    # 4. Extract ZIP into fresh extract-<runId> inside stagingDir, verifying every entry stays inside extractDir
    New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
    $extractRootSep = [System.IO.Path]::GetFullPath($extractDir).TrimEnd('\', '/') + '\'
    $newFiles = New-Object 'System.Collections.Generic.List[string]'
    $newSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)

    $zip = [System.IO.Compression.ZipFile]::OpenRead($pkgPath)
    try {
        foreach ($entry in $zip.Entries) {
            $raw = $entry.FullName
            $isDir = $raw.EndsWith('/') -or $raw.EndsWith('\')
            $rel = Test-SafeRelativePath $raw $isDir
            if ($null -eq $rel) { throw "Unsafe ZIP entry: $raw" }
            if ($rel.Length -eq 0) {
                if ($isDir) { continue }
                throw "Empty ZIP entry"
            }
            $dest = [System.IO.Path]::GetFullPath((Join-Path $extractDir ($rel.Replace('/', '\'))))
            if (-not $dest.StartsWith($extractRootSep, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "ZIP slip detected: $raw"
            }
            if ($isDir) {
                New-Item -ItemType Directory -Path $dest -Force | Out-Null
                continue
            }
            $parentDir = [System.IO.Path]::GetDirectoryName($dest)
            if ($parentDir -and -not (Test-Path -LiteralPath $parentDir -PathType Container)) {
                New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
            }
            $inStream = $entry.Open()
            try {
                $outStream = [System.IO.File]::Create($dest)
                try {
                    $inStream.CopyTo($outStream)
                } finally {
                    $outStream.Dispose()
                }
            } finally {
                $inStream.Dispose()
            }
            if ($newSet.Add($rel)) {
                $newFiles.Add($rel)
            }
        }
    } finally {
        $zip.Dispose()
    }

    if (-not (Test-Path -LiteralPath (Join-Path $extractDir $exeName) -PathType Leaf)) {
        throw "Extracted archive missing main executable"
    }

    # 5. Read prior manifest (ignoring any traversal paths)
    $priorFiles = New-Object 'System.Collections.Generic.List[string]'
    if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
        foreach ($line in @(Get-Content -LiteralPath $manifestPath -Encoding UTF8)) {
            $rel = Test-SafeRelativePath ($line.Trim()) $false
            if ([string]::IsNullOrEmpty($rel)) { continue }
            $cand = [System.IO.Path]::GetFullPath((Join-Path $targetFull ($rel.Replace('/', '\'))))
            if (-not $cand.StartsWith($targetRootSep, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
            $priorFiles.Add($rel)
        }
    }

    # 6. Transactional swap inside targetDir (preserves unrelated user files)
    $toBackup = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rel in $newFiles) { [void]$toBackup.Add($rel) }
    foreach ($rel in $priorFiles) { [void]$toBackup.Add($rel) }

    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    $swapStarted = $true

    foreach ($rel in $toBackup) {
        $targetFile = Join-Path $targetFull ($rel.Replace('/', '\'))
        if (Test-Path -LiteralPath $targetFile -PathType Leaf) {
            $bakFile = Join-Path $backupDir ($rel.Replace('/', '\'))
            Copy-WithRetry $targetFile $bakFile
            $backedUp.Add($rel)
            [void]$backedUpSet.Add($rel)
        }
    }

    foreach ($rel in $newFiles) {
        $srcFile = Join-Path $extractDir ($rel.Replace('/', '\'))
        $dstFile = Join-Path $targetFull ($rel.Replace('/', '\'))
        $existed = $backedUpSet.Contains($rel)
        Copy-WithRetry $srcFile $dstFile
        if (-not $existed) {
            $added.Add($rel)
        }
    }

    foreach ($rel in $priorFiles) {
        if (-not $newSet.Contains($rel)) {
            $staleFile = Join-Path $targetFull ($rel.Replace('/', '\'))
            if (Test-Path -LiteralPath $staleFile -PathType Leaf) {
                Remove-FileWithRetry $staleFile
                Remove-EmptyParents ([System.IO.Path]::GetDirectoryName($staleFile)) $targetFull
            }
        }
    }

    $sorted = @($newFiles | Sort-Object)
    $manifestTmp = $manifestPath + ".tmp"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($manifestTmp, (($sorted -join "`n") + "`n"), $utf8NoBom)
    if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
        [System.IO.File]::Delete($manifestPath)
    }
    [System.IO.File]::Move($manifestTmp, $manifestPath)
    $committed = $true
} catch {
    if ($swapStarted -and -not $committed) {
        foreach ($rel in $added) {
            try {
                $dstFile = Join-Path $targetFull ($rel.Replace('/', '\'))
                Remove-FileWithRetry $dstFile
                Remove-EmptyParents ([System.IO.Path]::GetDirectoryName($dstFile)) $targetFull
            } catch { }
        }
        foreach ($rel in $backedUp) {
            try {
                $bakFile = Join-Path $backupDir ($rel.Replace('/', '\'))
                $dstFile = Join-Path $targetFull ($rel.Replace('/', '\'))
                if (Test-Path -LiteralPath $bakFile -PathType Leaf) {
                    Copy-WithRetry $bakFile $dstFile
                }
            } catch { }
        }
        Remove-Item -LiteralPath ($manifestPath + ".tmp") -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
} finally {
    if ($committed) {
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $pkgPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
    if ($lockStream) {
        $lockStream.Dispose()
    }
    if ($restart -eq '1' -and (-not $abortNoRelaunch)) {
        foreach ($entry in @(Get-ChildItem env:AUN_UPD_* -ErrorAction SilentlyContinue)) {
            Remove-Item ("env:" + $entry.Name) -ErrorAction SilentlyContinue
        }
        if (Test-Path -LiteralPath $exeFull -PathType Leaf) {
            Start-Process -FilePath $exeFull -WorkingDirectory $targetFull
        }
    }
}
""";
}
