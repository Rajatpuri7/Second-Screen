# Contributing to Second Screen

Thank you for contributing to **Second Screen**. Please read our [Code of Conduct](CODE_OF_CONDUCT.md) and review [`ARCHITECTURE.md`](ARCHITECTURE.md) before opening a pull request.

## Engineering Standards

Every contribution must preserve these core invariants:

1. **Zero Runtime Dependencies & Sub-10 MB Ceiling:** All C# code under `src/` must compile cleanly with Windows's built-in `.NET Framework 4.8` compiler (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`) using strict **C# 5.0 syntax**, `/warn:4`, `/warnaserror+`, UTF-8 without BOM, and an `// SPDX-License-Identifier: MIT` header.
2. **Deterministic Reproducible Builds:** Repeated invocations of `build.ps1` must produce bit-for-bit identical `bin\SecondScreen.exe` SHA-256 digests.
3. **Calm, Restrained Interface:** Maintain native Light and Dark parity with zero visual clutter, zero emojis in UI chrome or user docs, and zero clipping across narrow and desktop viewports.
4. **Loopback-Isolated Security:** Host UI and `/api/*` endpoints must remain strictly loopback-only with cryptographic `X-Host-Token` verification, local-only `Content-Security-Policy`, and zero wildcard CORS. Never weaken the Layer-4 local-subnet gate.
5. **Zero Background Footprint:** Closing the host window must unplug all SudoVDA monitors, restore speaker state (never touching microphone capture devices), close port `47890`, and exit with zero lingering processes.
6. **Smart App Control Compatibility:** Keep both `SecondScreen.exe` and `Start-SecondScreen.cmd` (`Launch-SecondScreen.ps1`) working cleanly without requiring users to change Windows security policies.

## Local Build & Verification

```powershell
# 1. Deterministic build: bin\SecondScreen.exe & dist\SecondScreen-Portable-win64.zip (< 1 MB)
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1

# 2. Optional: also build the per-user Windows installer (requires Inno Setup 6)
powershell -NoProfile -ExecutionPolicy Bypass -File build.ps1 -BuildInstaller

# 3. Verify ABI struct sizes, embedded UI assets, and SudoVDA driver
powershell -NoProfile -ExecutionPolicy Bypass -File Launch-SecondScreen.ps1 --self-test

# 4. Benchmark DXGI capture, Dirty-Tile delta, and Hardware H.264 MFT + fMP4 muxer
powershell -NoProfile -ExecutionPolicy Bypass -File Launch-SecondScreen.ps1 --bench-codecs

# 5. Fast static hygiene & ISO/IEC 18004 QR regression check (matches GitHub Actions CI)
python -B tests\verify_all.py --qr-only

# 6. Full 11-gate live hardware & real-Edge CDP verification suite (writes temp screenshots)
python -B tests\verify_all.py --shot-dir $env:TEMP\ss_verify
```

## Pull Request Guidelines & Checklist

1. Fork the repository, create a topic branch from `main`, and use concise [Conventional Commits](https://www.conventionalcommits.org/) messages (`feat:`, `fix:`, `docs:`, `build:`, `test:`).
2. Keep pull requests focused and include a short summary of local test results.
3. **Outbound License:** By submitting a pull request, you agree that your contributions will be licensed under the project's [MIT License](LICENSE).
4. Note: `pip install pillow` is only needed if you regenerate `ui/secondscreen.ico` or `ui/icon-*.png` via `ui/generate_icons.py`.

- `build.ps1` passes with **0 errors and 0 warnings** and identical SHA-256 across 2 consecutive passes.
- `dist\SecondScreen-Portable-win64.zip` remains strictly under **10 MB** (target `< 2 MB`).
- `python -B tests\verify_all.py --qr-only` passes cleanly.
- Changes affecting capture, codecs, networking, driver lifecycle, or UI pass the full 11-gate `tests\verify_all.py` suite and leave 1 monitor and 0 lingering processes after exit.
- Do not commit compiled artifacts (`bin/`, `dist/`), `.lnk` shortcuts, logs, or screenshots containing personal network names (SSIDs) or hostnames.
