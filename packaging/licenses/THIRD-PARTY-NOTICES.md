# Al Ummah Now Tools: third-party notices

Al Ummah Now Tools is the staff app for imports into Al Ummah Now. This file and the others in this
`licenses` folder ship inside every package (Windows `.msi` and `.zip`, macOS `.app`, Linux `.deb` and
`.tar.gz`) and are attached to each GitHub release as `AlUmmahNow-Tools-<version>-licenses.zip`.

| Component | Where it is | Licence | Notice |
|---|---|---|---|
| aun-core (`AlUmmahNow.Core`) | `aun_core.dll` / `libaun_core.so` / `libaun_core.dylib` | Al Ummah Now | Its Rust crates: `aun-core-rust-crates.txt` |
| whisper.cpp and ggml (speech to text) | compiled into aun-core (crate `whisper-rs-sys`, which carries the whisper.cpp source) | MIT | `whisper.cpp-MIT.txt` |
| Whisper models (`ggml-*.bin`) | **not in the package**: downloaded once on first use from `huggingface.co/ggerganov/whisper.cpp`, checked against aun-core's SHA-256 catalog | MIT (OpenAI) | `openai-whisper-models-MIT.txt` |
| FFmpeg | **not in the package** (see below) | LGPL-2.1+ / GPL, as built by whoever built it | — |
| OpenH264 | **not in the package** (see below) | BSD-2-Clause, Cisco binary licence | — |
| .NET runtime, Uno Platform, SkiaSharp and the other NuGet packages | the app folder | MIT and others | `NUGET-PACKAGES.txt` (generated for each release) |
| Uno Platform's `Uno.UI.dll`, **changed** (see below) | the app folder | Apache-2.0 | `NUGET-PACKAGES.txt` |

## Uno Platform: a changed file

The `Uno.UI.dll` in these packages is a changed copy of Uno Platform's desktop (Skia) runtime from the
`Uno.WinUI` 6.5.237 package (Apache License 2.0). As section 4(b) of that licence asks, this notice says it was
changed. The build changes it, in `AlUmmahNow.VisualImporterUno/AlUmmahNow.VisualImporterUno/UnoSkiaTextFix.targets`
in this app's source, and makes five fixes:

- **Glyph vertical offsets.** Uno passed HarfBuzz's y-up glyph offsets straight to Skia's y-down canvas, so Arabic
  marks were drawn too far above or below their letters (`UnicodeText.Draw`).
- **Right-to-left text alignment.** Uno placed text by its alignment alone, so text that runs right to left started at
  the left edge. Left and Right are now swapped for right-to-left text, as WinUI does (`UnicodeText`'s constructor).
- **Caret of an empty box.** In an empty box whose text starts at the right, the caret was drawn at the left. It is drawn
  where the text will start (`UnicodeText.GetCaretRectForIndex`).
- **Wrapped lines.** Uno counted the space a wrapped line ends in, so the text was wider than its place and a
  right-to-left line lost the edge of its first letter. The text now keeps to its place, and such a line starts at the
  right edge (`UnicodeText`'s constructor and `LayoutLines`).
- **Scrolling of a text box.** A box scrolled to its caret over a second, and one that grew meanwhile stayed scrolled past
  its text. It now scrolls at once (`TextBox.UpdateScrolling`).

Nothing else in the file changes. The build refuses a `Uno.UI.dll` it doesn't know, and the package in the NuGet
cache is left as it is.

## FFmpeg

This release does **not** include FFmpeg. Encoding on the computer (TA-12) and reading the sound for speech to
text (TA-13) use the `ffmpeg` and `ffprobe` already installed on the computer (the FFmpeg settings page, or the
system `PATH`). Without them the app lets the server encode, and transcription is unavailable.

When the packages start carrying FFmpeg (wiki TOOLS-ADMIN TA-19), these rules apply and this file changes with it:

- an **LGPL** build only: configured without `--enable-gpl` and `--enable-nonfree`, so no libx264, libx265 or
  other GPL parts; shared libraries (or a separate `ffmpeg` executable) that the user can replace;
- its `configure` line, the exact source tarball (or a written offer for it) and the LGPL-2.1 text go into this
  folder, and this notice names FFmpeg and links <https://ffmpeg.org>;
- H.264 comes from the system's hardware encoders (VideoToolbox, Media Foundation, NVENC, QSV, AMF, VAAPI).

## OpenH264

This release does **not** include OpenH264. When it is used as the software H.264 fallback (TA-19), Cisco's
patent licence applies only to **Cisco's own binary**, so:

- the app downloads Cisco's prebuilt `libopenh264` from `ciscobinary.openh264.org` on first use, after telling
  the user, and checks it; it is never put in our packages or built by us;
- the user can turn it off, and the app works without it (the server encodes);
- the app shows "OpenH264 Video Codec provided by Cisco Systems, Inc." with the BSD-2-Clause licence text.

## Questions

Source for this app: <https://github.com/Al-Ummah-Now/AlUmmahNowTools>. Licence questions: open an issue there.
