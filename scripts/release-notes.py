#!/usr/bin/env python3
"""Release page text for Al Ummah Now Tools.

Usage: release-notes.py <tag> <version> <windows-signed: true|false> <mac-signed: true|false> <generated-notes.md>
<generated-notes.md> is GitHub's generated list of merged PRs since the previous tag (the release job asks the
API for it). Prints Markdown, kept short: what's new (packaging/release-notes/en.txt and ar.txt, the same text the
app shows), the downloads, a one-line note per unsigned platform, then the merged PRs folded away. The full install
guide is docs/INSTALL.md; which server release each page needs is packaging/SERVER-REQUIREMENTS.md.
"""
import pathlib
import sys

tag, version, win_signed, mac_signed, generated = sys.argv[1:6]
win_signed, mac_signed = win_signed == "true", mac_signed == "true"
root = pathlib.Path(__file__).resolve().parent.parent
notes = root / "packaging" / "release-notes"
en = (notes / "en.txt").read_text(encoding="utf-8").strip()
ar = (notes / "ar.txt").read_text(encoding="utf-8").strip()
prs = pathlib.Path(generated).read_text(encoding="utf-8").strip() if pathlib.Path(generated).exists() else ""
# GitHub's generated list starts with its own "## What's Changed" heading; the fold below names it instead
prs = prs.removeprefix("## What's Changed").strip()
w = "" if win_signed else "-unsigned"
m = "" if mac_signed else "-unsigned"

unsigned = []
if not win_signed:
    unsigned.append("Windows: if SmartScreen stops it, choose *More info*, then *Run anyway*.")
if not mac_signed:
    unsigned.append(
        "macOS: after copying the app to Applications, run "
        "`xattr -dr com.apple.quarantine \"/Applications/Al Ummah Now Tools.app\"` once."
    )
unsigned_note = ("\n" + "\n".join("- " + line for line in unsigned) + "\n") if unsigned else ""

changes = f"\n<details><summary>Merged changes</summary>\n\n{prs}\n\n</details>\n" if prs else ""

print(f"""## What's new

{en}

<div dir="rtl" lang="ar">

{ar}

</div>

## Download

| System | File | Updates |
|---|---|---|
| Windows 10/11 | `AlUmmahNow-Tools-Windows-{version}-x64-Setup{w}.exe` | Automatic (also `.msi` and portable `.zip`) |
| macOS 13+, Apple silicon | `AlUmmahNow-Tools-macOS-{version}-arm64{m}.dmg` | Automatic |
| macOS 13+, Intel | `AlUmmahNow-Tools-macOS-{version}-x64{m}.dmg` | Automatic |
| Ubuntu / Debian | `alummahnow-tools_{version}_amd64.deb` | Notifies and opens releases page (Linux `.tar.gz` updates automatically) |

Already installed? Windows `Setup` and macOS `.dmg` update themselves automatically. If you are on an older Windows
`.msi`, portable `.zip`, or Linux `.tar.gz` (`v2026.12.11` or earlier), download this release once manually — from this
release onward, Windows (`Setup`, `.msi`, portable `.zip`), macOS (`.dmg`), and Linux (`.tar.gz`) all update
themselves automatically in-app. Linux `.deb` installs notify you and open this page. MSI, portable zip, Linux tarball,
checksums and licences are in the files below. Install help: [docs/INSTALL.md](https://github.com/Al-Ummah-Now/AlUmmahNowTools/blob/{tag}/docs/INSTALL.md).
{unsigned_note}{changes}""")
