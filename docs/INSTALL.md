# Installing Al Ummah Now Tools

The staff app for bulk imports into Al Ummah Now: sign in with your Al Ummah Now staff account (admins only), pick the
environment, then import folders of videos with their caption, chapter, thumbnail and metadata files. Arabic and English.
Every release is on the [releases page](https://github.com/Al-Ummah-Now/AlUmmahNowTools/releases/latest).

## Which file

| System | File | Install |
|---|---|---|
| Windows 10/11, x64 | `…-x64-Setup.exe` | Run it (for you only, no administrator rights); updates itself |
| Windows, for every user of the PC | `…-x64.msi` | Run it as administrator; Start menu → Al Ummah Now Tools |
| Windows, no install | `…-x64-portable.zip` | Unzip, run `AlUmmahNow.VisualImporterUno.exe` |
| macOS 13+, Apple silicon | `…-arm64.dmg` | Open, drag to Applications |
| macOS 13+, Intel | `…-x64.dmg` | Open, drag to Applications |
| Ubuntu 22.04+ / Debian, x86-64 | `alummahnow-tools_…_amd64.deb` | `sudo apt install ./alummahnow-tools_…_amd64.deb` |
| Any Linux, x86-64 | `…-Linux-…-x64.tar.gz` | Unpack, run `AlUmmahNow.VisualImporterUno` |

File names end in `-unsigned` while the builds are not code-signed.

## Updates

On Windows install with the `Setup` file once; on macOS drag the app from the `.dmg` to Applications once. After that the
app updates itself (Settings → Updates). If you used the MSI or the portable zip on Windows, install the `Setup` file once
(you can then uninstall the old one; your settings and imports stay). The MSI, the portable zip and the Linux packages tell
you about a new version and open the releases page.

## Unsigned builds

- **Windows:** SmartScreen shows "Windows protected your PC": choose *More info*, then *Run anyway*.
- **macOS:** after copying the app to Applications, run
  `xattr -dr com.apple.quarantine "/Applications/Al Ummah Now Tools.app"` once, or macOS says it is damaged.

Check each download against `SHA256SUMS.txt`. Signed builds follow once the project's certificates are set
([RELEASE.md](RELEASE.md)).

## Encoding and speech to text

Encoding on the computer and speech to text need `ffmpeg` and `ffprobe` (Windows: `winget install Gyan.FFmpeg.Essentials`;
macOS: `brew install ffmpeg`; Linux: `sudo apt install ffmpeg`). Without them the server encodes and transcription is off.
ffmpeg 8.0 or later is best: 6.1 to 7.1 stop at a damaged picture in a VP9 file, and the app then has to decode it a second time.
The speech model downloads once, on first use. Third-party licences: `AlUmmahNow-Tools-<version>-licenses.zip`, also in each
package's `licenses` folder.

## Server releases

Each page needs a server release of its own; the list is [packaging/SERVER-REQUIREMENTS.md](../packaging/SERVER-REQUIREMENTS.md).
Production always runs the latest server release, so this only matters on an older test environment.
