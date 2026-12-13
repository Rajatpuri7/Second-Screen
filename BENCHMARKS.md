# Second Screen — Real Hardware Benchmarks

All measurements below were collected directly on real Windows 11 hardware with zero synthetic mocks via `build.ps1`, `Launch-SecondScreen.ps1 --bench-codecs`, and the 11-gate live-browser hardware integration suite (`tests/verify_all.py`).

## Test Machine
- **OS:** Windows 11 Home 64-bit (**Smart App Control Enabled**)
- **CPU / GPUs:** 13th Gen Intel Core i5-13450HX · Intel UHD Graphics + NVIDIA GeForce RTX 4050 Laptop GPU
- **Virtual Display Driver:** SudoVDA `v1.10.9.289` (Protocol `0.2.1`)
- **Primary Display:** `1920 × 1080 @ 144 Hz` (140% DPI scaling)
- **Simultaneous Connected External Displays:**
  - Slot 1 (`iPad Pro`): `2000 × 1200 @ 60 Hz` (Right)
  - Slot 2 (`Living Room TV`): `1280 × 720 @ 60 Hz` (Left)
  - Slot 3 (`Galaxy Tab`): `1440 × 900 @ 60 Hz` (Above)
  - **Total Simultaneous Active Windows Monitors:** **4 independent displays**

---

## 1. Footprint & Package Efficiency

| Artifact | Measured Value (`v1.0.0`) | Notes |
| :--- | :---: | :--- |
| **`SecondScreen.exe`** *(single self-contained executable with embedded UI, PWA, and multi-res icons)* | **`452.0 KB`** (`462,848 B`) | Zero external DLLs; 2-pass bit-for-bit deterministic build |
| **`SecondScreen-v1.0.0-win64-portable.zip`** *(executable, Smart App Control launcher, C# source, UI, SudoVDA driver, notices, guide)* | **`0.88 MB`** (`918,090 B`) | **> 11× below 10 MB ceiling**; SHA-256 published in `SHA256SUMS.txt` |
| **Background Processes After Close** | **`0 processes / 0 open ports`** | Clean teardown on window close or `Quit` |
| **Ghost Virtual Monitors After Close** | **`0`** *(returns cleanly to 1 monitor)* | Guaranteed by `RemoveAll()` + SudoVDA kernel watchdog |

---

## 2. Capture & Codec Latency (`--bench-codecs` & Live Pipeline)

| Pipeline Stage | Measured (`v1.0.0`) | Notes |
| :--- | :---: | :--- |
| **Zero-Copy GPU Hardware H.264 (`1920×1080`, `--bench-codecs`)** | **`3.59 ms`** (`7.8 KB`, `avc1.42402A`) | `IMFDXGIDeviceManager` + GPU `ID3D11VideoProcessor` BGRA→NV12 + Intel Quick Sync Video H.264 MFT (`h264_hw: true`, `676 B` fMP4 init) |
| **Mobile H.264 Level 4.2 Compatibility (`<= 1920×1152 @ 60 Hz`)** | **`avc1.42402A`** (QSV) / **`avc1.42C02A`** (CPU) | Explicit `MF_MT_MPEG2_PROFILE=66` + `MF_MT_MPEG2_LEVEL=42` whenever `<= 8,704` MBs/frame & `<= 522,240` MB/s |
| **Dirty-Tile Delta Encode (`256×128` changed rect, `--bench-codecs`)** | **`0.30 ms`** (`2.6 KB`) | Pre-allocated worker streams + cached `EncoderParameters` |
| **Full-Frame DXGI 1.2 CPU Readback (`1920×1080`, `--bench-codecs`)** | **`3.46 ms`** | Cached COM VTable delegates, 4-band parallel readback, zero GDI fallback on timeout |
| **Full-Frame Delta Encode (`1920×1080`, 4 MCU Strips, `--bench-codecs`)** | **`2.79 ms`** (`173.7 KB`) | Capped at 4 MCU-aligned strips for lower mobile decode overhead |
| **Live Plain-HTTP LAN MSE First Non-Black Frame (4:3 iPad `1536×1152`)** | **`106 ms`** post-ready | `99.96%` non-black (`3.30 s` total including SudoVDA Plug-and-Play arrival) |
| **Live Plain-HTTP LAN MSE Live-Edge Lag (Real Edge Browser)** | **`11 ms`** live (`10–21 ms` across 4 angles) | Constant nominal `trun` duration + `1.12×` smooth catch-up (`> 28 ms`) + `75 ms` hard-seek ceiling; `100%` non-black Delta↔MSE transitions |

---

## 3. Live 11-Gate Real-Browser Verification (`tests/verify_all.py`)

| Gate | Verified Result (`v1.0.0`) | Status |
| :--- | :--- | :---: |
| **0. Static Hygiene & ISO/IEC 18004 QR Decoder (`RS == 0`)** | 0 BOMs, 0 banned copy/APIs/emojis, 12/12 QR payloads verified (`V2-M..V6-M`, `RS == 0`) | **PASS** |
| **1. CIDR Gate (`SEC-T01`), Driver & Audio Probe** | SudoVDA `v0.2.1` open, WASAPI `eRender` loopback ready, 1 idle monitor, port 80 unbound | **PASS** |
| **2. Zero-WAN Security Suite (`SEC-T02..T12, T17`)** | DNS rebinding, CSWSH, loopback `X-Host-Token`, ADB route, strict CSP, 0 CORS, 413 cap, ReDoS `69.4 ms` | **PASS** |
| **3. Real Edge CDP: Host Dark/Light + PNG QR + ADB + LAN MSE & Static Settle** | Direct PNG QR decode (`RS == 0`), ADB detach `337 ms`, 4:3 iPad `1536×1152` (`106 ms` post-ready), live LAN HW MSE **`11 ms`** lag (`100%` non-black), crisp RGB static settle (`100%` non-black) | **PASS** |
| **4. Resize Stability, 4-Angle MSE Rotation, Drawer, Clipboard, Keyboard & Touch** | 0 teardowns on resize, `0°/90°/180°/270°` live LAN MSE `100%` non-black (`10–21 ms` lag), 390px/768px 0-clipping drawer (`>= 44 px`), plain-HTTP clipboard, `< iOS 17.1` Delta fallback (`81.9%`) | **PASS** |
| **5. Smart TV `/tv` 1-Click PC Approve & Decline** | Live 4-digit match banner, 1-click Approve (`80.25%` non-black) & Decline verified | **PASS** |
| **6. 3 Simultaneous Displays (`host-3screens.png`)** | 4 monitors (`right`, `left`, `above`), 4→0 Identify HUD, live `2000×1200` HW H.264 + `0x05` cursor, immediate 4→1 detach | **PASS** |
| **7. 20s Grace Window & `resume_token` Rotation** | Unexpected drop preserves monitor → token resumes & rotates → stale token rejected → auto-detach at `20.73 s` | **PASS** |
| **8. Per-IP PIN & Smart TV Pairing Rate Limits** | 5/60s PIN lockout + auto-rotation (`SEC-T13`); 4th TV pair blocked (`SEC-T16`) | **PASS** |
| **9. Live GUI Launch & `WM_CLOSE` Teardown** | Native GUI launch → `WM_CLOSE` → 1 monitor, port `47890` closed, 0 lingering processes, 0 temp UI dirs | **PASS** |
| **10. Isolated Portable ZIP (`0.88 MB`) & Non-Interference** | Isolated `--self-test` PASS & `--bench-codecs` PASS (`h264_hw: true`, `3.59 ms`, `avc1.42402A`); personal firewall & repo root untouched | **PASS** |

## 4. Clean-Room End-User Verification
- **Windows 11 Smart App Control + Mark-of-the-Web (`ZoneId=3`) + Stripped `PATH` (zero dev tools):** Extracted `SecondScreen-Portable-win64.zip` into an isolated temp directory, stamped `ZoneId=3` onto every file, stripped `PATH` to OS system directories only, launched via `Start-SecondScreen.cmd`, verified live GUI window and port `47890`, sent `WM_CLOSE`, and verified clean teardown (`0` lingering processes, `0` open ports, `0` temp UI dirs).
- **Windows 10/11 Installer (`SecondScreen-v1.0.0-win64-setup.exe`) & Native `SecondScreen.exe`:** Verified automatically in GitHub Actions `windows-latest` CI via clean-room silent install (`/VERYSILENT`) -> stripped-PATH `SecondScreen.exe --self-test` -> silent uninstall -> zero-leftover check.
