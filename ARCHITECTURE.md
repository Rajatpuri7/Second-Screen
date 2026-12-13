# Second Screen — System Architecture

**Second Screen** is a **sub-1 MB, zero-dependency, hardware-agnostic multi-display engine** for Windows 10/11. Every subsystem speaks directly to native Windows user-mode/COM APIs without Electron, Node.js, FFmpeg, or always-on background services.

```mermaid
flowchart LR
    subgraph Host["Windows 10/11 Host (SecondScreen.exe — 508.0 KB)"]
        VDA["SudoVDA UMDF Driver\nDirect User-Mode IOCTL\n(Up to 3 Dynamic Virtual Displays)"]
        TOPO["DisplayTopology\nQueryDisplayConfig / SetDisplayConfig\nExtend + Mirror Capture + DWM Identify HUD"]
        CAP["DxgiCapture x3\nIDXGIOutputDuplication + Zero-Copy VRAM Hook\n0°/90°/180°/270° + Partial Staging + Per-Monitor GDI"]
        ENC1["MfH264Encoder + Fmp4Muxer\nZero-Copy D3D11 VideoProcessor NV12 + HW MFT\n(Level 4.2 <= 1920x1152@60 + Live ABR + Warm MSE)"]
        ENC2["DirtyTileEncoder\nPartial CopySubresourceRegion + Cached JPEG Tiles\n(4 MCU-Aligned Strips, Crisp Static Settle)"]
        AUD["AudioStreamer\nWASAPI eRender Loopback\nPCM Float Decimation + IMA-ADPCM"]
        INP["InputInjector\nWin32 InjectTouchInput + 3/4-Finger Gestures\n+ Icon-Safe Pinch + Clipboard"]
        NET["NetServer (Raw TcpListener :47890)\nLoopback-Isolated Host API + X-Host-Token\nL4 CIDR Gate + allow-firewall.cmd + USB RNDIS/NCM"]
        UI["Split-View Host UI (900x620)\nMatte 2D Stage + ISO/IEC 18004 EC-M QR"]
    end

    subgraph Clients["Up to 3 Simultaneous Devices (Zero App Install PWA)"]
        C1["Slot 1\niPad / Tablet\n2000×1200 @ 60Hz"]
        C2["Slot 2\nSmart TV / Monitor\n1280×720 @ 60Hz"]
        C3["Slot 3\nPhone / Laptop\n1440×900 @ 60Hz"]
    end

    VDA --> TOPO
    TOPO --> CAP
    CAP --> ENC1
    CAP --> ENC2
    ENC1 --> NET
    ENC2 --> NET
    AUD --> NET
    NET --> INP
    NET <--> UI
    NET <--> C1
    NET <--> C2
    NET <--> C3
```

---

## Core Subsystems

### 1. Direct User-Mode Virtual Display Control (`SudoVdaDriver.cs`)
- Opens the `SudoVDA` user-mode Indirect Display Driver (`UMDF 2.25 / IddCx 1.2`) via `SetupDiGetClassDevsW` + `CreateFileW` (`{e5bcc234-1e0c-418a-a0d4-ef8b7501414d}`) with **zero runtime Administrator privileges**.
- Verifies protocol compatibility (`0.2.1`), maintains deterministic per-slot GUIDs (`Slot 1..3`), automatically switches newly arrived monitors from Windows 11's Clone default into independent Extended Desktop paths (`SDC_APPLY | SDC_TOPOLOGY_EXTEND`), enforces exact requested resolution via `ChangeDisplaySettingsExW`, and runs a UMDF driver watchdog heartbeat (`IOCTL_DRIVER_PING`) guaranteeing zero orphaned ghost monitors even on process termination.

### 2. Multi-Monitor 2D Arrangement, Mirror & Native Identify HUD (`DisplayTopology.cs`)
- Supports free-form magnetic 2D drag-and-drop, directional presets (`Left`, `Above`, `Right`, `Below`), per-display `0°/90°/180°/270°` orientation, and live **Mirror** capture (`This PC` directly via DXGI with virtual monitors cleanly detached and restored seamlessly on **Extend**) with connected-graph validation (`EnsureAllConnected`) before calling `SetDisplayConfig`.
- Spawns restrained native Win32 DWM rounded translucent `Identify` overlays (`SecondScreenIdentifyHUD`) across every physical and virtual display simultaneously, then smoothly alpha-fades and destroys every HWND.

### 3. Per-Display Capture, Decoupled Cursor & Zero-Copy Dual Codecs (`DxgiCapture.cs`, `MfH264Encoder.cs`, `DirtyTileEncoder.cs`, `StreamSession.cs`)
- **Hardware-Decoupled Cursor (`0x05`):** Cursor coordinates are never painted into `_frameBuf` and cursor-only updates (`LastPresentTime == 0 && AccumulatedFrames == 0`) never trigger full-frame copies. Instead, 6-byte binary packets (`[0x05][u16 x][u16 y][u8 visible]`) drive a crisp white client vector SVG cursor overlay.
- **Per-Monitor Mixed-DPI Safety & Zero-Copy Capture (`DxgiCapture.cs`):** Shares the D3D11 device with `MfH264Encoder` via `CaptureWithGpuHook` (`~0.1 ms` GPU texture hook, zero CPU bytes read back during H.264 streaming), uses partial `CopySubresourceRegion` staging transfers when upright dirty regions are `< 50%` of the frame and the CPU framebuffer is fresh, and enforces `SetThreadDpiAwarenessContext(-4)` + per-monitor `CreateDCW` + `BitBlt` on the GDI fallback so mixed-DPI monitors never bleed across virtual displays.
- **Dirty-Tile Adaptive Delta Codec (`0x02`):** Unions DXGI `GetFrameMoveRects` destination/source bounds with `GetFrameDirtyRects` (transformed from raw unrotated scanout coordinates into upright `0°/90°/180°/270°` desktop space alongside `Parallel.For` pixel un-rotation) and encodes changed regions with pre-allocated worker streams and 4 MCU-aligned JPEG strips (`0.44 ms` for a `256×128` tile, `3.97 ms` full `1920×1080` frame in `--bench-codecs`).
- **Zero-Copy D3D11 GPU Hardware H.264 MFT (`0x01` / `0x03`):** Borrows `DxgiCapture`'s D3D11 device via `IMFDXGIDeviceManager`, runs GPU `ID3D11VideoProcessorBlt` BGRA→NV12 into a 3-slot `MFCreateDXGISurfaceBuffer` VRAM ring, binds an adapter-LUID matched hardware MFT via `MFTEnum2` (`5.10 ms` mean `1920×1080` encode in `--bench-codecs`), caps Constrained Baseline + Level 4.2 (`MF_MT_MPEG2_PROFILE=66`, `MF_MT_MPEG2_LEVEL=42`) whenever `macroblocks <= 8,704` and `macroblocks * fps <= 522,240` (`<= 1920×1152 @ 60 Hz` emits `avc1.42402A` on QSV and `avc1.42C02A` on CPU fallback for broad mobile hardware decoder support), dynamically scales bitrate (`6–18 Mbps` USB-C, `2.5–14 Mbps` Wi-Fi) from live ACK RTT/jitter/drops, and keeps `MediaSource` warm across `Auto` static settle so resuming video motion starts without destroying the client's hardware decoder.

### 4. Native Win32 Multi-Touch, Mic-Safe Audio, Universal Clipboard & Loopback Security (`InputInjector.cs`, `AudioStreamer.cs`, `NetServer.cs`, `HubController.cs`)
- **Multi-Touch & Special Keys:** Injects genuine Win32 multi-touch contacts (`InitializeTouchInjection` / `InjectTouchInput` with zeroed raw geometry, `POINTER_FLAG_CANCELED = 0x8000`, and monitor-clamped contact boxes), handles 3-/4-finger Windows 11 shell gestures, guards desktop `Progman`/`WorkerW` views against Ctrl+Wheel icon zooming, sets `KEYEVENTF_EXTENDEDKEY` for navigation/arrow/Win keys, and injects atomic `Ctrl+C/V/Z/Y` shortcuts under Per-Monitor v2 DPI awareness.
- **Two-Sided Mic-Safe Audio:** WASAPI `eRender`-only loopback (never touches `eCapture` microphone) with `WAVEFORMATEXTENSIBLE` PCM float detection and >48 kHz decimation, chunked strictly `<= 2048` frames per IMA-ADPCM packet, with automatic `AUDCLNT_E_DEVICE_INVALIDATED` Bluetooth hot-swap recovery, two-sided host↔client subscription sync + one-tap client **Tap for Sound** unlock, and automatic speaker-mute restore on disconnect or quit.
- **Bidirectional Universal Clipboard:** Event-driven `GetClipboardSequenceNumber()` host→client push paired with client Sidecar Copy/Paste sync and echo suppression.
- **Loopback-Isolated Security & Non-Admin Firewall Diagnostics:** Enforces a Layer-4 local-subnet CIDR gate before reading a single byte and a 10s total wall-clock handshake deadline. On LAN peers, `GET /` serves only the display client, while host control routes (`/index.html`, `/ws/control`, `/api/*`) enforce loopback validation (`403` on LAN), omit wildcard CORS, and require a per-launch 128-bit cryptographic `X-Host-Token` on all `GET` and `POST /api/*` routes. Non-admin registry probing (`< 5 ms`) detects Windows Defender Firewall blocks and invokes readable single-flight [`driver/allow-firewall.cmd`](driver/allow-firewall.cmd) to enable scoped `LocalSubnet` LAN/USB access and set USB tethering interface metric `500`.
