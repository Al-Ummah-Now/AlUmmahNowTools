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
}
