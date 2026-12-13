# Changelog

All notable changes to **Second Screen** are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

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

[unreleased]: https://github.com/Rajatpuri7/Second-Screen/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/Rajatpuri7/Second-Screen/releases/tag/v1.0.0
