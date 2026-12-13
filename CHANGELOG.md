# Changelog

All notable changes to **Second Screen** are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.1.0] - 2026-12-14

### What Changed Since v1.0.0 (Side-by-Side)

| Area | v1.0.0 | v1.1.0 |
| :--- | :--- | :--- |
| **Mirror Mode** | Launched `DisplaySwitch.exe /clone`, which forced mismatched laptop resolutions and lost DXGI capture on virtual monitors | Clean zero-copy primary-display DXGI mirror (`1920x1080`, 1 monitor, zero laptop resolution downgrade); restores saved extended monitor size and layout on **Extend** |
| **USB Wired Connection** | Required manual network tweaks or optional `adb.exe` polling | 100% plug-and-play USB tethering with zero Developer Options/ADB, readable `driver/allow-firewall.cmd` offline wired rule, USB interface metric `500` (keeps PC internet on Wi-Fi), **USB / Wi-Fi** QR switcher, and interactive animated **Setup Guide** |
| **Windows 11 Multi-Touch** | `InjectTouchInput` failed with `ERROR_INVALID_PARAMETER`, falling back to single-finger mouse drag | Verified native Win32 multi-touch (`14 ok, 0 fail`), 3-finger (Task View, Show Desktop, App Switch) and 4-finger (Virtual Desktop, Quick Settings) gestures, plus desktop icon zoom protection |
| **Window Dragging & Warm Resume** | 2 ms QSV timeout & 2 s MSE trim could drop H.264 back to JPEG or wipe active GOPs mid-drag | 12 ms QSV wait + async packet drain, 1 s GOP, live ABR congestion control (`6–18 Mbps` USB / `2.5–14 Mbps` Wi-Fi), warm `MediaSource` resume (`8 ms` lag), and `activeStreamIsVideo` surface lock |
| **Aspect Ratio & Quick Reconnect** | Fixed initial resolution; re-scan QR on reconnect | **Fit Screen** & Fullscreen auto aspect-ratio snap (`1280x800` verified), **Pause / Extend** standby screen, and 1-tap **Add to Home Screen** shortcut |
| **Screen Speaker Audio** | Browser autoplay could leave `AudioContext` suspended when switching to `Screen` | Auto-unlocks on tap + top **Tap for Sound** pill, `WAVEFORMATEXTENSIBLE` float/high-rate WASAPI support |
| **Package Footprint** | `454.0 KB` EXE / `0.89 MB` Portable ZIP | `508.0 KB` deterministic EXE / `0.92 MB` Portable ZIP (`< 10 MB` target) |

### Added
- **Plug-and-Play USB Tethering Without ADB or Wi-Fi:** Added readable `driver/allow-firewall.cmd` scoped LocalSubnet wired firewall rules, automatic `Private` profile tagging for USB RNDIS/NCM adapters, interface metric `500` so PC internet stays on Wi-Fi/Ethernet, priority **USB / Wi-Fi** QR switching, and an animated inline Android / iPad USB **Setup Guide** modal.
- **Native Mirror Topology (`Mirror` & `Extend`):** Switching to **Mirror** now cleanly detaches virtual extended displays and mirrors `This PC` live via zero-copy DXGI/GPU H.264 without flickering or degrading the PC's native resolution, then restores virtual monitors when switching back to **Extend**.
- **PC Pause / Extend & Standby Screen:** Pause or re-attach any extended display straight from Windows while showing a clean dark **Display Paused** standby card with **Wake Display** on the client.
- **Fit Screen & Home Screen Shortcut:** Added client **Fit Screen** and Fullscreen automatic aspect-ratio matching to eliminate top/bottom letterboxing bars, plus one-tap **Add to Home Screen** PWA installation (`ui/manifest.json`) for instant future reconnects without re-scanning QR codes.
- **Windows 11 Multi-Touch Gestures & Desktop Icon Guard:** Added 3-finger (Task View, Show Desktop, App Switch) and 4-finger (Virtual Desktop swipe, Quick Settings tap) gestures plus `Progman`/`WorkerW`/`SHELLDLL_DefView` Ctrl+Wheel filtering to prevent desktop icons from rescaling.
- **Live Congestion Control & Browser Sound Unlock:** Added RTT/jitter/drop-driven dynamic H.264 bitrate scaling (`6–18 Mbps` USB-C, `2.5–14 Mbps` Wi-Fi), TCP KeepAlive, WASAPI `WAVEFORMATEXTENSIBLE` float/high-rate decimation, and a top **Tap for Sound** pill to unlock `AudioContext` under browser autoplay policies.

### Changed
- **Removed ADB Clutter & Simplified Host UI:** Removed background `adb.exe` polling and ADB launch paths in favor of zero-developer-options USB tethering, collapsed **Preferences** cleanly in the sidebar, and positioned **Setup Guide** directly on the **USB Cable** row.
- **Readable Single-Flight UAC Firewall Elevation:** Replaced Base64-encoded PowerShell firewall commands with `driver/allow-firewall.cmd` guarded by a single-flight lock so UAC prompts never queue repeatedly.
- **Capture & Encoder Pacing:** Tuned DXGI capture pacing (`64 Hz`), 1-second H.264 keyframe intervals, a `12 ms` Intel QSV output wait with async pending-packet drain, and dynamic wall-clock fMP4 frame durations.

### Fixed
- **Native Win32 `InjectTouchInput` Failures:** Removed invalid `POINTER_FLAG_PRIMARY` flags, zeroed raw pointer/contact fields, fixed `POINTER_FLAG_CANCELED` (`0x8000`), clamped contact boxes inside monitor bounds, and cleared stale contacts before re-`DOWN`.
- **Window Dragging Stutter & Warm Resume Visibility:** Kept `MediaSource` warm across static Delta transitions, widened MSE buffer trims (`> 6.0 s`, leaving `3.0 s`) to prevent wiping active GOPs, gated asynchronous `<video>` reveals behind `activeStreamIsVideo`, and blocked DXGI cursor metadata updates from resetting static connects.
- **Per-Monitor DPI Input Mapping Under PowerShell Launcher:** Ensured `InputInjector` threads apply Per-Monitor v2 DPI awareness (`SetThreadDpiAwarenessContext(-4)`) so `Start Second Screen.lnk` input stays pixel-exact on high-DPI displays.

## [1.0.0] - 2026-12-13

### Added
- **On-Demand Virtual Displays:** Creates up to 3 simultaneous independent extended Windows 10/11 monitors via bundled SudoVDA (`v1.10.9.289`) with zero idle monitors and automatic detach on disconnect or quit.
- **Zero-Install Browser Client:** Full-bleed display client for iPad, iPhone, Android tablets and phones, laptops, and Smart TVs with auto-fading left-edge control drawer (Fullscreen, Rotate, Touch, Mode, Sound, Keyboard, plain-HTTP Clipboard, Disconnect).
- **Dual-Codec Streaming Pipeline:**
  - Zero-copy D3D11 GPU hardware H.264 (`IMFDXGIDeviceManager` + GPU `ID3D11VideoProcessor` BGRA-to-NV12 + Media Foundation H.264 hardware encoder MFTs) capped at Constrained Baseline Level 4.2 up to `1920x1152 @ 60 Hz` for mobile hardware decoders.
  - Adaptive Dirty-Tile JPEG Delta codec for sharp static desktop text and automatic fallback for older browsers (including iOS 15.0–17.0 iPads without MSE).
  - Decoupled 6-byte vector cursor streaming.
- **Three Connection Paths:** Wi-Fi QR code & 4-digit Room Code (with active Wi-Fi SSID/band display when available and Windows Mobile Hotspot detection), USB tethering (plus loopback `/screen` for automatic `adb reverse`), and direct-IP Smart TV pairing with 1-click PC Approve / Decline.
- **Full 4-Angle Rotation & 2D Arrangement:** Magnetic drag-and-drop monitor arrangement, native Windows Identify overlays, `0° / 90° / 180° / 270°` orientation, and aligned multi-touch / keyboard / clipboard / render-only system audio.
- **Local-Network Security:** Socket-level local-subnet CIDR gate, loopback-isolated host control plane with per-launch 128-bit `X-Host-Token`, 96-bit QR token, per-IP and global rate-limited rotatable 4-digit Room Code, local-only CSP with `frame-ancestors 'none'`, and scoped Private/Domain Windows Firewall rules.
- **Self-Contained Packaging & CI/CD:**
  - Deterministic Windows x64 executable (`SecondScreen.exe`) compiled with built-in `.NET Framework 4.8` and full Win32 version metadata.
  - Self-contained Portable ZIP (`< 1 MB`) with root `SecondScreen.exe` and Windows 11 Smart App Control safe launcher (`Start-SecondScreen.cmd`).
  - Per-user Windows Setup Installer (`SecondScreen-v1.0.0-win64-setup.exe`) with Start Menu shortcut and clean Add/Remove Programs uninstaller.
  - Reproducible GitHub Actions CI & tag-driven Release workflows with SHA-256 checksums (`SHA256SUMS.txt`).

[unreleased]: https://github.com/Rajatpuri7/Second-Screen/compare/v1.1.0...HEAD
[1.1.0]: https://github.com/Rajatpuri7/Second-Screen/releases/tag/v1.1.0
[1.0.0]: https://github.com/Rajatpuri7/Second-Screen/releases/tag/v1.0.0
