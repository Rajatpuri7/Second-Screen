# Security Policy

## Supported Versions

Security fixes are released for the latest minor version on the `main` branch.

| Version | Supported |
| :--- | :--- |
| `1.0.x` | Yes |

## Reporting a Vulnerability

Do **not** open a public GitHub issue for security vulnerabilities.

Instead, report vulnerabilities privately through [GitHub Private Vulnerability Reporting](https://github.com/Rajatpuri7/second-screen/security/advisories/new). Include:

- A clear description of the vulnerability and its impact.
- Step-by-step reproduction instructions or a proof-of-concept.
- Affected version, Windows build, and network configuration.

You can expect an initial acknowledgment within 72 hours and coordinated disclosure once a fix is verified and released.

---

## Security Architecture & Trust Boundaries

Second Screen is designed strictly for **trusted local networks** (home Wi-Fi, office LAN, Windows Mobile Hotspot, or direct USB tethering). It uses zero cloud relays, zero external accounts, and zero telemetry.

### Controls Enforced by Default

1. **Socket-Level Local-Subnet Gate:** Incoming TCP connections from non-local / routable internet IP addresses are dropped before reading a single byte. Only RFC 1918 private IPv4 ranges (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`), link-local (`169.254.0.0/16`, `fe80::/10`), ULA IPv6 (`fc00::/7`), and loopback (`127.0.0.1`, `::1`) are accepted.
2. **Loopback-Isolated Host Control Plane:** All host UI and management APIs (`/`, `/api/*`, `/ws/control`) bind strictly to loopback validation (`403` on LAN), omit wildcard CORS headers, validate `Origin` and `Host` headers against DNS rebinding, and require a per-launch 128-bit cryptographic `X-Host-Token`.
3. **Per-Launch Pairing & Brute-Force Protection:** Every launch generates a fresh 96-bit QR session token and rotatable 4-digit Room Code. Five failed Room Code attempts within 60 seconds trigger a per-IP lockout and automatic Room Code rotation. Smart TV pairing requests require explicit 1-click PC approval and are rate-limited.
4. **Strict Browser Headers:** Every HTTP response sets a strict `Content-Security-Policy`, `X-Frame-Options: DENY`, `X-Content-Type-Options: nosniff`, `Referrer-Policy: no-referrer`, and `Cache-Control: no-store`.
5. **Scoped Firewall Rules & Clean Teardown:** Clicking **Allow Access** creates inbound rules strictly scoped to `LocalSubnet` on ports `47890-47899` (TCP) and `47891`/`5353` (UDP) for `Private` and `Domain` profiles only—never `Public`. Quitting detaches all virtual displays, closes port `47890`, and leaves zero background services running.
6. **Playback-Only Audio:** Audio streaming uses WASAPI render loopback (`eRender`) only and never opens microphone capture devices.

### Known Boundary: Plain HTTP on Local Networks

Second Screen serves plain HTTP/WebSocket traffic on port `47890` so phones, tablets, and Smart TVs connect in one tap without installing custom root certificates or clicking past browser TLS warnings.

**Implication:** Video frames, input events, and synced clipboard text are **not encrypted in transit over Wi-Fi**. Do not use Second Screen on untrusted shared networks (cafes, hotels, airports, or shared dorm/guest Wi-Fi). On shared networks, use direct USB tethering or a private WPA2/WPA3 Windows Mobile Hotspot instead.

---

## Bundled Third-Party Binaries & Driver Certificate Transparency

To provide zero-terminal virtual display setup on Windows 10/11, Second Screen bundles two unmodified third-party components in `driver/`:

| File | Origin | Version | SHA-256 |
| :--- | :--- | :--- | :--- |
| `driver/SudoVDA.dll` | [SudoMaker/SudoVDA](https://github.com/SudoMaker/SudoVDA) | `1.10.9.289` | `47ee263cb5de9382c6630a2d7f3dafec4a49419f953beec869ca5dd0c460ff63` |
| `driver/SudoVDA.inf` | [SudoMaker/SudoVDA](https://github.com/SudoMaker/SudoVDA) | `1.10.9.289` | `ad69ac682756f0cf339b081fac7e6e8159fdf2ca01ca69df8945c7246c286925` |
| `driver/sudovda.cat` | [SudoMaker/SudoVDA](https://github.com/SudoMaker/SudoVDA) | `1.10.9.289` | `2f9189de5604bec9d86f51640cc540639e394d9ad0f8e689129375e95f2d22f8` |
| `driver/sudovda.cer` | [SudoMaker/SudoVDA](https://github.com/SudoMaker/SudoVDA) | `CN=sudovda@su.mk` | `6accdcd519f6179d967db4eaa20ecf25a732ba30e87f4cffebc768b2c13c9007` |
| `driver/nefconc.exe` | [nefarius/nefcon](https://github.com/nefarius/nefcon) | `1.12.0.0` | `9dba1f1a9e2b21843c4a0ca6c6ffa9e747250dd6e42c8c14325ca069ad43ea8f` |

**Driver certificate note:** SudoVDA is an open-source user-mode Indirect Display Driver (UMDF/IddCx) signed with SudoMaker's self-signed certificate (`CN=sudovda@su.mk`, SHA-1 thumbprint `3C918FC73525AD8B1521B6DB26B71F694277CC49`). When you click **Install Driver** and approve Windows UAC, `driver/install-driver.cmd` installs this certificate into the local machine `Root` and `TrustedPublisher` stores so Windows allows the driver to load.

To remove the virtual display driver and Second Screen firewall rules at any time, run `driver\uninstall-driver.cmd` as Administrator. To also remove the SudoVDA certificate (only if no other application such as Apollo uses SudoVDA), run:

```cmd
driver\uninstall-driver.cmd --remove-cert
```

---

## Verifying Release Checksums

Every GitHub Release includes `SHA256SUMS.txt` generated directly by GitHub Actions CI. Before running a downloaded release, verify its SHA-256 hash in PowerShell:

```powershell
Get-FileHash .\SecondScreen-v1.0.0-win64-portable.zip -Algorithm SHA256
Get-Content .\SHA256SUMS.txt
```

Note: Open-source releases are currently unsigned. Because `SecondScreen.exe` is deterministically compiled from source by `build.ps1`, you can also verify bit-for-bit reproducibility locally using Windows's built-in `.NET Framework 4.8` compiler.
