// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SecondScreen
{
    internal sealed class DisplayInfo
    {
        public string Id;
        public string GdiName;
        public int Number;
        public string Name;
        public bool IsPrimary;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public string Side;
        public uint ColorRef; // 0x00BBGGRR for Win32 GDI
    }

    internal sealed class DisplayTopology
    {
        private static int _identifySeq = 0;
        private readonly object _lock = new object();
        private readonly HashSet<IntPtr> _seenWindows = new HashSet<IntPtr>();
        private IntPtr _winEventHook = IntPtr.Zero;
        private Win32.WinEventDelegate _winEventDelegate;

        public volatile bool FollowCursor = true;
        public string CurrentTopologyMode = "extend";

        // Restrained Apple HIG accents in Win32 COLORREF (0x00BBGGRR):
        // Primary: Neutral Graphite (#48484A), External Displays: Apple Blue (#0A84FF)
        public static readonly uint[] SlotColorRefs = new uint[] { 0x004A4848, 0x00FF840A, 0x00FF840A, 0x00FF840A };

        private static void ResolveUprightSize(string gdi, Win32.DISPLAYCONFIG_SOURCE_MODE sm, uint targetRot, out int w, out int h)
        {
            if (!string.IsNullOrEmpty(gdi))
            {
                Win32.DEVMODE dm = new Win32.DEVMODE();
                dm.dmSize = (ushort)Marshal.SizeOf(typeof(Win32.DEVMODE));
                if (Win32.EnumDisplaySettingsW(gdi, -1, ref dm) && dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
                {
                    w = (int)dm.dmPelsWidth;
                    h = (int)dm.dmPelsHeight;
                    return;
                }
            }
            bool swapped = (targetRot == 2 || targetRot == 4);
            w = swapped ? (int)sm.height : (int)sm.width;
            h = swapped ? (int)sm.width : (int)sm.height;
        }

        public List<DisplayInfo> QueryActiveDisplays(Dictionary<string, string> gdiToLabel, Dictionary<string, int> gdiToSlot)
        {
            List<DisplayInfo> list = new List<DisplayInfo>();
            uint pc, mc;
            if (Win32.GetDisplayConfigBufferSizes(Win32.QDC_ONLY_ACTIVE_PATHS, out pc, out mc) != 0 || pc == 0)
                return list;

            Win32.DISPLAYCONFIG_PATH_INFO[] paths = new Win32.DISPLAYCONFIG_PATH_INFO[pc];
            Win32.DISPLAYCONFIG_MODE_INFO[] modes = new Win32.DISPLAYCONFIG_MODE_INFO[mc];
            if (Win32.QueryDisplayConfig(Win32.QDC_ONLY_ACTIVE_PATHS, ref pc, paths, ref mc, modes, IntPtr.Zero) != 0)
                return list;

            // Map each unique source mode to its GDI device name
            HashSet<uint> seenSources = new HashSet<uint>();
            DisplayInfo primary = null;

            for (int i = 0; i < pc; i++)
            {
                uint mIdx = paths[i].sourceInfo.modeInfoIdx;
                if (mIdx >= mc || modes[mIdx].infoType != Win32.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE) continue;
                if (!seenSources.Add(mIdx)) continue;

                Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME sn = new Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                sn.header.type = Win32.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                sn.header.size = (uint)Marshal.SizeOf(typeof(Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                sn.header.adapterId = paths[i].sourceInfo.adapterId;
                sn.header.id = paths[i].sourceInfo.id;
                string gdi = (Win32.DisplayConfigGetDeviceInfo(ref sn) == 0 && !string.IsNullOrEmpty(sn.viewGdiDeviceName))
                    ? sn.viewGdiDeviceName : ("DISPLAY" + (i + 1));

                Win32.DISPLAYCONFIG_SOURCE_MODE sm = modes[mIdx].sourceMode;
                bool isPrim = (sm.posX == 0 && sm.posY == 0);
                int effW, effH;
                ResolveUprightSize(gdi, sm, paths[i].targetInfo.rotation, out effW, out effH);
                DisplayInfo di = new DisplayInfo();
                di.GdiName = gdi;
                di.IsPrimary = isPrim;
                di.X = sm.posX;
                di.Y = sm.posY;
                di.Width = effW;
                di.Height = effH;

                int slotIdx = 0;
                bool hasSlot = false;
                string lbl = null;
                if (gdiToLabel != null)
                {
                    lock (gdiToLabel)
                    {
                        if (gdiToSlot != null) hasSlot = gdiToSlot.TryGetValue(gdi, out slotIdx);
                        gdiToLabel.TryGetValue(gdi, out lbl);
                    }
                }
                else if (gdiToSlot != null)
                {
                    hasSlot = gdiToSlot.TryGetValue(gdi, out slotIdx);
                }

                if (hasSlot)
                {
                    di.Id = "slot" + slotIdx;
                    di.Number = slotIdx + 1;
                    di.ColorRef = SlotColorRefs[Math.Min(slotIdx, SlotColorRefs.Length - 1)];
                }
                else if (isPrim)
                {
                    di.Id = "primary";
                    di.Number = 1;
                    di.ColorRef = SlotColorRefs[0];
                }
                else
                {
                    di.Id = "ext" + (list.Count + 1);
                    di.Number = list.Count + 1;
                    di.ColorRef = SlotColorRefs[Math.Min(list.Count, SlotColorRefs.Length - 1)];
                }

                if (!string.IsNullOrEmpty(lbl))
                    di.Name = lbl;
                else
                    di.Name = isPrim ? "This PC" : ("Display " + di.Number);

                if (isPrim) primary = di;
                list.Add(di);
            }

            if (primary == null && list.Count > 0) primary = list[0];
            foreach (DisplayInfo d in list)
            {
                if (d == primary) { d.Side = "center"; continue; }
                d.Side = ComputeSide(primary, d);
            }

            // Sort: primary first, then by slot number
            list.Sort(delegate(DisplayInfo a, DisplayInfo b)
            {
                if (a.IsPrimary && !b.IsPrimary) return -1;
                if (!a.IsPrimary && b.IsPrimary) return 1;
                return a.Number.CompareTo(b.Number);
            });
            return list;
        }

        private static string ComputeSide(DisplayInfo pr, DisplayInfo sc)
        {
            if (sc.X + sc.Width <= pr.X + 20) return "left";
            if (sc.X >= pr.X + pr.Width - 20) return "right";
            if (sc.Y + sc.Height <= pr.Y + 20) return "above";
            if (sc.Y >= pr.Y + pr.Height - 20) return "below";
            return "right";
        }

        /// <summary>
        /// Places a target display on a side preset ("left", "right", "above", "below") OR custom (x, y)
        /// with automatic magnetic edge-snapping so Windows SetDisplayConfig never rejects disconnected/overlapping layouts.
        /// </summary>
        public bool ArrangeDisplay(string targetGdi, string side, int? customX, int? customY, bool flashIdentify, Dictionary<string, string> labels, Dictionary<string, int> slots, out string message)
        {
            lock (_lock)
            {
                uint pc, mc;
                if (Win32.GetDisplayConfigBufferSizes(Win32.QDC_ONLY_ACTIVE_PATHS, out pc, out mc) != 0 || pc == 0)
                {
                    message = "Could not query Windows display config.";
                    return false;
                }
                Win32.DISPLAYCONFIG_PATH_INFO[] paths = new Win32.DISPLAYCONFIG_PATH_INFO[pc];
                Win32.DISPLAYCONFIG_MODE_INFO[] modes = new Win32.DISPLAYCONFIG_MODE_INFO[mc];
                if (Win32.QueryDisplayConfig(Win32.QDC_ONLY_ACTIVE_PATHS, ref pc, paths, ref mc, modes, IntPtr.Zero) != 0)
                {
                    message = "QueryDisplayConfig failed.";
                    return false;
                }

                // Map mode index -> GDI name
                int primMode = -1;
                int tgtMode = -1;
                List<int> allModes = new List<int>();
                HashSet<uint> seen = new HashSet<uint>();
                Dictionary<int, string> modeGdi = new Dictionary<int, string>();
                Dictionary<int, Win32.POINT> modeSizes = new Dictionary<int, Win32.POINT>();

                for (int i = 0; i < pc; i++)
                {
                    uint mIdx = paths[i].sourceInfo.modeInfoIdx;
                    if (mIdx >= mc || modes[mIdx].infoType != Win32.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE) continue;
                    if (!seen.Add(mIdx)) continue;

                    Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME sn = new Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    sn.header.type = Win32.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    sn.header.size = (uint)Marshal.SizeOf(typeof(Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    sn.header.adapterId = paths[i].sourceInfo.adapterId;
                    sn.header.id = paths[i].sourceInfo.id;
                    string gdi = (Win32.DisplayConfigGetDeviceInfo(ref sn) == 0 && !string.IsNullOrEmpty(sn.viewGdiDeviceName))
                        ? sn.viewGdiDeviceName : "";

                    int mi = (int)mIdx;
                    int ew, eh;
                    ResolveUprightSize(gdi, modes[mi].sourceMode, paths[i].targetInfo.rotation, out ew, out eh);
                    modeGdi[mi] = gdi;
                    modeSizes[mi] = new Win32.POINT { X = ew, Y = eh };
                    allModes.Add(mi);
                    if (modes[mi].sourceMode.posX == 0 && modes[mi].sourceMode.posY == 0 && primMode < 0)
                        primMode = mi;
                    if (!string.IsNullOrEmpty(targetGdi) && string.Equals(gdi, targetGdi, StringComparison.OrdinalIgnoreCase))
                        tgtMode = mi;
                }

                if (primMode < 0 || tgtMode < 0 || tgtMode == primMode)
                {
                    message = "Target display is not currently active.";
                    return false;
                }

                int pw = modeSizes[primMode].X;
                int ph = modeSizes[primMode].Y;
                int tw = modeSizes[tgtMode].X;
                int th = modeSizes[tgtMode].Y;

                int nx, ny;
                if (customX.HasValue && customY.HasValue)
                {
                    nx = customX.Value;
                    ny = customY.Value;
                }
                else
                {
                    string s = (side ?? "right").ToLowerInvariant();
                    if (s == "left") { nx = -tw; ny = 0; }
                    else if (s == "above") { nx = (pw - tw) / 2; ny = -th; }
                    else if (s == "below") { nx = (pw - tw) / 2; ny = ph; }
                    else { nx = pw; ny = 0; }
                }

                // Resolve overlaps against ALL other active monitors and snap magnetically to closest edge
                SnapWithoutOverlap(modes, modeSizes, allModes, primMode, tgtMode, ref nx, ref ny);
                modes[tgtMode].sourceMode.posX = nx;
                modes[tgtMode].sourceMode.posY = ny;

                // Ensure entire monitor graph stays connected (no detached islands)
                EnsureAllConnected(modes, modeSizes, allModes, primMode);

                uint flags = Win32.SDC_APPLY | Win32.SDC_USE_SUPPLIED_DISPLAY_CONFIG | Win32.SDC_ALLOW_CHANGES | Win32.SDC_SAVE_TO_DATABASE;
                int err = Win32.SetDisplayConfig(pc, paths, mc, modes, flags);
                if (err != 0)
                {
                    // Retry without SDC_SAVE_TO_DATABASE in case of virtual monitor topology constraint
                    err = Win32.SetDisplayConfig(pc, paths, mc, modes, Win32.SDC_APPLY | Win32.SDC_USE_SUPPLIED_DISPLAY_CONFIG | Win32.SDC_ALLOW_CHANGES);
                }

                if (err != 0)
                {
                    message = "Windows rejected display position (code " + err + ").";
                    return false;
                }

                if (flashIdentify)
                {
                    IdentifyScreens(1800, labels, slots);
                }
                string friendly = (labels != null && labels.ContainsKey(targetGdi)) ? labels[targetGdi] : targetGdi;
                message = string.Format("{0} positioned ({1}, {2})", friendly, nx, ny);
                return true;
            }
        }

        private static bool RectsOverlap(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh)
        {
            return ax < bx + bw && ax + aw > bx && ay < by + bh && ay + ah > by;
        }

        private static bool RectsTouch(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh)
        {
            bool hTouch = (ax + aw == bx || bx + bw == ax) && (ay < by + bh && ay + ah > by);
            bool vTouch = (ay + ah == by || by + bh == ay) && (ax < bx + bw && ax + aw > bx);
            return hTouch || vTouch;
        }

        private static void SnapWithoutOverlap(Win32.DISPLAYCONFIG_MODE_INFO[] modes, Dictionary<int, Win32.POINT> modeSizes, List<int> allModes, int primIdx, int tgtIdx, ref int nx, ref int ny)
        {
            int tw = modeSizes[tgtIdx].X;
            int th = modeSizes[tgtIdx].Y;

            // Collect all static anchors (every active monitor except target)
            List<Win32.RECT> anchors = new List<Win32.RECT>();
            foreach (int idx in allModes)
            {
                if (idx == tgtIdx) continue;
                int ax = modes[idx].sourceMode.posX;
                int ay = modes[idx].sourceMode.posY;
                int aw = modeSizes[idx].X;
                int ah = modeSizes[idx].Y;
                anchors.Add(new Win32.RECT(ax, ay, ax + aw, ay + ah));
            }

            // Generate magnetic edge-snapped candidates around every anchor and pick the closest non-overlapping one
            long bestDist = long.MaxValue;
            int bestX = nx, bestY = ny;

            foreach (Win32.RECT a in anchors)
            {
                int cy = Math.Max(a.Top - th + 80, Math.Min(a.Bottom - 80, ny));
                if (Math.Abs(cy - a.Top) <= 80) cy = a.Top;
                else if (Math.Abs((cy + th) - a.Bottom) <= 80) cy = a.Bottom - th;
                int cx = Math.Max(a.Left - tw + 80, Math.Min(a.Right - 80, nx));
                if (Math.Abs(cx - a.Left) <= 80) cx = a.Left;
                else if (Math.Abs((cx + tw) - a.Right) <= 80) cx = a.Right - tw;
                int[,] cands = new int[,]
                {
                    { a.Right, cy },
                    { a.Left - tw, cy },
                    { cx, a.Top - th },
                    { cx, a.Bottom }
                };
                for (int c = 0; c < 4; c++)
                {
                    int px = cands[c, 0];
                    int py = cands[c, 1];
                    bool overlap = false;
                    foreach (Win32.RECT o in anchors)
                    {
                        if (RectsOverlap(px, py, tw, th, o.Left, o.Top, o.Width, o.Height))
                        {
                            overlap = true;
                            break;
                        }
                    }
                    if (!overlap)
                    {
                        long dx = (long)(px - nx);
                        long dy = (long)(py - ny);
                        long dist = dx * dx + dy * dy;
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            bestX = px;
                            bestY = py;
                        }
                    }
                }
            }
            nx = bestX;
            ny = bestY;
        }

        private static void EnsureAllConnected(Win32.DISPLAYCONFIG_MODE_INFO[] modes, Dictionary<int, Win32.POINT> modeSizes, List<int> allModes, int primIdx)
        {
            HashSet<int> connected = new HashSet<int>();
            connected.Add(primIdx);
            bool progress = true;
            while (progress)
            {
                progress = false;
                foreach (int idx in allModes)
                {
                    if (connected.Contains(idx)) continue;
                    int ix = modes[idx].sourceMode.posX, iy = modes[idx].sourceMode.posY;
                    int iw = modeSizes[idx].X, ih = modeSizes[idx].Y;
                    foreach (int c in connected)
                    {
                        int cx = modes[c].sourceMode.posX, cy = modes[c].sourceMode.posY;
                        int cw = modeSizes[c].X, ch = modeSizes[c].Y;
                        if (RectsTouch(ix, iy, iw, ih, cx, cy, cw, ch))
                        {
                            connected.Add(idx);
                            progress = true;
                            break;
                        }
                    }
                }
            }
            // Pull any detached monitor directly onto the nearest connected edge
            foreach (int idx in allModes)
            {
                if (connected.Contains(idx)) continue;
                int nx = modes[idx].sourceMode.posX;
                int ny = modes[idx].sourceMode.posY;
                SnapWithoutOverlap(modes, modeSizes, new List<int>(connected), primIdx, idx, ref nx, ref ny);
                modes[idx].sourceMode.posX = nx;
                modes[idx].sourceMode.posY = ny;
                connected.Add(idx);
            }
        }

        public string GetPrimaryGdiName()
        {
            string primary = null;
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hm, IntPtr hdc, ref Win32.RECT rc, IntPtr data)
            {
                Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
                mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                if (Win32.GetMonitorInfoW(hm, ref mi) && (mi.dwFlags & 1) != 0)
                {
                    primary = mi.szDevice;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return primary;
        }

        public bool SetTopologyMode(string mode, out string message)
        {
            string m = (mode ?? "extend").ToLowerInvariant();
            if (m != "extend" && m != "clone" && m != "external" && m != "internal")
            {
                message = "Unknown topology mode: " + mode;
                return false;
            }
            string prev = CurrentTopologyMode;
            CurrentTopologyMode = m;
            try
            {
                if (m == "clone")
                {
                    if (prev == "external")
                    {
                        Win32.SetDisplayConfig(0, null, 0, null, Win32.SDC_APPLY | Win32.SDC_TOPOLOGY_INTERNAL);
                        Thread.Sleep(250);
                    }
                    message = "Mirror Screens";
                    return true;
                }
                if (m == "extend")
                {
                    if (prev == "external" || prev == "internal")
                    {
                        Win32.SetDisplayConfig(0, null, 0, null, Win32.SDC_APPLY | Win32.SDC_TOPOLOGY_EXTEND);
                        Thread.Sleep(250);
                    }
                    message = "Extended Desktop";
                    return true;
                }
                string displaySwitch = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DisplaySwitch.exe");
                ProcessStartInfo psi = new ProcessStartInfo(displaySwitch, "/" + m);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process proc = Process.Start(psi);
                if (proc != null) proc.WaitForExit(1500);
                Thread.Sleep(200);
                message = m == "external" ? "External Screens Only" : "PC Screen Only";
                return true;
            }
            catch (Exception ex)
            {
                message = "Display topology switch failed: " + ex.Message;
                return false;
            }
        }

        public string GetDisplaySide(string targetGdi, Dictionary<string, string> labels, Dictionary<string, int> slots, string fallbackSide)
        {
            if (string.IsNullOrEmpty(targetGdi)) return fallbackSide;
            try
            {
                List<DisplayInfo> list = QueryActiveDisplays(labels, slots);
                for (int i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i].GdiName, targetGdi, StringComparison.OrdinalIgnoreCase))
                    {
                        string s = list[i].Side;
                        if (s == "left" || s == "right" || s == "above" || s == "below")
                            return s;
                        break;
                    }
                }
            }
            catch { }
            return fallbackSide;
        }

        public bool GetDisplayMode(string gdiName, out int width, out int height, out uint orientation)
        {
            width = 0;
            height = 0;
            orientation = 0;
            if (string.IsNullOrEmpty(gdiName)) return false;
            Win32.DEVMODE dm = new Win32.DEVMODE();
            dm.dmSize = (ushort)Marshal.SizeOf(typeof(Win32.DEVMODE));
            if (!Win32.EnumDisplaySettingsW(gdiName, -1, ref dm)) return false;
            width = (int)dm.dmPelsWidth;
            height = (int)dm.dmPelsHeight;
            orientation = dm.dmDisplayOrientation;
            return width > 0 && height > 0;
        }

        public bool SetOrientation(string gdiName, int degrees, out string message)
        {
            if (string.IsNullOrEmpty(gdiName)) { message = "No display selected"; return false; }
            int deg = ((degrees % 360) + 360) % 360;
            if (deg != 0 && deg != 90 && deg != 180 && deg != 270)
                deg = (((deg + 45) / 90) % 4) * 90;

            Win32.DEVMODE dm = new Win32.DEVMODE();
            dm.dmSize = (ushort)Marshal.SizeOf(typeof(Win32.DEVMODE));
            if (!Win32.EnumDisplaySettingsW(gdiName, -1, ref dm))
            {
                message = "Display settings unavailable for " + gdiName;
                return false;
            }
            uint targetOrient = 0;
            if (deg == 90) targetOrient = 1;
            else if (deg == 180) targetOrient = 2;
            else if (deg == 270) targetOrient = 3;

            bool wasPortrait = (dm.dmDisplayOrientation == 1 || dm.dmDisplayOrientation == 3);
            bool wantPortrait = (targetOrient == 1 || targetOrient == 3);
            if (wasPortrait != wantPortrait)
            {
                uint tmp = dm.dmPelsWidth;
                dm.dmPelsWidth = dm.dmPelsHeight;
                dm.dmPelsHeight = tmp;
            }
            dm.dmDisplayOrientation = targetOrient;
            dm.dmFields = 0x00000080 | 0x00080000 | 0x00100000; // DM_DISPLAYORIENTATION | DM_PELSWIDTH | DM_PELSHEIGHT
            // Use dwflags=0 (dynamic session change, NOT CDS_UPDATEREGISTRY) so temporary tablet rotations never poison future connects
            int r = Win32.ChangeDisplaySettingsExW(gdiName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
            message = r == 0 ? ("Rotated to " + deg + "°") : ("Rotation failed (" + r + ")");
            return r == 0;
        }

        // =====================================================================
        // Native Win32 DWM Rounded-Corner Translucent "Identify Screens" HUD
        // =====================================================================
        public void IdentifyScreens(int durationMs, Dictionary<string, string> labels, Dictionary<string, int> slots)
        {
            int mySeq = Interlocked.Increment(ref _identifySeq);
            List<DisplayInfo> displays = QueryActiveDisplays(labels, slots);
            if (displays.Count == 0) return;

            Thread t = new Thread(delegate()
            {
                RunIdentifyHudThread(mySeq, durationMs, displays);
            });
            t.IsBackground = true;
            t.Name = "SecondScreen-IdentifyHUD";
            t.Start();
        }

        private static void RunIdentifyHudThread(int mySeq, int durationMs, List<DisplayInfo> displays)
        {
            IntPtr hInst = Win32.GetModuleHandleW(null);
            string clsName = "SecondScreenIdentifyHUD_" + mySeq;
            Dictionary<IntPtr, DisplayInfo> meta = new Dictionary<IntPtr, DisplayInfo>();
            List<IntPtr> hwnds = new List<IntPtr>();

            IntPtr fNum = Win32.CreateFontW(-40, 0, 0, 0, 600, 0, 0, 0, 0, 0, 0, 5, 0, "Segoe UI Variable Display");
            IntPtr fTit = Win32.CreateFontW(-24, 0, 0, 0, 600, 0, 0, 0, 0, 0, 0, 5, 0, "Segoe UI Variable Display");
            IntPtr fSub = Win32.CreateFontW(-14, 0, 0, 0, 500, 0, 0, 0, 0, 0, 0, 5, 0, "Segoe UI");
            IntPtr brBg = Win32.CreateSolidBrush(0x00242220);
            IntPtr brLine = Win32.CreateSolidBrush(0x003D3A38);

            Win32.WndProcDelegate wndProc = delegate(IntPtr hw, uint msg, UIntPtr wp, IntPtr lp)
            {
                if (msg == 0x000F && meta.ContainsKey(hw))
                {
                    Win32.PAINTSTRUCT ps;
                    IntPtr dc = Win32.BeginPaint(hw, out ps);
                    DisplayInfo d = meta[hw];
                    int rw = 380, rh = 132;
                    Win32.RECT full = new Win32.RECT(0, 0, rw, rh);
                    Win32.FillRect(dc, ref full, brBg);

                    // Subtle 1px hairline top edge (Apple HIG dark material feel — zero neon bar)
                    Win32.RECT topHair = new Win32.RECT(0, 0, rw, 1);
                    Win32.FillRect(dc, ref topHair, brLine);

                    IntPtr brAc = Win32.CreateSolidBrush(d.IsPrimary ? 0x004A4848u : 0x00FF840Au);
                    Win32.RECT badge = new Win32.RECT(22, 34, 86, 98);
                    Win32.FillRect(dc, ref badge, brAc);

                    Win32.SetBkMode(dc, 1);
                    Win32.SetTextColor(dc, 0x00FFFFFF);
                    Win32.SelectObject(dc, fNum);
                    Win32.DrawTextW(dc, d.Number.ToString(), -1, ref badge, 0x25);

                    Win32.RECT rTit = new Win32.RECT(104, 28, rw - 18, 62);
                    Win32.SelectObject(dc, fTit);
                    Win32.DrawTextW(dc, d.Name, -1, ref rTit, 0x20);

                    string sideTxt = "Primary Display";
                    if (d.Side == "left") sideTxt = "Left of Primary";
                    else if (d.Side == "right") sideTxt = "Right of Primary";
                    else if (d.Side == "above") sideTxt = "Above Primary";
                    else if (d.Side == "below") sideTxt = "Below Primary";

                    Win32.SetTextColor(dc, d.IsPrimary ? 0x00B8B8BEu : 0x00FF9F45u);
                    Win32.SelectObject(dc, fSub);
                    Win32.RECT rSub = new Win32.RECT(104, 66, rw - 18, 90);
                    Win32.DrawTextW(dc, sideTxt, -1, ref rSub, 0x20);

                    Win32.SetTextColor(dc, 0x0098989E);
                    Win32.RECT rRes = new Win32.RECT(104, 92, rw - 18, 116);
                    Win32.DrawTextW(dc, string.Format("{0} × {1}", d.Width, d.Height), -1, ref rRes, 0x20);

                    Win32.DeleteObject(brAc);
                    Win32.EndPaint(hw, ref ps);
                    return IntPtr.Zero;
                }
                return Win32.DefWindowProcW(hw, msg, wp, lp);
            };

            Win32.WNDCLASSW wc = new Win32.WNDCLASSW();
            wc.lpfnWndProc = wndProc;
            wc.hInstance = hInst;
            wc.lpszClassName = clsName;
            Win32.RegisterClassW(ref wc);

            // WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE
            uint exStyle = 0x080800A8;
            uint style = 0x80000000; // WS_POPUP

            foreach (DisplayInfo d in displays)
            {
                int rw = 380, rh = 132;
                int hx = d.X + (d.Width - rw) / 2;
                int hy = d.Y + (d.Height - rh) / 2;
                IntPtr hw = Win32.CreateWindowExW(exStyle, clsName, "SecondScreenIdentifyHUD", style, hx, hy, rw, rh, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                if (hw != IntPtr.Zero)
                {
                    meta[hw] = d;
                    hwnds.Add(hw);
                    int roundPref = 2; // DWMWCP_ROUND
                    Win32.DwmSetWindowAttribute(hw, 33, ref roundPref, 4);
                    Win32.SetLayeredWindowAttributes(hw, 0, 232, 2);
                    Win32.ShowWindow(hw, 4); // SW_SHOWNOACTIVATE
                    Win32.UpdateWindow(hw);
                }
            }

            Stopwatch sw = Stopwatch.StartNew();
            Win32.MSG m;
            while (sw.ElapsedMilliseconds < durationMs && _identifySeq == mySeq)
            {
                while (Win32.PeekMessageW(out m, IntPtr.Zero, 0, 0, 1))
                {
                    Win32.TranslateMessage(ref m);
                    Win32.DispatchMessageW(ref m);
                }
                Thread.Sleep(25);
            }

            byte[] fade = new byte[] { 190, 140, 90, 45, 0 };
            for (int i = 0; i < fade.Length && _identifySeq == mySeq; i++)
            {
                foreach (IntPtr hw in hwnds)
                    Win32.SetLayeredWindowAttributes(hw, 0, fade[i], 2);
                Thread.Sleep(28);
            }

            foreach (IntPtr hw in hwnds) Win32.DestroyWindow(hw);
            Win32.DeleteObject(fNum);
            Win32.DeleteObject(fTit);
            Win32.DeleteObject(fSub);
            Win32.DeleteObject(brBg);
            Win32.DeleteObject(brLine);
            Win32.UnregisterClassW(clsName, hInst);
            GC.KeepAlive(wndProc);
        }

        // =====================================================================
        // Smart Window Placement (Cursor-Following + Ctrl+Alt+M Throw Window)
        // =====================================================================
        public void StartWindowFollowHook()
        {
            Win32.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (Win32.IsWindowVisible(h)) _seenWindows.Add(h);
                return true;
            }, IntPtr.Zero);

            _winEventDelegate = delegate(IntPtr hook, uint evType, IntPtr hwnd, int idObj, int idChild, uint th, uint tm)
            {
                if (idObj == 0 && idChild == 0 && hwnd != IntPtr.Zero)
                    PullWindowToCursorMonitor(hwnd);
            };
            _winEventHook = Win32.SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, _winEventDelegate, 0, 0, 0);
        }

        public void StopWindowFollowHook()
        {
            if (_winEventHook != IntPtr.Zero)
            {
                Win32.UnhookWinEvent(_winEventHook);
                _winEventHook = IntPtr.Zero;
            }
        }

        public void ThrowForegroundWindowToNextMonitor()
        {
            IntPtr fg = Win32.GetForegroundWindow();
            if (fg == IntPtr.Zero) return;
            List<KeyValuePair<IntPtr, Win32.MONITORINFOEX>> mons = EnumMonitors();
            if (mons.Count < 2) return;
            IntPtr cur = Win32.MonitorFromWindow(fg, 2);
            int idx = -1;
            for (int i = 0; i < mons.Count; i++)
            {
                if (mons[i].Key == cur) { idx = i; break; }
            }
            int nextIdx = (idx + 1) % mons.Count;
            MoveWindowToMonitor(fg, mons[nextIdx].Value);
        }

        private void PullWindowToCursorMonitor(IntPtr hw)
        {
            if (!FollowCursor || hw == IntPtr.Zero || _seenWindows.Contains(hw) || !Win32.IsWindowVisible(hw)) return;
            int st = Win32.GetWindowLongW(hw, -16);
            int ex = Win32.GetWindowLongW(hw, -20);
            if ((st & 0x40000000) != 0 || (ex & 0x80) != 0 || (st & 0x00C00000) == 0) return;

            int len = Win32.GetWindowTextLengthW(hw);
            if (len <= 0) return;
            StringBuilder sb = new StringBuilder(len + 1);
            Win32.GetWindowTextW(hw, sb, len + 1);
            string title = sb.ToString();
            if (title == "Second Screen" || title == "Program Manager" || title.StartsWith("SecondScreenIdentifyHUD")) return;

            _seenWindows.Add(hw);
            if (_seenWindows.Count > 500) _seenWindows.Clear();

            List<KeyValuePair<IntPtr, Win32.MONITORINFOEX>> mons = EnumMonitors();
            Win32.POINT pt;
            if (mons.Count < 2 || !Win32.GetCursorPos(out pt)) return;
            IntPtr cm = Win32.MonitorFromPoint(pt, 2);
            if (cm != Win32.MonitorFromWindow(hw, 2))
            {
                foreach (KeyValuePair<IntPtr, Win32.MONITORINFOEX> kv in mons)
                {
                    if (kv.Key == cm && (kv.Value.dwFlags & 1) == 0)
                    {
                        MoveWindowToMonitor(hw, kv.Value);
                        break;
                    }
                }
            }
        }

        private static List<KeyValuePair<IntPtr, Win32.MONITORINFOEX>> EnumMonitors()
        {
            List<KeyValuePair<IntPtr, Win32.MONITORINFOEX>> res = new List<KeyValuePair<IntPtr, Win32.MONITORINFOEX>>();
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hm, IntPtr hdc, ref Win32.RECT rc, IntPtr data)
            {
                Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
                mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                if (Win32.GetMonitorInfoW(hm, ref mi))
                    res.Add(new KeyValuePair<IntPtr, Win32.MONITORINFOEX>(hm, mi));
                return true;
            }, IntPtr.Zero);
            return res;
        }

        private static void MoveWindowToMonitor(IntPtr hw, Win32.MONITORINFOEX mi)
        {
            if (hw == IntPtr.Zero || !Win32.IsWindow(hw)) return;
            bool zoomed = Win32.IsZoomed(hw);
            if (zoomed) Win32.ShowWindow(hw, 9);
            Win32.RECT rc;
            if (!Win32.GetWindowRect(hw, out rc)) return;
            int mw = mi.rcWork.Width;
            int mh = mi.rcWork.Height;
            int w = Math.Min(rc.Width, Math.Max(320, mw - 40));
            int h = Math.Min(rc.Height, Math.Max(240, mh - 40));
            int x = mi.rcWork.Left + Math.Max(0, (mw - w) / 2);
            int y = mi.rcWork.Top + Math.Max(0, (mh - h) / 2);
            Win32.SetWindowPos(hw, IntPtr.Zero, x, y, w, h, 0x0014);
            if (zoomed) Win32.ShowWindow(hw, 3);
        }
    }
}
