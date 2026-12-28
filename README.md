<img src="Assets/Capture-512.png" width="128" alt="Capture icon">

# Capture

**English** · [Türkçe](README.tr.md)

Capture is a lightweight screen recorder and screenshot tool for Windows by **Creaps**. It waits in the system tray, records
the screen, a window, an area or just audio with one shortcut, and opens a small editor where you trim the clip and save it.
Recording runs on the graphics card when one is available, so even 1440p at 60 fps stays smooth.

![Main window](docs/main-en.png)

## Features

- **Sources:** all screens, one screen, a single window, a selected area, or audio only.
- **Audio:** microphone and system audio (WASAPI), recorded together and aligned to the video.
- **Hardware encoding:** NVIDIA NVENC, AMD AMF or Intel Quick Sync is detected automatically; x264 on the processor otherwise.
  Screen capture uses Desktop Duplication (`ddagrab`), so frames stay on the GPU.
- **Trim and save:** after you stop, a review window lets you play, trim the start and end, and save as MP4, MKV, WebM, MOV,
  GIF, a PNG frame, MP3, M4A, WAV, FLAC, OGG or Opus. "Fast" mode cuts without re-encoding in seconds.
- **Open in Cutline:** sends the recording straight to the Cutline video editor (if Cutline is installed).
- **Screenshots:** freezes the screen, lets you select an area (rotatable), a freeform shape (transparent outside) or a
  full screen, and draw on it: arrow, line, rectangle, ellipse,
  pen, highlighter, text, numbered steps and pixelate. Drag a drawing to move it, with any tool (hold `Ctrl`, `⌘` on a Mac, to
  switch between moving and drawing). Copy to the clipboard or save as PNG/JPEG.
- **Fresh start every time:** screenshot mode, tool (rectangle), color and the recording source and area go back to the standard
  choices; the thickness stays as you set it. *Remember my last choices* in Settings keeps them instead.
- **HDR displays:** with Windows HDR on, recordings and screenshots look the way the screen does: the HDR desktop is
  captured in floating point and converted on the graphics card, mapping Windows' *SDR content brightness* to white and
  rolling bright highlights off softly. Optional *Record HDR (HDR10)* (Settings, shown only on an HDR display) records
  HEVC 10-bit with HDR10 (BT.2020 PQ) instead.
- **Stays out of the picture:** the recording indicator, countdown and area frame are excluded from the recording.
- **Its own notifications:** after a screenshot or a saved recording, a small polaroid-style card shows a thumbnail of the
  shot with *Open*, *Copy*, *Show in folder* and *Open in Cutline*. It never takes focus, stays quiet while a fullscreen app or
  game runs or Focus Assist / Do Not Disturb is on, and can be turned off in Settings.
- **Global shortcuts** (changeable): `Alt+X` start/stop (with an area it first shows the area and waits for `Enter` or `Alt+X`), `Ctrl+Alt+A` audio only, `Ctrl+Alt+K` show window,
  `Alt+A` screenshot.
- **English / Turkish** interface, chosen from the Windows language on first start and changeable in Settings.

| Review and trim | Screenshot editor |
|---|---|
| ![Review window](docs/review-en.png) | ![Screenshot editor](docs/screenshot-editor-en.png) |

| Settings | Notification |
|---|---|
| ![Settings](docs/settings-en.png) | ![Notification](docs/notification-en.png) |

## System requirements

- Windows 10 or 11, 64-bit.
- **Windows 10 version 2004 (May 2020 Update) or newer** for keeping Capture's own indicator, countdown and area frame out of
  recordings and screenshots. On older versions recording works, but these small windows can appear in the video.
- .NET 10 Desktop Runtime (the installer downloads it from Microsoft if it is missing).
- A graphics card with NVENC, AMF or Quick Sync is recommended; without one, x264 on the processor is used.
- **Frame generation (DLSS Frame Generation, FSR, AFMF):** the generated in-between frames are usually made in a way
  Windows' screen capture can't see, so a game rendering 30 fps and shown at 60 records as about 30-40 different frames
  per second. Capture measures this after each recording and says so in the review window. It does not hook into games
  (that would risk anti-cheat problems).
- Memory, measured on Windows 10 (2560×1440 screen, 60 fps, NVENC, microphone + system audio):

| State | Capture | ffmpeg (recording only) |
|---|---|---|
| Waiting in the tray | 5–15 MB working set (about 60 MB private) | – |
| Recording | about 90 MB | about 270 MB* |
| Review window open after recording | about 170 MB | – |

\* Most of ffmpeg's working set is its shared libraries; the actual extra memory is lower.

## Installation

1. Download `Capture-0.0.3-Setup.exe` from the [Releases](../../releases) page and run it.
2. The installer is not signed, so Windows SmartScreen may say *"Windows protected your PC"*.
   Click **More info → Run anyway**.
3. The Creaps Installer installs Capture for your user only (no administrator rights) into
   `%LOCALAPPDATA%\Programs\Creaps\Capture`, adds a Start menu shortcut (and a desktop shortcut if you leave it ticked) and installs
   the .NET 10 Desktop Runtime from Microsoft if it is missing. ffmpeg is included.

**Updates:** Capture checks GitHub for a new version once a day (Settings → Updates, can be turned off) and shows a small
notification with what's new; *Update* downloads, verifies and installs it, then starts Capture again. Only the version
request is sent, nothing else.

Uninstall from *Settings → Apps*. Your recordings are never deleted; settings are deleted only if you tick
*Also delete my settings and data*.

## Capture on a Mac

- Download `Capture-<version>-Mac-arm64.dmg` (Apple Silicon: M1 and later) or `Capture-<version>-Mac-x64.dmg` (Intel) from the release page,
  open it and drag Capture to Applications. Needs macOS 14 or later. ffmpeg is included.
- Capture has no paid Apple certificate yet, so macOS stops it the first time: choose **Done**, then
  **System Settings → Privacy & Security → Open Anyway**. macOS may ask again after an update.
- macOS asks for permission to record the screen and, if you use it, the microphone. If recording doesn't start after you allow it, quit Capture once and open it again.
  After an update macOS may forget the screen permission: switch Capture off and on again under **Privacy & Security → Screen & System Audio Recording**.
- Capture lives in the menu bar. It records all displays, one display, a window, an area or sound only, with system sound and microphone,
  and takes screenshots you can draw on. Shortcuts can be changed in its settings.
- Settings and log: `~/Library/Application Support/Creaps/Capture`. The Mac version is in `Mac/` (Avalonia and a small Swift recorder); `Mac/package.sh` builds it on a Mac.

## Optional components

- **ffmpeg** is included in the installer. If it is missing (for example when building from source), Capture downloads an
  official build once from [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds) into `%LOCALAPPDATA%\Creaps\ffmpeg`
  (about 90 MB). Cutline and Alchemy use the same folder. Capture also finds ffmpeg on `PATH`.
- **Cutline** (video editor) enables the *Open in Cutline* button. Without it the button is disabled.

## Where things are stored

| What | Where |
|---|---|
| Settings and log | `%APPDATA%\Creaps\Capture` |
| Temporary recording parts (deleted after saving or closing) | `%LOCALAPPDATA%\Creaps\Capture` |
| Recordings and screenshots | `Videos\Capture Recordings` by default (changeable in Settings) |

Settings of the older recorder (`%LOCALAPPDATA%\KesitKayit`) are copied on first start; the old folder is left in place.
If you used the old recorder, its existing recordings folder in `Videos` keeps being used.

## Building from source

Requirements: .NET 10 SDK; for the installer, `creaps-pack.exe` from the Creaps Installer repo (cloned next to this one, or
set `CREAPS_PACK` to its path).

- `Build.cmd`: builds into `App\Capture.exe` (works even while Capture is running). Log: `build.log`.
- `Package.cmd`: publishes a release build and creates `Dist\Capture-0.0.3-Setup.exe` and its `.sha256`. Put ffmpeg (`ffmpeg.exe`,
  `ffprobe.exe` and their DLLs) into `deps\ffmpeg\` first; if that folder is empty it is taken from `%LOCALAPPDATA%\Creaps\ffmpeg`.

Or by hand: `dotnet build Capture.csproj -c Release`.

## Licenses

- Capture: © 2026 Onur AVCI. All rights reserved. See [LICENSE](LICENSE).
- [FFmpeg](https://ffmpeg.org) is included as separate programs (`ffmpeg.exe`, `ffprobe.exe` and DLLs) under the
  **GNU GPL v3**. Capture runs them as external processes. FFmpeg source code: <https://ffmpeg.org/download.html>.
  Both the bundled and the downloaded build are the win64 *gpl-shared* build from
  [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds).
- **Exact FFmpeg source of the bundled build:** `ffmpeg version n9.1-55-g7b14643730` = FFmpeg commit [7b14643730](https://github.com/FFmpeg/FFmpeg/tree/7b14643730) on the `release/9.1` branch; build scripts: [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds). The GPL v3 text ships next to it as `ffmpeg\LICENSE.txt`.
- [NAudio](https://github.com/naudio/NAudio): MIT License.
- [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (Direct3D 11 / DXGI / D3DCompiler bindings for the HDR capture) and
  [SharpGen.Runtime](https://github.com/SharpGenTools/SharpGenTools): MIT License.
- Mac version: the .NET runtime, [Avalonia](https://avaloniaui.net), SkiaSharp and HarfBuzzSharp: MIT License; the font [Inter](https://rsms.me/inter/): SIL Open Font License 1.1;
  FFmpeg 9.1 as separate programs under the **GNU GPL v3**, build by [Martin Riedl](https://ffmpeg.martin-riedl.de) ([build script](https://git.martin-riedl.de/ffmpeg/build-script)), source: <https://ffmpeg.org/releases/ffmpeg-9.1.tar.xz>.
