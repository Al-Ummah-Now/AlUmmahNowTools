using System.Diagnostics;
using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Instance;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// Self-updater for Windows portable <c>.zip</c> installs.
/// Stages and validates the verified <c>.zip</c> in <see cref="PrivateFolder"/> (including zip-slip, collision,
/// size/entry limits, and main exe checks), then applies on exit via a detached PowerShell helper with
/// symlink/junction containment, exclusive manifest replacement, and transactional backup/rollback that preserves
/// unrelated user files.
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
        var readyPath = Path.Combine(_stagingDir, $"apply-ready-{runId}.tmp");
        File.WriteAllText(scriptPath, BuildApplyScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var startInfo = BuildProcessStartInfo(scriptPath, restart, runId, readyPath);
        using var process = Process.Start(startInfo) ?? throw new IOException("failed to start portable ZIP update helper");
        StagedPackage.WaitForHelperLock(process, _stagingDir, readyPath, runId, TimeSpan.FromSeconds(8));
    }

    internal ProcessStartInfo BuildProcessStartInfo(string scriptPath, bool restart, string runId, string? readyPath = null)
    {
        if (_package is null || _artifact is null)
            throw new InvalidOperationException("no staged package");

        readyPath ??= Path.Combine(_stagingDir, $"apply-ready-{runId}.tmp");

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
        psi.Environment["AUN_UPD_READY"] = readyPath;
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
    /// environment variables. Enforces archive limits & collision checks, reparse-point containment across
    /// target root and every path segment, pre-copy tracking of added files, exclusive sibling manifest temp file
    /// with <c>File.Replace(..., [NullString]::Value)</c>, and mandatory-backup rollback that preserves the backup
    /// directory and suppresses relaunch if any restore step fails.
    /// </summary>
    internal static string BuildApplyScript() => """
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$parentPid = [int]$env:AUN_UPD_PID
$lockPath = $env:AUN_UPD_LOCK
$readyPath = $env:AUN_UPD_READY
$pkgPath = $env:AUN_UPD_PKG
$expectedSize = [long]$env:AUN_UPD_SIZE
$expectedSha = $env:AUN_UPD_SHA256.ToLowerInvariant()
$targetDir = $env:AUN_UPD_TARGET_DIR
$exeName = $env:AUN_UPD_EXE_NAME
$stagingDir = $env:AUN_UPD_STAGING_DIR
$scriptPath = $env:AUN_UPD_SCRIPT
$restart = $env:AUN_UPD_RESTART
$runId = $env:AUN_UPD_RUN_ID

$maxEntries = 10000
$maxTotalBytes = [long]1073741824

function Test-IsReparsePoint([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return $false }
    try {
        return (([System.IO.File]::GetAttributes($path) -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
    } catch {
        return $true
    }
}

function Assert-SafeTargetPath([string]$root, [string]$rel) {
    if (-not (Test-Path -LiteralPath $root -PathType Container) -or (Test-IsReparsePoint $root)) {
        throw "Unsafe target root: $root"
    }
    $clean = Test-SafeRelativePath $rel $false
    if ([string]::IsNullOrEmpty($clean)) { throw "Unsafe target relative path: $rel" }
    $rootFull = [System.IO.Path]::GetFullPath($root).TrimEnd('\', '/')
    $rootSep = $rootFull + '\'
    $full = [System.IO.Path]::GetFullPath((Join-Path $rootFull ($clean.Replace('/', '\'))))
    if (-not $full.StartsWith($rootSep, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Target path escapes root: $rel"
    }
    $segments = $clean.Split('/')
    $cur = $rootFull
    for ($i = 0; $i -lt $segments.Length; $i++) {
        $cur = Join-Path $cur $segments[$i]
        $isLeaf = ($i -eq ($segments.Length - 1))
        if (Test-Path -LiteralPath $cur) {
            if (Test-IsReparsePoint $cur) { throw "Target path contains reparse point: $cur" }
            if ((-not $isLeaf) -and (-not (Test-Path -LiteralPath $cur -PathType Container))) {
                throw "Target intermediate component is not a directory: $cur"
            }
        }
    }
}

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
            if ((Test-IsReparsePoint $cur) -or (-not (Test-Path -LiteralPath $cur -PathType Container))) { break }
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
if ($readyPath -and $runId) {
    try {
        [System.IO.File]::WriteAllText($readyPath, $runId, (New-Object System.Text.UTF8Encoding($false)))
    } catch { }
}

$targetFull = [System.IO.Path]::GetFullPath($targetDir).TrimEnd('\', '/')
$targetRootSep = $targetFull + '\'
$exeFull = [System.IO.Path]::GetFullPath((Join-Path $targetFull $exeName))
$extractDir = Join-Path $stagingDir ("extract-" + $runId)
$backupDir = Join-Path $targetFull (".aun-update-backup-" + $runId)
$manifestPath = Join-Path $targetFull ".aun-portable-files.txt"
$manifestTmp = Join-Path $targetFull (".aun-portable-files-" + $runId + ".tmp")

$swapStarted = $false
$committed = $false
$manifestTmpCreated = $false
$rollbackOk = $true
$abortNoRelaunch = $false
$backedUp = New-Object 'System.Collections.Generic.List[string]'
$backedUpSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$added = New-Object 'System.Collections.Generic.List[string]'

try {
    # 0. Verify targetDir itself is a real directory and not a reparse point / junction
    if (-not (Test-Path -LiteralPath $targetFull -PathType Container) -or (Test-IsReparsePoint $targetFull)) {
        $abortNoRelaunch = $true
        throw "Unsafe target directory: $targetFull"
    }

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

    # 4. Extract ZIP into fresh extract-<runId> inside stagingDir, enforcing entry limits, collisions, and zip-slip checks
    New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
    $extractRootSep = [System.IO.Path]::GetFullPath($extractDir).TrimEnd('\', '/') + '\'
    $newFiles = New-Object 'System.Collections.Generic.List[string]'
    $seenEntries = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $newSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $entryCount = 0
    $totalBytes = [long]0
    $copyBuf = New-Object byte[] 65536

    $zip = [System.IO.Compression.ZipFile]::OpenRead($pkgPath)
    try {
        foreach ($entry in $zip.Entries) {
            $entryCount++
            if ($entryCount -gt $maxEntries) { throw "ZIP exceeds max entry limit" }
            $unixType = (([uint32]$entry.ExternalAttributes -shr 16) -band 0xF000)
            if ($unixType -eq 0xA000) { throw "ZIP contains symlink entry" }
            $raw = $entry.FullName
            $isDir = $raw.EndsWith('/') -or $raw.EndsWith('\')
            $rel = Test-SafeRelativePath $raw $isDir
            if ($null -eq $rel) { throw "Unsafe ZIP entry: $raw" }
            if ($rel.Length -eq 0) {
                if ($isDir) { continue }
                throw "Empty ZIP entry"
            }
            if (-not $seenEntries.Add($rel)) { throw "Duplicate or case-colliding ZIP entry: $raw" }
            $dest = [System.IO.Path]::GetFullPath((Join-Path $extractDir ($rel.Replace('/', '\'))))
            if (-not $dest.StartsWith($extractRootSep, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "ZIP slip detected: $raw"
            }
            if ($isDir) {
                New-Item -ItemType Directory -Path $dest -Force | Out-Null
                continue
            }
            if ($entry.Length -lt 0 -or ($totalBytes + $entry.Length) -gt $maxTotalBytes) {
                throw "ZIP exceeds max uncompressed size"
            }
            $parentDir = [System.IO.Path]::GetDirectoryName($dest)
            if ($parentDir -and -not (Test-Path -LiteralPath $parentDir -PathType Container)) {
                New-Item -ItemType Directory -Path $parentDir -Force | Out-Null
            }
            $inStream = $entry.Open()
            try {
                $outStream = [System.IO.File]::Create($dest)
                try {
                    while (($n = $inStream.Read($copyBuf, 0, $copyBuf.Length)) -gt 0) {
                        $totalBytes += $n
                        if ($totalBytes -gt $maxTotalBytes) { throw "ZIP exceeds max uncompressed size" }
                        $outStream.Write($copyBuf, 0, $n)
                    }
                } finally {
                    $outStream.Dispose()
                }
            } finally {
                $inStream.Dispose()
            }
            [void]$newSet.Add($rel)
            $newFiles.Add($rel)
        }
    } finally {
        $zip.Dispose()
    }

    if (-not (Test-Path -LiteralPath (Join-Path $extractDir $exeName) -PathType Leaf)) {
        throw "Extracted archive missing main executable"
    }

    # 5. Read prior manifest (rejecting reparse point, ignoring any traversal paths)
    if (Test-IsReparsePoint $manifestPath) {
        throw "Manifest is a reparse point"
    }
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

    # 6. Transactional swap inside targetDir (enforces reparse-point containment and preserves unrelated user files)
    $toBackup = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($rel in $newFiles) { [void]$toBackup.Add($rel) }
    foreach ($rel in $priorFiles) { [void]$toBackup.Add($rel) }

    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    $swapStarted = $true

    foreach ($rel in $toBackup) {
        Assert-SafeTargetPath $targetFull $rel
        $targetFile = Join-Path $targetFull ($rel.Replace('/', '\'))
        if (Test-Path -LiteralPath $targetFile -PathType Leaf) {
            $bakFile = Join-Path $backupDir ($rel.Replace('/', '\'))
            Copy-WithRetry $targetFile $bakFile
            $backedUp.Add($rel)
            [void]$backedUpSet.Add($rel)
        }
    }

    foreach ($rel in $newFiles) {
        Assert-SafeTargetPath $targetFull $rel
        $srcFile = Join-Path $extractDir ($rel.Replace('/', '\'))
        $dstFile = Join-Path $targetFull ($rel.Replace('/', '\'))
        $existed = $backedUpSet.Contains($rel)
        # Record newly added file BEFORE copy so a partial/interrupted copy is removed during rollback
        if (-not $existed) {
            $added.Add($rel)
        }
        Copy-WithRetry $srcFile $dstFile
    }

    foreach ($rel in $priorFiles) {
        if (-not $newSet.Contains($rel)) {
            Assert-SafeTargetPath $targetFull $rel
            $staleFile = Join-Path $targetFull ($rel.Replace('/', '\'))
            if (Test-Path -LiteralPath $staleFile -PathType Leaf) {
                Remove-FileWithRetry $staleFile
                Remove-EmptyParents ([System.IO.Path]::GetDirectoryName($staleFile)) $targetFull
            }
        }
    }

    if ((Test-IsReparsePoint $manifestPath) -or (Test-IsReparsePoint $manifestTmp)) {
        throw "Manifest or temp path is a reparse point"
    }
    $sorted = @($newFiles | Sort-Object)
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $manifestBytes = $utf8NoBom.GetBytes((($sorted -join "`n") + "`n"))
    $mfs = [System.IO.File]::Open($manifestTmp, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
    $manifestTmpCreated = $true
    try {
        $mfs.Write($manifestBytes, 0, $manifestBytes.Length)
    } finally {
        $mfs.Dispose()
    }
    if (Test-Path -LiteralPath $manifestPath -PathType Leaf) {
        [System.IO.File]::Replace($manifestTmp, $manifestPath, [System.Management.Automation.Language.NullString]::Value)
    } else {
        [System.IO.File]::Move($manifestTmp, $manifestPath)
    }
    $manifestTmpCreated = $false
    $committed = $true
} catch {
    if ($swapStarted -and -not $committed) {
        $rollbackOk = $true
        foreach ($rel in $added) {
            try {
                Assert-SafeTargetPath $targetFull $rel
                $dstFile = Join-Path $targetFull ($rel.Replace('/', '\'))
                Remove-FileWithRetry $dstFile
                Remove-EmptyParents ([System.IO.Path]::GetDirectoryName($dstFile)) $targetFull
            } catch {
                $rollbackOk = $false
            }
        }
        foreach ($rel in $backedUp) {
            try {
                Assert-SafeTargetPath $targetFull $rel
                $bakFile = Join-Path $backupDir ($rel.Replace('/', '\'))
                $dstFile = Join-Path $targetFull ($rel.Replace('/', '\'))
                if (-not (Test-Path -LiteralPath $bakFile -PathType Leaf)) {
                    $rollbackOk = $false
                    continue
                }
                Copy-WithRetry $bakFile $dstFile
            } catch {
                $rollbackOk = $false
            }
        }
        if ($manifestTmpCreated) {
            Remove-Item -LiteralPath $manifestTmp -Force -ErrorAction SilentlyContinue
        }
        if ($rollbackOk) {
            Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
        } else {
            # Preserve backupDir and do not relaunch a partially rolled-back install
            $abortNoRelaunch = $true
        }
    }
} finally {
    if ($committed) {
        Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $pkgPath -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue
    if ($readyPath) { Remove-Item -LiteralPath $readyPath -Force -ErrorAction SilentlyContinue }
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
