[English](README.md) | [Русский](README.ru.md)

# Volume Mixer for Windows 11

[![Build & Validate](https://github.com/Tryharder782/windows-volume-mixer/actions/workflows/build.yml/badge.svg)](https://github.com/Tryharder782/windows-volume-mixer/actions/workflows/build.yml)
[![Latest Release](https://img.shields.io/github/v/release/Tryharder782/windows-volume-mixer)](https://github.com/Tryharder782/windows-volume-mixer/releases/latest)
[![.NET 9](https://img.shields.io/badge/.NET-9.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![Windows 11](https://img.shields.io/badge/Windows-11-0078D6?logo=windows)](https://www.microsoft.com/windows)
[![Manifest V3](https://img.shields.io/badge/Chromium-Manifest%20V3-4285F4?logo=googlechrome&logoColor=white)](VolumeMixer.Extension/manifest.json)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)

A lightweight, minimalist Windows 11 volume mixer flyout inspired by macOS Control Center. Adjust per-application WASAPI volume, independently control individual Chromium browser tabs, scrub media from a collapsible lock-screen player drawer, and switch saved output/microphone profiles in one click — without stealing focus or raising the taskbar over borderless fullscreen games.

---

## Features

- **Windows 11 Acrylic & Mica Glassmorphism**: Uses `SetWindowCompositionAttribute` (`ACCENT_ENABLE_ACRYLICBLURBEHIND` / `ACCENT_ENABLE_BLURBEHIND`) so translucent blur stays active even when the overlay is unfocused.
- **macOS Control Center UX**: Thick pill sliders with mouse-wheel support, smooth `CubicEase` transitions for opening, panels, drawers, and toggles, occupying roughly ~10% of the screen above the system tray.
- **Game-Friendly Non-Activating Overlay**: Shown with `WS_EX_NOACTIVATE` and dismissed via a scoped `WH_MOUSE_LL` outside-click hook (only active while open) so borderless fullscreen games never lose focus or trigger the Windows taskbar.
- **Per-App WASAPI Mixer**: Groups audio sessions by process, caches executable icons and friendly `FileDescription` names, and persists per-app volume/mute state across sessions (`%LocalAppData%\VolumeMixer\volumes.json`).
- **Per-Tab Chromium Audio Control**: Pairs with a Manifest V3 extension (Chrome, Edge, Brave, Opera, Vivaldi, Yandex) over a zero-admin loopback RFC 6455 WebSocket server (`127.0.0.1:49152`):
  - Uses Web Audio API `GainNode` (immune to YouTube Stable Volume resets) with automatic fallback to `HTMLMediaElement.volume` for cross-origin media without CORS.
  - Displays each tab's own favicon (supporting HTTP/HTTPS and base64 data URIs) and transcodes `.webp` / `.avif` thumbnails in-browser for WPF.
  - Keeps MV3 service workers alive via a 20s ping/pong heartbeat and starts every newly opened tab at `100%` volume.
- **Collapsible Lock-Screen Media Player (`▾` / `▴`)**: Hidden by default on every playable app (via Windows SMTC) and browser tab (via `navigator.mediaSession`). Expands to reveal album/video artwork, title, artist/channel, crisp vector `Prev / Play-Pause / Next` buttons, `LIVE` indicator for streams, and commit-on-release timeline scrubbing.
- **Customizable Global Hotkeys, Language & Autostart**: Built-in hotkey recorder for Toggle Mixer (default `Ctrl + Shift + V`), Master Mute, Active Window Mute, and Toggle Music Everywhere (`Ctrl + Alt + M`), live **English / Russian** UI switcher in **Settings**, plus silent `--tray` Windows autostart and desktop-scoped single-instance wakeup.
- **Built-In Audio Device Profiles & Auto-Switch**: Configure Headphones / Speakers outputs and Headset / Desktop microphones in **Settings** (resilient to USB endpoint GUID changes via automatic friendly-name rebinding). Switch profiles in one click, split-select **Output / Microphone** via `IPolicyConfig`, or let **AudioAutoSwitchService** (`HidSharp` wireless headset power detection + WASAPI endpoint state notifications) switch automatically when powering headphones on/off.
- **Music Everywhere (`♫`) Dual-Output Sync**: Built-in synchronized dual-speaker output (PC Speakers + Bluetooth Speaker simultaneously) redesigned in translucent Acrylic/macOS glassmorphism:
  - Virtual Bus routing (`VB-Cable`, `AudioRelay`, `Steam Streaming Speakers`) or zero-bus `Direct Mirror` mode, with `SafetyBufferMs` jitter buffer and PI clock drift compensation.
  - Independent `0–150%` per-speaker volume & mute, live stereo VU meters, `-200..+500 ms` delay offset slider with nudge buttons, metronome click test, and acoustic chirp microphone auto-calibration.
  - Per-speaker profile memory (`SpeakerProfiles`), automatic WASAPI crash/exit audio recovery, global toggle hotkey (default `Ctrl + Alt + M`), and one-click migration from legacy `%AppData%\MusicEverywhere\config.json`.
- **Low Resource Footprint**: Zero background UI polling timers when minimized to the tray.

---

## Architecture

```mermaid
flowchart LR
    subgraph Desktop["VolumeMixer.App (.NET 9 WPF)"]
        UI["FlyoutWindow (Acrylic / Lock-Screen Drawer)"]
        Audio["AudioService (NAudio WASAPI + VolumeStore)"]
        SMTC["MediaControlService (WinRT SMTC)"]
        Devices["AudioDeviceService (Audio Profiles + PolicyConfig)"]
        WS["TabWebSocketServer (127.0.0.1:49152)"]
        UI --> Audio
        UI --> SMTC
        UI --> Devices
        UI --> WS
    end

    subgraph Browser["VolumeMixer.Extension (Chromium MV3)"]
        BG["background.js (SW + Heartbeat + WebP Transcoder)"]
        CS["content.js (GainNode / Timeline / DOM Observer)"]
        PB["page_bridge.js (MAIN world MediaSession)"]
        BG <--> CS
        CS <--> PB
    end

    WS <-->|"RFC 6455 WebSocket (JSON)"| BG
```

---

## Quick Start

### Option A: Download Prebuilt Release (Recommended)

1. Ensure the **.NET 9 Desktop Runtime (x64)** is installed ([download from Microsoft](https://dotnet.microsoft.com/download/dotnet/9.0)).
2. Download `VolumeMixer-v1.0.0-win-x64.exe` and `VolumeMixer-Extension-v1.0.0.zip` from the [Latest Release](https://github.com/Tryharder782/windows-volume-mixer/releases/latest).
3. Place `VolumeMixer-v1.0.0-win-x64.exe` in a permanent folder (e.g., `C:\Tools\VolumeMixer\VolumeMixer.exe`) and run it — press `Ctrl + Shift + V` or click the tray icon to open the mixer.
4. *(Optional)* Extract `VolumeMixer-Extension-v1.0.0.zip` and load the browser extension (see below).

### Option B: Build from Source

**Prerequisites**: Windows 10 (build 22621+) or Windows 11, [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0).

```powershell
git clone https://github.com/Tryharder782/windows-volume-mixer.git
cd windows-volume-mixer

# Build solution
dotnet build VolumeMixer.sln -c Release

# Or publish a standalone single-file executable
dotnet publish VolumeMixer.App/VolumeMixer.App.csproj -c Release -r win-x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --self-contained false -o publish
```

### Browser Extension Setup (Per-Tab Audio)

1. Open `chrome://extensions` (or `brave://extensions`, `edge://extensions`, `opera://extensions`).
2. Enable **Developer mode**.
3. Click **Load unpacked** and select the `VolumeMixer.Extension` folder (or the extracted `VolumeMixer-Extension-v1.0.0.zip` folder). You can copy the path directly from the app's **Settings** tab via **"Копировать путь к расширению"**.

---

## Configuration & File Locations

| File | Purpose |
| :--- | :--- |
| `%LocalAppData%\VolumeMixer\settings.json` | Global hotkeys (`Ctrl+Shift+V` mixer, `Ctrl+Alt+M` Music Everywhere, mute binds), backdrop mode (`Acrylic` / `Mica`), `RunAtStartup`, `WebSocketPort` (`49152`), and saved `AudioProfiles`. |
| `%LocalAppData%\VolumeMixer\volumes.json` | Saved per-application volume and mute states across sessions. |
| `%LocalAppData%\VolumeMixer\sync.json` | Saved Music Everywhere dual-output device IDs, speaker delay/volume profiles, and crash-recovery state (auto-migrated from `%AppData%\MusicEverywhere\config.json` on first launch). |

---

## Project Structure

```text
├── .github/workflows/build.yml          # GitHub Actions CI (.NET 9 build + JS validation)
├── VolumeMixer.sln                      # Visual Studio / dotnet solution
├── VolumeMixer.App/                     # .NET 9 WPF desktop application
│   ├── Assets/VolumeMixer.ico           # Multi-resolution application icon
│   ├── Controls/                        # Translucent stereo VU meter control
│   ├── Converters/                      # Pill fill width converter & commit-on-release drag behavior
│   ├── Models/                          # Settings, audio session, and browser tab models
│   ├── Services/                        # WASAPI, SMTC, WebSocket server, Win32, hotkeys, tray, bridge
│   ├── Sync/                            # Music Everywhere dual-output WASAPI sync, PI buffer & calibrator
│   ├── Themes/Styles.xaml               # Pill sliders, animated toggles, transport & seek styles
│   └── Views/                           # Acrylic flyout window, Sync tab & lock-screen media drawer UI
└── VolumeMixer.Extension/               # Chromium Manifest V3 extension
    ├── manifest.json                    # Extension manifest (MAIN + ISOLATED world scripts)
    ├── page_bridge.js                   # Captures MediaSession metadata & action handlers
    ├── content.js                       # GainNode volume scaling, timeline & playback control
    └── background.js                    # WebSocket client, 20s heartbeat & WebP/AVIF transcoder
```

---

## Known Limitations & Tips

- **DRM-Protected Video (Widevine)**: Sites such as Netflix may restrict Web Audio `GainNode` capture in JS; use the browser's main application slider for those tabs.
- **Exclusive Fullscreen Games**: Legacy games running in true Exclusive Fullscreen may minimize when any overlay opens. Use **Borderless Windowed** mode for seamless overlay support without taskbar popups.
- **Port Conflict (`49152`)**: If another service uses port `49152`, change `WebSocketPort` in `%LocalAppData%\VolumeMixer\settings.json` and `WS_URL` in `VolumeMixer.Extension/background.js`.

---

## License

Released under the [MIT License](LICENSE).
