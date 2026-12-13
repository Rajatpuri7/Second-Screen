<p align="center">
  <img src="ui/icon-192.png" width="84" height="84" alt="Second Screen icon">
</p>

<h1 align="center">Second Screen</h1>

<p align="center">
  <strong>Use any iPad, Android tablet, phone, laptop, or Smart TV as an extended Windows 10/11 monitor — directly in its browser, with no client app to install.</strong>
</p>

<p align="center">
  <a href="https://github.com/Rajatpuri7/Second-Screen/releases/latest"><strong>Download for Windows x64</strong></a>
  &middot;
  <a href="USER_GUIDE.md">User Guide</a>
  &middot;
  <a href="SECURITY.md">Security</a>
  &middot;
  <a href="LICENSE">MIT License</a>
</p>

<p align="center">
  <img src="docs/screenshots/host-3screens.png" width="820" alt="Second Screen host app managing three simultaneous extended displays around a Windows PC">
</p>

---

## Download & Run

No accounts, no companion mobile app, and no background services left running after you quit.

1. **Download** the latest release from [**GitHub Releases**](https://github.com/Rajatpuri7/Second-Screen/releases/latest):
   - **Windows Installer (`SecondScreen-v1.1.0-win64-setup.exe`)** — Per-user setup with Start Menu shortcut and Windows uninstaller. Recommended for standard Windows 10 and Windows 11 PCs. *(If Windows 11 Smart App Control blocks the installer without a "Run anyway" option, download the Portable ZIP below instead.)*
   - **Portable ZIP (`SecondScreen-v1.1.0-win64-portable.zip`, under 1 MB)** — Self-contained folder with no installation required. Recommended on Windows 11 PCs with **Smart App Control** enabled.
2. **Launch Second Screen:**
   - **Installer:** Open **Second Screen** from the Start Menu.
   - **Portable ZIP:** If **Smart App Control** is enabled, right-click the downloaded `.zip`, choose **Properties**, check **Unblock**, and click **OK** before extracting. Then extract the archive and double-click **`SecondScreen.exe`** — or double-click **`Start-SecondScreen.cmd`** on Windows 11 Smart App Control PCs.
3. **Connect a screen:**
   - *(First launch only)* If a notice appears at the top of the window, click **Install Driver** (one-time virtual display setup) or **Allow Access** (adds scoped local-subnet firewall rules for Private/Domain Wi-Fi and wired USB tethering).
   - Scan the QR code with your phone or tablet, plug in a USB cable with USB tethering on (no Wi-Fi or Developer Options required), or open the displayed `http://<your-pc-ip>:47890` address on any laptop or Smart TV.

> **Unsigned open-source builds:** Releases are built without a commercial EV signing certificate; the standalone `SecondScreen.exe` binary is deterministically reproducible via `build.ps1`. Windows SmartScreen may show *Windows protected your PC* on first launch — choose **More info -> Run anyway**, or use the Portable ZIP (right-click `.zip` -> **Properties -> Unblock** before extracting) with `Start-SecondScreen.cmd` on Windows 11 Smart App Control PCs. Checksums are published in `SHA256SUMS.txt` on every release.

---

## What It Does

- **Zero Client Install:** Works in modern Safari, Chrome, Edge, Firefox, and built-in Smart TV browsers — including iPads on iOS 15.0–17.0 via automatic Canvas rendering fallback (no companion app needed). Tap **Add to Home Screen** in the client drawer to save a 1-tap shortcut for future connects without re-scanning QR codes.
- **Extend, Mirror & Fit Screen:** Extend up to 3 independent displays with magnetic drag-and-drop and `0° / 90° / 180° / 270°` rotation, switch to **Mirror** anytime to mirror `This PC` live without changing your laptop resolution, use **Fit Screen** (or enter **Fullscreen**) to match your device's exact aspect ratio without black bars, or click **Pause / Extend** on Windows to detach and re-attach a screen cleanly.
- **Sharp Text and Smooth Motion:** Uses GPU hardware H.264 video with adaptive bitrate congestion control during scrolling, window dragging, and video playback, then seamlessly switches back to crisp high-detail desktop tiles once motion stops.
- **Three Connection Paths:**
  - **Wi-Fi / Mobile Hotspot:** One-tap QR code or 4-digit Room Code, showing your active Wi-Fi network name and band *(when available)* right on the Connect card.
  - **Plug-and-Play USB Cable:** Plug in your USB cable and enable **USB tethering** on Android (or **Personal Hotspot** on cellular iPhone/iPad with Apple's USB driver) — no Developer Options, USB Debugging, or ADB required. Second Screen auto-detects the wired link, prioritizes the USB QR code (with a **USB / Wi-Fi** switcher and interactive **Setup Guide**), configures offline wired firewall rules when **Allow Access** is clicked once, and sets USB adapter metric `500` so PC internet stays on Wi-Fi/Ethernet.
  - **Smart TV:** Open the direct IP address on port `47890`, select **Request Access**, confirm the 4-digit match code, and click **Approve** on your PC.
- **Native Windows 11 Multi-Touch, Keyboard, Clipboard & Audio:** Full native touch injection (tap, drag, two-finger right-click/scroll/pinch with desktop icon zoom protection, three-finger Task View/Show Desktop/app switching, four-finger virtual desktop swipe & Quick Settings tap), mobile on-screen keyboard, bidirectional clipboard sync, and system playback audio (`PC`, `Screen`, or `Both`) with a 1-tap **Tap for Sound** unlock pill.
- **Clean Exit:** Closing the window immediately detaches all virtual monitors, closes port `47890`, and leaves zero background processes running. Brief Wi-Fi drops preserve your monitor layout for 20 seconds so open windows stay put while your device reconnects.

---

## Interface

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/host-ready-dark.png">
    <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/host-ready-light.png">
    <img src="docs/screenshots/host-ready-dark.png" width="760" alt="Second Screen connect view in native dark and light appearance">
  </picture>
</p>

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/host-tv-approve.png" alt="Smart TV 1-click pairing approval banner on PC"><br>
      <sub>Smart TV 1-click pairing confirmation</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/client-drawer-open.png" alt="Connected browser screen with left-edge control drawer open"><br>
      <sub>Unobstructed client canvas with slide-out drawer</sub>
    </td>
  </tr>
</table>

---

## PC Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl + Alt + M` | Move the active window to the next display |
| `Ctrl + Alt + I` | Flash native **Identify** numbers on all displays |
| `Ctrl + Alt + B` | Sleep physical monitors (move mouse or press any key to wake) |

---

## Local-Network Security

- **Local Network Only:** Non-local internet connections are dropped at the socket layer before reading a single byte. There are no cloud relays, accounts, or outbound telemetry.
- **Loopback-Isolated Controls:** Host controls and APIs accept requests exclusively from your own PC and require a per-launch cryptographic token. Room Codes lock out and rotate automatically after 5 failed attempts per device (or 12 across multiple addresses).
- **Plain-HTTP Trust Boundary:** Second Screen uses plain HTTP on port `47890` so phones, tablets, and Smart TVs connect in one tap without untrusted certificate prompts. Use it on trusted home, office, or USB networks — not shared public Wi-Fi.

See [`SECURITY.md`](SECURITY.md) for the full threat model, bundled driver certificate transparency, and SHA-256 verification steps.

---

## Building from Source

Requires only Windows 10 or Windows 11 (64-bit) with its built-in `.NET Framework 4.8` compiler — no Visual Studio, .NET SDK, Node.js, or FFmpeg needed:

```powershell
# Compile deterministic bin\SecondScreen.exe and dist\SecondScreen-Portable-win64.zip
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1

# Verify driver ABI, runtime assets, and SudoVDA status
powershell -NoProfile -ExecutionPolicy Bypass -File Launch-SecondScreen.ps1 --self-test

# Run static hygiene and QR regression checks (Python 3 stdlib + Microsoft Edge)
python -B tests\verify_all.py --qr-only
```

To also build the per-user Windows Installer locally (requires [Inno Setup 6.3+](https://jrsoftware.org/inno-setup)):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -BuildInstaller
```

---

## Documentation

| Document | Contents |
| :--- | :--- |
| [`USER_GUIDE.md`](USER_GUIDE.md) | Setup for Wi-Fi, Mobile Hotspot, USB Cable, and Smart TVs, gestures, uninstall, and troubleshooting |
| [`ARCHITECTURE.md`](ARCHITECTURE.md) | Virtual display driver, capture/codec pipeline, protocol, and security architecture |
| [`BENCHMARKS.md`](BENCHMARKS.md) | Real-hardware footprint, capture/encode latency, and 11-gate verification summary |
| [`SECURITY.md`](SECURITY.md) | Vulnerability reporting, threat model, bundled binary hashes, and checksum verification |
| [`CONTRIBUTING.md`](CONTRIBUTING.md) | Engineering standards, local test commands, and pull request guidelines |
| [`CHANGELOG.md`](CHANGELOG.md) | Version history |
| [`NOTICE`](NOTICE) | Third-party licenses and provenance for bundled driver utilities (`SudoVDA`, `nefcon`) |

---

## License

Second Screen is released under the [MIT License](LICENSE). Bundled third-party virtual display utilities (`driver/SudoVDA.*` and `driver/nefconc.exe`) remain under their respective open-source licenses; see [`NOTICE`](NOTICE) for full license texts and provenance.
