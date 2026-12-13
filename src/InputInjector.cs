// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SecondScreen
{
    /// <summary>
    /// Maps normalized [0..1] pointer/touch/stylus coordinates from any remote client
    /// into exact multi-monitor Win32 virtual desktop coordinates and injects native input.
    /// </summary>
    internal sealed class InputInjector
    {
        private const int SM_XVIRTUALSCREEN  = 76;
        private const int SM_YVIRTUALSCREEN  = 77;
        private const int SM_CXVIRTUALSCREEN = 78;
        private const int SM_CYVIRTUALSCREEN = 79;

        private const uint MOUSEEVENTF_MOVE        = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN    = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP      = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN   = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP     = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN  = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP    = 0x0040;
        private const uint MOUSEEVENTF_WHEEL       = 0x0800;
        private const uint MOUSEEVENTF_HWHEEL      = 0x1000;
        private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        private const uint MOUSEEVENTF_ABSOLUTE    = 0x8000;

        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP       = 0x0002;
        private const uint KEYEVENTF_UNICODE     = 0x0004;

        private bool _touchInitialized = false;
        private readonly object _touchLock = new object();
        private readonly Dictionary<uint, Win32.POINTER_TOUCH_INFO> _activeTouches = new Dictionary<uint, Win32.POINTER_TOUCH_INFO>();

        public InputInjector()
        {
            try
            {
                _touchInitialized = Win32.InitializeTouchInjection(10, 1); // TOUCH_FEEDBACK_DEFAULT
            }
            catch
            {
                _touchInitialized = false;
            }
        }

        private static void ToVirtualAbs(Win32.RECT monBounds, float nx, float ny, bool flip180, out int px, out int py, out int absX, out int absY)
        {
            if (float.IsNaN(nx) || float.IsInfinity(nx)) nx = 0.5f;
            if (float.IsNaN(ny) || float.IsInfinity(ny)) ny = 0.5f;
            float cx = Math.Max(0f, Math.Min(1f, nx));
            float cy = Math.Max(0f, Math.Min(1f, ny));
            if (flip180)
            {
                cx = 1f - cx;
                cy = 1f - cy;
            }
            px = monBounds.Left + (int)(cx * Math.Max(1, monBounds.Width - 1));
            py = monBounds.Top + (int)(cy * Math.Max(1, monBounds.Height - 1));

            int vx = Win32.GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = Win32.GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32.GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32.GetSystemMetrics(SM_CYVIRTUALSCREEN));

            absX = (int)(((long)(px - vx) * 65535L) / Math.Max(1, vw - 1));
            absY = (int)(((long)(py - vy) * 65535L) / Math.Max(1, vh - 1));
        }

        /// <summary>
        /// Binary input packet from client:
        /// [0] = 0x10 (mouse): [1] action (0=move,1=down,2=up,3=wheel,4=pinch-zoom), [2] btn (0=L,1=M/HWheel,2=R), [3..6] float nx, [7..10] float ny, [11..14] int delta
        /// [0] = 0x11 (touch): [1] action (0=down,1=move,2=up,3=cancel), [2] id (clamped 0..9), [3..6] float nx, [7..10] float ny, [11..14] float pressure
        /// [0] = 0x12 (key):   [1] action (0=down,1=up,2=text), [2..3] ushort vk, [4..] utf8 text when action==2
        /// </summary>
        public void HandleBinaryInput(byte[] data, Win32.RECT monBounds, bool flip180)
        {
            if (data == null || data.Length < 2) return;
            byte kind = data[0];
            if (kind == 0x10 && data.Length >= 15)
            {
                byte action = data[1];
                byte btn = data[2];
                float nx = BitConverter.ToSingle(data, 3);
                float ny = BitConverter.ToSingle(data, 7);
                int delta = BitConverter.ToInt32(data, 11);
                InjectMouse(monBounds, action, btn, nx, ny, delta, flip180);
            }
            else if (kind == 0x11 && data.Length >= 15)
            {
                byte action = data[1];
                byte id = data[2];
                float nx = BitConverter.ToSingle(data, 3);
                float ny = BitConverter.ToSingle(data, 7);
                float pressure = BitConverter.ToSingle(data, 11);
                InjectTouch(monBounds, action, id, nx, ny, pressure, flip180);
            }
            else if (kind == 0x12 && data.Length >= 4)
            {
                byte action = data[1];
                ushort vk = BitConverter.ToUInt16(data, 2);
                if (action == 2 && data.Length > 4)
                {
                    string txt = Encoding.UTF8.GetString(data, 4, data.Length - 4);
                    InjectUnicodeText(txt);
                }
                else
                {
                    InjectKey(vk, action == 1);
                }
            }
        }

        public void InjectMouse(Win32.RECT monBounds, byte action, byte btn, float nx, float ny, int delta, bool flip180)
        {
            if (monBounds.Width <= 0 || monBounds.Height <= 0) return;
            int px, py, absX, absY;
            ToVirtualAbs(monBounds, nx, ny, flip180, out px, out py, out absX, out absY);

            if (action == 4)
            {
                if (delta == 0) return;
                // Pinch-Zoom: atomic Move -> VK_CONTROL Down -> MOUSEEVENTF_WHEEL(delta) -> VK_CONTROL Up
                Win32.INPUT[] z = new Win32.INPUT[4];
                z[0].type = 0; // INPUT_MOUSE
                z[0].u.mi.dx = absX;
                z[0].u.mi.dy = absY;
                z[0].u.mi.dwFlags = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_MOVE;

                z[1].type = 1; // INPUT_KEYBOARD
                z[1].u.ki.wVk = 0x11; // VK_CONTROL
                z[1].u.ki.dwFlags = 0;

                z[2].type = 0; // INPUT_MOUSE
                z[2].u.mi.dx = absX;
                z[2].u.mi.dy = absY;
                z[2].u.mi.mouseData = unchecked((uint)delta);
                z[2].u.mi.dwFlags = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_WHEEL;

                z[3].type = 1; // INPUT_KEYBOARD
                z[3].u.ki.wVk = 0x11; // VK_CONTROL
                z[3].u.ki.dwFlags = KEYEVENTF_KEYUP;

                Win32.SendInput(4, z, Marshal.SizeOf(typeof(Win32.INPUT)));
                return;
            }

            uint flags = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_MOVE;
            uint mData = 0;
            if (action == 1)
            {
                if (btn == 2) flags |= MOUSEEVENTF_RIGHTDOWN;
                else if (btn == 1) flags |= MOUSEEVENTF_MIDDLEDOWN;
                else flags |= MOUSEEVENTF_LEFTDOWN;
            }
            else if (action == 2)
            {
                if (btn == 2) flags |= MOUSEEVENTF_RIGHTUP;
                else if (btn == 1) flags |= MOUSEEVENTF_MIDDLEUP;
                else flags |= MOUSEEVENTF_LEFTUP;
            }
            else if (action == 3)
            {
                if (delta == 0) return;
                flags |= (btn == 1) ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
                mData = unchecked((uint)delta);
            }

            Win32.INPUT[] inp = new Win32.INPUT[1];
            inp[0].type = 0; // INPUT_MOUSE
            inp[0].u.mi.dx = absX;
            inp[0].u.mi.dy = absY;
            inp[0].u.mi.mouseData = mData;
            inp[0].u.mi.dwFlags = flags;
            Win32.SendInput(1, inp, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        public void ClearActiveTouches()
        {
            if (!_touchInitialized) return;
            lock (_touchLock)
            {
                if (_activeTouches.Count == 0) return;
                List<Win32.POINTER_TOUCH_INFO> list = new List<Win32.POINTER_TOUCH_INFO>(_activeTouches.Count);
                foreach (KeyValuePair<uint, Win32.POINTER_TOUCH_INFO> kv in _activeTouches)
                {
                    Win32.POINTER_TOUCH_INFO c = kv.Value;
                    c.pointerInfo.pointerFlags = 0x00040000u | 0x00000020u; // UP | CANCELED
                    list.Add(c);
                }
                _activeTouches.Clear();
                try { Win32.InjectTouchInput((uint)list.Count, list.ToArray()); } catch { }
            }
        }

        public void InjectTouch(Win32.RECT monBounds, byte action, byte id, float nx, float ny, float pressure, bool flip180)
        {
            if (monBounds.Width <= 0 || monBounds.Height <= 0) return;
            if (float.IsNaN(pressure) || float.IsInfinity(pressure)) pressure = 0.5f;

            int px, py, absX, absY;
            ToVirtualAbs(monBounds, nx, ny, flip180, out px, out py, out absX, out absY);

            if (_touchInitialized)
            {
                lock (_touchLock)
                {
                    uint pid = id > 9 ? 9u : (uint)id;
                    // Convert any existing DOWN contacts to UPDATE so all held fingers stay valid together
                    List<uint> existingIds = new List<uint>(_activeTouches.Keys);
                    for (int i = 0; i < existingIds.Count; i++)
                    {
                        uint eid = existingIds[i];
                        if (eid == pid) continue;
                        Win32.POINTER_TOUCH_INFO held = _activeTouches[eid];
                        held.pointerInfo.pointerFlags = 0x00020000u | 0x00000002u | 0x00000004u; // UPDATE | INRANGE | INCONTACT
                        _activeTouches[eid] = held;
                    }

                    Win32.POINTER_TOUCH_INFO cur = new Win32.POINTER_TOUCH_INFO();
                    cur.pointerInfo.pointerType = 2; // PT_TOUCH
                    cur.pointerInfo.pointerId = pid;
                    cur.pointerInfo.ptPixelLocation.X = px;
                    cur.pointerInfo.ptPixelLocation.Y = py;
                    cur.touchMask = 0x00000001u | 0x00000004u; // CONTACTAREA | PRESSURE
                    cur.rcContact = new Win32.RECT(px - 4, py - 4, px + 4, py + 4);
                    cur.pressure = (uint)Math.Max(1, Math.Min(1024, (int)(pressure * 1024f)));

                    bool removing = false;
                    if (action == 0)
                    {
                        cur.pointerInfo.pointerFlags = 0x00010000u | 0x00000002u | 0x00000004u; // DOWN | INRANGE | INCONTACT
                        if (_activeTouches.Count < 10 || _activeTouches.ContainsKey(pid))
                            _activeTouches[pid] = cur;
                    }
                    else if (action == 1)
                    {
                        if (!_activeTouches.ContainsKey(pid))
                        {
                            cur.pointerInfo.pointerFlags = 0x00010000u | 0x00000002u | 0x00000004u;
                            if (_activeTouches.Count < 10) _activeTouches[pid] = cur;
                        }
                        else
                        {
                            cur.pointerInfo.pointerFlags = 0x00020000u | 0x00000002u | 0x00000004u; // UPDATE | INRANGE | INCONTACT
                            _activeTouches[pid] = cur;
                        }
                    }
                    else
                    {
                        removing = true;
                        if (!_activeTouches.ContainsKey(pid)) return;
                        cur.pointerInfo.pointerFlags = action == 3
                            ? (0x00040000u | 0x00000020u) // UP | CANCELED
                            : 0x00040000u;                // UP
                        _activeTouches[pid] = cur;
                    }

                    Win32.POINTER_TOUCH_INFO[] contacts = new Win32.POINTER_TOUCH_INFO[_activeTouches.Count];
                    _activeTouches.Values.CopyTo(contacts, 0);
                    bool ok = contacts.Length > 0 && Win32.InjectTouchInput((uint)contacts.Length, contacts);
                    if (removing) _activeTouches.Remove(pid);
                    if (ok) return;
                    _activeTouches.Clear();
                }
            }

            // Seamless fallback to virtual-desktop mouse drag if OS blocks touch injection
            byte mAct = action == 0 ? (byte)1 : ((action == 2 || action == 3) ? (byte)2 : (byte)0);
            InjectMouse(monBounds, mAct, 0, nx, ny, 0, flip180);
        }

        private static bool IsExtendedKey(ushort vk)
        {
            return vk == 0x21 || vk == 0x22 || vk == 0x23 || vk == 0x24 || // PgUp, PgDn, End, Home
                   vk == 0x25 || vk == 0x26 || vk == 0x27 || vk == 0x28 || // Arrows
                   vk == 0x2D || vk == 0x2E ||                             // Ins, Del
                   vk == 0x5B || vk == 0x5C ||                             // LWin, RWin
                   vk == 0xA3 || vk == 0xA5 ||                             // RCtrl, RAlt
                   vk == 0x6F || vk == 0x90;                               // Divide, NumLock
        }

        public void InjectKey(ushort vk, bool keyUp)
        {
            if (vk == 0) return;
            Win32.INPUT[] inp = new Win32.INPUT[1];
            inp[0].type = 1; // INPUT_KEYBOARD
            inp[0].u.ki.wVk = vk;
            uint fl = IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
            if (keyUp) fl |= KEYEVENTF_KEYUP;
            inp[0].u.ki.dwFlags = fl;
            Win32.SendInput(1, inp, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        public void InjectCtrlShortcut(ushort vk)
        {
            if (vk == 0) return;
            Win32.INPUT[] inp = new Win32.INPUT[4];
            inp[0].type = 1; inp[0].u.ki.wVk = 0x11; inp[0].u.ki.dwFlags = 0; // VK_CONTROL down
            inp[1].type = 1; inp[1].u.ki.wVk = vk; inp[1].u.ki.dwFlags = IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
            inp[2].type = 1; inp[2].u.ki.wVk = vk; inp[2].u.ki.dwFlags = (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u) | KEYEVENTF_KEYUP;
            inp[3].type = 1; inp[3].u.ki.wVk = 0x11; inp[3].u.ki.dwFlags = KEYEVENTF_KEYUP;
            Win32.SendInput((uint)inp.Length, inp, Marshal.SizeOf(typeof(Win32.INPUT)));
        }

        public void InjectUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            List<Win32.INPUT> list = new List<Win32.INPUT>(text.Length * 2);
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                Win32.INPUT d = new Win32.INPUT();
                d.type = 1; d.u.ki.wScan = (ushort)ch; d.u.ki.dwFlags = KEYEVENTF_UNICODE;
                Win32.INPUT u = new Win32.INPUT();
                u.type = 1; u.u.ki.wScan = (ushort)ch; u.u.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
                list.Add(d);
                list.Add(u);
            }
            if (list.Count > 0)
            {
                Win32.INPUT[] arr = list.ToArray();
                Win32.SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(Win32.INPUT)));
            }
        }

        public static string GetClipboardTextSafe()
        {
            string res = "";
            try
            {
                Thread t = new Thread(delegate()
                {
                    try { if (Clipboard.ContainsText()) res = Clipboard.GetText(); } catch { }
                });
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                t.Join(400);
            }
            catch { }
            return res ?? "";
        }

        public static bool SetClipboardTextSafe(string text)
        {
            if (text == null) return false;
            bool ok = false;
            try
            {
                Thread t = new Thread(delegate()
                {
                    try { Clipboard.SetText(text); ok = true; } catch { }
                });
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                t.Join(400);
            }
            catch { }
            return ok;
        }
    }
}
