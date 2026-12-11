using System.Diagnostics;
using System.Security.Cryptography;
using AlUmmahNow.ToolsCore.Instance;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// The one update package waiting to be installed, in the folder the platform's updater reads. Only a file this run
/// wrote counts: whatever is already there is removed first, and its size and SHA-256 are checked against the signed
/// manifest again right before it is handed over, so a file planted or replaced in between is never installed.
/// </summary>
public sealed class StagedPackage
{
    private readonly byte[] _sha256;
    private readonly long _size;
    private readonly string _root;

    private StagedPackage(string path, string root, CoreArtifact artifact)
    {
        Path = path;
        _root = root;
        _sha256 = Convert.FromHexString(artifact.Sha256);
        _size = (long)artifact.Size;
    }

    public string Path { get; }

    /// <summary>
    /// Makes the folder this user's alone (<see cref="PrivateFolder"/>), acquires exclusive ownership of
    /// <c>applying.lock</c>, clears every package/helper it holds, and describes the one about to be written there.
    /// </summary>
    /// <exception cref="IOException">the folder isn't private or an update is currently in progress</exception>
    public static StagedPackage Prepare(string folder, string fileName, CoreArtifact artifact, string? root = null)
    {
        if (string.IsNullOrEmpty(fileName)
            || fileName is "." or ".."
            || fileName.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0
            || System.IO.Path.GetFileName(fileName) != fileName)
        {
            throw new ArgumentException("Invalid staged package filename.", nameof(fileName));
        }

        root ??= PrivateFolder.UserRoot;
        PrivateFolder.Ensure(folder, root);
        using var lockStream = TryAcquireUpdaterLock(folder) ?? throw new IOException("update in progress");
        ClearCore(folder);
        return new StagedPackage(System.IO.Path.Combine(folder, fileName), root, artifact);
    }

    /// <summary>
    /// Removes packages, half-written files, helper scripts, and temp extraction folders an earlier run left.
    /// Always acquires exclusive ownership of <c>applying.lock</c> first and fails closed (deletes nothing) if
    /// the lock cannot be acquired for any reason.
    /// </summary>
    public static void Clear(string folder)
    {
        if (!Directory.Exists(folder)) return;
        using var lockStream = TryAcquireUpdaterLock(folder);
        if (lockStream is null) return;
        ClearCore(folder);
    }

    /// <summary>
    /// Waits briefly after spawning an out-of-process update helper until THAT helper acknowledges owning
    /// <c>applying.lock</c> via its per-run ready file (<paramref name="readyPath"/>), eliminating the handoff race
    /// window before the parent exits. If the child exits early or times out, settles (terminates) the child before
    /// throwing; if settlement cannot be confirmed, throws <see cref="HelperHandoffIndeterminateException"/> so the
    /// caller suppresses fallback relaunch rather than colliding with a still-running helper.
    /// </summary>
    internal static void WaitForHelperLock(
        Process process,
        string stagingDir,
        string readyPath,
        string runId,
        TimeSpan timeout,
        Action<Process>? killTreeOverride = null,
        Action<Process>? killDirectOverride = null)
    {
        try
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (process.HasExited)
                {
                    TryDeleteFile(readyPath);
                    throw new IOException($"update helper exited before acquiring lock (code {process.ExitCode})");
                }
                if (IsReadyAck(readyPath, runId) && InstallGuard.IsUpdaterLockHeld(stagingDir) && !process.HasExited)
                    return;
                Thread.Sleep(20);
            }
            if (!process.HasExited && IsReadyAck(readyPath, runId) && InstallGuard.IsUpdaterLockHeld(stagingDir) && !process.HasExited)
                return;
        }
        catch (IOException)
        {
            throw;
        }
        catch (Exception)
        {
            // Fall through to confirmed settlement before deciding whether fallback relaunch is safe
        }

        var settled = false;
        try
        {
            if (!process.HasExited)
            {
                try
                {
                    if (killTreeOverride is not null) killTreeOverride(process);
                    else process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                    // Tree kill can throw AggregateException (e.g. partial signal refusal on Unix); try killing the helper directly
                    try
                    {
                        if (!process.HasExited)
                        {
                            if (killDirectOverride is not null) killDirectOverride(process);
                            else process.Kill();
                        }
                    }
                    catch (Exception)
                    {
                        // Direct kill also failed; verify HasExited below
                    }
                }
                settled = process.WaitForExit(2000) || process.HasExited;
            }
            else
            {
                settled = true;
            }
        }
        catch (Exception)
        {
            try { settled = process.HasExited; } catch { settled = false; }
        }

        if (!settled)
            throw new HelperHandoffIndeterminateException("update helper did not settle after handoff timeout");

        TryDeleteFile(readyPath);
        throw new IOException("update helper did not acquire lock in time");
    }

    private static bool IsReadyAck(string readyPath, string runId)
    {
        try
        {
            if (!File.Exists(readyPath)) return false;
            var info = new FileInfo(readyPath);
            if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return string.Equals(File.ReadAllText(readyPath, System.Text.Encoding.UTF8).Trim(), runId, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup
        }
    }

    private static void ClearCore(string folder)
    {
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder).ToList())
        {
            var name = System.IO.Path.GetFileName(file);
            if (IsStagedArtifactOrHelper(name))
                File.Delete(file);
        }
        foreach (var dir in Directory.EnumerateDirectories(folder).ToList())
        {
            var name = System.IO.Path.GetFileName(dir);
            if (!name.StartsWith("extract-", StringComparison.OrdinalIgnoreCase)) continue;
            var isLink = new DirectoryInfo(dir).LinkTarget is not null || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0;
            Directory.Delete(dir, recursive: !isLink);
        }
    }

    private static FileStream? TryAcquireUpdaterLock(string folder)
    {
        var lockPath = System.IO.Path.Combine(folder, InstallGuard.UpdaterLockFileName);
        try
        {
            if (new FileInfo(lockPath).LinkTarget is not null
                || (File.Exists(lockPath) && (File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0))
            {
                return null;
            }
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
            if (new FileInfo(lockPath).LinkTarget is not null
                || (File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
            {
                stream.Dispose();
                return null;
            }
            return stream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsStagedArtifactOrHelper(string name) =>
        name.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("apply-update-", StringComparison.OrdinalIgnoreCase)
            && (name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sh", StringComparison.OrdinalIgnoreCase)))
        || (name.StartsWith("apply-ready-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    /// <exception cref="UpdateVerificationException">the file is missing or is not the one the signed manifest lists</exception>
    public void Verify()
    {
        try
        {
            PrivateFolder.Ensure(System.IO.Path.GetDirectoryName(Path)!, _root);
            using var file = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            // A link would let the updater read something else than was checked
            if (new FileInfo(Path).LinkTarget is not null || file.Length != _size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), _sha256))
                throw new UpdateVerificationException("hash");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateVerificationException("hash");
        }
    }

    public void Discard()
    {
        try
        {
            File.Delete(Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind: never installed, because nothing is without Verify, and cleared at the next start
        }
    }
}

/// <summary>
/// Thrown when an out-of-process update helper timed out during handoff and could not be confirmed exited.
/// Callers must suppress fallback relaunch so a newly started app instance cannot collide with the live helper.
/// </summary>
public sealed class HelperHandoffIndeterminateException : IOException
{
    public HelperHandoffIndeterminateException(string message) : base(message) { }
}
