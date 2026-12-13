# Second Screen — User Guide

Use any iPad, Android tablet, phone, laptop, or Smart TV as an extended Windows 10/11 monitor over your local network or USB cable — with no app to install on your screen, no account, and zero background services left behind when you quit.

---

## 1. Installing & Launching on Windows

Download the latest release from [GitHub Releases](https://github.com/Rajatpuri7/Second-Screen/releases/latest):

### Option 1: Windows Installer (Recommended for Standard Windows 10 / 11 PCs)
1. Download and run **`SecondScreen-v1.1.0-win64-setup.exe`**.
   - Installs cleanly for your user account (no administrator prompt needed) and creates a **Second Screen** shortcut in the Start Menu.
   - Because open-source releases are unsigned, Windows SmartScreen may ask for confirmation on first run — click **More info -> Run anyway**. *(If Windows 11 Smart App Control blocks the installer without a "Run anyway" option, download Option 2 below instead.)*
2. Open **Second Screen** from the Start Menu.

### Option 2: Portable ZIP (Recommended for Windows 11 with Smart App Control Enabled)
1. Download **`SecondScreen-v1.1.0-win64-portable.zip`**. If Smart App Control is active, right-click the `.zip`, choose **Properties**, check **Unblock**, and click **OK** before extracting.
2. Extract the archive into any folder and double-click **`SecondScreen.exe`** for instant native launch — or double-click **`Start-SecondScreen.cmd`** if Windows 11 Smart App Control blocks unsigned executables.
   - `Start-SecondScreen.cmd` compiles and runs the engine in memory via Windows's Microsoft-signed `.NET Framework 4.8` runtime without weakening any Windows security policy.

### First-Time Prompts (Shown Only When Needed)
- **Virtual Display Driver:** If the yellow driver notice appears at the top of the window, click **Install Driver** and approve the Windows UAC prompt once. This installs the bundled SudoVDA virtual display driver (along with its Code-Signing-only certificate `CN=sudovda@su.mk`, see [`SECURITY.md`](SECURITY.md)) and adds local-network firewall rules so Windows can extend up to 3 independent displays.
- **Windows Firewall:** If the yellow firewall notice appears, click **Allow Access** and approve the Windows UAC prompt once. This runs `driver/allow-firewall.cmd` to add inbound local-subnet rules strictly for TCP `47890-47899` (`Private,Domain` LAN + wired USB local-subnet) and UDP `47891` / `5353` (`Private,Domain` only), switches matched USB tethering adapters to **Private** so offline wired tethering is not blocked, and sets USB interface metric `500` so your PC keeps internet traffic on Wi-Fi/Ethernet. *(Never switches a Public Wi-Fi network to Private automatically; if Windows marked trusted home Wi-Fi as Public, switch it in Windows Settings -> Network & internet -> Wi-Fi.)*

---

## 2. Three Ways to Connect a Screen

### Option A: Wi-Fi (Phones, Tablets, Laptops & All Wi-Fi-Only iPads)
1. Ensure your PC and screen are on the same Wi-Fi network (5 GHz recommended for lowest latency).
2. **One-tap QR pairing:** Point your phone or tablet camera at the QR code in Second Screen and open the link — your extended display starts automatically.
3. **Manual browser entry:** Open `http://<your-pc-ip>:47890` in Safari, Chrome, Edge, or Firefox, then enter the 4-digit **Room Code** shown on your PC (or tap **Request Access on PC** for one-click approval).
4. Works on modern browsers as well as older tablets (including iPads on iOS 15.0–17.0) via automatic adaptive Canvas tile rendering.

### Option B: USB Cable (Plug-and-Play Wired Link, Zero Developer Settings)
- **Android phones and tablets:**
  1. Connect your Android phone or tablet to your PC using a USB data cable (no Developer Options or USB Debugging needed).
  2. On your Android device, open **Settings -> Network & internet (or Connections / Connection & sharing) -> Hotspot & tethering -> USB tethering** and turn it **ON**. *(Windows 10/11 includes the USB tethering network driver natively.)*
  3. Second Screen detects the wired adapter automatically, prioritizes the USB QR code and link (`http://<usb-ip>:47890`) with a **USB / Wi-Fi** toggle if both are active, and shows an interactive **Setup Guide** button right on the **USB Cable** row.
  4. *(First time only)* If the yellow banner warns about firewall or Public USB network rules, click **Allow Access** once and approve the Windows UAC prompt. Second Screen opens the scoped local-subnet wired port, marks only the USB tethering adapter as **Private** so wired streaming works completely offline (even with Wi-Fi turned off), and sets USB interface metric `500` so your PC never routes normal internet traffic over your phone or tablet.
  5. Scan the USB QR code in Chrome (or enter the `http://<usb-ip>:47890` link into your tablet's browser). If Android/Chrome mentions "No internet", ignore that warning and proceed — your PC and tablet talk directly over the USB cable.
  6. *(Optional)* Once connected, open the left control drawer and tap **Add to Home Screen** (or save a bookmark in Chrome) so next time you plug in and turn on USB tethering, one tap opens your second display without re-scanning the QR code.
- **Cellular iPhones and iPads:**
  - USB tethering to Windows works when Apple's USB Ethernet driver (installed by the **Apple Devices** app or **iTunes for Windows**) is present. Turn on **Personal Hotspot -> Maximize Compatibility / USB**, keep PC Wi-Fi on, and open the detected wired address.
- **Wi-Fi-only iPads:**
  - Apple restricts USB tethering (Personal Hotspot) to Wi-Fi + Cellular models. Connect Wi-Fi-only iPads over 5 GHz Wi-Fi using Option A.

### Option C: Smart TV (1-Click PC Approval)
1. Open your Smart TV's built-in web browser.
2. Enter the **Wi-Fi** address with `/tv` at the end — for example `http://192.168.1.50:47890/tv`. Using the direct IP address and `/tv` ensures reliable connections across LG webOS, Samsung Tizen, Android TV, and other TV browsers without relying on `.local` name lookup.
3. Press **OK / Enter** on your TV remote to select **Request Access**.
4. A 4-digit confirmation code appears on both your TV and your PC's **Smart TV wants to connect** banner. Confirm the codes match and click **Approve** on your PC.
5. **TV Remote Controls:** While streaming, press **Escape**, **Menu**, or **Back** on your remote to open the control drawer, use the arrow keys and **OK / Enter** to adjust settings (such as **Fullscreen** or **Disconnect**), and press **Escape / Back** again to return to full-screen view.

---

## 3. Arranging & Managing Displays on Your PC

- **Display Topology (Top Toolbar):** Switch between **Extend** (up to 3 independent virtual extended workspaces), **Mirror** (live mirrors `This PC` onto your connected screen(s) at your PC's crisp native resolution without changing laptop scaling or leaving extra desktop space off-screen), and **External Only**.
- **Drag-to-Arrange:** In **Extend** mode, drag any connected display around **This PC** in the **Arrangement** stage to match your physical desk — mouse movement across edges updates immediately and flashes native Windows monitor numbers. You can also snap displays to **Left**, **Above**, **Right**, **Below**, or click **Auto** in the Inspector.
- **Pause / Extend Display:** Click **Pause** on any connected display card to temporarily detach its virtual monitor and show a dark **Display Paused** standby screen on your tablet; click **Extend** on Windows (or **Wake Display** on the tablet) to bring it right back.
- **Identify Displays:** Click **Identify** in the toolbar (or press `Ctrl + Alt + I`) to briefly show large display numbers on every screen.
- **Orientation (`0° / 90° / 180° / 270°`):** In **Extend** mode, rotate any external display upright for vertical coding, chat, or reading. Touch and mouse input automatically align with the rotated display across all four angles.
- **Display Mode:**
  - **Auto (Recommended):** Delivers crisp desktop text immediately, uses GPU hardware H.264 video with adaptive bitrate control during scrolling, dragging, or video playback, and switches static text back to sharp high-detail tiles once motion stops.
  - **Smooth:** Keeps hardware H.264 video active continuously for video and motion-heavy work.
  - **Crisp:** Uses adaptive Canvas tile rendering continuously for sharp documents, terminals, and code.
- **Preferences (Collapsible Section in Left Sidebar):** Expand **Preferences** to configure:
  - **Sound Output (`PC`, `Screen`, `Both`):** Second Screen captures system playback audio only (`Screen` routes cleanly to your tablet/TV speakers with zero local echo; `Both` plays on both devices, though Windows OS loopback buffering introduces an inherent ~30–50 ms offset relative to the laptop speakers).
  - **Window Follow:** Automatically bring newly launched windows onto your cursor's active display.
  - **Clipboard Sync:** Bidirectional plain-HTTP text clipboard sync between Windows and connected screens.
  - **Blank PC Screen (`Ctrl + Alt + B`):** Put physical monitors to sleep for passive viewing on your external screen; any mouse movement, keyboard input, or touch wakes the displays.
- **Light & Dark Appearance:** Click the sun/moon icon in the toolbar to switch between Light and Dark themes.

---

## 4. Controls & Gestures on Your Connected Screen

Once connected, your screen displays an unobstructed full-bleed Windows desktop with no permanent toolbars, gear icons, or telemetry overlays.

### Opening the Control Drawer
Tap the subtle edge handle centered on the left edge of the screen (it starts visible for 3 seconds when you connect, then fades to a quiet translucent handle so it never blocks your windows). On a keyboard or TV remote, press **Escape**, **Menu**, or **Back**.

The drawer gives you quick access to display, input, clipboard, and shortcut controls:
- **Fullscreen:** Enter or exit browser fullscreen mode (and automatically snap the virtual monitor aspect ratio in Extend mode to remove top/bottom letterboxing bars; on iPhone/iPad Safari, tap **Share -> Add to Home Screen** and open the icon for full-screen display mode).
- **Rotate:** Cycle the virtual display through `0°`, `90°`, `180°`, and `270°` in Extend mode.
- **Touch:** Cycle between Windows **Native** multi-touch, **Trackpad**, and **View Only**.
- **Mode:** Cycle between **Auto**, **Smooth**, and **Crisp**.
- **Sound:** Turn audio **On** or **Off** (always starts muted so mobile browsers never block playback; if host Sound Output is set to Screen or Both before you touch the screen, tap **Sound** or the top **Tap for Sound** pill once to unlock audio).
- **Keyboard:** Opens your phone or tablet's on-screen keyboard cleanly without disturbing or resetting the display.
- **Fit Screen:** Snaps the virtual extended monitor resolution cleanly to match your browser/tablet aspect ratio (eliminates black bars).
- **Clipboard:**
  - **Copy from PC:** Copies the latest text from your Windows clipboard onto your phone or tablet — even over local HTTP.
  - **Paste here to send to PC + Send:** Paste text from your phone or tablet to send it straight to your Windows clipboard.
- **Add to Home Screen:** Saves Second Screen as a 1-tap full-screen shortcut on supported Android and iPadOS/iOS browsers so you never need to re-scan QR codes.
- **Disconnect:** Ends the session cleanly and detaches the virtual display from Windows right away.

### Multi-Touch Gestures
| Gesture | Action on Windows |
| :--- | :--- |
| **1-finger tap or drag** | Native Windows touch press, tap, selection, and window drag strictly within this display |
| **2-finger tap** | Clean right-click (or two-finger scroll/pinch zoom with desktop icon zoom protection) |
| **2-finger drag / pinch** | Smooth vertical and horizontal scrolling, and in-app pinch zoom |
| **3-finger swipe up / down** | Open Task View (`Win + Tab`) / Show Desktop (`Win + D`) |
| **3-finger swipe left / right** | Switch between open apps |
| **4-finger swipe left / right** | Switch Windows virtual desktops |
| **4-finger tap** | Open Windows Quick Settings (`Win + A`) |

---

## 5. PC Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl + Alt + M` | Move the active window to the next display |
| `Ctrl + Alt + I` | Flash native **Identify** numbers on all displays |
| `Ctrl + Alt + B` | Sleep physical monitors (move mouse or press any key to wake) |

---

## 6. Clean Disconnects, Brief Drops & Uninstalling

- **Explicit Disconnect or Quit:** Clicking **Disconnect** (on either your device or PC) or **Quit** (or closing the window) detaches virtual displays immediately (within 2 seconds), restores PC speaker mute settings if audio was routed to the screen, closes port `47890`, removes the temporary browser UI directory, and exits with **zero** background processes and **zero** ghost monitors. *(Only a bounded diagnostic log `%TEMP%\SecondScreen.log` is retained between runs for startup troubleshooting.)*
- **Brief Wi-Fi Interruptions (20-Second Grace Window):** If a tablet or TV briefly drops Wi-Fi or locks its screen, Second Screen pauses capture right away and preserves your virtual monitor layout for **20 seconds** so your open Windows apps stay in place while the browser auto-reconnects. If the screen does not return within 20 seconds, the virtual display detaches automatically to keep GPU memory clean.
- **Uninstalling Second Screen:**
  1. *(Optional, run **before** uninstalling or deleting the app folder)* To also remove the SudoVDA virtual display driver and Second Screen firewall rules, right-click `driver\uninstall-driver.cmd` (default Installer path: `%LOCALAPPDATA%\Programs\Second Screen\driver\uninstall-driver.cmd`) and choose **Run as administrator**. Pass `--remove-cert` in an elevated Command Prompt only if no other app uses SudoVDA and you also want to remove its test-signing certificate.
  2. **Remove the app:** Use **Windows Settings -> Apps -> Installed apps -> Second Screen -> Uninstall** (or delete the folder if you used the Portable ZIP).

---

## 7. Security & Local-Network Privacy

- **Local Network Only:** Second Screen accepts connections strictly from local network and USB addresses, dropping non-local internet traffic at the socket layer before reading a single byte. There are no cloud accounts, external servers, or subscriptions.
- **Per-Launch Codes & Host Isolation:** Every launch generates a new 4-digit Room Code, 96-bit QR token, and 128-bit host token. Five incorrect codes within 60 seconds lock the device temporarily and rotate the Room Code automatically (with an additional global limit across multiple addresses). Host controls and APIs accept requests exclusively from your PC itself.
- **Plain-HTTP Local-Network Boundary:** Second Screen uses plain HTTP on port `47890` so phones, tablets, and Smart TVs connect in one tap without untrusted certificate errors or custom root certificates. Because local HTTP traffic (including synced clipboard text and input) is not encrypted on the air, use Second Screen on trusted home, office, or wired USB networks — not shared public Wi-Fi (Windows Firewall rules apply only to Private and Domain profiles).

See [`SECURITY.md`](SECURITY.md) for full details.

---

## 8. Troubleshooting

- **My phone, tablet, or TV shows "This site can't be reached" (`ERR_CONNECTION_FAILED` / `ERR_CONNECTION_TIMED_OUT`):**
  1. Check for the yellow firewall banner at the top of Second Screen and click **Allow Access**. If Windows marked your home or office Wi-Fi as **Public**, switch it to **Private** under **Windows Settings -> Network & internet -> Wi-Fi -> Network profile type** (never switch shared public Wi-Fi to Private).
  2. **Match the exact Wi-Fi name and band** shown under **Connect a Display** (when available, e.g., `2.4 GHz` vs `5 GHz`). Many dual-band fiber routers isolate 2.4 GHz and 5 GHz clients from each other — putting both devices on the same 5 GHz SSID gives the lowest latency and fixes cross-band blocks.
  3. **Bypass router AP / Client Isolation with Windows Mobile Hotspot:** If your router (or office/hotel Wi-Fi) blocks device-to-device traffic even on the same SSID, turn on **Windows Settings -> Network & internet -> Mobile hotspot**, connect your phone/tablet to your PC's hotspot, and open the **Mobile Hotspot** address (`http://192.168.137.1:47890`) shown under **Connection** or **Add Display**.
  4. **On iPhone / iPad Chrome:** Allow **iOS Settings -> Privacy & Security -> Local Network -> Chrome** (or open the address in **Safari**, which is recommended on iOS).
  5. Make sure you included `:47890` at the end of the address (for example `http://192.168.1.50:47890`).
- **Windows 11 Smart App Control blocked `SecondScreen.exe` or the Setup Installer:**
  - Download the **Portable ZIP** (`SecondScreen-v1.1.0-win64-portable.zip`), right-click the `.zip` -> **Properties -> Unblock -> OK**, extract it, and double-click **`Start-SecondScreen.cmd`**. It runs natively through Microsoft-signed `.NET Framework 4.8` without disabling Smart App Control.
- **USB tethering link shows "No internet" or refuses to load offline:**
  - Turn Wi-Fi off or leave it on as you prefer, make sure **USB tethering** is **On** on your phone/tablet, and click **Allow Access** once on the yellow banner inside Second Screen on your PC (runs `driver/allow-firewall.cmd`, sets only the USB tethering adapter to **Private**, and assigns interface metric `500`). Note that you may also see a harmless system browser warning saying "No internet" — open the exact `http://<usb-ip>:47890` link directly over USB.
- **No sound on my tablet or TV:**
  1. In Second Screen on your PC, open **Preferences** and set **Sound Output** to **Screen** or **Both** (or tap **Sound** in the client drawer to automatically route **Both**).
  2. On your connected screen, tap the top **Tap for Sound** pill (or open the left control drawer and tap **Sound**) once so it switches to **On** (mobile browsers block audio until a user tap unlocks the page). Note: use **Screen** if you hear echo between laptop and tablet speakers in **Both** mode.
- **Opening the mobile keyboard or rotating my browser window changed the view:**
  - Browser window resizing, address-bar hiding, and opening the on-screen keyboard scale smoothly in place without disconnecting or resetting your Windows display. To switch between portrait and landscape desktop layout, tap **Rotate** inside the drawer or choose an angle under **Orientation** on your PC.
- **USB tethering routed my PC's internet over mobile data:**
  - Leave your PC's Wi-Fi connected while USB tethering is active. If Windows still prefers the USB adapter for internet, set your Wi-Fi adapter's IPv4 Interface Metric lower than the USB adapter in Windows Network Adapter Properties.
