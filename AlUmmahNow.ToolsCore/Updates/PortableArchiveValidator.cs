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
    public const int MaxEntries = 10_000;
    public const long MaxTotalUncompressedBytes = 1024L * 1024L * 1024L; // 1 GiB
    private const int MaxSymlinkResolutionDepth = 16;

    /// <summary>
    /// Validates every entry in a Windows portable ZIP archive: rejects traversal, rooted paths, drive letters,
    /// symlinks, duplicate/case-colliding entries, file/directory conflicts, zip bombs (entry count and actual
    /// decompressed bytes), control characters, and archives missing <paramref name="expectedExeName"/> at root.
    /// </summary>
    /// <exception cref="UpdateVerificationException">thrown with <c>bad_manifest</c> when validation fails</exception>
    public static IReadOnlyList<string> ValidateZip(
        string zipPath,
        string expectedExeName,
        int maxEntries = MaxEntries,
        long maxTotalUncompressedBytes = MaxTotalUncompressedBytes)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || string.IsNullOrWhiteSpace(expectedExeName))
            throw new UpdateVerificationException("bad_manifest");

        var fakeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "aun-zip-validate-root"));
        var fakeRootSep = fakeRoot.EndsWith(Path.DirectorySeparatorChar) ? fakeRoot : fakeRoot + Path.DirectorySeparatorChar;
        var files = new List<string>();
        var seenAll = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allPaths = new List<string>();
        var foundMainExe = false;
        var entryCount = 0;
        long totalDeclaredBytes = 0;
        long totalActualBytes = 0;
        var buffer = new byte[65536];

        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                if (++entryCount > maxEntries)
                    throw new UpdateVerificationException("bad_manifest");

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

                if (!seenAll.Add(normalized))
                    throw new UpdateVerificationException("bad_manifest");

                var osRel = normalized.Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.GetFullPath(Path.Combine(fakeRoot, osRel));
                if (!dest.StartsWith(fakeRootSep, StringComparison.Ordinal))
                    throw new UpdateVerificationException("bad_manifest");

                allPaths.Add(normalized);
                if (isDir) continue;

                if (entry.Length < 0)
                    throw new UpdateVerificationException("bad_manifest");
                totalDeclaredBytes += entry.Length;
                if (totalDeclaredBytes > maxTotalUncompressedBytes)
                    throw new UpdateVerificationException("bad_manifest");

                // Verify actual decompressed byte count to defeat lied ZIP central directory headers
                using (var stream = entry.Open())
                {
                    int n;
                    while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalActualBytes += n;
                        if (totalActualBytes > maxTotalUncompressedBytes)
                            throw new UpdateVerificationException("bad_manifest");
                    }
                }

                fileSet.Add(normalized);
                files.Add(normalized);
                if (string.Equals(normalized, expectedExeName, StringComparison.OrdinalIgnoreCase))
                    foundMainExe = true;
            }

            // Reject any entry whose ancestor is also a regular file
            foreach (var p in allPaths)
            {
                if (HasAncestorIn(p, fileSet))
                    throw new UpdateVerificationException("bad_manifest");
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
    /// symlinks escaping the archive root or dangling (every symlink must terminate at an existing entry in the
    /// archive), unsafe hardlinks (must target a regular file, counted toward materialized byte budget, cannot be
    /// ancestors), duplicate/case-colliding entries, special device/FIFO entries, archive bombs (entry count and
    /// uncompressed size), and archives missing <paramref name="expectedExeName"/>.
    /// </summary>
    /// <exception cref="UpdateVerificationException">thrown with <c>bad_manifest</c> when validation fails</exception>
    public static IReadOnlyList<string> ValidateTarGz(
        string tarGzPath,
        string expectedExeName,
        int maxEntries = MaxEntries,
        long maxTotalUncompressedBytes = MaxTotalUncompressedBytes)
    {
        if (string.IsNullOrWhiteSpace(tarGzPath) || string.IsNullOrWhiteSpace(expectedExeName))
            throw new UpdateVerificationException("bad_manifest");

        var fakeRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "aun-tar-validate-root"));
        var fakeRootSep = fakeRoot.EndsWith(Path.DirectorySeparatorChar) ? fakeRoot : fakeRoot + Path.DirectorySeparatorChar;
        var files = new List<string>();
        var seenCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var symlinks = new Dictionary<string, string>(StringComparer.Ordinal);
        var regularFiles = new Dictionary<string, long>(StringComparer.Ordinal);
        var hardLinkPaths = new HashSet<string>(StringComparer.Ordinal);
        var hardLinks = new List<(string Path, string LinkName)>();
        var allEntries = new List<string>();
        var foundMainExe = false;
        var entryCount = 0;
        long totalDeclaredBytes = 0;
        long totalActualBytes = 0;
        var buffer = new byte[65536];

        try
        {
            using var file = File.OpenRead(tarGzPath);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            using var reader = new TarReader(gzip, leaveOpen: false);

            while (reader.GetNextEntry(copyData: false) is { } entry)
            {
                if (++entryCount > maxEntries)
                    throw new UpdateVerificationException("bad_manifest");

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

                // Reject backslashes in tar paths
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

                if (!seenCaseInsensitive.Add(normalized))
                    throw new UpdateVerificationException("bad_manifest");

                var osRel = normalized.Replace('/', Path.DirectorySeparatorChar);
                var dest = Path.GetFullPath(Path.Combine(fakeRoot, osRel));
                if (!dest.StartsWith(fakeRootSep, StringComparison.Ordinal))
                    throw new UpdateVerificationException("bad_manifest");

                allEntries.Add(normalized);

                if (entry.EntryType == TarEntryType.SymbolicLink)
                {
                    if (string.IsNullOrEmpty(entry.LinkName)
                        || entry.LinkName.IndexOfAny(['\0', '\r', '\n', '\\']) >= 0
                        || entry.LinkName.StartsWith('/'))
                        throw new UpdateVerificationException("bad_manifest");
                    symlinks[normalized] = entry.LinkName;
                    files.Add(normalized);
                    continue;
                }

                if (entry.EntryType == TarEntryType.HardLink)
                {
                    if (string.IsNullOrEmpty(entry.LinkName)
                        || entry.LinkName.IndexOfAny(['\0', '\r', '\n', '\\']) >= 0
                        || entry.LinkName.StartsWith('/'))
                        throw new UpdateVerificationException("bad_manifest");
                    hardLinkPaths.Add(normalized);
                    hardLinks.Add((normalized, entry.LinkName));
                    files.Add(normalized);
                    continue;
                }

                if (isDir)
                {
                    continue;
                }

                if (entry.Length < 0)
                    throw new UpdateVerificationException("bad_manifest");
                totalDeclaredBytes += entry.Length;
                if (totalDeclaredBytes > maxTotalUncompressedBytes)
                    throw new UpdateVerificationException("bad_manifest");

                long entryActualBytes = 0;
                if (entry.DataStream is { } dataStream)
                {
                    int n;
                    while ((n = dataStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        entryActualBytes += n;
                        totalActualBytes += n;
                        if (totalActualBytes > maxTotalUncompressedBytes)
                            throw new UpdateVerificationException("bad_manifest");
                    }
                }

                regularFiles[normalized] = Math.Max(entry.Length, entryActualBytes);
                files.Add(normalized);
                if (string.Equals(normalized, expectedExeName, StringComparison.Ordinal))
                    foundMainExe = true;
            }

            // 1. Reject any entry whose ancestor is a symlink, regular file, or hardlink
            var nonDirAncestors = new HashSet<string>(symlinks.Keys, StringComparer.Ordinal);
            foreach (var r in regularFiles.Keys) nonDirAncestors.Add(r);
            foreach (var h in hardLinkPaths) nonDirAncestors.Add(h);
            foreach (var p in allEntries)
            {
                if (HasAncestorIn(p, nonDirAncestors))
                    throw new UpdateVerificationException("bad_manifest");
            }

            // Record directories that will actually exist in the committed installation (parents of installed files/links;
            // explicit empty directories are not part of NEW_LIST and therefore must not be symlink referents or traversal hops).
            var installedDirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in files)
            {
                var idx = p.IndexOf('/');
                while (idx > 0)
                {
                    installedDirs.Add(p[..idx]);
                    idx = p.IndexOf('/', idx + 1);
                }
            }

            // 2. Verify every hardlink targets an existing regular file in the archive and count its materialized size
            var symlinkKeySet = new HashSet<string>(symlinks.Keys, StringComparer.Ordinal);
            foreach (var (_, linkTarget) in hardLinks)
            {
                var normalizedTarget = NormalizeSafeRelativePath(linkTarget, allowTrailingSeparator: false, stripLeadingDotSlash: true);
                if (string.IsNullOrEmpty(normalizedTarget))
                    throw new UpdateVerificationException("bad_manifest");
                if (!regularFiles.TryGetValue(normalizedTarget, out var targetSize) || HasAncestorIn(normalizedTarget, symlinkKeySet))
                    throw new UpdateVerificationException("bad_manifest");
                totalDeclaredBytes += targetSize;
                totalActualBytes += targetSize;
                if (totalDeclaredBytes > maxTotalUncompressedBytes || totalActualBytes > maxTotalUncompressedBytes)
                    throw new UpdateVerificationException("bad_manifest");
            }

            // 3. Resolve every symlink step-by-step through the archive's symlink table (with cycle & depth guard),
            //    requiring every intermediate traversed directory to exist in the committed installation and the
            //    final target to be an existing regular file or hardlink in the archive (never a directory or dangling path).
            foreach (var (linkPath, linkTarget) in symlinks)
            {
                var resolvedSegments = ResolveTarSymlink(linkPath, linkTarget, symlinks, installedDirs, depth: 0);
                if (resolvedSegments.Count == 0)
                    throw new UpdateVerificationException("bad_manifest");
                var resolvedPath = string.Join('/', resolvedSegments);
                if (!regularFiles.ContainsKey(resolvedPath) && !hardLinkPaths.Contains(resolvedPath))
                    throw new UpdateVerificationException("bad_manifest");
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

    private static List<string> ResolveTarSymlink(
        string linkPath,
        string linkTarget,
        Dictionary<string, string> symlinks,
        HashSet<string> installedDirs,
        int depth)
    {
        if (depth > MaxSymlinkResolutionDepth)
            throw new UpdateVerificationException("bad_manifest");
        if (string.IsNullOrEmpty(linkTarget)
            || linkTarget.IndexOfAny(['\0', '\r', '\n', '\\']) >= 0
            || linkTarget.StartsWith('/')
            || linkTarget.EndsWith('/'))
            throw new UpdateVerificationException("bad_manifest");

        var currentSegments = linkPath.Split('/').ToList();
        currentSegments.RemoveAt(currentSegments.Count - 1);

        var targetParts = linkTarget.Split('/');
        for (var i = 0; i < targetParts.Length; i++)
        {
            var part = targetParts[i];
            var hasMore = i < targetParts.Length - 1;
            if (part.Length == 0 || part == ".") continue;
            if (part == "..")
            {
                if (currentSegments.Count == 0)
                    throw new UpdateVerificationException("bad_manifest");
                // The OS kernel requires the directory being ascended from to actually exist on disk.
                var curDir = string.Join('/', currentSegments);
                if (!installedDirs.Contains(curDir))
                    throw new UpdateVerificationException("bad_manifest");
                currentSegments.RemoveAt(currentSegments.Count - 1);
                continue;
            }
            if (part.Contains(':'))
                throw new UpdateVerificationException("bad_manifest");

            currentSegments.Add(part);
            var candidate = string.Join('/', currentSegments);
            if (symlinks.TryGetValue(candidate, out var nestedTarget))
            {
                currentSegments = ResolveTarSymlink(candidate, nestedTarget, symlinks, installedDirs, depth + 1);
                candidate = string.Join('/', currentSegments);
            }
            if (hasMore && !installedDirs.Contains(candidate))
            {
                // Any non-terminal component (whether direct or resolved through a nested symlink) must be a committed directory.
                throw new UpdateVerificationException("bad_manifest");
            }
        }

        return currentSegments;
    }

    private static bool HasAncestorIn(string path, HashSet<string> set)
    {
        var idx = path.IndexOf('/');
        while (idx > 0)
        {
            if (set.Contains(path[..idx])) return true;
            idx = path.IndexOf('/', idx + 1);
        }
        return false;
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
/// enforces symlink/reparse-point containment across the target root and every intermediate directory/leaf,
/// backs up overwritten/removed files, preserves unrelated user files, writes manifest via an exclusive
/// <c>CreateNew</c> sibling temp file, treats every recorded backup as mandatory during rollback, and
/// preserves the backup directory if any rollback step fails.
/// </summary>
public static class PortableDirectorySwap
{
    public static void Apply(
        string extractDir,
        string targetDir,
        IReadOnlyList<string> newFiles,
        bool caseInsensitive,
        string? runId = null,
        Action<string>? beforeCopyFile = null,
        Action<string>? beforeRestoreFile = null)
    {
        runId ??= Guid.NewGuid().ToString("N");
        var targetFull = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        AssertDirectoryNotReparse(targetFull);

        var backupDir = Path.Combine(targetFull, $".aun-update-backup-{runId}");
        var manifestPath = Path.Combine(targetFull, PortableArchiveValidator.ManifestFileName);
        var manifestTmp = Path.Combine(targetFull, $".aun-portable-files-{runId}.tmp");
        var manifestTmpCreated = false;
        var comparer = caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        if (IsReparseOrSymlink(manifestPath))
            throw new IOException($"Unsafe manifest path (symlink/reparse point): {manifestPath}");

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
            // 1. Validate containment & back up existing files that will be overwritten or removed
            foreach (var rel in toBackup)
            {
                AssertSafeTargetPath(targetFull, rel);
                var targetFile = ToOsPath(targetFull, rel);
                if (!File.Exists(targetFile)) continue;
                var backupFile = ToOsPath(backupDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
                File.Copy(targetFile, backupFile, overwrite: true);
                backedUp.Add(rel);
                backedUpSet.Add(rel);
            }

            // 2. Copy new files from extractDir into targetDir (record added BEFORE copy so partial copies roll back)
            foreach (var rel in newFiles)
            {
                AssertSafeTargetPath(targetFull, rel);
                var src = ToOsPath(extractDir, rel);
                var dst = ToOsPath(targetFull, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                var existed = backedUpSet.Contains(rel);
                if (!existed) added.Add(rel);
                beforeCopyFile?.Invoke(rel);
                File.Copy(src, dst, overwrite: true);
            }

            // 3. Remove stale files listed in prior manifest that are absent from newFiles, pruning empty dirs
            foreach (var rel in priorFiles)
            {
                if (newSet.Contains(rel)) continue;
                AssertSafeTargetPath(targetFull, rel);
                var stale = ToOsPath(targetFull, rel);
                if (File.Exists(stale))
                {
                    File.Delete(stale);
                    PruneEmptyParents(Path.GetDirectoryName(stale)!, targetFull);
                }
            }

            // 4. Commit sorted manifest via exclusive CreateNew sibling temp file + atomic replace
            if (IsReparseOrSymlink(manifestPath) || IsReparseOrSymlink(manifestTmp))
                throw new IOException($"Unsafe manifest path (symlink/reparse point): {manifestPath}");
            var sorted = newFiles.OrderBy(f => f, comparer).ToList();
            var payloadBytes = new UTF8Encoding(false).GetBytes(string.Join('\n', sorted) + (sorted.Count > 0 ? "\n" : ""));
            using (var mfs = new FileStream(manifestTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                manifestTmpCreated = true;
                mfs.Write(payloadBytes, 0, payloadBytes.Length);
            }
            if (File.Exists(manifestPath))
                File.Replace(manifestTmp, manifestPath, destinationBackupFileName: null);
            else
                File.Move(manifestTmp, manifestPath);
            manifestTmpCreated = false;
        }
        catch
        {
            // Full rollback: delete newly added files and restore EVERY recorded backup file (missing backup = failure).
            // If ANY rollback step fails, preserve backupDir so no data is permanently lost.
            var rollbackOk = true;
            foreach (var rel in added)
            {
                try
                {
                    AssertSafeTargetPath(targetFull, rel);
                    var dst = ToOsPath(targetFull, rel);
                    if (File.Exists(dst)) File.Delete(dst);
                    PruneEmptyParents(Path.GetDirectoryName(dst)!, targetFull);
                }
                catch
                {
                    rollbackOk = false;
                }
            }
            foreach (var rel in backedUp)
            {
                try
                {
                    AssertSafeTargetPath(targetFull, rel);
                    beforeRestoreFile?.Invoke(rel);
                    var src = ToOsPath(backupDir, rel);
                    var dst = ToOsPath(targetFull, rel);
                    if (!File.Exists(src))
                    {
                        rollbackOk = false;
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    File.Copy(src, dst, overwrite: true);
                }
                catch
                {
                    rollbackOk = false;
                }
            }
            if (manifestTmpCreated)
            {
                try
                {
                    if (File.Exists(manifestTmp)) File.Delete(manifestTmp);
                }
                catch
                {
                    // Best-effort cleanup of temp manifest we created
                }
            }
            if (rollbackOk) TryDeleteDirectory(backupDir);
            throw;
        }

        TryDeleteDirectory(backupDir);
    }

    internal static void AssertSafeTargetPath(string targetFull, string rel)
    {
        AssertDirectoryNotReparse(targetFull);
        var normalized = PortableArchiveValidator.NormalizeSafeRelativePath(rel, allowTrailingSeparator: false, stripLeadingDotSlash: false)
            ?? throw new IOException($"Unsafe relative path: {rel}");
        if (normalized.Length == 0)
            throw new IOException($"Empty relative path: {rel}");

        var rootSep = targetFull + Path.DirectorySeparatorChar;
        var fullTarget = Path.GetFullPath(Path.Combine(targetFull, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullTarget.StartsWith(rootSep, StringComparison.Ordinal))
            throw new IOException($"Path escapes target directory: {rel}");

        var segments = normalized.Split('/');
        var cur = targetFull;
        for (var i = 0; i < segments.Length; i++)
        {
            cur = Path.Combine(cur, segments[i]);
            var isLeaf = i == segments.Length - 1;
            if (IsReparseOrSymlink(cur))
                throw new IOException($"Unsafe target path (symlink/reparse point): {rel}");
            if (!isLeaf && File.Exists(cur) && !Directory.Exists(cur))
                throw new IOException($"Intermediate path component is not a directory: {rel}");
        }
    }

    private static void AssertDirectoryNotReparse(string dir)
    {
        if (!Directory.Exists(dir) || IsReparseOrSymlink(dir))
            throw new IOException($"Unsafe target directory (missing or symlink/reparse point): {dir}");
    }

    private static bool IsReparseOrSymlink(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null) return true;
            if (new DirectoryInfo(path).LinkTarget is not null) return true;
            if (File.Exists(path) || Directory.Exists(path))
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
                if (IsReparseOrSymlink(current) || !Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).Any()) break;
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
            if (Directory.Exists(path) && !IsReparseOrSymlink(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
