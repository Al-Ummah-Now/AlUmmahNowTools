using System.Diagnostics;
using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Instance;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// Self-updater for Linux portable <c>.tar.gz</c> installs (user-writable folders outside system paths).
/// Stages and validates the verified <c>.tar.gz</c> inside <see cref="PrivateFolder"/> (rejecting tar-slip,
/// escaping/dangling/chained symlinks, unsafe hardlinks, duplicate/case-colliding entries, special device files,
/// archive bombs, and missing main executable), then applies on exit via a detached POSIX <c>/bin/sh</c> helper
/// with mandatory exclusive <c>applying.lock</c>, SHA-256 re-verification, streaming bounded extraction, symlink
/// containment, exclusive manifest replacement, transactional backup/rollback swap, and relaunch.
/// </summary>
public sealed class LinuxTarInstaller : IUpdateInstaller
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

    public LinuxTarInstaller(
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

    public string ArtifactKind => "tar";
    public bool CanSelfUpdate => _ready;

    public Task StageAsync(string packagePath, CoreRelease release, CoreArtifact artifact, CancellationToken cancel)
    {
        if (!_ready) throw new InvalidOperationException("not a self-updating install");
        cancel.ThrowIfCancellationRequested();
        var fileName = $"tools-{release.Version}-{_arch}.tar.gz";
        var package = StagedPackage.Prepare(_stagingDir, fileName, artifact, _privateRoot);
        try
        {
            File.Copy(packagePath, package.Path, overwrite: true);
            package.Verify();
            PortableArchiveValidator.ValidateTarGz(package.Path, _exeName);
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
        var scriptPath = Path.Combine(_stagingDir, $"apply-update-{runId}.sh");
        var readyPath = Path.Combine(_stagingDir, $"apply-ready-{runId}.tmp");
        File.WriteAllText(scriptPath, BuildApplyScript().Replace("\r\n", "\n"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var startInfo = BuildProcessStartInfo(scriptPath, restart, runId, readyPath: readyPath);
        using var process = Process.Start(startInfo) ?? throw new IOException("failed to start Linux tar.gz update helper");
        StagedPackage.WaitForHelperLock(process, _stagingDir, readyPath, runId, TimeSpan.FromSeconds(8));
    }

    internal ProcessStartInfo BuildProcessStartInfo(string scriptPath, bool restart, string runId, int? parentPidOverride = null, string? readyPath = null)
    {
        if (_package is null || _artifact is null)
            throw new InvalidOperationException("no staged package");

        readyPath ??= Path.Combine(_stagingDir, $"apply-ready-{runId}.tmp");

        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            WorkingDirectory = _stagingDir,
        };
        psi.ArgumentList.Add(scriptPath);

        // Never allow an inherited AUN_UPD_LOCK_HELD to bypass locking in the child helper
        psi.Environment.Remove("AUN_UPD_LOCK_HELD");
        psi.Environment["AUN_UPD_PID"] = (parentPidOverride ?? Environment.ProcessId).ToString(CultureInfo.InvariantCulture);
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
    /// POSIX <c>/bin/sh</c> apply script with zero interpolated paths: every parameter comes from <c>AUN_UPD_*</c>
    /// environment variables. Enforces mandatory exclusive <c>applying.lock</c> (<c>flock</c> or <c>python3</c>
    /// <c>fcntl.flock</c>; verifies fd 9 if <c>AUN_UPD_LOCK_HELD=1</c>; fails closed if neither is available),
    /// SHA-256 re-verification, streaming bounded extraction, existing-referent symlink containment on both payload
    /// and live target directory, exclusive <c>noclobber</c> sibling manifest temp file, mandatory-backup rollback
    /// preserving the backup directory and suppressing relaunch if any restore step fails.
    /// </summary>
    internal static string BuildApplyScript() => """
#!/bin/sh
set -u

# Mandatory exclusive lock on applying.lock: never run unlocked and never trust a forged AUN_UPD_LOCK_HELD.
LOCK_FD_OPEN=0
if command -v flock >/dev/null 2>&1; then
    exec 9>"$AUN_UPD_LOCK" || exit 0
    flock -n 9 || exit 0
    LOCK_FD_OPEN=1
elif command -v python3 >/dev/null 2>&1; then
    if [ "${AUN_UPD_LOCK_HELD:-0}" = "1" ]; then
        python3 -c '
import fcntl, os, sys
lock_path = os.environ["AUN_UPD_LOCK"]
try:
    s_fd = os.fstat(9)
    s_path = os.stat(lock_path)
    if (s_fd.st_dev, s_fd.st_ino) != (s_path.st_dev, s_path.st_ino):
        sys.exit(1)
    probe = os.open(lock_path, os.O_RDWR)
    try:
        try:
            fcntl.flock(probe, fcntl.LOCK_EX | fcntl.LOCK_NB)
            # Lock was NOT held: forged AUN_UPD_LOCK_HELD
            sys.exit(1)
        except BlockingIOError:
            pass
    finally:
        os.close(probe)
except OSError:
    sys.exit(1)
' || exit 1
        LOCK_FD_OPEN=1
    else
        exec python3 -c '
import fcntl, os, sys
lock_path = os.environ["AUN_UPD_LOCK"]
script_path = os.environ["AUN_UPD_SCRIPT"]
fd = os.open(lock_path, os.O_CREAT | os.O_RDWR, 0o600)
try:
    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
except BlockingIOError:
    os.close(fd)
    sys.exit(0)
if fd != 9:
    os.dup2(fd, 9)
    os.close(fd)
os.set_inheritable(9, True)
env = os.environ.copy()
env["AUN_UPD_LOCK_HELD"] = "1"
os.execve("/bin/sh", ["/bin/sh", script_path], env)
'
    fi
else
    exit 1
fi

if [ -n "${AUN_UPD_READY:-}" ] && [ -n "${AUN_UPD_RUN_ID:-}" ]; then
    printf '%s\n' "$AUN_UPD_RUN_ID" > "$AUN_UPD_READY" 2>/dev/null || true
fi

MAX_ENTRIES=10000
MAX_TOTAL_BYTES=1073741824
MAX_TOTAL_KB=1048576

WORK_DIR="$AUN_UPD_STAGING_DIR/extract-$AUN_UPD_RUN_ID"
PAYLOAD_DIR="$WORK_DIR/payload"
NEW_LIST="$WORK_DIR/new.txt"
PRIOR_LIST="$WORK_DIR/prior.txt"
TO_BACKUP_LIST="$WORK_DIR/to-backup.txt"
BACKED_LIST="$WORK_DIR/backed.txt"
ADDED_LIST="$WORK_DIR/added.txt"
SYMLINK_TARGETS_LIST="$WORK_DIR/symlink-targets.txt"
BACKUP_DIR="$AUN_UPD_TARGET_DIR/.aun-update-backup-$AUN_UPD_RUN_ID"
MANIFEST_PATH="$AUN_UPD_TARGET_DIR/.aun-portable-files.txt"
MANIFEST_TMP="$AUN_UPD_TARGET_DIR/.aun-portable-files-$AUN_UPD_RUN_ID.tmp"

ABORT_NO_RELAUNCH=0
SWAP_STARTED=0
COMMITTED=0
MANIFEST_TMP_CREATED=0
ROLLBACK_OK=1

assert_safe_target_path() {
    rel_check="$1"
    allow_leaf_link="$2"
    if [ -L "$AUN_UPD_TARGET_DIR" ] || [ ! -d "$AUN_UPD_TARGET_DIR" ]; then
        return 1
    fi
    case "$rel_check" in
        ""|/*|..|../*|*/..|*/../*|*:*|*\\*) return 1 ;;
    esac
    cur="$AUN_UPD_TARGET_DIR"
    rem="$rel_check"
    while :; do
        case "$rem" in
            */*)
                seg="${rem%%/*}"
                rem="${rem#*/}"
                if [ -z "$seg" ] || [ "$seg" = "." ] || [ "$seg" = ".." ]; then return 1; fi
                cur="$cur/$seg"
                if [ -L "$cur" ]; then return 1; fi
                if [ -e "$cur" ] && [ ! -d "$cur" ]; then return 1; fi
                ;;
            *)
                if [ -z "$rem" ] || [ "$rem" = "." ] || [ "$rem" = ".." ]; then return 1; fi
                cur="$cur/$rem"
                if [ "$allow_leaf_link" -eq 0 ] && [ -L "$cur" ]; then return 1; fi
                break
                ;;
        esac
    done
    return 0
}

prune_empty_parents() {
    parent="$1"
    while [ "$parent" != "$AUN_UPD_TARGET_DIR" ] && [ "$parent" != "/" ] && [ "$parent" != "." ]; do
        if [ -L "$parent" ] || [ ! -d "$parent" ]; then break; fi
        rmdir "$parent" 2>/dev/null || break
        parent=$(dirname "$parent")
    done
}

rollback() {
    ROLLBACK_OK=1
    if [ -f "$ADDED_LIST" ]; then
        while IFS= read -r rel; do
            [ -n "$rel" ] || continue
            if ! assert_safe_target_path "$rel" 1; then
                ROLLBACK_OK=0
                continue
            fi
            if [ -e "$AUN_UPD_TARGET_DIR/$rel" ] || [ -L "$AUN_UPD_TARGET_DIR/$rel" ]; then
                rm -f "$AUN_UPD_TARGET_DIR/$rel" 2>/dev/null || ROLLBACK_OK=0
            fi
            prune_empty_parents "$(dirname "$AUN_UPD_TARGET_DIR/$rel")"
        done < "$ADDED_LIST"
    fi
    if [ -f "$BACKED_LIST" ]; then
        while IFS= read -r rel; do
            [ -n "$rel" ] || continue
            if [ ! -f "$BACKUP_DIR/$rel" ] && [ ! -L "$BACKUP_DIR/$rel" ]; then
                ROLLBACK_OK=0
                continue
            fi
            allow_link=0
            if [ -L "$BACKUP_DIR/$rel" ]; then allow_link=1; fi
            if ! assert_safe_target_path "$rel" "$allow_link"; then
                ROLLBACK_OK=0
                continue
            fi
            dst="$AUN_UPD_TARGET_DIR/$rel"
            mkdir -p "$(dirname "$dst")" 2>/dev/null || { ROLLBACK_OK=0; continue; }
            rm -f "$dst" 2>/dev/null || { ROLLBACK_OK=0; continue; }
            cp -P -p "$BACKUP_DIR/$rel" "$dst" 2>/dev/null || ROLLBACK_OK=0
        done < "$BACKED_LIST"
    fi
    if [ "$MANIFEST_TMP_CREATED" -eq 1 ]; then
        rm -f "$MANIFEST_TMP" 2>/dev/null
    fi
    if [ "$ROLLBACK_OK" -eq 1 ]; then
        rm -rf "$BACKUP_DIR" 2>/dev/null
    else
        ABORT_NO_RELAUNCH=1
    fi
}

cleanup_and_exit() {
    code="$1"
    if [ "$SWAP_STARTED" -eq 1 ] && [ "$COMMITTED" -eq 0 ]; then
        rollback
    fi
    if [ "$COMMITTED" -eq 1 ]; then
        rm -rf "$BACKUP_DIR" 2>/dev/null
    fi
    rm -rf "$WORK_DIR" 2>/dev/null
    rm -f "$AUN_UPD_PKG" 2>/dev/null
    rm -f "$AUN_UPD_SCRIPT" 2>/dev/null
    if [ -n "${AUN_UPD_READY:-}" ]; then
        rm -f "$AUN_UPD_READY" 2>/dev/null
    fi
    if [ "$LOCK_FD_OPEN" -eq 1 ]; then
        exec 9>&- 2>/dev/null
    fi
    if [ "$AUN_UPD_RESTART" = "1" ] && [ "$ABORT_NO_RELAUNCH" -eq 0 ]; then
        exe_path="$AUN_UPD_TARGET_DIR/$AUN_UPD_EXE_NAME"
        if [ -f "$exe_path" ] && [ ! -L "$exe_path" ] && [ -x "$exe_path" ]; then
            target_cd="$AUN_UPD_TARGET_DIR"
            unset AUN_UPD_PID AUN_UPD_LOCK AUN_UPD_READY AUN_UPD_LOCK_HELD AUN_UPD_PKG AUN_UPD_SIZE AUN_UPD_SHA256 \
                  AUN_UPD_TARGET_DIR AUN_UPD_EXE_NAME AUN_UPD_STAGING_DIR \
                  AUN_UPD_SCRIPT AUN_UPD_RESTART AUN_UPD_RUN_ID
            (cd "$target_cd" && "$exe_path" >/dev/null 2>&1 &)
        fi
    fi
    exit "$code"
}

# 0. Verify targetDir itself is a real directory and not a symlink
if [ -L "$AUN_UPD_TARGET_DIR" ] || [ ! -d "$AUN_UPD_TARGET_DIR" ]; then
    ABORT_NO_RELAUNCH=1
    cleanup_and_exit 1
fi

# 1. Wait up to 60s for parent PID to exit
wait_i=0
while [ "$AUN_UPD_PID" -gt 0 ] && kill -0 "$AUN_UPD_PID" 2>/dev/null; do
    if [ "$wait_i" -ge 240 ]; then
        ABORT_NO_RELAUNCH=1
        cleanup_and_exit 1
    fi
    sleep 0.25 2>/dev/null || sleep 1
    wait_i=$((wait_i + 1))
done

# 2. Refuse and abort cleanly if another copy is still running from targetDir (Linux /proc)
if [ -d /proc ]; then
    target_real=$(cd "$AUN_UPD_TARGET_DIR" && pwd -P) || cleanup_and_exit 1
    exe_real="$target_real/$AUN_UPD_EXE_NAME"
    for p_exe in /proc/[0-9]*/exe; do
        [ -L "$p_exe" ] || continue
        p_target=$(readlink "$p_exe" 2>/dev/null || true)
        if [ "$p_target" = "$exe_real" ]; then
            ABORT_NO_RELAUNCH=1
            cleanup_and_exit 0
        fi
    done
fi

# 3. Re-verify staged .tar.gz is a regular non-symlink file with exact size and SHA-256
if [ ! -f "$AUN_UPD_PKG" ] || [ -L "$AUN_UPD_PKG" ]; then
    cleanup_and_exit 1
fi
actual_size=$(wc -c < "$AUN_UPD_PKG" | tr -d '[:space:]')
if [ "$actual_size" != "$AUN_UPD_SIZE" ]; then
    cleanup_and_exit 1
fi
if command -v sha256sum >/dev/null 2>&1; then
    actual_sha=$(sha256sum "$AUN_UPD_PKG" | awk '{print tolower($1)}')
elif command -v shasum >/dev/null 2>&1; then
    actual_sha=$(shasum -a 256 "$AUN_UPD_PKG" | awk '{print tolower($1)}')
else
    cleanup_and_exit 1
fi
if [ "$actual_sha" != "$AUN_UPD_SHA256" ]; then
    cleanup_and_exit 1
fi

# 4. Bounded streaming extraction into fresh WORK_DIR/payload inside stagingDir
rm -rf "$WORK_DIR" || cleanup_and_exit 1
mkdir -p "$PAYLOAD_DIR" || cleanup_and_exit 1
: > "$SYMLINK_TARGETS_LIST" || cleanup_and_exit 1

if command -v python3 >/dev/null 2>&1; then
    python3 -c '
import os, stat, sys, tarfile

pkg = sys.argv[1]
payload = os.path.realpath(sys.argv[2])
exe_name = sys.argv[3]
max_entries = int(sys.argv[4])
max_bytes = int(sys.argv[5])
symlink_targets_out = sys.argv[6]

def norm_rel(raw, allow_trailing):
    if not raw or "\0" in raw or "\r" in raw or "\n" in raw or "\\" in raw:
        return None
    if raw.startswith("/"):
        return None
    u = raw.rstrip("/") if allow_trailing else raw
    while u.startswith("./"):
        u = u[2:]
    if u in ("", "."):
        return ""
    if u.startswith("/"):
        return None
    parts = u.split("/")
    for seg in parts:
        if seg in ("", ".", "..") or ":" in seg:
            return None
    return "/".join(parts)

seen_lower = set()
non_dirs = set()
regular_sizes = {}
symlinks = []
hardlinks = []
all_paths = []
entry_count = 0
total_bytes = 0

with tarfile.open(pkg, "r:gz") as tf:
    for m in tf:
        entry_count += 1
        if entry_count > max_entries:
            sys.exit(1)
        is_dir = m.isdir()
        if not (m.isreg() or is_dir or m.issym() or m.islnk()):
            sys.exit(1)
        if is_dir and m.name in (".", "./"):
            continue
        rel = norm_rel(m.name, is_dir)
        if rel is None:
            sys.exit(1)
        if rel == "":
            if is_dir:
                continue
            sys.exit(1)
        low = rel.lower()
        if low in seen_lower:
            sys.exit(1)
        seen_lower.add(low)
        all_paths.append(rel)
        parts = rel.split("/")
        for i in range(1, len(parts)):
            if "/".join(parts[:i]) in non_dirs:
                sys.exit(1)
        dst = os.path.join(payload, rel)
        if is_dir:
            # Do not materialize explicit empty directories: NEW_LIST installs only files and links,
            # so omitting empty directories ensures symlink resolution checks the exact committed tree.
            continue
        non_dirs.add(rel)
        if m.issym():
            if not m.linkname or m.linkname.startswith("/") or "\0" in m.linkname or "\r" in m.linkname or "\n" in m.linkname or "\\" in m.linkname:
                sys.exit(1)
            symlinks.append((rel, m.linkname))
            continue
        if m.islnk():
            if not m.linkname or m.linkname.startswith("/") or "\0" in m.linkname or "\r" in m.linkname or "\n" in m.linkname or "\\" in m.linkname:
                sys.exit(1)
            hardlinks.append((rel, m.linkname))
            continue
        if m.size < 0 or total_bytes + m.size > max_bytes:
            sys.exit(1)
        parent = os.path.dirname(dst)
        if parent:
            os.makedirs(parent, exist_ok=True)
        src = tf.extractfile(m)
        if src is None:
            sys.exit(1)
        written = 0
        with src, open(dst, "wb") as out:
            while True:
                chunk = src.read(65536)
                if not chunk:
                    break
                written += len(chunk)
                total_bytes += len(chunk)
                if total_bytes > max_bytes:
                    sys.exit(1)
                out.write(chunk)
        os.chmod(dst, (m.mode & 0o777) or 0o644)
        regular_sizes[rel] = written

for p in all_paths:
    parts = p.split("/")
    for i in range(1, len(parts)):
        if "/".join(parts[:i]) in non_dirs:
            sys.exit(1)

for rel, target_raw in hardlinks:
    trel = norm_rel(target_raw, False)
    if not trel or trel not in regular_sizes:
        sys.exit(1)
    total_bytes += regular_sizes[trel]
    if total_bytes > max_bytes:
        sys.exit(1)
    dst = os.path.join(payload, rel)
    parent = os.path.dirname(dst)
    if parent:
        os.makedirs(parent, exist_ok=True)
    os.link(os.path.join(payload, trel), dst)

for rel, linkname in symlinks:
    dst = os.path.join(payload, rel)
    parent = os.path.dirname(dst)
    if parent:
        os.makedirs(parent, exist_ok=True)
    os.symlink(linkname, dst)

resolved_targets = []
for rel, _ in symlinks:
    dst = os.path.join(payload, rel)
    try:
        st = os.stat(dst)
    except OSError:
        sys.exit(1)
    if not stat.S_ISREG(st.st_mode):
        sys.exit(1)
    resolved = os.path.realpath(dst)
    if resolved == payload or not resolved.startswith(payload + os.sep):
        sys.exit(1)
    resolved_targets.append(os.path.relpath(resolved, payload).replace(os.sep, "/"))

if exe_name not in regular_sizes:
    sys.exit(1)

with open(symlink_targets_out, "w", encoding="utf-8") as f:
    for r in sorted(set(resolved_targets)):
        f.write(r + "\n")
' "$AUN_UPD_PKG" "$PAYLOAD_DIR" "$AUN_UPD_EXE_NAME" "$MAX_ENTRIES" "$MAX_TOTAL_BYTES" "$SYMLINK_TARGETS_LIST" || cleanup_and_exit 1
else
    # Shell-only fallback: pre-check member count, collisions, safe names, and declared byte budget before tar -xzf
    (tar --numeric-owner -tvzf "$AUN_UPD_PKG" 2>/dev/null || tar -tvzf "$AUN_UPD_PKG") > "$WORK_DIR/verbose.txt" || cleanup_and_exit 1
    tar -tzf "$AUN_UPD_PKG" > "$WORK_DIR/members.txt" || cleanup_and_exit 1
    member_count=$(wc -l < "$WORK_DIR/members.txt" | tr -d '[:space:]')
    if [ "$member_count" -gt "$MAX_ENTRIES" ]; then
        cleanup_and_exit 1
    fi
    declared_bytes=$(awk '{ t = substr($1, 1, 1); if (t == "-") { if ($2 ~ /\// && $3 ~ /^[0-9]+$/) sz = $3; else if ($5 ~ /^[0-9]+$/) sz = $5; else exit 2; sum += sz } } END { printf "%.0f", sum + 0 }' "$WORK_DIR/verbose.txt") || cleanup_and_exit 1
    if [ "$declared_bytes" -gt "$MAX_TOTAL_BYTES" ]; then
        cleanup_and_exit 1
    fi
    : > "$WORK_DIR/norm-lower.txt" || cleanup_and_exit 1
    bad_member=0
    while IFS= read -r member; do
        case "$member" in
            /*|..|../*|*/..|*/../*|*\\*|*:*)
                bad_member=1
                break
                ;;
        esac
        norm=$(printf '%s' "$member" | sed -e 's|^\./||' -e 's|/$||')
        if [ -z "$norm" ] || [ "$norm" = "." ]; then continue; fi
        printf '%s\n' "$norm" | tr 'A-Z' 'a-z' >> "$WORK_DIR/norm-lower.txt"
    done < "$WORK_DIR/members.txt"
    if [ "$bad_member" -ne 0 ]; then
        cleanup_and_exit 1
    fi
    raw_lines=$(wc -l < "$WORK_DIR/norm-lower.txt" | tr -d '[:space:]')
    uniq_lines=$(LC_ALL=C sort -u "$WORK_DIR/norm-lower.txt" | wc -l | tr -d '[:space:]')
    if [ "$raw_lines" != "$uniq_lines" ]; then
        cleanup_and_exit 1
    fi

    tar -xzf "$AUN_UPD_PKG" -C "$PAYLOAD_DIR" || cleanup_and_exit 1
    total_kb=$(du -sk "$PAYLOAD_DIR" | awk '{print $1}') || cleanup_and_exit 1
    if [ "$total_kb" -gt "$MAX_TOTAL_KB" ]; then
        cleanup_and_exit 1
    fi

    # Prune empty directories (ensuring extracted dirs are owner-writable first) and abort if pruning fails
    find "$PAYLOAD_DIR" -type d -exec chmod u+rwx {} + || cleanup_and_exit 1
    find "$PAYLOAD_DIR" -mindepth 1 -depth -type d -empty -delete || cleanup_and_exit 1
    payload_real=$(cd "$PAYLOAD_DIR" && pwd -P) || cleanup_and_exit 1
    find "$PAYLOAD_DIR" -type l > "$WORK_DIR/symlinks.txt" || cleanup_and_exit 1
    while IFS= read -r sl; do
        [ -n "$sl" ] || continue
        sl_target=$(readlink "$sl" 2>/dev/null) || cleanup_and_exit 1
        case "$sl_target" in
            /*|*/) cleanup_and_exit 1 ;;
        esac
        # Kernel stat(2) check on the link itself rejects dangling links, missing/.. hops, and directory targets
        if [ ! -f "$sl" ]; then
            cleanup_and_exit 1
        fi
        sl_parent=$(cd "$(dirname "$sl")" && cd "$(dirname "$sl_target")" 2>/dev/null && pwd -P) || cleanup_and_exit 1
        sl_resolved="$sl_parent/$(basename "$sl_target")"
        case "$sl_resolved" in
            "$payload_real"/*) ;;
            *) cleanup_and_exit 1 ;;
        esac
        if [ ! -f "$sl_resolved" ]; then
            cleanup_and_exit 1
        fi
        printf '%s\n' "${sl_resolved#"$payload_real/"}" >> "$SYMLINK_TARGETS_LIST"
    done < "$WORK_DIR/symlinks.txt"
fi

if [ ! -f "$PAYLOAD_DIR/$AUN_UPD_EXE_NAME" ] || [ -L "$PAYLOAD_DIR/$AUN_UPD_EXE_NAME" ]; then
    cleanup_and_exit 1
fi

: > "$NEW_LIST" || cleanup_and_exit 1
: > "$PRIOR_LIST" || cleanup_and_exit 1
: > "$BACKED_LIST" || cleanup_and_exit 1
: > "$ADDED_LIST" || cleanup_and_exit 1

(cd "$PAYLOAD_DIR" && find . \( -type f -o -type l \) | sed 's|^\./||' | LC_ALL=C sort) > "$NEW_LIST" || cleanup_and_exit 1

# Verify every symlink's resolved target path is also safe inside live targetDir
while IFS= read -r ref_rel; do
    [ -n "$ref_rel" ] || continue
    assert_safe_target_path "$ref_rel" 1 || cleanup_and_exit 1
done < "$SYMLINK_TARGETS_LIST"

# 5. Read prior manifest (rejecting symlink or directory, ignoring any traversal/rooted entries)
if [ -L "$MANIFEST_PATH" ] || [ -d "$MANIFEST_PATH" ]; then
    cleanup_and_exit 1
fi
if [ -f "$MANIFEST_PATH" ]; then
    while IFS= read -r line || [ -n "$line" ]; do
        line=$(printf '%s' "$line" | tr -d '\r')
        [ -n "$line" ] || continue
        case "$line" in
            /*|..|../*|*/..|*/../*|*:*|*\\*) continue ;;
        esac
        printf '%s\n' "$line" >> "$PRIOR_LIST"
    done < "$MANIFEST_PATH"
fi

# 6. Transactional swap inside targetDir (enforces symlink containment and preserves unrelated user files)
LC_ALL=C sort -u "$NEW_LIST" "$PRIOR_LIST" > "$TO_BACKUP_LIST" || cleanup_and_exit 1
mkdir -p "$BACKUP_DIR" || cleanup_and_exit 1
SWAP_STARTED=1

while IFS= read -r rel; do
    [ -n "$rel" ] || continue
    allow_link=0
    if [ -L "$PAYLOAD_DIR/$rel" ] || ! grep -Fxq -- "$rel" "$NEW_LIST"; then allow_link=1; fi
    assert_safe_target_path "$rel" "$allow_link" || cleanup_and_exit 1
    target_file="$AUN_UPD_TARGET_DIR/$rel"
    if [ -f "$target_file" ] || [ -L "$target_file" ]; then
        bak_file="$BACKUP_DIR/$rel"
        mkdir -p "$(dirname "$bak_file")" || cleanup_and_exit 1
        cp -P -p "$target_file" "$bak_file" || cleanup_and_exit 1
        printf '%s\n' "$rel" >> "$BACKED_LIST" || cleanup_and_exit 1
    fi
done < "$TO_BACKUP_LIST"

while IFS= read -r rel; do
    [ -n "$rel" ] || continue
    allow_link=0
    if [ -L "$PAYLOAD_DIR/$rel" ]; then allow_link=1; fi
    assert_safe_target_path "$rel" "$allow_link" || cleanup_and_exit 1
    dst="$AUN_UPD_TARGET_DIR/$rel"
    if [ -d "$dst" ] && [ ! -L "$dst" ]; then
        cleanup_and_exit 1
    fi
    mkdir -p "$(dirname "$dst")" || cleanup_and_exit 1
    if grep -Fxq -- "$rel" "$BACKED_LIST"; then
        rm -f "$dst" || cleanup_and_exit 1
    else
        # Record newly added path BEFORE copy so a partial/interrupted copy is removed during rollback
        printf '%s\n' "$rel" >> "$ADDED_LIST" || cleanup_and_exit 1
    fi
    cp -P -p "$PAYLOAD_DIR/$rel" "$dst" || cleanup_and_exit 1
done < "$NEW_LIST"

while IFS= read -r rel; do
    [ -n "$rel" ] || continue
    if ! grep -Fxq -- "$rel" "$NEW_LIST"; then
        assert_safe_target_path "$rel" 1 || cleanup_and_exit 1
        stale="$AUN_UPD_TARGET_DIR/$rel"
        if [ -f "$stale" ] || [ -L "$stale" ]; then
            rm -f "$stale" || cleanup_and_exit 1
            prune_empty_parents "$(dirname "$stale")"
        fi
    fi
done < "$PRIOR_LIST"

if [ -L "$MANIFEST_PATH" ] || [ -d "$MANIFEST_PATH" ] || [ -e "$MANIFEST_TMP" ] || [ -L "$MANIFEST_TMP" ]; then
    cleanup_and_exit 1
fi
# Exclusively create MANIFEST_TMP first and mark ownership immediately so a short write still cleans up on rollback
(set -C; : > "$MANIFEST_TMP") || cleanup_and_exit 1
MANIFEST_TMP_CREATED=1
cat "$NEW_LIST" > "$MANIFEST_TMP" || cleanup_and_exit 1
mv -f "$MANIFEST_TMP" "$MANIFEST_PATH" || cleanup_and_exit 1
MANIFEST_TMP_CREATED=0
COMMITTED=1

cleanup_and_exit 0
""";
}
