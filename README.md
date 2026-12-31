# AlUmmahNowTools

A comprehensive .NET 8/9 solution for video content management, processing, and cloud storage operations with cross-platform GUI (Uno Platform), CLI interfaces, and SignalR-based real-time communication.

## ?? Quick Start

### Prerequisites
- .NET 8.0 SDK (for core libraries and services)
- .NET 9.0 SDK (for Uno Platform GUI)
- Visual Studio 2022, VS Code, or Rider

### Build & Run
```bash
# Fetch the pinned AlUmmahNow.Core package once (sign-in and token storage)
scripts/fetch-core.sh

# Build entire solution (Note: Uno Platform project requires NET 9 SDK)
dotnet build

# Run FileScanService (for the CLI import tool only)
cd AlUmmahNow.FileScanService
dotnet run

# In another terminal, run CLI import tool
cd AlUmmahNow.DataImporter
dotnet run -- --help

# Run cross-platform GUI application (Windows, Linux, macOS)
cd AlUmmahNow.VisualImporterUno/AlUmmahNow.VisualImporterUno
dotnet run
```

## ?? Key Projects

- **AlUmmahNow.Data** - Shared data models and storage services
- **AlUmmahNow.Importer** - Core import business logic
- **AlUmmahNow.DataImporter** - Command-line SignalR client for file scanning
- **AlUmmahNow.ToolsCore** - Staff sign-in for Al Ummah Now Tools: browser sign-in through Al Ummah Now Auth (PKCE, loopback redirect), the staff check against the admin API, per-environment token storage (Windows DPAPI, macOS Keychain, Linux libsecret) and saved preferences
- **AlUmmahNow.VisualImporterUno** - Cross-platform visual import interface (Uno Platform - Windows, Linux, macOS, Web, Mobile)
- **AlUmmahNow.FileScanService** - Background file scanning service with SignalR Hub, used by the CLI only
- **AlUmmahNow.Tests** - Comprehensive test suite (258 tests)

## Al Ummah Now Tools sign-in

The desktop app opens on a sign-in screen. Staff sign in with their browser (the password never enters the app), then the app checks `GET /api/admin/import/me` on the admin API: only accounts with import access reach the workspace. Production is the default environment; Stage and QA are picked on the sign-in screen or from the account menu, and each keeps its own sign-in. The header carries the language switch (English and Arabic, right to left), light and dark (the first run follows the device), the account menu and the environment badge.

Arabic text uses the bundled IBM Plex Sans Arabic (SIL Open Font License, `Assets/Fonts`), because Uno's Skia text needs one font that carries both Arabic letters and Latin punctuation to order a line correctly.

## Brands

One app serves every brand of the platform. `brands/brands.json` is a checked copy of AlUmmahNow's `packages/tenancy/brands.json` (never edit it: `node scripts/brands.mjs sync <commit>`), and `brands/<id>/tools.json` has this app's sign-in client per environment; a brand without one is not offered. Each brand has its own sign-in (aun-core's `AuthManager.ForTenant`, which refuses another brand's token or saved session), queue, work files, settings and folder scanner records, under `aun-tenants/<id>/`; Al Ummah Now's stay where they always were. Choosing a brand stays hidden (`ToolsBrands.ChooserApproved`) until its design is approved.

## Titles and descriptions on import

A video's title and description come from the folder's CSV, then `lesson.info.json` (yt-dlp), then `lesson.json`; a later file wins for what it gives. One given without its language (yt-dlp's, a plain `title` or `description` key or column) goes into the Arabic or the English field by its letters: more Arabic letters than others is Arabic. The metadata's `language` decides only a tie or a text without letters, and links are not counted. Urdu, Persian, French and every other language go into the English field, as before. `titleEn`, `titleAr`, `title_en`, `title_ar` and `title: { en, ar }` always stay as written. When two files give different languages both are kept, and the stronger file's is the one shown first. `lesson.description` (plain UTF-8, at most 5,000 characters) is read only when no other file has a description.

## Caption languages on import

The folder scan takes each caption file's language from its name first (`lesson.ar.srt`, `lesson.en.vtt`), then from the video's metadata (`lesson.json`, `lesson.info.json` or the folder's CSV). For a file with neither (`lesson.srt`), it reads the start of the file (at most 64 KB, UTF-8 with or without a byte order mark, or UTF-16), leaves out the timings, cue numbers, tags and the WebVTT header, and looks at the letters (`AlUmmahNow.ToolsCore/Import/CaptionLanguageDetector.cs`). It runs on the computer, with no AI and no network:

- **Arabic** when at least 80 % of the letters are Arabic script and the text has no Urdu or Persian letters (پ چ ژ گ ٹ ڈ ڑ ں ہ ۂ ے, or ی and ک written instead of ي and ك), which share the script;
- **English** when at least 80 % are Latin and at least 20 % of the words are common English words (the, and, of, to, is, that, you, …), which French, Malay, Turkish, German or Spanish text does not reach;
- otherwise (fewer than 20 letters, mixed scripts, another language) **unknown**.

A detected language shows in the review table as "Arabic (detected)" («العربية (مكتشفة)») so it can be checked. An unknown file keeps its note in the row, and a list under it lets the admin choose Arabic or English for that file, or leave it out (the default). A file named with a language is used ahead of a detected or chosen one of the same language. `FolderScanner.Scan`'s `batchLanguage` remains a last resort for the scale benchmark and its fixtures; the app passes none.

## Speech to text on import (TA-13)

When a batch is added with "Transcribe the videos that have no captions", each video without caption files of its own is transcribed on the admin's computer after its upload, with whisper.cpp inside aun-core (Metal on macOS, Vulkan on Windows and Linux, the CPU otherwise). The model (default `large-v3-turbo`; smaller ones can be chosen) downloads once into the app's data folder and its checksum is checked. Quran recitation is matched against the server's Quran index (`GET /api/admin/import/quran-index`) and sent only as verse references, never as text. The transcript goes to `POST /api/admin/import/items/:id/transcript` as a new version of the language's captions (it never stops because captions exist, and the log names the version it made), and, when the batch was added with "Ask the server to translate the captions", the app asks the server to translate it into the site's other language once that version has its text (`POST /items/:id/translations`). A video with its own caption files skips transcription; those files are published as they are, and the server translates from the published track (TA-20). Each translation is a new version that a person publishes. Every transcript and translation request carries its own `requestId`, saved with the queue, so sending it again after a lost answer or a restart makes no second version. A transcription that fails here goes to the Errors page; the video is imported without a transcript.

## Social sources (super admins)

The **Social sources** page (wiki TOOLS-ADMIN TA-13) is shown only to accounts holding `import_sources:manage` (super admins). It lists a channel's social import sources, or every channel's: an RSS, Atom or podcast feed, Bluesky, Mastodon, a Telegram channel or a YouTube channel, each imported as the channel's community posts. A source is added from an account the owner connected in Studio, or with the owner's written permission recorded on the source (Telegram only from a connection). From the list a super admin runs **Sync now**, changes the schedule (only when asked, hourly, daily, weekly), turns a source off or on, removes it, reads its latest items and why one was left out, and opens its **Sync job**: state, attempts, next try, reason, log, **Try again** and Copy log.

The app only asks: admin-api `/api/admin/import/sources` (TA-9) stores nothing itself, api-videos runs one queued, idempotent `import.source-sync` admin job per source (retry with backoff, then the DLQ and the admin **Errors** page with Retry), and jobs are read and retried through `/api/content/jobs`. Screenshots: `TOOLS_DEMO=1 TOOLS_DEMO_ROLE=super_admin TOOLS_DEMO_PAGE=SocialSources`, with `TOOLS_DEMO_SOCIAL=job|items|add|remove|all|empty`.

## The guide

Pages keep what was chosen on them while other pages are open, until sign-out: `Shell/KeptPages.cs`. A new page with choices of its own is registered with `Keep` in `Shell/PageModels.cs` and follows `Shell/PageVisit.cs`. To see leaving and coming back: `TOOLS_DEMO=1 TOOLS_DEMO_PAGE=Import TOOLS_DEMO_AWAY=Dashboard`, with `TOOLS_DEMO_AWAY_LOG=<file>` and `TOOLS_DEMO_AWAY_SCROLL=<px>`.

The **Guide** page explains every page, setting, state and message of the app in English and Arabic, offline. Its text is `Guide/guide.json`; a new control, state or message without an entry there fails `GuideCompleteTests`. How to write one: [docs/GUIDE.md](docs/GUIDE.md). Screenshots: `TOOLS_DEMO=1 TOOLS_DEMO_PAGE=Guide`, with `TOOLS_DEMO_PART=<topic>` or `TOOLS_DEMO_PART=<topic>:<entry>`, or `TOOLS_DEMO_GUIDE_SEARCH=<words_with_underscores>`; over the sign-in screen: `TOOLS_DEMO_STATE=signedout TOOLS_DEMO_DIALOG=guide`.

## Desktop widgets (Windows)

The **Desktop widgets** page puts live widgets on the Windows desktop. There are twelve, each small, medium or large; the large size has the second layer (comparisons, averages, the busiest day, lists):

- **Look after the site**: needs attention (a press on a line opens its admin page), site health, live now, jobs (the server's, with this computer's own imports).
- **Who comes and what they watch**: users, site visits, playback, most viewed videos, content, newsletter.
- **What it costs**: costs (the Costs page's Estimate, Measured and Final labels) and Cloudflare usage against what the plan includes.

**Presets** decide what is on the desktop, with an arrangement for the screen that is there. They are on the page, each with a picture, and in the tray icon's menu:

| Preset | Widgets |
| --- | --- |
| All | all twelve |
| Critical | needs attention, site health, costs, jobs, live now |
| Users | users, newsletter, site visits |
| Costs | costs, Cloudflare usage |
| Analytics | site visits, playback, content, top videos |
| Minimal | needs attention and site health, both small |

Moving, resizing, adding or removing a widget makes the arrangement **My layout**. It is kept while a preset is on, and is one press away. Where the screen is too small for a preset, its widgets get smaller first, and then the least important are left out until there is room; the page says how many fit. A change of monitor or scaling keeps the preset and lays it out again. The first start with an admin signed in puts Critical on the desktop, once: it says what needs somebody. A preset never changes how often the widgets update, and only those on the desktop are asked for.

Users, visits, playback, top videos, content and newsletter show 7, 30 or 90 days. Resting the pointer on a bar, a point or a line shows its exact figures. They stand on the wallpaper behind the other windows, stay on after **Show desktop** (Win+D), and are not on the taskbar or in Alt+Tab. Drag one to move it: it snaps to the screen's edges and to the others (hold Ctrl to place it freely). Size, place, period and monitor are kept in `widgets.json` beside the preferences. With more than one monitor, the page has them in a picture as they stand, numbered from left to right (Windows tells no program the numbers in its own Settings), and **Show numbers on screens** shows them on each. **Main screen**, the default, follows whichever is main; another one chosen moves all widgets there and takes the new ones. The tray icon does the same, and a widget's own menu moves that one alone. Hand-made layouts keep their arrangement where it fits. No widget is put over another: one there is no room for goes to another screen, or waits until there is room. While a chosen monitor is not connected its widgets are on the main one, and go back to their own places with it. A monitor is known by its device path, so it is the same one after a dock, another port order or sleep. The page and the tray icon have the background's opacity, lock, click-through while locked, keep on top, and **Start with Windows** (off by default). While a widget is on, closing the main window leaves the widgets running; the tray icon (Windows may keep it under the small arrow by the clock) opens, hides, refreshes and quits.

All of them share one request, admin-api `GET /api/widgets/summary` (AlUmmahNow #2724, and #2726 for the nine newer widgets), which names only the widgets that are on. **Settings → Update widgets** says how often: near real time (about once a minute), every 5, 15 (the default), 30 or 60 minutes, or only on Refresh. A part the server itself reads less often is not asked for sooner, and each widget shows when its figures are from. Nothing is asked for while the computer is locked or asleep, the screen is off, or other windows cover them all. Each part follows the account's own permissions. Figures are kept in memory only, are dropped at sign-out, and are never logged.

- `AlUmmahNow.ToolsCore/Widgets`: the answer, the schedule, the choices and the places. No windows, tested on every system.
- `Widgets/WidgetFaces*.cs` word the figures, `Widgets/FaceLayout.cs` says where each part stands (for the drawing and the pointer), `Widgets/WidgetPainter.cs` draws them (the desktop, the page's previews and the review pictures are the same drawing), `Widgets/DesktopWidgets.cs` holds the Windows windows and the tray icon. `Widgets/Monitors.cs` reads the monitors, `Widgets/ScreenNumbers.cs` shows their numbers.
- The page is hidden on macOS and Linux, except in the demo mode.

Screenshots: `TOOLS_DEMO=1 TOOLS_DEMO_PAGE=widgets TOOLS_DEMO_WIDGETS_ON=all|critical|users|costs|analytics|minimal|small|medium|large|medium:users,costs`, with `TOOLS_DEMO_WIDGETS=ok|over|quiet|empty|forbidden|failed|missing|offline|loading`; other monitors than there are: `TOOLS_DEMO_SCREENS=two|three|<file>` (see `Widgets/Monitors.cs`), with `TOOLS_DEMO_WIDGETS_SCREEN=demo-left|demo-tall` chosen; the choice in Settings: `TOOLS_DEMO_PAGE=settings TOOLS_DEMO_SETTINGS=widgets|widgets-open`. `TOOLS_DEMO=1 TOOLS_WIDGET_FRAMES=<folder>` writes every widget, size and state as pictures and ends. On a real Windows desktop at 2560 × 1440, with checks of how they behave there: `gh workflow run review-frames.yml --ref <branch> -f windows_widgets=true`.

## ??? Architecture

- **Cross-Platform GUI** - Uno Platform for Windows, Linux, macOS, Web, iOS, Android
- **SignalR-Based Communication** - Real-time updates and progress tracking
- **Clean Architecture** with separated concerns
- **Dependency Injection** throughout
- **Async/Await** for all I/O operations
- **SOLID Principles** implementation
- **Comprehensive Testing** - 258 tests with 97.7% pass rate

## ?? Documentation

- **[ARCHITECTURE.md](ARCHITECTURE.md)** - Detailed solution architecture
- **[.github/copilot-instructions.md](.github/copilot-instructions.md)** - Development guidelines

## ?? Configuration

Applications use **User Secrets** for sensitive configuration:

```bash
cd AlUmmahNow.DataImporter
dotnet user-secrets set "R2DB:S3Api" "your-endpoint"
dotnet user-secrets set "FileScanService:Url" "http://localhost:5000"
```

## ?? Supported Services

- **Cloudflare R2** - S3-compatible storage (active desktop imports upload through `admin-api` TUS to Cloudflare R2; legacy direct BunnyCDN/BunnyStream clients were removed under `TP-D4`)
- **DeepL** - Translation services
- **SignalR** - Real-time communication

## ?? Key Features

- **Cross-Platform Support** - Run on Windows, Linux, macOS (via Uno Platform)
- **Channel folders** - A folder linked to a channel uploads its new videos by itself while the desktop app is open (`AlUmmahNow.ToolsCore/Import/Folders`)
- **Multi-channel video organization** - Organized folder structure
- **Progress tracking** - Resume capability for interrupted operations
- **Duplicate detection** - SHA256 content hashing
- **Thumbnail management** - Automatic thumbnail extraction
- **Translation integration** - DeepL API support
- **Multiple interfaces** - CLI (cross-platform) and GUI (Uno Platform)