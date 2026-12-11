# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **Live Interface Language Switcher (RU / EN)**: Added an in-place **Interface language** toggle (`Русский` / `English`) in **Settings** (`Settings` -> `Language`), backed by `LocalizationService` (`Loc`) updating the Mixer, Music Everywhere Sync tab, Settings, tray context menu, and device labels without restarting.
- **Headset Power & Endpoint Auto-Switching (`AudioAutoSwitchService`)**: Automatically switches between **Headset** and **Speakers** audio profiles using HID vendor power reports (`HidSharp`, e.g., HyperX Cloud Stinger Core Wireless) and WASAPI endpoint connect/disconnect notifications, controlled by a toggle in **Settings**.
- **Music Everywhere Integration (`♫` tab)**: Merged standalone dual-output WASAPI audio synchronization directly into `VolumeMixer.App` (single tray icon and process):
  - Virtual Bus loopback capture (`VB-Cable`, `AudioRelay`, `Steam Streaming Speakers`), `Direct Mirror` mode, `SyncChannelBuffer` ring buffer with PI drift compensation, `0–150%` per-speaker gain, stereo Acrylic `VuMeterControl`, `-200..+500 ms` delay control with nudge buttons, metronome, and `AcousticCalibrator` microphone chirp auto-calibration.
  - Per-Bluetooth-speaker delay/volume profile persistence (`%LocalAppData%\VolumeMixer\sync.json`) with one-time auto-migration from `%AppData%\MusicEverywhere\config.json`.
  - Global **Toggle Sync** hotkey (default `Ctrl + Alt + M`), tray menu quick-toggle & balloon feedback, and automatic WASAPI recovery on startup/exit/unhandled exception.

### Fixed
- **USB Audio Endpoint Re-Enumeration Resilience**: Saved device profiles now store both endpoint IDs and friendly names (`HeadsetOutputName`, `SpeakerOutputName`, `HeadsetMicName`, `DesktopMicName`), automatically rebinding new Windows endpoint GUIDs after USB port swaps or driver updates.
- **Settings Dropdown & Switching Fixes**: Prevented `WH_MOUSE_LL` outside-click hook from dismissing the flyout when selecting items inside `ComboBox` popups, fixed `PolicyConfigClient` RCW lifetime and `IPolicyConfigVista` fallback, and updated `MacComboBoxStyle` rendering.

### Performance
- **Stutter-Free Settings & Profile Switching**: Moved audio endpoint enumeration and `IPolicyConfig` default-endpoint switching onto background worker tasks with instant optimistic UI highlights, added cached/diffed `ComboBox` binding (`LoadDeviceProfileCombosAsync`) and fast `GetDefaultAudioEndpoint` lookups for `ActiveProfile` / `GetProfileOutputs` / `GetProfileInputs`, and stopped redundant Windows Registry writes inside `SettingsService.Save()`.

## [1.0.0] - 2026-11-27

### Added
- **Windows 11 Acrylic & Mica Flyout**: Compact (~10% screen area) bottom-right overlay styled after macOS Control Center using `SetWindowCompositionAttribute` so blur remains active while unfocused.
- **Non-Activating Overlay Mode**: Uses `WS_EX_NOACTIVATE` and a temporary `WH_MOUSE_LL` outside-click hook so opening the mixer over borderless fullscreen games never triggers the Windows taskbar.
- **Per-App WASAPI Volume Mixer**: Process-grouped audio session mixer (`NAudio.Wasapi`) with cached executable icons, `FileDescription` display names, quick mute toggles, mouse-wheel slider control, and cross-session volume persistence (`%LocalAppData%\VolumeMixer\volumes.json`).
- **Per-Tab Chromium Audio Control**: Manifest V3 extension (`VolumeMixer.Extension`) paired with a loopback RFC 6455 WebSocket server (`127.0.0.1:49152`) supporting Chrome, Edge, Brave, Opera, Vivaldi, and Yandex:
  - Web Audio API `GainNode` volume control (resilient to YouTube Stable Volume normalization) with automatic CORS fallback to native element volume.
  - Per-tab favicons, automatic `.webp`/`.avif` artwork transcoding via `OffscreenCanvas`, 20s MV3 service worker heartbeat, and `100%` default volume for newly opened tabs.
- **Collapsible Lock-Screen Media Player**: Expandable (`▾`/`▴`) media drawer per playable app (WinRT SMTC) and browser tab (`navigator.mediaSession`) featuring rounded cover art, title/artist, vector transport buttons (`Previous`, `Play/Pause`, `Next`), `LIVE` indicator, and commit-on-release timeline scrubbing.
- **Global Hotkeys & System Integration**: In-place hotkey recorder (`Toggle Mixer` default `Ctrl + Shift + V`, `Master Mute`, `Active Window Mute`), silent `--tray` Windows autostart, desktop-scoped single-instance wakeup, and multi-resolution app icon.
- **Built-In Audio Device Profiles**: Self-contained output & microphone profile configuration in **Settings** (`%LocalAppData%\VolumeMixer\settings.json`), with one-click Headphones / Speakers+Mic switching and split Output / Microphone selection via `IPolicyConfig`, restoring the active profile across sessions.
- **UI Animations**: `CubicEase` window open/close scale & slide transitions, smooth drawer expansion/collapse, panel crossfade/slide, animated toggle switch, and button hover/press micro-interactions.

### Performance & Reliability
- Stopped all UI polling timers when the flyout is hidden in the system tray (`0%` background polling).
- In-place diff syncing for app sessions and browser tabs (`LastUserEditUtc` & `IsScrubbing` guards) to prevent slider drag interruptions during updates.
- Thread-safe debounced file persistence and UI-dispatcher marshaling for async favicon/artwork decoding.
