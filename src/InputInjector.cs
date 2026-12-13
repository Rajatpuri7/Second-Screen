// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    internal sealed class InputInjector : IDisposable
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

        private const uint POINTER_FLAG_INRANGE   = 0x00000002u;
        private const uint POINTER_FLAG_INCONTACT = 0x00000004u;
        private const uint POINTER_FLAG_CANCELED  = 0x00008000u;
        private const uint POINTER_FLAG_DOWN      = 0x00010000u;
        private const uint POINTER_FLAG_UPDATE    = 0x00020000u;
        private const uint POINTER_FLAG_UP        = 0x00040000u;

        private bool _touchInitialized = false;
        [ThreadStatic]
        private static bool _threadDpiSet;
        private readonly object _touchLock = new object();
        private readonly Dictionary<uint, Win32.POINTER_TOUCH_INFO> _activeTouches = new Dictionary<uint, Win32.POINTER_TOUCH_INFO>();
        private long _lastTouchInjectTick = 0;
        private long _touchOkCount = 0;
        private long _touchFailCount = 0;
        private int _lastTouchError = 0;
        private System.Threading.Timer _touchHeartbeatTimer;
        private bool _disposed = false;
        private bool _fallbackMouseDown = false;
        private byte _fallbackTouchId = 0;
        private Win32.RECT _lastFallbackBounds;
        private float _lastFallbackNx = 0.5f, _lastFallbackNy = 0.5f;
        private bool _lastFallbackFlip = false;

        public long TouchInjectOkCount { get { lock (_touchLock) { return _touchOkCount; } } }
        public long TouchInjectFailCount { get { lock (_touchLock) { return _touchFailCount; } } }
        public int LastTouchError { get { lock (_touchLock) { return _lastTouchError; } } }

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
            _touchHeartbeatTimer = new System.Threading.Timer(OnTouchHeartbeat, null, Timeout.Infinite, Timeout.Infinite);
        }

        private static bool IsDesktopWindowAt(int px, int py)
        {
            try
            {
                IntPtr h = Win32.WindowFromPoint(new Win32.POINT { X = px, Y = py });
                StringBuilder sb = new StringBuilder(64);
                for (int i = 0; i < 4 && h != IntPtr.Zero; i++)
                {
                    sb.Length = 0;
                    if (Win32.GetClassNameW(h, sb, sb.Capacity) > 0)
                    {
                        string cls = sb.ToString();
                        if (string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(cls, "SHELLDLL_DefView", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                    h = Win32.GetParent(h);
                }
            }
            catch { }
            return false;
        }

        private static void EnsureThreadDpi()
        {
            if (_threadDpiSet) return;
            _threadDpiSet = true;
            try { Win32.SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }
        }

        private static void ToVirtualAbs(Win32.RECT monBounds, float nx, float ny, bool flip180, out int px, out int py, out int absX, out int absY)
        {
            EnsureThreadDpi();
            if (float.IsNaN(nx) || float.IsInfinity(nx)) nx = 0.5f;
            if (float.IsNaN(ny) || float.IsInfinity(ny)) ny = 0.5f;
            float cx = Math.Max(0f, Math.Min(1f, nx));
            float cy = Math.Max(0f, Math.Min(1f, ny));
            if (flip180)
            {
                cx = 1f - cx;
                cy = 1f - cy;
            }
            px = monBounds.Left + (int)Math.Round(cx * Math.Max(0, monBounds.Width - 1));
            py = monBounds.Top + (int)Math.Round(cy * Math.Max(0, monBounds.Height - 1));

            int vx = Win32.GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = Win32.GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32.GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32.GetSystemMetrics(SM_CYVIRTUALSCREEN));

            long ax = ((long)(px - vx) * 65536L + 32768L) / vw;
            long ay = ((long)(py - vy) * 65536L + 32768L) / vh;
            absX = (int)Math.Max(0L, Math.Min(65535L, ax));
            absY = (int)Math.Max(0L, Math.Min(65535L, ay));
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
                if (IsDesktopWindowAt(px, py)) return;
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

        private void RecordTouchOutcomeLocked(bool ok, int err)
        {
            if (ok) _touchOkCount++;
            else
            {
                _touchFailCount++;
                _lastTouchError = err;
            }
        }

        public void ClearActiveTouches()
        {
            Win32.POINTER_TOUCH_INFO[] cancelArr = null;
            bool releaseFallback = false;
            Win32.RECT fbBounds = new Win32.RECT();
            float fbNx = 0.5f, fbNy = 0.5f;
            bool fbFlip = false;

            lock (_touchLock)
            {
                if (_touchInitialized && _activeTouches.Count > 0)
                {
                    cancelArr = new Win32.POINTER_TOUCH_INFO[_activeTouches.Count];
                    int i = 0;
                    foreach (KeyValuePair<uint, Win32.POINTER_TOUCH_INFO> kv in _activeTouches)
                    {
                        Win32.POINTER_TOUCH_INFO c = kv.Value;
                        c.pointerInfo.pointerFlags = POINTER_FLAG_UP | POINTER_FLAG_CANCELED;
                        c.pointerInfo.ptPixelLocationRaw = default(Win32.POINT);
                        c.rcContactRaw = default(Win32.RECT);
                        cancelArr[i++] = c;
                    }
                    _activeTouches.Clear();
                }
                else if (_activeTouches.Count > 0)
                {
                    _activeTouches.Clear();
                }

                if (_touchHeartbeatTimer != null)
                {
                    try { _touchHeartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }

                if (_fallbackMouseDown)
                {
                    releaseFallback = true;
                    _fallbackMouseDown = false;
                    fbBounds = _lastFallbackBounds;
                    fbNx = _lastFallbackNx;
                    fbNy = _lastFallbackNy;
                    fbFlip = _lastFallbackFlip;
                }
            }

            if (cancelArr != null)
            {
                int cancelErr = 0;
                bool ok = false;
                try { ok = InjectTouchWithRetry(cancelArr, out cancelErr); } catch { cancelErr = -1; }
                lock (_touchLock)
                {
                    RecordTouchOutcomeLocked(ok, cancelErr);
                }
            }
            if (releaseFallback)
            {
                InjectMouse(fbBounds, 2, 0, fbNx, fbNy, 0, fbFlip);
            }
        }

        private static bool InjectTouchWithRetry(Win32.POINTER_TOUCH_INFO[] contacts, out int lastErr)
        {
            lastErr = 0;
            if (contacts == null || contacts.Length == 0) return false;
            if (Win32.InjectTouchInput((uint)contacts.Length, contacts)) return true;
            lastErr = Marshal.GetLastWin32Error();
            if (lastErr == 21 || lastErr == 170) // ERROR_NOT_READY / ERROR_BUSY
            {
                Thread.Sleep(1);
                if (Win32.InjectTouchInput((uint)contacts.Length, contacts))
                {
                    lastErr = 0;
                    return true;
                }
                lastErr = Marshal.GetLastWin32Error();
            }
            return false;
        }

        private void OnTouchHeartbeat(object state)
        {
            lock (_touchLock)
            {
                if (_disposed || !_touchInitialized || _activeTouches.Count == 0)
                {
                    if (_touchHeartbeatTimer != null)
                    {
                        try { _touchHeartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                    }
                    return;
                }
                double elapsedMs = (Stopwatch.GetTimestamp() - _lastTouchInjectTick) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs < 32.0) return;

                List<uint> ids = new List<uint>(_activeTouches.Keys);
                for (int i = 0; i < ids.Count; i++)
                {
                    uint eid = ids[i];
                    Win32.POINTER_TOUCH_INFO held = _activeTouches[eid];
                    held.pointerInfo.pointerFlags = POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
                    held.pointerInfo.ptPixelLocationRaw = default(Win32.POINT);
                    held.rcContactRaw = default(Win32.RECT);
                    _activeTouches[eid] = held;
                }
                Win32.POINTER_TOUCH_INFO[] contacts = new Win32.POINTER_TOUCH_INFO[_activeTouches.Count];
                _activeTouches.Values.CopyTo(contacts, 0);
                int hbErr;
                bool ok = InjectTouchWithRetry(contacts, out hbErr);
                RecordTouchOutcomeLocked(ok, hbErr);
                _lastTouchInjectTick = Stopwatch.GetTimestamp();
                if (!ok)
                {
                    _activeTouches.Clear();
                    if (_touchHeartbeatTimer != null)
                    {
                        try { _touchHeartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                    }
                }
            }
        }

        public void InjectTouch(Win32.RECT monBounds, byte action, byte id, float nx, float ny, float pressure, bool flip180)
        {
            if (monBounds.Width <= 0 || monBounds.Height <= 0) return;
            if (float.IsNaN(pressure) || float.IsInfinity(pressure)) pressure = 0.5f;

            int px, py, absX, absY;
            ToVirtualAbs(monBounds, nx, ny, flip180, out px, out py, out absX, out absY);

            int vx = Win32.GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = Win32.GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, Win32.GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, Win32.GetSystemMetrics(SM_CYVIRTUALSCREEN));
            int minX = Math.Max(vx, monBounds.Left);
            int minY = Math.Max(vy, monBounds.Top);
            int maxX = Math.Min(vx + vw - 1, monBounds.Right - 1);
            int maxY = Math.Min(vy + vh - 1, monBounds.Bottom - 1);
            if (maxX < minX || maxY < minY) return;

            int cpx = Math.Max(minX, Math.Min(maxX, px));
            int cpy = Math.Max(minY, Math.Min(maxY, py));

            int rL = Math.Max(minX, cpx - 6);
            int rT = Math.Max(minY, cpy - 6);
            int rR = Math.Min(maxX, cpx + 6);
            int rB = Math.Min(maxY, cpy + 6);
            if (rR < rL) rR = rL;
            if (rB < rT) rB = rT;

            byte fallbackActionToSend = 255;

            lock (_touchLock)
            {
                if (_disposed) return;
                if (!_touchInitialized)
                {
                    if (action == 0)
                    {
                        if (!_fallbackMouseDown)
                        {
                            _fallbackMouseDown = true;
                            _fallbackTouchId = id;
                            _lastFallbackBounds = monBounds;
                            _lastFallbackNx = nx;
                            _lastFallbackNy = ny;
                            _lastFallbackFlip = flip180;
                            fallbackActionToSend = 1; // LEFTDOWN
                        }
                    }
                    else if (action == 1)
                    {
                        if (_fallbackMouseDown && id == _fallbackTouchId)
                        {
                            _lastFallbackBounds = monBounds;
                            _lastFallbackNx = nx;
                            _lastFallbackNy = ny;
                            _lastFallbackFlip = flip180;
                            fallbackActionToSend = 0; // MOVE
                        }
                    }
                    else
                    {
                        if (_fallbackMouseDown && id == _fallbackTouchId)
                        {
                            _fallbackMouseDown = false;
                            _lastFallbackBounds = monBounds;
                            _lastFallbackNx = nx;
                            _lastFallbackNy = ny;
                            _lastFallbackFlip = flip180;
                            fallbackActionToSend = 2; // LEFTUP (even on cancel)
                        }
                    }
                }
                else
                {
                    uint pid = id > 9 ? 9u : (uint)id;

                    // Convert any existing DOWN contacts to UPDATE so all held fingers stay valid together
                    List<uint> existingIds = new List<uint>(_activeTouches.Keys);
                    for (int i = 0; i < existingIds.Count; i++)
                    {
                        uint eid = existingIds[i];
                        if (eid == pid) continue;
                        Win32.POINTER_TOUCH_INFO held = _activeTouches[eid];
                        held.pointerInfo.pointerFlags = POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
                        held.pointerInfo.ptPixelLocationRaw = default(Win32.POINT);
                        held.rcContactRaw = default(Win32.RECT);
                        _activeTouches[eid] = held;
                    }

                    // Re-DOWN guard: if pid was left active (e.g., lost browser pointerup), lift cleanly before new DOWN
                    if (action == 0 && _activeTouches.ContainsKey(pid))
                    {
                        Win32.POINTER_TOUCH_INFO stale = _activeTouches[pid];
                        stale.pointerInfo.pointerFlags = POINTER_FLAG_UP;
                        stale.pointerInfo.ptPixelLocationRaw = default(Win32.POINT);
                        stale.rcContactRaw = default(Win32.RECT);
                        _activeTouches[pid] = stale;
                        Win32.POINTER_TOUCH_INFO[] liftArr = new Win32.POINTER_TOUCH_INFO[_activeTouches.Count];
                        _activeTouches.Values.CopyTo(liftArr, 0);
                        int liftErr;
                        bool liftOk = InjectTouchWithRetry(liftArr, out liftErr);
                        RecordTouchOutcomeLocked(liftOk, liftErr);
                        _lastTouchInjectTick = Stopwatch.GetTimestamp();
                        _activeTouches.Remove(pid);
                        if (!liftOk) _activeTouches.Clear();
                    }

                    Win32.POINTER_TOUCH_INFO cur = new Win32.POINTER_TOUCH_INFO();
                    cur.pointerInfo.pointerType = 2; // PT_TOUCH
                    cur.pointerInfo.pointerId = pid;
                    cur.pointerInfo.ptPixelLocation.X = cpx;
                    cur.pointerInfo.ptPixelLocation.Y = cpy;
                    cur.touchMask = 0x00000001u | 0x00000002u | 0x00000004u; // CONTACTAREA | ORIENTATION | PRESSURE
                    cur.rcContact = new Win32.RECT(rL, rT, rR, rB);
                    cur.orientation = 90u;
                    cur.pressure = (uint)Math.Max(1, Math.Min(1024, (int)(pressure * 1024f)));

                    bool removing = false;
                    if (action == 0)
                    {
                        cur.pointerInfo.pointerFlags = POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
                        if (_activeTouches.Count < 10)
                            _activeTouches[pid] = cur;
                    }
                    else if (action == 1)
                    {
                        if (!_activeTouches.ContainsKey(pid))
                        {
                            cur.pointerInfo.pointerFlags = POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
                            if (_activeTouches.Count < 10) _activeTouches[pid] = cur;
                        }
                        else
                        {
                            cur.pointerInfo.pointerFlags = POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
                            _activeTouches[pid] = cur;
                        }
                    }
                    else
                    {
                        removing = true;
                        Win32.POINTER_TOUCH_INFO prev;
                        if (!_activeTouches.TryGetValue(pid, out prev)) return;

                        // Microsoft InjectTouchInput contract: POINTER_FLAG_UP MUST match the preceding UPDATE's
                        // exact ptPixelLocation (otherwise ERROR_INVALID_PARAMETER=87 cancels all touches).
                        if (action == 2 && (prev.pointerInfo.ptPixelLocation.X != cpx || prev.pointerInfo.ptPixelLocation.Y != cpy))
                        {
                            Win32.POINTER_TOUCH_INFO upd = cur;
                            upd.pointerInfo.pointerFlags = POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
                            _activeTouches[pid] = upd;
                            Win32.POINTER_TOUCH_INFO[] moveArr = new Win32.POINTER_TOUCH_INFO[_activeTouches.Count];
                            _activeTouches.Values.CopyTo(moveArr, 0);
                            int moveErr;
                            bool moveOk = InjectTouchWithRetry(moveArr, out moveErr);
                            RecordTouchOutcomeLocked(moveOk, moveErr);
                            if (moveOk)
                            {
                                _lastTouchInjectTick = Stopwatch.GetTimestamp();
                                prev = upd;
                            }
                            else
                            {
                                cur.pointerInfo.ptPixelLocation = prev.pointerInfo.ptPixelLocation;
                                cur.rcContact = prev.rcContact;
                            }
                        }
                        else
                        {
                            cur.pointerInfo.ptPixelLocation = prev.pointerInfo.ptPixelLocation;
                            cur.rcContact = prev.rcContact;
                        }

                        cur.pointerInfo.pointerFlags = (action == 3)
                            ? (POINTER_FLAG_UP | POINTER_FLAG_CANCELED)
                            : POINTER_FLAG_UP;
                        _activeTouches[pid] = cur;
                    }

                    Win32.POINTER_TOUCH_INFO[] contacts = new Win32.POINTER_TOUCH_INFO[_activeTouches.Count];
                    _activeTouches.Values.CopyTo(contacts, 0);
                    int touchErr;
                    bool ok = InjectTouchWithRetry(contacts, out touchErr);
                    RecordTouchOutcomeLocked(ok, touchErr);
                    _lastTouchInjectTick = Stopwatch.GetTimestamp();
                    if (removing)
                    {
                        _activeTouches.Remove(pid);
                    }
                    if (_touchHeartbeatTimer != null)
                    {
                        try
                        {
                            if (ok && _activeTouches.Count > 0) _touchHeartbeatTimer.Change(40, 40);
                            else _touchHeartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite);
                        }
                        catch { }
                    }
                    if (ok) return;

                    _activeTouches.Clear();
                    if (_touchHeartbeatTimer != null)
                    {
                        try { _touchHeartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                    }
                    return;
                }
            }

            if (fallbackActionToSend != 255)
            {
                InjectMouse(monBounds, fallbackActionToSend, 0, nx, ny, 0, flip180);
            }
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

        public void InjectSystemGesture(string gesture)
        {
            if (string.IsNullOrEmpty(gesture)) return;
            ushort[] chord = null;
            if (gesture == "task_view") chord = new ushort[] { 0x5B, 0x09 };                // LWin + Tab
            else if (gesture == "show_desktop") chord = new ushort[] { 0x5B, 0x44 };       // LWin + D
            else if (gesture == "switch_next") chord = new ushort[] { 0x12, 0x09 };        // Alt + Tab
            else if (gesture == "switch_prev") chord = new ushort[] { 0x12, 0x10, 0x09 };  // Alt + Shift + Tab
            else if (gesture == "desk_next") chord = new ushort[] { 0x5B, 0x11, 0x27 };    // LWin + Ctrl + Right
            else if (gesture == "desk_prev") chord = new ushort[] { 0x5B, 0x11, 0x25 };    // LWin + Ctrl + Left
            else if (gesture == "quick_settings") chord = new ushort[] { 0x5B, 0x41 };     // LWin + A
            if (chord == null) return;

            int n = chord.Length;
            Win32.INPUT[] inp = new Win32.INPUT[n * 2];
            for (int i = 0; i < n; i++)
            {
                ushort vk = chord[i];
                inp[i].type = 1;
                inp[i].u.ki.wVk = vk;
                inp[i].u.ki.dwFlags = IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
            }
            for (int i = 0; i < n; i++)
            {
                ushort vk = chord[n - 1 - i];
                inp[n + i].type = 1;
                inp[n + i].u.ki.wVk = vk;
                inp[n + i].u.ki.dwFlags = (IsExtendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0u) | KEYEVENTF_KEYUP;
            }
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

        public void Dispose()
        {
            lock (_touchLock)
            {
                _disposed = true;
            }
            ClearActiveTouches();
            if (_touchHeartbeatTimer != null)
            {
                try { _touchHeartbeatTimer.Dispose(); } catch { }
                _touchHeartbeatTimer = null;
            }
        }
    }
}
