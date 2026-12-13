# Second Screen — User Guide

Use any iPad, Android tablet, phone, laptop, or Smart TV as an extended Windows 10/11 monitor over your local network or USB cable — with no app to install on your screen, no account, and zero background services left behind when you quit.

---

## 1. Installing & Launching on Windows

Download the latest release from [GitHub Releases](https://github.com/Rajatpuri7/second-screen/releases/latest):

### Option 1: Windows Installer (Recommended for Standard Windows 10 / 11 PCs)
1. Download and run **`SecondScreen-v1.0.0-win64-setup.exe`**.
   - Installs cleanly for your user account (no administrator prompt needed) and creates a **Second Screen** shortcut in the Start Menu.
   - Because open-source releases are unsigned, Windows SmartScreen may ask for confirmation on first run — click **More info -> Run anyway**.
2. Open **Second Screen** from the Start Menu.

### Option 2: Portable ZIP (Recommended for Windows 11 with Smart App Control Enabled)
1. Download and extract **`SecondScreen-v1.0.0-win64-portable.zip`** into any folder.
2. Double-click **`SecondScreen.exe`** for instant native launch — or double-click **`Start-SecondScreen.cmd`** if Windows 11 Smart App Control blocks unsigned executables.
   - `Start-SecondScreen.cmd` compiles and runs the engine in memory via Windows's Microsoft-signed `.NET Framework 4.8` runtime without weakening any Windows security policy.

### First-Time Prompts (Shown Only When Needed)
- **Virtual Display Driver:** If the yellow driver notice appears at the top of the window, click **Install Driver** and approve the Windows UAC prompt once. This installs the bundled SudoVDA virtual display driver so Windows can extend up to 3 independent displays.
- **Windows Firewall:** If the yellow firewall notice appears, click **Allow Access** and approve the Windows UAC prompt once. This adds a local-network rule strictly for ports `47890-47899` on Private and Domain networks without modifying your other firewall rules or opening Public Wi-Fi.

---

## 2. Three Ways to Connect a Screen

### Option A: Wi-Fi (Phones, Tablets, Laptops & All Wi-Fi-Only iPads)
1. Ensure your PC and screen are on the same Wi-Fi network (5 GHz recommended for lowest latency).
2. **One-tap QR pairing:** Point your phone or tablet camera at the QR code in Second Screen and open the link — your extended display starts automatically.
3. **Manual browser entry:** Open `http://<your-pc-ip>:47890` in Safari, Chrome, Edge, or Firefox, then enter the 4-digit **Room Code** shown on your PC (or tap **Request Access on PC** for one-click approval).
4. Works on modern browsers as well as older tablets (including iPads earlier than iOS 17.1) via automatic Dirty-Tile Canvas rendering.

### Option B: USB Cable (Low-Latency Wired Link)
- **Android phones and tablets:**
  1. Connect your device to your PC with a USB cable.
  2. Open **Settings -> Network & internet (or Connections) -> Hotspot & tethering -> USB tethering** and turn it on. Windows 10/11 recognizes Android USB tethering natively.
  3. Second Screen detects the wired link automatically and displays the wired address in the **USB Cable** row (`http://<usb-ip>:47890`). Open that address on your device (or click **Add Display** to view it).
  4. **Tip:** Keep your PC's Wi-Fi connected so normal internet traffic stays on Wi-Fi rather than your phone's cellular data plan.
  5. *(Optional for developers already using `adb reverse tcp:47890 tcp:47890`: Second Screen also serves the display client safely at `http://127.0.0.1:47890/screen` and `http://127.0.0.1:47890/?token=...`.)*
- **Cellular iPhones and iPads:**
  - USB tethering to Windows works when Apple's USB Ethernet driver (installed by the **Apple Devices** app or **iTunes for Windows**) is present. Turn on **Personal Hotspot -> Maximize Compatibility / USB**, keep PC Wi-Fi on, and open the detected wired address.
- **Wi-Fi-only iPads:**
  - Apple restricts USB tethering (Personal Hotspot) to Wi-Fi + Cellular models. Connect Wi-Fi-only iPads over 5 GHz Wi-Fi using Option A.

### Option C: Smart TV (1-Click PC Approval)
1. Open your Smart TV's built-in web browser.
2. Enter the short **Wi-Fi Address** shown on your PC — for example `http://192.168.1.50:47890` (or `http://192.168.1.50:47890/tv`). Using the direct IP address with `:47890` ensures reliable connections on LG webOS and Samsung Tizen TVs without depending on `.local` name lookup.
3. Press **OK / Enter** on your TV remote to select **Request Access**.
4. A 4-digit confirmation code appears on both your TV and your PC's **Pairing Request** banner. Confirm the codes match and click **Approve** on your PC.
5. **TV Remote Controls:** While streaming, press **Escape**, **Menu**, or **Back** on your remote to open the control drawer, use the arrow keys and **OK / Enter** to adjust settings (such as **Fullscreen** or **Disconnect**), and press **Escape / Back** again to return to full-screen view.

---

## 3. Arranging & Managing Displays on Your PC

- **Display Topology (Top Toolbar):** Switch between **Extend** (independent desktop workspace), **Mirror** (duplicate main screen), and **External Only**.
- **Drag-to-Arrange:** In the **Arrangement** well, drag any connected display around **This PC** to match your physical desk — mouse movement across edges updates immediately and flashes native Windows monitor numbers. You can also snap displays to **Left**, **Above**, **Right**, **Below**, or click **Auto** in the Inspector.
- **Identify Displays:** Click **Identify** in the toolbar (or press `Ctrl + Alt + I`) to briefly show large display numbers on every screen.
- **Orientation (`0° / 90° / 180° / 270°`):** Rotate any external display upright for vertical coding, chat, or reading. Touch and mouse input automatically align with the rotated display across all four angles.
- **Display Mode:**
  - **Auto (Recommended):** Delivers crisp desktop text immediately, uses hardware H.264 video during scrolling or video playback, and refines static text back to crisp full-color detail once motion stops.
  - **Smooth:** Keeps hardware H.264 video active continuously for video and motion-heavy work.
  - **Crisp:** Uses Dirty-Tile rendering continuously for razor-sharp documents, terminals, and code.
- **Sound Output (Sidebar):** Choose **PC**, **Screen**, or **Both**. Second Screen captures system playback audio only.
- **Window Follow & Clipboard Sync (Sidebar):** Enable **Window Follow** so newly launched apps open on whichever screen your cursor is on, and **Clipboard Sync** to share copied text across screens.
- **Blank PC Screen (Sidebar):** Click **Blank** (or press `Ctrl + Alt + B`) to turn off your main PC monitor while continuing to work on your external display. Move your mouse or press any key to wake your PC screen.
- **Light & Dark Appearance:** Click the sun/moon icon in the toolbar to switch between Light and Dark themes.

---

## 4. Controls & Gestures on Your Connected Screen

Once connected, your screen displays an unobstructed full-bleed Windows desktop with no permanent toolbars, gear icons, or telemetry overlays.

### Opening the Control Drawer
Tap the subtle edge handle centered on the left edge of the screen (it starts visible for 3 seconds when you connect, then fades to a quiet translucent handle so it never blocks your windows). On a keyboard or TV remote, press **Escape**, **Menu**, or **Back**.

The drawer gives you quick access to eight controls:
- **Fullscreen:** Enter or exit browser fullscreen mode (where supported by your browser).
- **Rotate:** Cycle the virtual display through `0°`, `90°`, `180°`, and `270°`.
- **Touch:** Toggle between interactive **Touch (On)** and **View Only**.
- **Mode:** Cycle between **Auto**, **Smooth**, and **Crisp**.
- **Sound:** Turn audio **On** or **Off** (always starts muted so mobile browsers never block playback; tap once to enable sound).
- **Keyboard:** Opens your phone or tablet's on-screen keyboard cleanly without disturbing or resetting the display.
- **Clipboard:**
  - **Copy from PC:** Copies the latest text from your Windows clipboard onto your phone or tablet — even over local HTTP.
  - **Paste here to send to PC + Send:** Paste text from your phone or tablet to send it straight to your Windows clipboard.
- **Disconnect:** Ends the session cleanly and detaches the virtual display from Windows right away.

### Multi-Touch Gestures
| Gesture | Action on Windows |
| :--- | :--- |
| **1-finger tap or drag** | Left-click, drag, and select strictly within this display (never jumps to your main PC monitor) |
| **2-finger tap** | Right-click cleanly with no long-press delay |
| **2-finger drag** | Smooth vertical and horizontal scrolling |
| **2-finger pinch / spread** | Zoom in and out |

---

## 5. PC Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl + Alt + M` | Move the active window to the next display |
| `Ctrl + Alt + I` | Flash native **Identify** numbers on all displays |
| `Ctrl + Alt + B` | Blank the primary PC screen |

---

## 6. Clean Disconnects, Brief Drops & Uninstalling

- **Explicit Disconnect or Quit:** Clicking **Disconnect** (on either your device or PC) or **Quit** (or closing the window) detaches virtual displays immediately (within 2 seconds), restores speaker settings, closes port `47890`, and exits with **zero** background processes, **zero** ghost monitors, and **zero** leftover temp files.
- **Brief Wi-Fi Interruptions (20-Second Grace Window):** If a tablet or TV briefly drops Wi-Fi or locks its screen, Second Screen pauses capture right away and preserves your virtual monitor layout for **20 seconds** so your open Windows apps stay in place while the browser auto-reconnects seamlessly. If the screen does not return within 20 seconds, the virtual display detaches automatically to keep GPU memory clean.
- **Uninstalling Second Screen:**
  - **App:** Use **Windows Settings -> Apps -> Installed apps -> Second Screen -> Uninstall** (or simply delete the folder if you used the Portable ZIP).
  - **Optional virtual display driver & firewall cleanup:** Right-click `driver\uninstall-driver.cmd` and choose **Run as administrator** (or run `driver\uninstall-driver.cmd --remove-cert` in an elevated Command Prompt if no other app uses SudoVDA and you also want to remove its test-signing certificate).

---

## 7. Security & Local-Network Privacy

- **Local Network Only:** Second Screen accepts connections strictly from local network and USB addresses, dropping non-local internet traffic at the socket layer before reading a single byte. There are no cloud accounts, external servers, or subscriptions.
- **Per-Launch Codes & Host Isolation:** Every launch generates a new 4-digit Room Code, 96-bit QR token, and 128-bit host token. Five incorrect codes within 60 seconds lock the device temporarily and rotate the Room Code automatically. Host controls and APIs accept requests exclusively from your PC itself.
- **Plain-HTTP Local-Network Boundary:** Second Screen uses plain HTTP on port `47890` so phones, tablets, and Smart TVs connect in one tap without untrusted certificate errors or custom root certificates. Because local HTTP traffic is not encrypted on the air, use Second Screen on trusted home, office, or wired USB networks — not shared public Wi-Fi (Windows Firewall rules apply only to Private and Domain profiles).

See [`SECURITY.md`](SECURITY.md) for full details.

---

## 8. Troubleshooting

- **My phone, tablet, or TV shows "This site can't be reached" (`ERR_CONNECTION_FAILED` / `ERR_CONNECTION_TIMED_OUT`):**
  1. Check for the yellow firewall banner at the top of Second Screen (which also detects when Windows defaulted your Wi-Fi to **Public**) and click **Allow Access**.
  2. **Match the exact Wi-Fi name and band** shown under **Connect a Display** (for example `2.4 GHz` vs `5 GHz`). Many dual-band fiber routers isolate 2.4 GHz and 5 GHz clients from each other — putting both devices on the same 5 GHz SSID gives the lowest latency and fixes cross-band blocks.
  3. **Bypass router AP / Client Isolation with Windows Mobile Hotspot:** If your router (or office/hotel Wi-Fi) blocks device-to-device traffic even on the same SSID, turn on **Windows Settings -> Network & internet -> Mobile hotspot**, connect your phone/tablet to your PC's hotspot, and open the **Mobile Hotspot** address (`http://192.168.137.1:47890`) shown in Second Screen.
  4. **On iPhone / iPad Chrome:** Allow **iOS Settings -> Privacy & Security -> Local Network -> Chrome** (or open the address in **Safari**, which is recommended on iOS).
  5. Make sure you included `:47890` at the end of the address (for example `http://192.168.1.50:47890`).
- **Windows 11 Smart App Control blocked `SecondScreen.exe` or the Setup Installer:**
  - Download the **Portable ZIP** (`SecondScreen-v1.0.0-win64-portable.zip`), extract it, and double-click **`Start-SecondScreen.cmd`**. It runs natively through Microsoft-signed `.NET Framework 4.8` without disabling Smart App Control.
- **No sound on my tablet or TV:**
  1. In Second Screen on your PC, set **Sound Output** to **Screen** or **Both**.
  2. On your connected screen, tap the left edge handle and tap **Sound** so it reads **On** (browsers require a user tap before playing audio).
- **Opening the mobile keyboard or rotating my browser window changed the view:**
  - Browser window resizing, address-bar hiding, and opening the on-screen keyboard scale smoothly in place without disconnecting or resetting your Windows display. To switch between portrait and landscape desktop layout, tap **Rotate** inside the drawer or choose an angle under **Orientation** on your PC.
- **USB tethering routed my PC's internet over mobile data:**
  - Leave your PC's Wi-Fi connected while USB tethering is active. If Windows still prefers the USB adapter for internet, set your Wi-Fi adapter's IPv4 Interface Metric lower than the USB adapter in Windows Network Adapter Properties.
