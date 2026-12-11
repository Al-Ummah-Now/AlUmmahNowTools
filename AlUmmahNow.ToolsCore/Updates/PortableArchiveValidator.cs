using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// Pre-validates portable update archives (.zip and .tar.gz) before staging completes and provides safe
/// manifest sanitization and transactional directory swap logic for portable updates.
/// </summary>
public static class PortableArchiveValidator
{
    public const string ManifestFileName = ".aun-portable-files.txt";

    /// <summary>
    /// Validates every entry in a Windows portable ZIP archive: rejects traversal, rooted paths, drive letters,
    /// symlinks, control characters, and archives missing <paramref name="expectedExeName"/> at archive root.
    /// </summary>
    /// <exception cref="UpdateVerificationException">thrown with <c>bad_manifest</c> when validation fails</exception>
    public static IReadOnlyList<string> ValidateZip(string zipPath, string expectedExeName)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || string.IsNullOrWhiteSpace(expectedExeName))
            throw new UpdateVerificationException("bad_manifest");

        var fakeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "aun-zip-validate-root"));
        var fakeRootSep = fakeRoot.EndsWith(Path.DirectorySeparatorChar) ? fakeRoot : fakeRoot + Path.DirectorySeparatorChar;
        var files = new List<string>();
        var foundMainExe = false;

        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                var raw = entry.FullName;
                if (string.IsNullOrEmpty(raw)) throw new UpdateVerificationException("bad_manifest");

                // Reject Unix symlinks embedded in ZIP archives (S_IFLNK = 0120000 = 0xA000)
                var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixType == 0xA000) throw new UpdateVerificationException("bad_manifest");

                var isDir = raw.EndsWith('/') || raw.EndsWith('\\');
                var normalized = NormalizeSafeRelativePath(raw, allowTrailingSeparator: isDir, stripLeadingDotSlash: false);
                if (normalized is null) throw new UpdateVerificationException("bad_manifest");
                if (normalized.Length == 0)
                {
                    if (isDir) continue;
                    throw new UpdateVerificationException("bad_manifest");
                }

                var osRel = normalized.Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.GetFullPath(Path.Combine(fakeRoot, osRel));
                if (!dest.StartsWith(fakeRootSep, StringComparison.Ordinal))
                    throw new UpdateVerificationException("bad_manifest");

                if (isDir) continue;

                files.Add(normalized);
                if (string.Equals(normalized, expectedExeName, StringComparison.OrdinalIgnoreCase))
                    foundMainExe = true;
            }
        }
        catch (UpdateVerificationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new UpdateVerificationException("bad_manifest");
        }

        if (!foundMainExe) throw new UpdateVerificationException("bad_manifest");
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    /// <summary>
    /// Validates every entry in a Linux portable <c>.tar.gz</c> archive: rejects tar-slip, absolute paths,
    /// symlinks/hardlinks escaping the archive root, special device/FIFO entries, and archives missing
    /// <paramref name="expectedExeName"/> at archive root.
    /// </summary>
    /// <exception cref="UpdateVerificationException">thrown with <c>bad_manifest</c> when validation fails</exception>
    public static IReadOnlyList<string> ValidateTarGz(string tarGzPath, string expectedExeName)
    {
        if (string.IsNullOrWhiteSpace(tarGzPath) || string.IsNullOrWhiteSpace(expectedExeName))
            throw new UpdateVerificationException("bad_manifest");

        var fakeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "aun-tar-validate-root"));
        var fakeRootSep = fakeRoot.EndsWith(Path.DirectorySeparatorChar) ? fakeRoot : fakeRoot + Path.DirectorySeparatorChar;
        var files = new List<string>();
        var foundMainExe = false;

        try
        {
            using var file = File.OpenRead(tarGzPath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new TarReader(gzip, leaveOpen: false);

            while (reader.GetNextEntry(copyData: false) is { } entry)
            {
                switch (entry.EntryType)
                {
                    case TarEntryType.RegularFile:
                    case TarEntryType.V7RegularFile:
                    case TarEntryType.Directory:
                    case TarEntryType.SymbolicLink:
                    case TarEntryType.HardLink:
                        break;
                    default:
                        // Reject block devices, char devices, FIFOs, and unknown special files
                        throw new UpdateVerificationException("bad_manifest");
                }

                var raw = entry.Name;
                if (string.IsNullOrEmpty(raw)) throw new UpdateVerificationException("bad_manifest");

                // Reject backslashes in tar paths (could confuse cross-platform tools)
                if (raw.Contains('\\')) throw new UpdateVerificationException("bad_manifest");

                var isDir = entry.EntryType == TarEntryType.Directory;
                if (isDir && raw is "." or "./") continue;

                var normalized = NormalizeSafeRelativePath(raw, allowTrailingSeparator: isDir, stripLeadingDotSlash: true);
                if (normalized is null) throw new UpdateVerificationException("bad_manifest");
                if (normalized.Length == 0)
                {
                    if (isDir) continue;
                    throw new UpdateVerificationException("bad_manifest");
                }

                var osRel = normalized.Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.GetFullPath(Path.Combine(fakeRoot, osRel));
                if (!dest.StartsWith(fakeRootSep, StringComparison.Ordinal))
                    throw new UpdateVerificationException("bad_manifest");

                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                {
                    ValidateTarLinkTarget(entry.EntryType, entry.LinkName, dest, fakeRoot, fakeRootSep);
                    files.Add(normalized);
                    continue;
                }

                if (isDir) continue;

                files.Add(normalized);
                if (string.Equals(normalized, expectedExeName, StringComparison.Ordinal))
                    foundMainExe = true;
            }
        }
        catch (UpdateVerificationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or EndOfStreamException or UnauthorizedAccessException)
        {
            throw new UpdateVerificationException("bad_manifest");
        }

        if (!foundMainExe) throw new UpdateVerificationException("bad_manifest");
        files.Sort(StringComparer.Ordinal);
        return files;
    }

    private static void ValidateTarLinkTarget(TarEntryType entryType, string? linkName, string entryFullPath, string fakeRoot, string fakeRootSep)
    {
        if (string.IsNullOrEmpty(linkName)
            || linkName.IndexOfAny(['\0', '\r', '\n', '\\']) >= 0
            || linkName.StartsWith('/'))
            throw new UpdateVerificationException("bad_manifest");

        if (entryType == TarEntryType.HardLink)
        {
            var normalizedTarget = NormalizeSafeRelativePath(linkName, allowTrailingSeparator: false, stripLeadingDotSlash: true);
            if (string.IsNullOrEmpty(normalizedTarget)) throw new UpdateVerificationException("bad_manifest");
            var hardTarget = Path.GetFullPath(Path.Combine(fakeRoot, normalizedTarget.Replace('/', Path.DirectorySeparatorChar)));
            if (!hardTarget.StartsWith(fakeRootSep, StringComparison.Ordinal))
                throw new UpdateVerificationException("bad_manifest");
            return;
        }

        // SymbolicLink: relative to the symlink's parent directory; resolve and verify it never escapes fakeRoot
        var parentDir = Path.GetDirectoryName(entryFullPath) ?? fakeRoot;
        var resolved = Path.GetFullPath(Path.Combine(parentDir, linkName.Replace('/', Path.DirectorySeparatorChar)));
        if (!resolved.StartsWith(fakeRootSep, StringComparison.Ordinal))
            throw new UpdateVerificationException("bad_manifest");
    }

    /// <summary>
    /// Normalizes a relative archive entry path to forward-slash form, returning <c>null</c> if the path attempts
    /// traversal, is rooted, contains a drive letter, or contains control characters.
    /// </summary>
    public static string? NormalizeSafeRelativePath(string raw, bool allowTrailingSeparator, bool stripLeadingDotSlash)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.IndexOfAny(['\0', '\r', '\n']) >= 0) return null;
        if (raw.StartsWith('/') || raw.StartsWith('\\')) return null;

        var unified = raw.Replace('\\', '/');
        if (allowTrailingSeparator)
            unified = unified.TrimEnd('/');

        if (stripLeadingDotSlash)
        {
            while (unified.StartsWith("./", StringComparison.Ordinal))
                unified = unified[2..];
            if (unified == ".") return string.Empty;
        }

        if (unified.Length == 0) return string.Empty;
        if (unified.StartsWith('/')) return null;
        if (Path.IsPathRooted(unified)) return null;

        var segments = unified.Split('/');
        if (segments.Length == 0) return null;
        // Reject Windows drive letters like "C:" or "C:foo" in first segment (or colon anywhere in Windows paths)
        if (segments[0].Contains(':')) return null;

        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..") return null;
            if (seg.Contains(':')) return null;
        }

        return string.Join('/', segments);
    }

    /// <summary>Filters prior <c>.aun-portable-files.txt</c> lines, silently ignoring blanks and any traversal/rooted entry.</summary>
    public static IReadOnlyList<string> SanitizeManifestEntries(IEnumerable<string> lines, string targetDir)
    {
        var root = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootSep = root + Path.DirectorySeparatorChar;
        var clean = new List<string>();
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            var normalized = NormalizeSafeRelativePath(trimmed, allowTrailingSeparator: false, stripLeadingDotSlash: false);
            if (string.IsNullOrEmpty(normalized)) continue;
            var dest = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(rootSep, StringComparison.Ordinal)) continue;
            clean.Add(normalized);
        }
        return clean;
    }
}

/// <summary>
/// Cross-platform transactional swap implementation matching the PowerShell and POSIX sh apply helpers:
/// backs up overwritten/removed files, preserves unrelated user files, prunes stale files from
/// <c>.aun-portable-files.txt</c>, and performs full rollback on any failure before commit.
/// </summary>
public static class PortableDirectorySwap
{
    public static void Apply(
        string extractDir,
        string targetDir,
        IReadOnlyList<string> newFiles,
        bool caseInsensitive,
        string? runId = null,
        Action<string>? beforeCopyFile = null)
    {
        runId ??= Guid.NewGuid().ToString("N");
        var targetFull = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var backupDir = Path.Combine(targetFull, $".aun-update-backup-{runId}");
        var manifestPath = Path.Combine(targetFull, PortableArchiveValidator.ManifestFileName);
        var comparer = caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var priorFiles = File.Exists(manifestPath)
            ? PortableArchiveValidator.SanitizeManifestEntries(File.ReadAllLines(manifestPath, Encoding.UTF8), targetFull)
            : Array.Empty<string>();

        var newSet = new HashSet<string>(newFiles, comparer);
        var toBackup = new HashSet<string>(newFiles, comparer);
        foreach (var prior in priorFiles) toBackup.Add(prior);

        var backedUp = new List<string>();
        var backedUpSet = new HashSet<string>(comparer);
        var added = new List<string>();

        Directory.CreateDirectory(backupDir);
        try
        {
            // 1. Back up existing files that will be overwritten or removed (unrelated user files are untouched)
            foreach (var rel in toBackup)
            {
                var targetFile = ToOsPath(targetFull, rel);
                if (!File.Exists(targetFile)) continue;
                var backupFile = ToOsPath(backupDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
                File.Copy(targetFile, backupFile, overwrite: true);
                backedUp.Add(rel);
                backedUpSet.Add(rel);
            }

            // 2. Copy new files from extractDir into targetDir
            foreach (var rel in newFiles)
            {
                beforeCopyFile?.Invoke(rel);
                var src = ToOsPath(extractDir, rel);
                var dst = ToOsPath(targetFull, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                var existed = backedUpSet.Contains(rel);
                File.Copy(src, dst, overwrite: true);
                if (!existed) added.Add(rel);
            }

            // 3. Remove stale files listed in prior manifest that are absent from newFiles, pruning empty dirs
            foreach (var rel in priorFiles)
            {
                if (newSet.Contains(rel)) continue;
                var stale = ToOsPath(targetFull, rel);
                if (File.Exists(stale))
                {
                    File.Delete(stale);
                    PruneEmptyParents(Path.GetDirectoryName(stale)!, targetFull);
                }
            }

            // 4. Commit sorted manifest atomically
            var sorted = newFiles.OrderBy(f => f, comparer).ToList();
            var manifestTmp = manifestPath + ".tmp";
            File.WriteAllText(manifestTmp, string.Join('\n', sorted) + (sorted.Count > 0 ? "\n" : ""), new UTF8Encoding(false));
            File.Move(manifestTmp, manifestPath, overwrite: true);
        }
        catch
        {
            // Full rollback: delete newly added files and restore every backed-up file
            foreach (var rel in added)
            {
                try
                {
                    var dst = ToOsPath(targetFull, rel);
                    if (File.Exists(dst)) File.Delete(dst);
                    PruneEmptyParents(Path.GetDirectoryName(dst)!, targetFull);
                }
                catch
                {
                    // Best-effort rollback of added files
                }
            }
            foreach (var rel in backedUp)
            {
                try
                {
                    var src = ToOsPath(backupDir, rel);
                    var dst = ToOsPath(targetFull, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    if (File.Exists(src)) File.Copy(src, dst, overwrite: true);
                }
                catch
                {
                    // Best-effort restore of backed-up files
                }
            }
            TryDeleteDirectory(backupDir);
            throw;
        }

        TryDeleteDirectory(backupDir);
    }

    private static string ToOsPath(string root, string rel) => Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));

    private static void PruneEmptyParents(string dir, string stopAt)
    {
        var current = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var stop = Path.GetFullPath(stopAt).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!string.Equals(current, stop, StringComparison.OrdinalIgnoreCase) && current.Length > stop.Length)
        {
            try
            {
                if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any()) break;
                Directory.Delete(current);
                var next = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(next)) break;
                current = next.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                break;
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
