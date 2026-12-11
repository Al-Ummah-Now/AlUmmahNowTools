using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AlUmmahNow.ToolsCore.Updates;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>
/// Linux portable <c>.tar.gz</c> archive validation (tar-slip, symlinks/hardlinks escaping root, special device files,
/// missing main executable) and real POSIX <c>/bin/sh</c> end-to-end swap and rollback execution tests.
/// </summary>
public sealed class LinuxTarValidationTests : IDisposable
{
    private const string ExeName = "AlUmmahNow.VisualImporterUno";
    private readonly string _root = Directory.CreateTempSubdirectory("tools-tar-test-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string CreateTarGz(string fileName, Action<TarWriter> populate)
    {
        var path = Path.Combine(_root, fileName);
        using var fs = File.Create(path);
        using var gzip = new GZipStream(fs, CompressionLevel.Fastest);
        using var writer = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false);
        populate(writer);
        return path;
    }

    private static void AddFile(TarWriter writer, string name, string content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
            Mode = mode,
        };
        writer.WriteEntry(entry);
    }

    private static CoreArtifact ArtifactFor(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return new CoreArtifact("tools", "linux", "x64", "tar", "https://example.com/pkg.tar.gz", Convert.ToHexStringLower(SHA256.HashData(bytes)), (ulong)bytes.Length);
    }

    [Fact]
    public void Valid_tar_gz_including_dot_slash_prefix_and_internal_symlink_passes()
    {
        var tar = CreateTarGz("valid.tar.gz", w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./"));
            AddFile(w, "./" + ExeName, "#!/bin/sh\necho v2\n");
            AddFile(w, "./scanner/AlUmmahNow.FileScanService", "scanner-v2");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "./scanner/scan-link") { LinkName = "AlUmmahNow.FileScanService" });
        });

        var files = PortableArchiveValidator.ValidateTarGz(tar, ExeName);
        Assert.Contains(ExeName, files);
        Assert.Contains("scanner/AlUmmahNow.FileScanService", files);
        Assert.Contains("scanner/scan-link", files);
    }

    [Theory]
    [InlineData("../evil.so")]
    [InlineData("sub/../../evil.so")]
    [InlineData("/etc/evil.so")]
    [InlineData(@"sub\evil.so")]
    public void Tar_slip_and_absolute_paths_throw_bad_manifest(string badName)
    {
        var tar = CreateTarGz("slip.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            AddFile(w, badName, "evil");
        });
        var ex = Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(tar, ExeName));
        Assert.Equal("bad_manifest", ex.Reason);
    }

    [Theory]
    [InlineData(TarEntryType.SymbolicLink, "link", "/etc/passwd")]
    [InlineData(TarEntryType.SymbolicLink, "sub/link", "../../outside")]
    [InlineData(TarEntryType.HardLink, "hard", "../outside")]
    [InlineData(TarEntryType.HardLink, "hard", "/etc/passwd")]
    public void Symlink_or_hardlink_escaping_root_throws_bad_manifest(TarEntryType type, string name, string target)
    {
        var tar = CreateTarGz("bad-link.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(type, name) { LinkName = target });
        });
        var ex = Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(tar, ExeName));
        Assert.Equal("bad_manifest", ex.Reason);
    }

    [Fact]
    public void Special_device_or_fifo_and_missing_exe_throw_bad_manifest()
    {
        var fifo = CreateTarGz("fifo.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, "pipe"));
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(fifo, ExeName)).Reason);

        var noExe = CreateTarGz("no-exe.tar.gz", w => AddFile(w, "other-bin", "bin"));
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(noExe, ExeName)).Reason);

        var corrupt = Path.Combine(_root, "corrupt.tar.gz");
        File.WriteAllText(corrupt, "not a gzip stream");
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(corrupt, ExeName)).Reason);
    }

    [Fact]
    public async Task Posix_shell_apply_helper_swaps_end_to_end_preserves_user_files_and_prunes_stale()
    {
        if (OperatingSystem.IsWindows()) return;

        var staging = Path.Combine(_root, "staging");
        var target = Directory.CreateDirectory(Path.Combine(_root, "install")).FullName;

        // Seed existing v1 install + unrelated user file + stale file in prior manifest
        File.WriteAllText(Path.Combine(target, ExeName), "#!/bin/sh\necho v1\n");
        File.WriteAllText(Path.Combine(target, "keep-me.txt"), "precious user data");
        Directory.CreateDirectory(Path.Combine(target, "legacy"));
        File.WriteAllText(Path.Combine(target, "legacy", "old.so"), "stale");
        var outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "do not touch");
        File.WriteAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName), new[]
        {
            ExeName,
            "legacy/old.so",
            "../outside.txt",
        });

        var tar = CreateTarGz("v2.tar.gz", w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "./"));
            AddFile(w, "./" + ExeName, "#!/bin/sh\necho v2\n");
            AddFile(w, "./scanner/AlUmmahNow.FileScanService", "scanner-v2");
        });
        var artifact = ArtifactFor(tar);

        var installer = new LinuxTarInstaller(staging, target, ExeName, "x64", privateRoot: _root);
        Assert.True(installer.CanSelfUpdate);
        Assert.Equal("tar", installer.ArtifactKind);
        await installer.StageAsync(tar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);
        installer.VerifyStaged();

        var runId = Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(staging, $"apply-update-{runId}.sh");
        File.WriteAllText(scriptPath, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var psi = installer.BuildProcessStartInfo(scriptPath, restart: false, runId, parentPidOverride: 0);
        psi.RedirectStandardError = true;
        psi.RedirectStandardOutput = true;
        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000);
        Assert.True(proc.ExitCode == 0, $"helper exited {proc.ExitCode}: {stderr}");

        Assert.Equal("#!/bin/sh\necho v2\n", File.ReadAllText(Path.Combine(target, ExeName)));
        Assert.Equal("scanner-v2", File.ReadAllText(Path.Combine(target, "scanner", "AlUmmahNow.FileScanService")));
        Assert.Equal("precious user data", File.ReadAllText(Path.Combine(target, "keep-me.txt")));
        Assert.False(File.Exists(Path.Combine(target, "legacy", "old.so")));
        Assert.False(Directory.Exists(Path.Combine(target, "legacy")));
        Assert.True(File.Exists(outside));
        Assert.Equal(new[] { ExeName, "scanner/AlUmmahNow.FileScanService" }, File.ReadAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName)));
        Assert.False(File.Exists(scriptPath));
        Assert.Empty(Directory.GetFiles(staging, "*.tar.gz"));
        Assert.Empty(Directory.GetDirectories(staging, "extract-*"));
        Assert.Empty(Directory.GetDirectories(target, ".aun-update-backup-*"));
    }

    [Fact]
    public async Task Posix_shell_apply_helper_rolls_back_completely_when_copy_fails()
    {
        if (OperatingSystem.IsWindows()) return;

        var staging = Path.Combine(_root, "staging-rb");
        var target = Directory.CreateDirectory(Path.Combine(_root, "install-rb")).FullName;

        File.WriteAllText(Path.Combine(target, ExeName), "#!/bin/sh\necho v1\n");
        File.WriteAllText(Path.Combine(target, "keep-me.txt"), "precious user data");
        // Put a directory where the archive tries to write "zzz-blocked.so" so the helper fails mid-swap after writing ExeName and aaa-new.so!
        Directory.CreateDirectory(Path.Combine(target, "zzz-blocked.so"));
        File.WriteAllLines(Path.Combine(target, PortableArchiveValidator.ManifestFileName), new[] { ExeName });

        var tar = CreateTarGz("v2-rb.tar.gz", w =>
        {
            AddFile(w, ExeName, "#!/bin/sh\necho v2\n");
            AddFile(w, "aaa-new.so", "new-lib");
            AddFile(w, "zzz-blocked.so", "cannot-overwrite-dir");
        });
        var artifact = ArtifactFor(tar);

        var installer = new LinuxTarInstaller(staging, target, ExeName, "x64", privateRoot: _root);
        await installer.StageAsync(tar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);

        var runId = Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(staging, $"apply-update-{runId}.sh");
        File.WriteAllText(scriptPath, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var psi = installer.BuildProcessStartInfo(scriptPath, restart: false, runId, parentPidOverride: 0);
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(30_000);
        Assert.NotEqual(0, proc.ExitCode);

        // Full rollback: v1 exe restored, newly added aaa-new.so deleted, user file untouched, backup dir cleaned up
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));
        Assert.Equal("precious user data", File.ReadAllText(Path.Combine(target, "keep-me.txt")));
        Assert.False(File.Exists(Path.Combine(target, "aaa-new.so")));
        Assert.True(Directory.Exists(Path.Combine(target, "zzz-blocked.so")));
        Assert.Empty(Directory.GetDirectories(target, ".aun-update-backup-*"));
    }

    [Fact]
    public void Tar_rejects_chained_symlinks_file_under_symlink_dir_cycles_bad_hardlinks_collisions_and_limits()
    {
        // Chained symlinks escaping root: a/link1 -> ../b/link2 -> ../../outside
        var chained = CreateTarGz("chained.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "a/link1") { LinkName = "../b/link2" });
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "b/link2") { LinkName = "../../outside" });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(chained, ExeName)).Reason);

        // File placed beneath a symlink directory
        var underLink = CreateTarGz("under-link.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "dir") { LinkName = "realdir" });
            AddFile(w, "dir/escape.txt", "pwn");
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(underLink, ExeName)).Reason);

        // Symlink cycle: a -> b, b -> a
        var cycle = CreateTarGz("cycle.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "a") { LinkName = "b" });
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "b") { LinkName = "a" });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(cycle, ExeName)).Reason);

        // Hardlink to missing file or symlink
        var hardMissing = CreateTarGz("hard-missing.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "h") { LinkName = "does-not-exist" });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(hardMissing, ExeName)).Reason);

        var hardToLink = CreateTarGz("hard-to-link.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "sym") { LinkName = ExeName });
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "h") { LinkName = "sym" });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(hardToLink, ExeName)).Reason);

        // Valid hardlink to regular file passes
        var hardValid = CreateTarGz("hard-valid.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "alias") { LinkName = ExeName });
        });
        Assert.Contains("alias", PortableArchiveValidator.ValidateTarGz(hardValid, ExeName));

        // Duplicate / case-colliding entries
        var dupCase = CreateTarGz("dup-case.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            AddFile(w, "Lib.so", "1");
            AddFile(w, "lib.so", "2");
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(dupCase, ExeName)).Reason);

        // Entry count & uncompressed size limits
        var many = CreateTarGz("many.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            AddFile(w, "a.so", "1");
            AddFile(w, "b.so", "2");
            AddFile(w, "c.so", "3");
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(many, ExeName, maxEntries: 3)).Reason);

        var large = CreateTarGz("large.tar.gz", w =>
        {
            AddFile(w, ExeName, new string('x', 500));
            AddFile(w, "big.so", new string('y', 600));
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(large, ExeName, maxTotalUncompressedBytes: 1000)).Reason);

        // Dangling symlink (target does not exist in archive) is rejected
        var dangling = CreateTarGz("dangling.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "dangling-link") { LinkName = "nonexistent-target.so" });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(dangling, ExeName)).Reason);

        // Hardlink ancestor conflict (entry beneath a hardlink path) is rejected
        var hardAncestor = CreateTarGz("hard-ancestor.tar.gz", w =>
        {
            AddFile(w, ExeName, "exe");
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "alias") { LinkName = ExeName });
            AddFile(w, "alias/child.so", "bad");
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(hardAncestor, ExeName)).Reason);

        // Hardlink materialized size counts toward total uncompressed byte budget
        var hardBudget = CreateTarGz("hard-budget.tar.gz", w =>
        {
            AddFile(w, ExeName, new string('x', 600));
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "alias") { LinkName = ExeName });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(hardBudget, ExeName, maxTotalUncompressedBytes: 1000)).Reason);
    }

    [Fact]
    public async Task Posix_shell_apply_helper_enforces_symlink_containment_and_mandatory_lock()
    {
        if (OperatingSystem.IsWindows()) return;

        var staging = Path.Combine(_root, "staging-sec");
        var target = Directory.CreateDirectory(Path.Combine(_root, "install-sec")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside-sec")).FullName;

        File.WriteAllText(Path.Combine(outside, "victim.so"), "outside-untouched");
        File.WriteAllText(Path.Combine(target, ExeName), "#!/bin/sh\necho v1\n");
        Directory.CreateSymbolicLink(Path.Combine(target, "scanner"), outside);

        var tar = CreateTarGz("v2-sec.tar.gz", w =>
        {
            AddFile(w, ExeName, "#!/bin/sh\necho v2\n");
            AddFile(w, "scanner/victim.so", "overwritten");
        });
        var artifact = ArtifactFor(tar);
        var installer = new LinuxTarInstaller(staging, target, ExeName, "x64", privateRoot: _root);
        await installer.StageAsync(tar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);

        // 1. Live helper refuses symlinked scanner/ dir and does not touch outside file
        var runId1 = Guid.NewGuid().ToString("N");
        var scriptPath1 = Path.Combine(staging, $"apply-update-{runId1}.sh");
        File.WriteAllText(scriptPath1, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath1, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var psi1 = installer.BuildProcessStartInfo(scriptPath1, restart: false, runId1, parentPidOverride: 0);
        using (var p1 = Process.Start(psi1)!)
        {
            p1.WaitForExit(30_000);
            Assert.NotEqual(0, p1.ExitCode);
        }
        Assert.Equal("outside-untouched", File.ReadAllText(Path.Combine(outside, "victim.so")));
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));

        // Re-stage for lock tests (fix target to be clean)
        Directory.Delete(Path.Combine(target, "scanner"));
        await installer.StageAsync(tar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);

        // 2. When applying.lock is held exclusively by C# FileStream, helper exits cleanly without touching target
        var lockPath = Path.Combine(staging, "applying.lock");
        var runId2 = Guid.NewGuid().ToString("N");
        var scriptPath2 = Path.Combine(staging, $"apply-update-{runId2}.sh");
        File.WriteAllText(scriptPath2, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath2, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1))
        {
            var psi2 = installer.BuildProcessStartInfo(scriptPath2, restart: false, runId2, parentPidOverride: 0);
            using var p2 = Process.Start(psi2)!;
            p2.WaitForExit(30_000);
            Assert.Equal(0, p2.ExitCode);
        }
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));
        Assert.True(File.Exists(scriptPath2)); // did not run or consume staged files

        // 3. When neither flock nor python3 is on PATH, helper fails closed (exit 1) and never runs unlocked
        var emptyBin = Directory.CreateDirectory(Path.Combine(_root, "empty-bin")).FullName;
        var psi3 = installer.BuildProcessStartInfo(scriptPath2, restart: false, runId2, parentPidOverride: 0);
        psi3.Environment["PATH"] = emptyBin;
        using (var p3 = Process.Start(psi3)!)
        {
            p3.WaitForExit(30_000);
            Assert.NotEqual(0, p3.ExitCode);
        }
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));
    }

    [Fact]
    public async Task Posix_shell_apply_helper_preserves_backup_and_suppresses_relaunch_when_rollback_restore_fails()
    {
        if (OperatingSystem.IsWindows()) return;

        var staging = Path.Combine(_root, "staging-rbfail");
        var target = Directory.CreateDirectory(Path.Combine(_root, "install-rbfail")).FullName;
        var relaunchMarker = Path.Combine(_root, "relaunch-marker.txt");

        var exePath = Path.Combine(target, ExeName);
        File.WriteAllText(exePath, $"#!/bin/sh\necho RELAUNCHED > \"{relaunchMarker}\"\n");
        File.SetUnixFileMode(exePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(Path.Combine(target, "zzz-blocked.so"));

        var tar = CreateTarGz("v2-rbfail.tar.gz", w =>
        {
            AddFile(w, ExeName, $"#!/bin/sh\necho V2 > \"{relaunchMarker}\"\n");
            AddFile(w, "zzz-blocked.so", "cannot-overwrite-dir");
        });
        var artifact = ArtifactFor(tar);

        var installer = new LinuxTarInstaller(staging, target, ExeName, "x64", privateRoot: _root);
        await installer.StageAsync(tar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [artifact]), artifact, CancellationToken.None);

        // Shim cp on PATH to fail ONLY when restoring from .aun-update-backup-* (source arg $3)
        var shimBin = Directory.CreateDirectory(Path.Combine(_root, "shim-bin")).FullName;
        var cpShim = Path.Combine(shimBin, "cp");
        File.WriteAllText(cpShim, "#!/bin/sh\ncase \"${3:-}\" in */.aun-update-backup-*) exit 1 ;; esac\nexec /bin/cp \"$@\"\n", new UTF8Encoding(false));
        File.SetUnixFileMode(cpShim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var runId = Guid.NewGuid().ToString("N");
        var scriptPath = Path.Combine(staging, $"apply-update-{runId}.sh");
        File.WriteAllText(scriptPath, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var psi = installer.BuildProcessStartInfo(scriptPath, restart: true, runId, parentPidOverride: 0);
        psi.Environment["PATH"] = shimBin + ":" + (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin");
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(30_000);
        Assert.NotEqual(0, proc.ExitCode);

        // Backup directory MUST be preserved and relaunch MUST be suppressed
        var backups = Directory.GetDirectories(target, ".aun-update-backup-*");
        Assert.Single(backups);
        Assert.True(File.Exists(Path.Combine(backups[0], ExeName)));
        await Task.Delay(300);
        Assert.False(File.Exists(relaunchMarker));
    }

    [Fact]
    public async Task Posix_shell_apply_helper_rejects_dangling_symlink_preexisting_manifest_tmp_and_forged_lock_env()
    {
        if (OperatingSystem.IsWindows()) return;

        var staging = Path.Combine(_root, "staging-r2");
        var target = Directory.CreateDirectory(Path.Combine(_root, "install-r2")).FullName;
        File.WriteAllText(Path.Combine(target, ExeName), "#!/bin/sh\necho v1\n");

        // 1. Live helper rejects a dangling symlink even if manually placed in staged archive
        var danglingTar = CreateTarGz("dangling-live.tar.gz", w =>
        {
            AddFile(w, ExeName, "#!/bin/sh\necho v2\n");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "bad-link") { LinkName = "missing.so" });
        });
        var danglingArtifact = ArtifactFor(danglingTar);
        PrivateFolder.Ensure(staging, _root);
        var stagedDangling = Path.Combine(staging, "tools-dangling.tar.gz");
        File.Copy(danglingTar, stagedDangling, overwrite: true);
        var runId1 = Guid.NewGuid().ToString("N");
        var scriptPath1 = Path.Combine(staging, $"apply-update-{runId1}.sh");
        File.WriteAllText(scriptPath1, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath1, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var psi1 = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = staging };
        psi1.ArgumentList.Add(scriptPath1);
        psi1.Environment.Remove("AUN_UPD_LOCK_HELD");
        psi1.Environment["AUN_UPD_PID"] = "0";
        psi1.Environment["AUN_UPD_LOCK"] = Path.Combine(staging, "applying.lock");
        psi1.Environment["AUN_UPD_PKG"] = stagedDangling;
        psi1.Environment["AUN_UPD_SIZE"] = danglingArtifact.Size.ToString();
        psi1.Environment["AUN_UPD_SHA256"] = danglingArtifact.Sha256;
        psi1.Environment["AUN_UPD_TARGET_DIR"] = target;
        psi1.Environment["AUN_UPD_EXE_NAME"] = ExeName;
        psi1.Environment["AUN_UPD_STAGING_DIR"] = staging;
        psi1.Environment["AUN_UPD_SCRIPT"] = scriptPath1;
        psi1.Environment["AUN_UPD_RESTART"] = "0";
        psi1.Environment["AUN_UPD_RUN_ID"] = runId1;
        using (var p1 = Process.Start(psi1)!)
        {
            p1.WaitForExit(30_000);
            Assert.NotEqual(0, p1.ExitCode);
        }
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));

        // 2. Pre-existing .aun-portable-files-<runId>.tmp is NOT overwritten/deleted and triggers clean rollback
        var goodTar = CreateTarGz("good-r2.tar.gz", w => AddFile(w, ExeName, "#!/bin/sh\necho v2\n"));
        var goodArtifact = ArtifactFor(goodTar);
        var installer = new LinuxTarInstaller(staging, target, ExeName, "x64", privateRoot: _root);
        await installer.StageAsync(goodTar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [goodArtifact]), goodArtifact, CancellationToken.None);

        var runId2 = "fixedlinuxrun";
        var preExistingTmp = Path.Combine(target, $".aun-portable-files-{runId2}.tmp");
        File.WriteAllText(preExistingTmp, "do-not-clobber-linux");
        var scriptPath2 = Path.Combine(staging, $"apply-update-{runId2}.sh");
        File.WriteAllText(scriptPath2, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath2, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var psi2 = installer.BuildProcessStartInfo(scriptPath2, restart: false, runId2, parentPidOverride: 0);
        using (var p2 = Process.Start(psi2)!)
        {
            p2.WaitForExit(30_000);
            Assert.NotEqual(0, p2.ExitCode);
        }
        Assert.Equal("do-not-clobber-linux", File.ReadAllText(preExistingTmp));
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));

        // 3. Existing directory named .aun-portable-files.txt must fail and roll back cleanly (never move temp inside dir)
        File.Delete(preExistingTmp);
        var manifestAsDir = Path.Combine(target, PortableArchiveValidator.ManifestFileName);
        Directory.CreateDirectory(manifestAsDir);
        await installer.StageAsync(goodTar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [goodArtifact]), goodArtifact, CancellationToken.None);
        var runIdDir = Guid.NewGuid().ToString("N");
        var scriptPathDir = Path.Combine(staging, $"apply-update-{runIdDir}.sh");
        File.WriteAllText(scriptPathDir, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPathDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using (var pDir = Process.Start(installer.BuildProcessStartInfo(scriptPathDir, restart: false, runIdDir, parentPidOverride: 0))!)
        {
            pDir.WaitForExit(30_000);
            Assert.NotEqual(0, pDir.ExitCode);
        }
        Assert.Empty(Directory.GetFiles(manifestAsDir));
        Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));
        Directory.Delete(manifestAsDir);

        // 4. Symlinks to explicit empty directories OR missing/../exe must be rejected by BOTH C# validator and live POSIX helper
        var emptyDirLinkTar = CreateTarGz("empty-dir-link.tar.gz", w =>
        {
            AddFile(w, ExeName, "#!/bin/sh\necho v2\n");
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "empty-dir/"));
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "dir-link") { LinkName = "empty-dir" });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(emptyDirLinkTar, ExeName)).Reason);

        var missingParentLinkTar = CreateTarGz("missing-parent-link.tar.gz", w =>
        {
            AddFile(w, ExeName, "#!/bin/sh\necho v2\n");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "bad-hop") { LinkName = $"missing/../{ExeName}" });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(missingParentLinkTar, ExeName)).Reason);

        var fileLinkDotTar = CreateTarGz("file-link-dot.tar.gz", w =>
        {
            AddFile(w, ExeName, "#!/bin/sh\necho v2\n");
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "file-link") { LinkName = ExeName });
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "dot-link") { LinkName = "file-link/." });
        });
        Assert.Equal("bad_manifest", Assert.Throws<UpdateVerificationException>(() => PortableArchiveValidator.ValidateTarGz(fileLinkDotTar, ExeName)).Reason);

        foreach (var badTar in new[] { emptyDirLinkTar, missingParentLinkTar, fileLinkDotTar })
        {
            var badArt = ArtifactFor(badTar);
            var stagedBad = Path.Combine(staging, Path.GetFileName(badTar));
            File.Copy(badTar, stagedBad, overwrite: true);
            var badRun = Guid.NewGuid().ToString("N");
            var badScript = Path.Combine(staging, $"apply-update-{badRun}.sh");
            File.WriteAllText(badScript, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
            File.SetUnixFileMode(badScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var badPsi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, WorkingDirectory = staging };
            badPsi.ArgumentList.Add(badScript);
            badPsi.Environment.Remove("AUN_UPD_LOCK_HELD");
            badPsi.Environment["AUN_UPD_PID"] = "0";
            badPsi.Environment["AUN_UPD_LOCK"] = Path.Combine(staging, "applying.lock");
            badPsi.Environment["AUN_UPD_PKG"] = stagedBad;
            badPsi.Environment["AUN_UPD_SIZE"] = badArt.Size.ToString();
            badPsi.Environment["AUN_UPD_SHA256"] = badArt.Sha256;
            badPsi.Environment["AUN_UPD_TARGET_DIR"] = target;
            badPsi.Environment["AUN_UPD_EXE_NAME"] = ExeName;
            badPsi.Environment["AUN_UPD_STAGING_DIR"] = staging;
            badPsi.Environment["AUN_UPD_SCRIPT"] = badScript;
            badPsi.Environment["AUN_UPD_RESTART"] = "0";
            badPsi.Environment["AUN_UPD_RUN_ID"] = badRun;
            using var pBad = Process.Start(badPsi)!;
            pBad.WaitForExit(30_000);
            Assert.NotEqual(0, pBad.ExitCode);
            Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));
        }

        // 5. BuildProcessStartInfo strips inherited AUN_UPD_LOCK_HELD; forged AUN_UPD_LOCK_HELD=1 fails closed on python3 fallback (PATH without flock)
        await installer.StageAsync(goodTar, new CoreRelease("2026.12.12", "v2026.12.12", "", "", [goodArtifact]), goodArtifact, CancellationToken.None);
        var runId3 = Guid.NewGuid().ToString("N");
        var scriptPath3 = Path.Combine(staging, $"apply-update-{runId3}.sh");
        File.WriteAllText(scriptPath3, LinuxTarInstaller.BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(false));
        File.SetUnixFileMode(scriptPath3, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var prevEnv = Environment.GetEnvironmentVariable("AUN_UPD_LOCK_HELD");
        try
        {
            Environment.SetEnvironmentVariable("AUN_UPD_LOCK_HELD", "1");
            var checkedPsi = installer.BuildProcessStartInfo(scriptPath3, restart: false, runId3, parentPidOverride: 0);
            Assert.False(checkedPsi.Environment.ContainsKey("AUN_UPD_LOCK_HELD"));

            // Build a restricted PATH containing python3 and core tools but excluding flock so Linux exercises the python3 branch too
            var noFlockBin = Path.Combine(_root, "no-flock-bin");
            Directory.CreateDirectory(noFlockBin);
            foreach (var tool in new[] { "python3", "sh", "rm", "mkdir", "cp", "mv", "cat", "find", "sed", "sort", "wc", "tr", "awk", "grep", "dirname", "basename", "tar", "du", "sha256sum", "shasum", "readlink", "sleep", "kill" })
            {
                foreach (var dir in new[] { "/usr/bin", "/bin", "/usr/local/bin", "/opt/homebrew/bin" })
                {
                    var candidate = Path.Combine(dir, tool);
                    var link = Path.Combine(noFlockBin, tool);
                    if (File.Exists(candidate) && !File.Exists(link))
                    {
                        File.CreateSymbolicLink(link, candidate);
                        break;
                    }
                }
            }

            // Explicitly forge AUN_UPD_LOCK_HELD=1 without fd 9 open under the python3 fallback: MUST exit non-zero and not touch target
            checkedPsi.Environment["PATH"] = noFlockBin;
            checkedPsi.Environment["AUN_UPD_LOCK_HELD"] = "1";
            using var p3 = Process.Start(checkedPsi)!;
            p3.WaitForExit(30_000);
            Assert.NotEqual(0, p3.ExitCode);
            Assert.Equal("#!/bin/sh\necho v1\n", File.ReadAllText(Path.Combine(target, ExeName)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUN_UPD_LOCK_HELD", prevEnv);
        }
    }
}
