# Releasing Al Ummah Now Tools

`.github/workflows/release.yml` builds, checks and publishes every release (wiki TOOLS-ADMIN, TA-15).

## Cut a release

1. Make sure `master`'s latest commit is green (`.NET Tests and Coverage`).
2. Check `packaging/SERVER-REQUIREMENTS.md`: every page in this release has its row, with the first videos
   release that serves it. A Tools PR that calls a new server route adds its row in the same PR.
3. Tag `master` with the US Eastern date (America/New_York, as the videos releases):
   ```sh
   git fetch origin
   tag=v$(TZ=America/New_York date +%Y.%m.%d)          # first release that day
   git tag -l "$tag*"                                   # taken? use $tag.2, $tag.3, ...
   git tag "$tag" origin/master && git push origin "$tag"
   ```
   Never move or reuse a tag. To retry a failed release, re-run that tag's workflow run.
4. Follow the `Release` run. It publishes the GitHub release at the end; share its link with staff.

## What the run does

| Job | Does |
|---|---|
| Version and tests | Refuses a tag that is not on `master` or not `vYYYY.MM.DD[.N]`; runs ToolsCore and importer tests; lists the NuGet packages' licences |
| windows | `win-x64` self-contained publish; portable `.zip`; per-machine `.msi` (WiX 5, `packaging/windows/tools.wxs`); installs the MSI, launches the installed app, uninstalls |
| macos | `osx-arm64` and `osx-x64` `.app` bundles (Uno `PackageFormat=app`) in `.dmg`s; launches the arm64 app |
| linux | `linux-x64` self-contained `.tar.gz` and `.deb` (`scripts/build-deb.sh`); installs the `.deb`, launches it under Xvfb, removes it |
| manifest | `app-release.json`: every file with its SHA-256 and the release notes; no secret. A dry run signs a copy with a throwaway key and checks that a change is refused |
| sign | Only on a tag, in the environment `update-signing`: refuses a commit that isn't on `master` or a manifest of another tag, signs `app-release.json`, verifies it under the key list the apps carry |
| release | Checks every file against the signed manifest; `SHA256SUMS.txt`, `AlUmmahNow-Tools-<version>-licenses.zip`, notes (`scripts/release-notes.py`: what's new in English and Arabic, the main downloads, one line per unsigned platform, the merged PRs folded away; install help is `docs/INSTALL.md`), then the GitHub release |

The launch check starts the installed app in demo mode (`TOOLS_DEMO=1`, no network, no sign-in) with
`TOOLS_SCREENSHOT`, which renders the window to a PNG and exits; no PNG within 120 s fails the run. The PNGs are
the `smoke-*` artifacts.

Then the run closes the app to check that closing quits it (Tools #78): `scripts/smoke-close.sh` (Windows:
`smoke-close.ps1`) starts the app in demo mode with an empty queue and `TOOLS_SMOKE_CLOSE`, so the app closes itself
after eight seconds (`close`: `Window.Close()`; `quit`: the request the close button, Cmd+Q and Dock > Quit make;
`terminate`, macOS only: the system's own terminate). The run fails unless the process ends within 8 s of the close (the app's own last-resort exit, 10 s after a clean stop, counts as a failure) and
no child process it started (the FileScan service, ffmpeg) is still alive.

Local pre-encoding uses `libx264`, then `libopenh264`, and probes no hardware encoder. Settings > Encoding >
**Use hardware encoding (experimental)** (off by default, saved as `HardwareEncoding` in `preferences.json`) puts the
platform's hardware encoders first (macOS: VideoToolbox; Linux: NVENC, Quick Sync, VA-API; Windows: NVENC, Quick Sync,
AMF, Media Foundation). Each is tried with a short test encode, its renditions are checked here with the server's rules,
and a failure moves the file to the next encoder before the server. Set `TOOLS_ENCODER` (`auto`: the setting decides;
`software`/`off`/`none`/`cpu`/`libx264`; or an explicit encoder such as `vt`, `nvenc`, `qsv`, `amf`, `vaapi`, `mf`, or
`openh264`) to override either way for debugging or support.

A pull request that changes `release.yml`, `packaging/**` or the release scripts runs the same jobs as a dry
run (version `vYYYY.MM.DD.0`, no release); so does **Run workflow** on the Actions page.

## Versions

Tag `vYYYY.MM.DD[.N]` (N is 1 when absent) becomes:

| Where | Value | Example for `v2026.11.22.2` |
|---|---|---|
| File names, About, `InformationalVersion`, `.deb` | tag without `v` | `2026.11.22.2` |
| Assembly and file version | `YYYY.M.D.N` | `2026.11.22.2` |
| MSI `ProductVersion` (major ≤ 255, only 3 fields compare) | `YY.M.(D×100+N)` | `26.11.2202` |
| Velopack package (3 fields) | `YYYY.M.(D×100+N)` | `2026.11.2202` |
| Uno `ApplicationDisplayVersion` / `ApplicationVersion` (macOS `CFBundleShortVersionString` / `CFBundleVersion`) | `YYYY.M.D` / `N` | `2026.11.22` / `2` |

## Signing

The run never fails for a missing signing value; it ships unsigned files named `*-unsigned.*`, says so in the
notes, and logs a `::notice::` naming what is missing. Set these repository (or organization) secrets:

| Platform | Secrets | Same names as |
|---|---|---|
| Windows Authenticode (exe and MSI) | `WINDOWS_CERT_PFX_BASE64`, `WINDOWS_CERT_PASSWORD` | AlUmmahNowDesktop `release.yml` |
| macOS Developer ID signing | `DEVELOPER_ID_P12` (base64 `.p12` of the *Developer ID Application* certificate), `DEVELOPER_ID_P12_PASSWORD`, `APPLE_TEAM_ID` | AlUmmahNowApple `release.yml` |
| macOS notarization | `ASC_KEY_ID`, `ASC_ISSUER_ID`, `ASC_KEY_P8` (App Store Connect API key, text of the `.p8`) | AlUmmahNowApple |

Signed macOS apps use the hardened runtime with `packaging/macos/entitlements.plist` (JIT and loading aun-core
and SkiaSharp). The `.dmg` is notarized and stapled.

## Third-party licences

`packaging/licenses/` goes into every package (a `licenses` folder next to the app; `/usr/share/doc/alummahnow-tools`
too on Linux) and into the release's licences zip:

- `THIRD-PARTY-NOTICES.md`: what is bundled and what is not (FFmpeg and OpenH264 are not bundled yet; the rules
  for when they are, TA-19), whisper.cpp, the Whisper models (downloaded on first use);
- `whisper.cpp-MIT.txt`, `openai-whisper-models-MIT.txt`;
- `aun-core-rust-crates.txt`: regenerate with `scripts/core-crate-licenses.py` whenever `scripts/fetch-core.sh`
  pins a new Core (instructions in the script);
- `NUGET-PACKAGES.txt`: generated by the run (`scripts/nuget-notices.py`), not committed.

## Updates

The app asks `GET /api/v1/app-config` for a newer release and installs only what our own key signed (wiki
AUN-APP-UPDATES). Operating-system code signing is separate and optional.

- **Windows Setup and the macOS `.dmg`** are Velopack builds (`scripts/vpk-pack.sh`) and update themselves. The MSI, the
  portable zip and the Linux packages show the notice, and **Download** opens the releases page.
- **An older Setup run by hand replaces a newer install**: Velopack's installer offers the downgrade, and `--silent` does it
  without asking. That is the user's own act on their own computer. The app itself never goes back to an older version,
  and once it runs it offers the newest one again. Take a release with a known fault off GitHub as well as yanking it.
- **`packaging/release-notes/en.txt` and `ar.txt`**: plain text, at most 1,500 characters each, shown under *What's new*.
  Change both before each release; a tag whose notes are the last release's is refused.
- **`app-release.json`** lists every file with its SHA-256 (`scripts/release-files.mjs`, `scripts/app-release.mjs`, a copy
  of AlUmmahNow `scripts/app-release/app-release.mjs`). The `sign` job signs it with `UPDATE_SIGNING_KEY` from the
  environment `update-signing`, and refuses a commit that isn't on `master`. A failed signature means no release.
- **Keys**: the root public key is in `AlUmmahNow.ToolsCore/Updates/CoreUpdateChecker.cs`; the root-signed key list is
  `AlUmmahNow.ToolsCore/Updates/keys/`, byte for byte the one on the `update-keys` release. Rotation and revocation:
  wiki §3.5.
- **Another copy running from the same install holds the update back**: Velopack's updater ends every process of the install
  folder. The app opens once per queue folder (a second start brings the open window forward), and an update installs only
  when no other copy runs from its install (`AlUmmahNow.ToolsCore/Instance/`).
- **Update test** (`.github/workflows/update-test.yml`): builds two versions with a test key, installs the first, and
  checks that it becomes the second on Windows and macOS, and that a changed package is refused. Test builds
  (`-p:UpdateTest=true`) are the only ones that take their key and server from the environment; `release.yml`
  never sets it and refuses a build that has them (`scripts/no-test-hooks.mjs`).

## Real update test

`.github/workflows/real-update.yml` installs a **published** release on throwaway Windows and macOS runners and lets it update itself
to a newer published one, with the real server answer (QA's `appUpdates` must be on), download, signature and updater. Run it after a
release, once QA offers it: `gh workflow run real-update.yml -f from=2026.11.25 -f to=2026.11.25.2`. It checks that the new version
is installed and starts, that the macOS signature still holds, and that the import queue is untouched. Production names lead nowhere on
the runner.

## Review frames

`.github/workflows/review-frames.yml` (Run workflow, or `gh workflow run review-frames.yml --ref <branch> -f states='…'`) builds the app
on a macOS runner and renders its own window to a PNG for each state, language and theme, so a UI change can be reviewed without a
local build. Each line of `states` is `name: VAR=value VAR=value`, the variables being the demo switches (`TOOLS_DEMO_PAGE=import`,
`TOOLS_DEMO_IMPORT=paused`, …). The run sets `TOOLS_DEMO`, `TOOLS_DEMO_LANG`, `TOOLS_DEMO_THEME`, `TOOLS_DEMO_UPDATE=none` (so the app never asks a server for updates) and the screenshot switches itself; a state cannot change them, except that it may give `TOOLS_DEMO_UPDATE` another value to show an update screen. The PNGs are the `review-frames` artifact.
