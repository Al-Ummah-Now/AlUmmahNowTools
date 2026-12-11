using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AlUmmahNow.ToolsCore.Updates;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// Portable ZIP archive validation (zip-slip, rooted paths, drive letters, missing main exe),
/// MSI/ZIP staging & script invariants, and transactional portable directory swap & rollback tests.
/// </summary>
public sealed class PortableZipValidationTests : IDisposable
{
    private const string ExeName = "AlUmmahNow.VisualImporterUno.exe";
    private readonly string _root = Directory.CreateTempSubdirectory("tools-zip-test-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string CreateZip(string fileName, params (string EntryName, string Content)[] entries)
    {
        var path = Path.Combine(_root, fileName);
        using var fs = File.Create(path);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
        return path;
    }

    private static CoreArtifact ArtifactFor(string path, string kind = "zip")
    {
        var bytes = File.ReadAllBytes(path);
        return new CoreArtifact("tools", "windows", "x64", kind, "https://example.com/pkg", Convert.ToHexStringLower(SHA256.HashData(bytes)), (ulong)bytes.Length);
    }

    [Fact]
    public async Task Valid_zip_passes_validation_and_stages_cleanly()
    {
        var zip = CreateZip("valid.zip",
            (ExeName, "exe-v2"),
            ("scanner/AlUmmahNow.FileScanService.exe", "scanner-v2"),
            ("licenses/THIRD-PARTY-NOTICES.md", "notices"));

        var files = PortableArchiveValidator.ValidateZip(zip, ExeName);
        Assert.Contains(ExeName, files);
        Assert.Contains("scanner/AlUmmahNow.FileScanService.exe", files);

        var staging = Path.Combine(_root, "staging");
        var target = Path.Combine(_root, "target");
        Directory.CreateDirectory(target);
        var artifact = ArtifactFor(zip);
        var installer = new PortableZipInstaller(staging, target, ExeName, "x64", privateRoot: _root);
        Assert.True(installer.CanSelfUpdate);
        Assert.Equal("zip", installer.ArtifactKind);

        await installer.StageAsync(zip, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);
        installer.VerifyStaged();

        // Tampering staged zip fails VerifyStaged
        var stagedPath = Path.Combine(staging, "tools-2026.12.12-x64.zip");
        var tampered = File.ReadAllBytes(stagedPath);
        tampered[0] ^= 1;
        File.WriteAllBytes(stagedPath, tampered);
        Assert.Equal("hash", Assert.Throws<UpdateVerificationException>(installer.VerifyStaged).Reason);
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("sub/../../evil.dll")]
    [InlineData("/abs/path/file.dll")]
    [InlineData("\\abs\\path\\file.dll")]
    [InlineData(@"C:\evil.dll")]
    [InlineData("C:evil.dll")]
    [InlineData("sub/../other.dll")]
    public async Task Zip_slip_or_rooted_entry_throws_bad_manifest_and_discards_staged_file(string badEntry)
    {
        var zip = CreateZip("evil.zip", (ExeName, "exe"), (badEntry, "pwn"));
        var ex = Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateZip(zip, ExeName));
        Assert.Equal("bad_manifest", ex.Reason);

        var staging = Path.Combine(_root, "staging-evil");
        var target = Path.Combine(_root, "target-evil");
        Directory.CreateDirectory(target);
        var artifact = ArtifactFor(zip);
        var installer = new PortableZipInstaller(staging, target, ExeName, "x64", privateRoot: _root);
        var stageEx = await Assert.ThrowsAsync<UpdateVerificationException>(() =>
            installer.StageAsync(zip, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None));
        Assert.Equal("bad_manifest", stageEx.Reason);
        Assert.Empty(Directory.GetFiles(staging, "*.zip"));
    }

    [Fact]
    public void Zip_missing_main_executable_or_corrupt_throws_bad_manifest()
    {
        var noExe = CreateZip("no-exe.zip", ("nested/" + ExeName, "exe"), ("foo.dll", "dll"));
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateZip(noExe, ExeName)).Reason);

        var corrupt = Path.Combine(_root, "corrupt.zip");
        File.WriteAllText(corrupt, "not a zip archive");
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateZip(corrupt, ExeName)).Reason);
    }

    [Fact]
    public void Portable_directory_swap_updates_files_preserves_user_files_and_prunes_stale_entries()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;
        var extract = Directory.CreateDirectory(Path.Combine(_root, "extract")).FullName;

        // Existing v1 install + unrelated user file + stale file from prior manifest + traversal attempt in manifest
        File.WriteAllText(Path.Combine(target, ExeName), "v1-exe");
        File.WriteAllText(Path.Combine(target, "keep-me.txt"), "user notes");
        Directory.CreateDirectory(Path.Combine(target, "old-dir"));
        File.WriteAllText(Path.Combine(target, "old-dir", "stale.dll"), "old-dll");
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "must not be deleted");
        File.WriteAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName), new[]
        {
            ExeName,
            "old-dir/stale.dll",
            "../outside.txt",
            "/etc/passwd",
        });

        // Extracted v2 files
        File.WriteAllText(Path.Combine(extract, ExeName), "v2-exe");
        Directory.CreateDirectory(Path.Combine(extract, "scanner"));
        File.WriteAllText(Path.Combine(extract, "scanner", "scan.exe"), "v2-scanner");

        PortableDirectorySwap.Apply(extract, target, new[] { ExeName, "scanner/scan.exe" }, caseInsensitive: true);

        Assert.Equal("v2-exe", File.ReadAllText(Path.Combine(target, ExeName)));
        Assert.Equal("v2-scanner", File.ReadAllText(Path.Combine(target, "scanner", "scan.exe")));
        Assert.Equal("user notes", File.ReadAllText(Path.Combine(target, "keep-me.txt")));
        Assert.False(File.Exists(Path.Combine(target, "old-dir", "stale.dll")));
        Assert.False(Directory.Exists(Path.Combine(target, "old-dir")));
        Assert.True(File.Exists(outside));
        Assert.Equal(new[] { ExeName, "scanner/scan.exe" }, File.ReadAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName)));
        Assert.Empty(Directory.GetDirectories(target, ".aun-update-backup-*"));
    }

    [Fact]
    public void Portable_directory_swap_rolls_back_completely_on_simulated_failure()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "install-rb")).FullName;
        var extract = Directory.CreateDirectory(Path.Combine(_root, "extract-rb")).FullName;

        File.WriteAllText(Path.Combine(target, ExeName), "v1-exe");
        File.WriteAllText(Path.Combine(target, "keep-me.txt"), "user notes");
        File.WriteAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName), new[] { ExeName });

        File.WriteAllText(Path.Combine(extract, ExeName), "v2-exe");
        File.WriteAllText(Path.Combine(extract, "brand-new.dll"), "v2-new");
        File.WriteAllText(Path.Combine(extract, "fails.dll"), "v2-boom");

        Assert.Throws<IOException>(() => PortableDirectorySwap.Apply(
            extract,
            target,
            new[] { ExeName, "brand-new.dll", "fails.dll" },
            caseInsensitive: true,
            beforeCopyFile: rel =>
            {
                if (rel == "fails.dll") throw new IOException("simulated disk error");
            }));

        Assert.Equal("v1-exe", File.ReadAllText(Path.Combine(target, ExeName)));
        Assert.Equal("user notes", File.ReadAllText(Path.Combine(target, "keep-me.txt")));
        Assert.False(File.Exists(Path.Combine(target, "brand-new.dll")));
        Assert.False(File.Exists(Path.Combine(target, "fails.dll")));
        Assert.Equal(new[] { ExeName }, File.ReadAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName)));
        Assert.Empty(Directory.GetDirectories(target, ".aun-update-backup-*"));
    }

    [Fact]
    public async Task Msi_and_zip_apply_scripts_use_only_env_vars_and_enforce_security_checks()
    {
        var msiScript = WindowsMsiInstaller.BuildApplyScript();
        Assert.Contains("$env:AUN_UPD_PKG", msiScript);
        Assert.Contains("$env:AUN_UPD_SHA256", msiScript);
        Assert.Contains("ReparsePoint", msiScript);
        Assert.Contains("-Command", msiScript);
        Assert.DoesNotContain("-EncodedCommand", msiScript);
        Assert.Contains("SystemDirectory", msiScript);
        Assert.Contains("msiexec.exe", msiScript);
        Assert.DoesNotContain("-FilePath 'msiexec.exe'", msiScript);
        Assert.Contains("CreateDirectory($d,$s)", msiScript);
        Assert.Contains("$f::Open($m,1,2,0)", msiScript);
        Assert.Contains("TransformBlock", msiScript);
        Assert.Contains("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", msiScript);
        Assert.Contains("INSTALLFOLDER=", msiScript);
        Assert.Contains("AUN_UPD_READY", msiScript);
        Assert.Contains("-Verb RunAs", msiScript);
        Assert.Contains("1223", msiScript);
        Assert.Contains("System.InvalidOperationException", msiScript);

        // Verify elevated command template has zero inner double quotes and stays strictly < 2080 chars
        // even with long paths including a 173-character Arabic installation path (which expands ~2.67x in UTF-8 Base64)
        Assert.DoesNotContain('"', WindowsMsiInstaller.ElevatedCommandTemplate);
        var longPkg = @"C:\Users\AdministratorWithALongUserName\AppData\Local\AlUmmahNow\Tools\updates\staged\tools-2026.12.12-x64-extra-padding.msi";
        var longTarget = @"C:\Program Files\Al Ummah Now Organization\Custom Install Directory With Spaces\Al Ummah Now Tools\v2026\Runtime";
        Assert.True(longPkg.Length >= 120);
        Assert.True(longTarget.Length >= 110);
        var elevatedArgs = WindowsMsiInstaller.FormatElevatedArguments(longPkg, longTarget, 123_456_789, new string('a', 64));
        Assert.True(elevatedArgs.Length < 2080, $"Elevated -ArgumentList length {elevatedArgs.Length} exceeds 2080-char ShellExecute limit");
        Assert.Equal(2, elevatedArgs.Count(c => c == '"'));

        var arabicStaging = @"C:\Users\user\AppData\Local\AlUmmahNow\Tools\updates\tools-2026.12.12.99-x64-staging-pad.msi";
        var arabicTarget = @"D:\برامج\" + new string('أ', 164);
        Assert.Equal(92, arabicStaging.Length);
        Assert.Equal(173, arabicTarget.Length);
        var arabicElevatedArgs = WindowsMsiInstaller.FormatElevatedArguments(arabicStaging, arabicTarget, 123_456_789, new string('a', 64));
        Assert.True(arabicElevatedArgs.Length < 2080, $"Arabic elevated -ArgumentList length {arabicElevatedArgs.Length} exceeds 2080-char ShellExecute limit");
        Assert.Equal(2, arabicElevatedArgs.Count(c => c == '"'));

        var zipScript = PortableZipInstaller.BuildApplyScript();
        Assert.Contains("$env:AUN_UPD_PKG", zipScript);
        Assert.Contains("$env:AUN_UPD_SHA256", zipScript);
        Assert.Contains("ReparsePoint", zipScript);
        Assert.Contains("Assert-SafeTargetPath", zipScript);
        Assert.Contains("[System.IO.File]::Replace($manifestTmp, $manifestPath, [System.Management.Automation.Language.NullString]::Value)", zipScript);
        Assert.DoesNotContain("[System.IO.File]::Replace($manifestTmp, $manifestPath, $null)", zipScript);
        Assert.Contains("[System.IO.FileMode]::CreateNew", zipScript);
        Assert.Contains("$rollbackOk", zipScript);
        Assert.Contains("$maxEntries", zipScript);
        Assert.Contains("$maxTotalBytes", zipScript);
        Assert.Contains("ZipFile", zipScript);
        Assert.Contains(".aun-portable-files.txt", zipScript);
        Assert.Contains(".aun-update-backup-", zipScript);

        // Verify WindowsMsiInstaller stages and verifies an .msi package cleanly
        var msiPath = Path.Combine(_root, "sample.msi");
        File.WriteAllBytes(msiPath, Encoding.UTF8.GetBytes("msi-bytes"));
        var artifact = ArtifactFor(msiPath, kind: "msi");
        var staging = Path.Combine(_root, "msi-staging");
        var installer = new WindowsMsiInstaller(staging, @"C:\Program Files\Al Ummah Now Tools", ExeName, "x64", privateRoot: _root);
        Assert.True(installer.CanSelfUpdate);
        Assert.Equal("msi", installer.ArtifactKind);
        await installer.StageAsync(msiPath, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);
        installer.VerifyStaged();
        var psi = installer.BuildProcessStartInfo(Path.Combine(staging, "apply-update-test.ps1"), restart: true);
        Assert.Equal(artifact.Sha256, psi.Environment["AUN_UPD_SHA256"]);
        Assert.Equal("1", psi.Environment["AUN_UPD_RESTART"]);
        Assert.False(string.IsNullOrWhiteSpace(psi.Environment["AUN_UPD_READY"]));

        // Verify overly long target path (> 2080-char elevated command) fails fast in Apply BEFORE spawning any helper
        var oversizedTarget = @"D:\برامج\" + new string('أ', 240);
        var oversizedStaging = Path.Combine(_root, "msi-oversized-staging");
        var oversizedInstaller = new WindowsMsiInstaller(oversizedStaging, oversizedTarget, ExeName, "x64", privateRoot: _root);
        await oversizedInstaller.StageAsync(msiPath, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);
        Assert.Throws<IOException>(() => oversizedInstaller.ApplyAndRestart());
        Assert.Empty(Directory.GetFiles(oversizedStaging, "apply-update-*.ps1"));
    }

    [Fact]
    public void WaitForHelperLock_requires_per_run_ack_from_live_child_and_settles_stray_child_on_timeout()
    {
        if (OperatingSystem.IsWindows()) return; // uses /bin/sh for quick deterministic child processes

        static System.Diagnostics.ProcessStartInfo Sh(string script)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(script);
            return psi;
        }

        var staging = Path.Combine(_root, "handoff-staging");
        PrivateFolder.Ensure(staging, _root);
        var lockPath = Path.Combine(staging, AlUmmahNow.ToolsCore.Instance.InstallGuard.UpdaterLockFileName);
        var runId = Guid.NewGuid().ToString("N");
        var readyPath = Path.Combine(staging, $"apply-ready-{runId}.tmp");

        // 1. Independent lock holder + already-exited child MUST throw (must not treat another holder as this helper)
        using (var otherHolder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            using var exitedChild = System.Diagnostics.Process.Start(Sh("exit 0"))!;
            exitedChild.WaitForExit(5000);
            Assert.True(exitedChild.HasExited);
            Assert.Throws<IOException>(() => StagedPackage.WaitForHelperLock(exitedChild, staging, readyPath, runId, TimeSpan.FromMilliseconds(300)));
        }

        // 2. Live child that never writes ready ack MUST time out, terminate the stray child, and throw
        using var stuckChild = System.Diagnostics.Process.Start(Sh("sleep 30"))!;
        Thread.Sleep(50);
        Assert.False(stuckChild.HasExited, "Stuck child must actually be alive before timeout");
        Assert.Throws<IOException>(() => StagedPackage.WaitForHelperLock(stuckChild, staging, readyPath, runId, TimeSpan.FromMilliseconds(200)));
        Assert.True(stuckChild.HasExited, "Stray helper process must be settled before throwing on handoff timeout");

        // 2b. If tree-kill throws AggregateException, direct Kill() fallback MUST settle the child, remove readyPath,
        //     and throw ordinary IOException (NOT HelperHandoffIndeterminateException)
        File.WriteAllText(readyPath, "other-run");
        using (var treeFailChild = System.Diagnostics.Process.Start(Sh("sleep 30"))!)
        {
            Thread.Sleep(50);
            Assert.False(treeFailChild.HasExited);
            var ex = Assert.Throws<IOException>(() =>
                StagedPackage.WaitForHelperLock(
                    treeFailChild,
                    staging,
                    readyPath,
                    runId,
                    TimeSpan.FromMilliseconds(150),
                    killTreeOverride: _ => throw new AggregateException("simulated Kill(true) refusal")));
            Assert.IsNotType<HelperHandoffIndeterminateException>(ex);
            Assert.True(treeFailChild.HasExited, "Direct Kill() fallback must settle the helper");
            Assert.False(File.Exists(readyPath), "Confirmed settlement should remove readyPath");
        }

        // 2c. If BOTH tree-kill and direct-kill fail and the child remains alive, MUST throw HelperHandoffIndeterminateException
        //     (so InstallOnQuit suppresses fallback relaunch) and MUST NOT delete readyPath
        File.WriteAllText(readyPath, "other-run");
        using var unkillableChild = System.Diagnostics.Process.Start(Sh("sleep 30"))!;
        try
        {
            Thread.Sleep(50);
            Assert.False(unkillableChild.HasExited);
            Assert.Throws<HelperHandoffIndeterminateException>(() =>
                StagedPackage.WaitForHelperLock(
                    unkillableChild,
                    staging,
                    readyPath,
                    runId,
                    TimeSpan.FromMilliseconds(150),
                    killTreeOverride: _ => throw new AggregateException("simulated Kill(true) refusal"),
                    killDirectOverride: _ => throw new System.ComponentModel.Win32Exception("simulated Kill() refusal")));
            Assert.False(unkillableChild.HasExited);
            Assert.True(File.Exists(readyPath));
        }
        finally
        {
            try { unkillableChild.Kill(entireProcessTree: true); unkillableChild.WaitForExit(2000); } catch { }
            if (File.Exists(readyPath)) File.Delete(readyPath);
        }

        // 3. Live child that acquires applying.lock itself AND writes matching readyPath succeeds
        var childPsi = Sh(
            """
            if command -v flock >/dev/null 2>&1; then
                exec 9>"$TEST_LOCK"
                flock -n 9 || exit 1
                printf '%s\n' "$TEST_RUN_ID" > "$TEST_READY"
                sleep 30
            else
                exec python3 -c '
            import fcntl, os, time
            fd = os.open(os.environ["TEST_LOCK"], os.O_CREAT | os.O_RDWR, 0o600)
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            with open(os.environ["TEST_READY"], "w") as f:
                f.write(os.environ["TEST_RUN_ID"] + "\n")
            time.sleep(30)
            '
            fi
            """);
        childPsi.Environment["TEST_LOCK"] = lockPath;
        childPsi.Environment["TEST_READY"] = readyPath;
        childPsi.Environment["TEST_RUN_ID"] = runId;
        using var goodChild = System.Diagnostics.Process.Start(childPsi)!;
        try
        {
            StagedPackage.WaitForHelperLock(goodChild, staging, readyPath, runId, TimeSpan.FromSeconds(5));
            Assert.False(goodChild.HasExited);
            Assert.True(AlUmmahNow.ToolsCore.Instance.InstallGuard.IsUpdaterLockHeld(staging));
        }
        finally
        {
            try { goodChild.Kill(entireProcessTree: true); goodChild.WaitForExit(2000); } catch { }
        }
    }

    [Fact]
    public void Zip_rejects_duplicate_case_collisions_file_dir_conflicts_and_size_or_entry_limits()
    {
        var dupCase = CreateZip("dup-case.zip", (ExeName, "exe"), ("Foo.dll", "a"), ("foo.dll", "b"));
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateZip(dupCase, ExeName)).Reason);

        var fileDirConflict = CreateZip("conflict.zip", (ExeName, "exe"), ("scanner", "file"), ("scanner/scan.exe", "nested"));
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateZip(fileDirConflict, ExeName)).Reason);

        var manyEntries = CreateZip("many.zip", (ExeName, "exe"), ("a.dll", "1"), ("b.dll", "2"), ("c.dll", "3"));
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateZip(manyEntries, ExeName, maxEntries: 3)).Reason);

        var tooLarge = CreateZip("large.zip", (ExeName, new string('x', 500)), ("big.bin", new string('y', 600)));
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateZip(tooLarge, ExeName, maxTotalUncompressedBytes: 1000)).Reason);
    }

    [Fact]
    public void Portable_directory_swap_rejects_symlinked_subdirectory_without_touching_outside_files()
    {
        if (OperatingSystem.IsWindows()) return; // creating directory symlinks requires Developer Mode / elevation on Windows

        var target = Directory.CreateDirectory(Path.Combine(_root, "install-sym")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside-dir")).FullName;
        var extract = Directory.CreateDirectory(Path.Combine(_root, "extract-sym")).FullName;

        File.WriteAllText(Path.Combine(outside, "victim.txt"), "untouched");
        File.WriteAllText(Path.Combine(outside, "scan.exe"), "outside-original");
        File.WriteAllText(Path.Combine(target, ExeName), "v1-exe");
        Directory.CreateSymbolicLink(Path.Combine(target, "scanner"), outside);
        File.WriteAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName), new[] { ExeName, "scanner/victim.txt" });

        File.WriteAllText(Path.Combine(extract, ExeName), "v2-exe");
        Directory.CreateDirectory(Path.Combine(extract, "scanner"));
        File.WriteAllText(Path.Combine(extract, "scanner", "scan.exe"), "v2-scanner");

        Assert.Throws<IOException>(() => PortableDirectorySwap.Apply(extract, target, new[] { ExeName, "scanner/scan.exe" }, caseInsensitive: true));

        Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "victim.txt")));
        Assert.Equal("outside-original", File.ReadAllText(Path.Combine(outside, "scan.exe")));
        Assert.Equal("v1-exe", File.ReadAllText(Path.Combine(target, ExeName)));
    }

    [Fact]
    public void Portable_directory_swap_cleans_partial_new_file_and_preserves_backup_when_restore_fails()
    {
        // 1. Failed partial copy of a newly added file must be removed on rollback
        var target1 = Directory.CreateDirectory(Path.Combine(_root, "install-partial")).FullName;
        var extract1 = Directory.CreateDirectory(Path.Combine(_root, "extract-partial")).FullName;
        File.WriteAllText(Path.Combine(target1, ExeName), "v1-exe");
        File.WriteAllText(Path.Combine(extract1, ExeName), "v2-exe");
        File.WriteAllText(Path.Combine(extract1, "partial-new.dll"), "v2-full");

        Assert.Throws<IOException>(() => PortableDirectorySwap.Apply(
            extract1,
            target1,
            new[] { ExeName, "partial-new.dll" },
            caseInsensitive: true,
            beforeCopyFile: rel =>
            {
                if (rel == "partial-new.dll")
                {
                    File.WriteAllText(Path.Combine(target1, "partial-new.dll"), "partial-bytes");
                    throw new IOException("interrupted mid-copy");
                }
            }));

        Assert.Equal("v1-exe", File.ReadAllText(Path.Combine(target1, ExeName)));
        Assert.False(File.Exists(Path.Combine(target1, "partial-new.dll")));
        Assert.Empty(Directory.GetDirectories(target1, ".aun-update-backup-*"));

        // 2. If a restore step fails during rollback, the backup directory must be preserved
        var target2 = Directory.CreateDirectory(Path.Combine(_root, "install-rb-fail")).FullName;
        var extract2 = Directory.CreateDirectory(Path.Combine(_root, "extract-rb-fail")).FullName;
        File.WriteAllText(Path.Combine(target2, ExeName), "v1-exe");
        File.WriteAllText(Path.Combine(extract2, ExeName), "v2-exe");
        File.WriteAllText(Path.Combine(extract2, "boom.dll"), "v2-boom");

        Assert.Throws<IOException>(() => PortableDirectorySwap.Apply(
            extract2,
            target2,
            new[] { ExeName, "boom.dll" },
            caseInsensitive: true,
            beforeCopyFile: rel => { if (rel == "boom.dll") throw new IOException("copy failed"); },
            beforeRestoreFile: rel => { if (rel == ExeName) throw new IOException("restore failed"); }));

        var backups = Directory.GetDirectories(target2, ".aun-update-backup-*");
        Assert.Single(backups);
        Assert.Equal("v1-exe", File.ReadAllText(Path.Combine(backups[0], ExeName)));
    }

    [Fact]
    public void Portable_directory_swap_uses_exclusive_manifest_tmp_and_treats_missing_backup_as_rollback_failure()
    {
        // 1. Pre-existing file at .aun-portable-files-<runId>.tmp must NOT be overwritten or deleted
        var target1 = Directory.CreateDirectory(Path.Combine(_root, "install-mtmp")).FullName;
        var extract1 = Directory.CreateDirectory(Path.Combine(_root, "extract-mtmp")).FullName;
        File.WriteAllText(Path.Combine(target1, ExeName), "v1-exe");
        File.WriteAllText(Path.Combine(extract1, ExeName), "v2-exe");
        var runId1 = "fixedrun1";
        var preExistingTmp = Path.Combine(target1, $".aun-portable-files-{runId1}.tmp");
        File.WriteAllText(preExistingTmp, "do-not-clobber");

        Assert.Throws<IOException>(() => PortableDirectorySwap.Apply(extract1, target1, new[] { ExeName }, caseInsensitive: true, runId: runId1));
        Assert.Equal("do-not-clobber", File.ReadAllText(preExistingTmp));
        Assert.Equal("v1-exe", File.ReadAllText(Path.Combine(target1, ExeName)));

        // 2. Missing backup entry during rollback must fail rollback and preserve remaining backups
        var target2 = Directory.CreateDirectory(Path.Combine(_root, "install-missing-bak")).FullName;
        var extract2 = Directory.CreateDirectory(Path.Combine(_root, "extract-missing-bak")).FullName;
        File.WriteAllText(Path.Combine(target2, ExeName), "v1-exe");
        File.WriteAllText(Path.Combine(target2, "keep-bak.dll"), "v1-dll");
        File.WriteAllText(Path.Combine(extract2, ExeName), "v2-exe");
        File.WriteAllText(Path.Combine(extract2, "keep-bak.dll"), "v2-dll");
        File.WriteAllText(Path.Combine(extract2, "boom.dll"), "v2-boom");
        var runId2 = "fixedrun2";

        Assert.Throws<IOException>(() => PortableDirectorySwap.Apply(
            extract2,
            target2,
            new[] { ExeName, "keep-bak.dll", "boom.dll" },
            caseInsensitive: true,
            runId: runId2,
            beforeCopyFile: rel => { if (rel == "boom.dll") throw new IOException("copy failed"); },
            beforeRestoreFile: rel =>
            {
                if (rel == ExeName)
                {
                    // Simulate missing backup file for ExeName while keep-bak.dll backup still exists
                    var missing = Path.Combine(target2, $".aun-update-backup-{runId2}", ExeName);
                    if (File.Exists(missing)) File.Delete(missing);
                }
            }));

        var backupDir = Path.Combine(target2, $".aun-update-backup-{runId2}");
        Assert.True(Directory.Exists(backupDir));
        Assert.Equal("v1-dll", File.ReadAllText(Path.Combine(backupDir, "keep-bak.dll")));
    }
}
