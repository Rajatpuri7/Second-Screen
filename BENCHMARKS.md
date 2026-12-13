# Second Screen — Real Hardware Benchmarks

All measurements below were collected directly on real Windows 11 hardware via `build.ps1`, `Launch-SecondScreen.ps1 --bench-codecs`, and the 11-gate live-browser hardware integration suite (`tests/verify_all.py`).

## Test Machine
- **OS:** Windows 11 Home 64-bit (**Smart App Control Enabled**)
- **CPU / GPUs:** 13th Gen Intel Core i5-13450HX · Intel UHD Graphics + NVIDIA GeForce RTX 4050 Laptop GPU
- **Virtual Display Driver:** SudoVDA `v1.10.9.289` (UMDF 2.25 / IddCx 1.2, Protocol `0.2.1`)
- **Primary Display:** `1920 × 1080 @ 144 Hz` (~140% DPI scaling)
- **Simultaneous Emulated Multi-Display Test Topology (Gate 6):**
  - Slot 1 (`iPad Pro` session profile): `2000 × 1200 @ 60 Hz` (Right)
  - Slot 2 (`Living Room TV` session profile): `1280 × 720 @ 60 Hz` (Left)
  - Slot 3 (`Galaxy Tab` loopback session profile): `1440 × 900 @ 60 Hz` (Above)
  - **Total Simultaneous Active Windows Monitors:** **4 independent SudoVDA + physical displays**

---

## 1. Version Comparison: `v1.0.0` vs `v1.1.0`

| Metric / Capability | `v1.0.0` | `v1.1.0` | Notes |
| :--- | :---: | :---: | :--- |
| **`SecondScreen.exe`** *(deterministic self-contained binary)* | `454.0 KB` (`464,896 B`) | **`508.0 KB` (`520,192 B`)** | 2-pass bit-for-bit identical SHA-256 (`csc.exe /warn:4 /warnaserror+`, 0 warnings) |
| **`SecondScreen-Portable-win64.zip`** *(full portable bundle)* | `0.89 MB` (`928,559 B`) | **`0.92 MB` (`963,660 B`)** | **> 10× below 10 MB ceiling**; now includes readable `driver/allow-firewall.cmd` |
| **Zero-Copy GPU Hardware H.264 (`1920×1080`, `--bench-codecs`)** | `5.58 ms` (`19.8 KB`) | **`5.10 ms` (`14.2 KB`)** | Intel Quick Sync Video H.264 MFT (`avc1.42402A`, `h264_hw: true`, `676 B` fMP4 init) |
| **Dirty-Tile Delta Encode (`256×128` tile, `--bench-codecs`)** | `0.68 ms` (`8.4 KB`) | **`0.44 ms` (`4.2 KB`)** | Faster tile compression at half the payload size |
| **Full-Frame Delta Encode (`1920×1080`, `--bench-codecs`)** | `7.39 ms` (`210.7 KB`) | **`3.97 ms` (`180.6 KB`)** | 4 MCU-aligned JPEG strips, ~1.86× faster full-frame encode |
| **Live Plain-HTTP LAN HW H.264 MSE Lag (Real Edge)** | `11 ms` | **`11 ms`** (`8 ms` warm resume) | Warm `MediaSource` resume after static settle verified without GOP wipe or decoder teardown |
| **Native Win32 Multi-Touch (`InjectTouchInput`)** | Mouse fallback on Win11 | **`14 ok, 0 fail`** | Genuine Win32 touch contacts + 3-/4-finger Windows 11 gestures + desktop icon zoom guard |
| **Mirror Topology (`Mirror` -> `Extend`)** | OS `/clone` broke DXGI capture | **`1920×1080` `100%` non-black -> `1280×800` restored** | Zero PC resolution downgrade, 1 active monitor while mirroring, exact extend size restored |
| **Aspect-Ratio Fit (`Fit Screen` / Fullscreen)** | Manual initial sizing only | **`1280×800` verified** | Eliminates top/bottom letterboxing bars on 16:10 / 4:3 tablets |
| **USB Wired Tethering Setup** | Manual / optional `adb.exe` | **Zero-ADB plug-and-play** | Scoped offline wired rule, USB adapter Private profile + interface metric `500`, animated Setup Guide |
| **Background Processes & Ghost Monitors After Close** | `0 / 0` | **`0 / 0`** | Clean `WM_CLOSE` teardown, port `47890` closed, `1` active monitor |

---

## 2. Capture & Codec Latency (`v1.1.0`, `--bench-codecs` & Live Pipeline)

| Pipeline Stage | Measured (`v1.1.0`) | Notes |
| :--- | :---: | :--- |
| **Zero-Copy GPU Hardware H.264 (`1920×1080`, `--bench-codecs`)** | **`5.10 ms`** (`14.2 KB`, `avc1.42402A`) | `IMFDXGIDeviceManager` + GPU `ID3D11VideoProcessor` BGRA→NV12 + Intel Quick Sync Video H.264 MFT (`12 ms` async output wait + pending-packet drain, 1 s GOP) |
| **Mobile H.264 Level 4.2 Compatibility (`<= 1920×1152 @ 60 Hz`)** | **`avc1.42402A`** (QSV) / **`avc1.42C02A`** (CPU) | Explicit `MF_MT_MPEG2_PROFILE=66` + `MF_MT_MPEG2_LEVEL=42` whenever `<= 8,704` MBs/frame & `<= 522,240` MB/s |
| **Dirty-Tile Delta Encode (`256×128` changed rect, `--bench-codecs`)** | **`0.44 ms`** (`4.2 KB`) | Pre-allocated worker streams + cached `EncoderParameters` |
| **Full-Frame DXGI 1.2 CPU Readback (`1920×1080`, `--bench-codecs`)** | **`5.73 ms`** | Cached COM VTable delegates, 4-band parallel readback (GDI fallback used only on initial frame or failed readback) |
| **Full-Frame Delta Encode (`1920×1080`, 4 MCU Strips, `--bench-codecs`)** | **`3.97 ms`** (`180.6 KB`) | Capped at 4 MCU-aligned JPEG strips for lower mobile decode overhead |
| **Live Plain-HTTP LAN First Non-Black Frame (4:3 iPad `1440×1080`)** | **`2006 ms`** post-ready | `99.96%` non-black (`4.35 s` total including SudoVDA Plug-and-Play arrival) |
| **Live Plain-HTTP LAN HW H.264 MSE Live-Edge Lag (Real Edge)** | **`11 ms`** live (`8 ms` warm resume; `14–56 ms` across 4 angles) | Dynamic wall-clock `trun` durations, smooth `1.06×`/`1.18×` catch-up, live ABR congestion control (`6–18 Mbps` USB / `2.5–14 Mbps` Wi-Fi), `0` console/page errors |

---

## 3. Live 11-Gate Real-Browser Verification (`v1.1.0`, `tests/verify_all.py`)

| Gate | Verified Result (`v1.1.0`) | Status |
| :--- | :--- | :---: |
| **0. Static Hygiene & ISO/IEC 18004 QR Decoder (`RS == 0`)** | 0 BOMs, 0 banned copy/APIs/emojis, 12/12 QR payloads verified (`V2-M..V6-M`, `RS == 0`) | **PASS** |
| **1. CIDR Gate (`SEC-T01`), Driver & Audio Probe** | SudoVDA `v0.2.1` open, WASAPI `eRender` loopback ready, 1 idle monitor, port 80 unbound | **PASS** |
| **2. Zero-WAN Security Suite (`SEC-T02..T12, T17`)** | DNS rebinding, CSWSH, loopback `X-Host-Token`, loopback route, local-only CSP + `frame-ancestors 'none'`, 0 CORS, 413 cap, ReDoS `40.7 ms` | **PASS** |
| **3. Real Edge CDP: Host Dark/Light + PNG QR + Loopback + LAN MSE, Static Settle & Warm Resume** | Direct PNG QR decode (`RS == 0`), explicit detach `273 ms`, 4:3 iPad `1440×1080` (`99.96%`), live LAN HW MSE **`11 ms`** lag (`100%` non-black, `35.6 fps`), crisp static settle (`surface=canvas`, `100%`), warm MSE resume (`surface=video`, `cvVis=False`, `seeking=False`, **`8 ms`** lag) | **PASS** |
| **4. Resize Stability, 4-Angle Rotation, Mirror -> Extend, Fit Screen, Drawer, Clipboard, Keyboard & Native Win32 Multi-Touch** | 0 teardowns on resize, `0°/90°/180°/270°` live LAN MSE `100%` non-black (`14–56 ms` lag, exact cursor), **Mirror (`1920×1080`, 1 monitor, `100%`) -> Extend (`1280×800`, 2 monitors)**, `Fit Screen (1280×800)`, 390px/768px 0-clipping drawer (`drRight=288<=390`), plain-HTTP clipboard, **Win32 multi-touch (`14 ok, 0 fail`)**, desktop icon spacing preserved, `< iOS 17.1` non-MSE Canvas fallback (`100%`) | **PASS** |
| **5. Smart TV `/tv` 1-Click PC Approve & Decline** | Live 4-digit match banner in Edge CDP, 1-click Approve (`100%` non-black) & Decline verified | **PASS** |
| **6. 3 Simultaneous Displays (`host-3screens.png`)** | 4 monitors (`right`, `left`, `above`) via 3 simultaneous local WebSocket display sessions, 4→0 Identify HUD, live `2000×1200` HW H.264 + `0x05` cursor, immediate 4→1 detach | **PASS** |
| **7. 20s Grace Window & `resume_token` Rotation** | Unexpected drop preserves monitor → token resumes & rotates → stale token rejected → auto-detach at `20.10 s` | **PASS** |
| **8. Per-IP PIN & Smart TV Pairing Rate Limits** | 5/60s PIN lockout + auto-rotation (`SEC-T13`); 4th TV pair blocked (`SEC-T16`) | **PASS** |
| **9. Live GUI Launch & `WM_CLOSE` Teardown** | Native `Start Second Screen.lnk` GUI launch → `WM_CLOSE` → 1 monitor, port `47890` closed, 0 lingering processes, 0 temp UI dirs | **PASS** |
| **10. Isolated Portable ZIP (`0.92 MB`) & Non-Interference** | Isolated `--self-test` PASS & `--bench-codecs` PASS (`h264_hw: true`, `avc1.42402A`, `5.66 ms` H.264); personal firewall & repo root untouched | **PASS** |

## 4. Clean-Room End-User Verification
- **Windows 11 Smart App Control + Stripped `PATH` (zero dev tools):** Verified locally via isolated Portable ZIP (`0.92 MB`) self-test and live `Start Second Screen.lnk` (`Start-SecondScreen.cmd` / `Launch-SecondScreen.ps1`) lifecycle with zero lingering processes, zero open ports, and zero temp UI leftovers.
- **Windows 10/11 Installer (`SecondScreen-v1.1.0-win64-setup.exe`) & Native `SecondScreen.exe`:** Verified automatically on every push and release tag by GitHub Actions `windows-latest` CI via 2-pass determinism build, standalone embedded-resource isolation check, clean-room silent install (`/VERYSILENT`) -> stripped-`PATH` `SecondScreen.exe --self-test` -> silent uninstall -> zero-leftover check.
