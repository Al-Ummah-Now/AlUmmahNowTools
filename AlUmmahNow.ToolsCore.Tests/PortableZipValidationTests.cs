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
        Assert.Contains("msiexec.exe", msiScript);
        Assert.Contains("-Verb RunAs", msiScript);
        Assert.Contains("1223", msiScript);

        var zipScript = PortableZipInstaller.BuildApplyScript();
        Assert.Contains("$env:AUN_UPD_PKG", zipScript);
        Assert.Contains("$env:AUN_UPD_SHA256", zipScript);
        Assert.Contains("ReparsePoint", zipScript);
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
    }
}
