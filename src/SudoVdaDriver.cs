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
    internal sealed class VirtualMonitorHandle
    {
        public Guid MonitorGuid;
        public Win32.LUID AdapterLuid;
        public uint TargetId;
        public string GdiDeviceName;
        public int Width;
        public int Height;
        public int RefreshRate;
        public string FriendlyName;
    }

    internal sealed class SudoVdaDriver : IDisposable
    {
        private readonly object _lock = new object();
        private IntPtr _handle = IntPtr.Zero;
        private Thread _pingThread;
        private volatile bool _running;
        private readonly Dictionary<Guid, VirtualMonitorHandle> _monitors = new Dictionary<Guid, VirtualMonitorHandle>();
        private readonly Dictionary<Guid, VirtualMonitorHandle> _lastRemoved = new Dictionary<Guid, VirtualMonitorHandle>();
        private uint _watchdogTimeoutSec = 3;

        public bool IsOpen { get { return _handle != IntPtr.Zero && _handle != new IntPtr(-1); } }
        public string ProtocolVersionString { get; private set; }
        public string LastError { get; private set; }

        public SudoVdaDriver()
        {
            ProtocolVersionString = "Not connected";
            LastError = "";
        }

        public static bool IsDriverInstalled()
        {
            Guid g = Win32.SUVDA_INTERFACE_GUID;
            IntPtr hDev = Win32.SetupDiGetClassDevsW(ref g, null, IntPtr.Zero, Win32.DIGCF_PRESENT | Win32.DIGCF_DEVICEINTERFACE);
            if (hDev == IntPtr.Zero || hDev == new IntPtr(-1)) return false;
            try
            {
                Win32.SP_DEVICE_INTERFACE_DATA ifc = new Win32.SP_DEVICE_INTERFACE_DATA();
                ifc.cbSize = (uint)Marshal.SizeOf(typeof(Win32.SP_DEVICE_INTERFACE_DATA));
                return Win32.SetupDiEnumDeviceInterfaces(hDev, IntPtr.Zero, ref g, 0, ref ifc);
            }
            finally
            {
                Win32.SetupDiDestroyDeviceInfoList(hDev);
            }
        }

        public static bool InstallDriverElevated(string baseDir, out string message)
        {
            string bat = Path.Combine(baseDir, "driver", "install-driver.cmd");
            if (!File.Exists(bat))
            {
                try
                {
                    string parentBat = Path.GetFullPath(Path.Combine(baseDir, "..", "driver", "install-driver.cmd"));
                    if (File.Exists(parentBat)) bat = parentBat;
                }
                catch { }
            }
            if (!File.Exists(bat))
            {
                message = "Driver bundle not found at: " + bat;
                return false;
            }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = bat;
                psi.WorkingDirectory = Path.GetDirectoryName(bat);
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process p = Process.Start(psi);
                if (p != null) p.WaitForExit(30000);
                bool ok = IsDriverInstalled();
                message = ok ? "SudoVDA Virtual Display Driver installed!" : "Driver installer exited; check UAC approval.";
                return ok;
            }
            catch (Exception ex)
            {
                message = "Driver install cancelled or failed: " + ex.Message;
                return false;
            }
        }

        public bool Open()
        {
            lock (_lock)
            {
                if (IsOpen) return true;
                string devPath = FindDevicePath();
                if (string.IsNullOrEmpty(devPath))
                {
                    LastError = "SudoVDA driver not found. Click 'Install Driver' in Second Screen.";
                    return false;
                }

                IntPtr h = Win32.CreateFileW(
                    devPath,
                    Win32.GENERIC_READ | Win32.GENERIC_WRITE,
                    Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    Win32.OPEN_EXISTING,
                    Win32.FILE_ATTR_SUDOVDA,
                    IntPtr.Zero);

                if (h == IntPtr.Zero || h == new IntPtr(-1))
                {
                    LastError = "CreateFileW failed (" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }

                // Check protocol version
                Win32.SUVDA_PROTOCOL_VERSION ver;
                if (!GetProtocolVersion(h, out ver))
                {
                    Win32.CloseHandle(h);
                    LastError = "IOCTL_GET_PROTOCOL_VERSION failed";
                    return false;
                }
                if (ver.Major != 0 || ver.Minor < 2)
                {
                    Win32.CloseHandle(h);
                    LastError = string.Format("Incompatible SudoVDA protocol {0}.{1}.{2}", ver.Major, ver.Minor, ver.Incremental);
                    return false;
                }
                ProtocolVersionString = string.Format("{0}.{1}.{2}", ver.Major, ver.Minor, ver.Incremental);

                // Query watchdog timeout
                Win32.VIRTUAL_DISPLAY_GET_WATCHDOG_OUT wd;
                if (GetWatchdog(h, out wd) && wd.Timeout > 0)
                {
                    _watchdogTimeoutSec = wd.Timeout;
                }

                _handle = h;
                _running = true;
                _pingThread = new Thread(PingLoop);
                _pingThread.IsBackground = true;
                _pingThread.Name = "SudoVDA-Watchdog";
                _pingThread.Start();
                LastError = "";
                return true;
            }
        }

        private void PingLoop()
        {
            int intervalMs = (int)Math.Max(400, (_watchdogTimeoutSec * 1000) / 3);
            while (_running)
            {
                IntPtr h = _handle;
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                {
                    uint br;
                    Win32.DeviceIoControl(h, Win32.IOCTL_DRIVER_PING, IntPtr.Zero, 0, IntPtr.Zero, 0, out br, IntPtr.Zero);
                }
                int slept = 0;
                while (_running && slept < intervalMs)
                {
                    Thread.Sleep(100);
                    slept += 100;
                }
            }
        }

        private static readonly Guid[] SlotMonitorGuids = new Guid[]
        {
            new Guid("a1000001-5ec0-4d00-9a01-000000000001"),
            new Guid("a1000002-5ec0-4d00-9a02-000000000002"),
            new Guid("a1000003-5ec0-4d00-9a03-000000000003")
        };

        public unsafe VirtualMonitorHandle AddDisplay(int slotId, int width, int height, int refreshHz, string deviceName, string serial)
        {
            lock (_lock)
            {
                if (!IsOpen && !Open()) return null;

                // Sanitize to even dimensions supported cleanly by Windows & H.264
                int w = Math.Max(640, Math.Min(3840, (width / 2) * 2));
                int h = Math.Max(480, Math.Min(2160, (height / 2) * 2));
                int hz = Math.Max(30, Math.Min(144, refreshHz));

                Guid guid = (slotId >= 1 && slotId <= SlotMonitorGuids.Length) ? SlotMonitorGuids[slotId - 1] : Guid.NewGuid();
                // Clean any stale previous monitor on this exact slot GUID first and wait for Windows CCD teardown
                if (_monitors.ContainsKey(guid))
                {
                    RemoveDisplayInternal(guid, true);
                }
                else
                {
                    VirtualMonitorHandle prevRemoved;
                    if (_lastRemoved.TryGetValue(guid, out prevRemoved))
                    {
                        if (prevRemoved != null)
                        {
                            HashSet<string> otherOwnedPrev = CollectOwnedGdiNames(guid);
                            if (IsMonitorActive(prevRemoved, otherOwnedPrev))
                            {
                                for (int wTry = 0; wTry < 30; wTry++)
                                {
                                    Thread.Sleep(40);
                                    if (!IsMonitorActive(prevRemoved, otherOwnedPrev)) break;
                                }
                                Thread.Sleep(100);
                            }
                        }
                        _lastRemoved.Remove(guid);
                    }
                }

                HashSet<string> ownedGdi = CollectOwnedGdiNames(guid);

                Win32.VIRTUAL_DISPLAY_ADD_PARAMS prm = new Win32.VIRTUAL_DISPLAY_ADD_PARAMS();
                prm.Width = (uint)w;
                prm.Height = (uint)h;
                prm.RefreshRate = (uint)(hz * 1000);
                prm.MonitorGuid = guid;

                string safeName = SanitizeAscii(deviceName, 13, "SecondScreen");
                string safeSer = SanitizeAscii(serial, 13, "SS0001");
                byte[] nb = Encoding.ASCII.GetBytes(safeName);
                byte[] sb = Encoding.ASCII.GetBytes(safeSer);
                for (int i = 0; i < nb.Length && i < 13; i++) prm.DeviceName[i] = nb[i];
                for (int i = 0; i < sb.Length && i < 13; i++) prm.SerialNumber[i] = sb[i];

                Win32.VIRTUAL_DISPLAY_ADD_OUT addOut = new Win32.VIRTUAL_DISPLAY_ADD_OUT();
                uint br;
                bool ok = false;
                for (int ioTry = 0; ioTry < 3; ioTry++)
                {
                    ok = Win32.DeviceIoControl(
                        _handle,
                        Win32.IOCTL_ADD_VIRTUAL_DISPLAY,
                        (IntPtr)(&prm),
                        (uint)Marshal.SizeOf(typeof(Win32.VIRTUAL_DISPLAY_ADD_PARAMS)),
                        (IntPtr)(&addOut),
                        (uint)Marshal.SizeOf(typeof(Win32.VIRTUAL_DISPLAY_ADD_OUT)),
                        out br,
                        IntPtr.Zero);
                    if (ok) break;
                    Thread.Sleep(120);
                }

                if (!ok)
                {
                    LastError = "IOCTL_ADD_VIRTUAL_DISPLAY failed (" + Marshal.GetLastWin32Error() + ")";
                    return null;
                }

                // Poll Windows QueryDisplayConfig until this EXACT TargetId materializes as an independent extended display
                string gdiName = null;
                Win32.LUID matchedLuid = addOut.AdapterLuid;
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    gdiName = FindDisplayNameByTarget(addOut.AdapterLuid, addOut.TargetId, ownedGdi, out matchedLuid);
                    if (!string.IsNullOrEmpty(gdiName)) break;
                    Thread.Sleep(55);
                }

                if (string.IsNullOrEmpty(gdiName))
                {
                    // On fresh Windows 11 installs, brand-new virtual monitors default to Clone/Duplicate. Force Extended topology first.
                    Win32.SetDisplayConfig(0, null, 0, null, Win32.SDC_APPLY | Win32.SDC_TOPOLOGY_EXTEND);
                    for (int attempt = 0; attempt < 10; attempt++)
                    {
                        Thread.Sleep(65);
                        gdiName = FindDisplayNameByTarget(addOut.AdapterLuid, addOut.TargetId, ownedGdi, out matchedLuid);
                        if (!string.IsNullOrEmpty(gdiName)) break;
                    }
                }

                if (string.IsNullOrEmpty(gdiName))
                {
                    // Explicitly activate this inactive target path in QDC_ALL_PATHS (retry cleanly during PnP arrival)
                    for (int actTry = 0; actTry < 5 && string.IsNullOrEmpty(gdiName); actTry++)
                    {
                        ActivateTargetPath(addOut.AdapterLuid, addOut.TargetId);
                        for (int attempt = 0; attempt < 5; attempt++)
                        {
                            Thread.Sleep(60);
                            gdiName = FindDisplayNameByTarget(addOut.AdapterLuid, addOut.TargetId, ownedGdi, out matchedLuid);
                            if (!string.IsNullOrEmpty(gdiName)) break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(gdiName))
                {
                    LastError = string.Format("Virtual monitor target {0} did not activate in Windows display config.", addOut.TargetId);
                    RemoveDisplayInternal(guid, true);
                    return null;
                }

                ApplyExactMode(gdiName, w, h, hz);

                // Post-add PnP stability verification: confirm monitor did not blink away or get renumbered
                Thread.Sleep(70);
                Win32.LUID confirmLuid;
                string confirmedGdi = FindDisplayNameByTarget(matchedLuid, addOut.TargetId, ownedGdi, out confirmLuid);
                if (string.IsNullOrEmpty(confirmedGdi))
                {
                    ActivateTargetPath(addOut.AdapterLuid, addOut.TargetId);
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        Thread.Sleep(60);
                        confirmedGdi = FindDisplayNameByTarget(addOut.AdapterLuid, addOut.TargetId, ownedGdi, out confirmLuid);
                        if (!string.IsNullOrEmpty(confirmedGdi)) break;
                    }
                }
                if (string.IsNullOrEmpty(confirmedGdi))
                {
                    LastError = string.Format("Virtual monitor target {0} vanished during PnP settle.", addOut.TargetId);
                    RemoveDisplayInternal(guid, true);
                    return null;
                }
                matchedLuid = confirmLuid;
                if (!string.Equals(confirmedGdi, gdiName, StringComparison.OrdinalIgnoreCase))
                {
                    gdiName = confirmedGdi;
                    ApplyExactMode(gdiName, w, h, hz);
                }
                else
                {
                    Win32.DEVMODE chk = new Win32.DEVMODE();
                    chk.dmSize = (ushort)Marshal.SizeOf(typeof(Win32.DEVMODE));
                    if (!Win32.EnumDisplaySettingsW(gdiName, -1, ref chk) || chk.dmPelsWidth != (uint)w || chk.dmPelsHeight != (uint)h || chk.dmDisplayOrientation != 0)
                    {
                        ApplyExactMode(gdiName, w, h, hz);
                    }
                }

                VirtualMonitorHandle vm = new VirtualMonitorHandle();
                vm.MonitorGuid = guid;
                vm.AdapterLuid = matchedLuid;
                vm.TargetId = addOut.TargetId;
                vm.GdiDeviceName = gdiName;
                vm.Width = w;
                vm.Height = h;
                vm.RefreshRate = hz;
                vm.FriendlyName = deviceName;
                _monitors[guid] = vm;
                return vm;
            }
        }

        private static bool ActivateTargetPath(Win32.LUID adapterLuid, uint targetId)
        {
            uint pc, mc;
            if (Win32.GetDisplayConfigBufferSizes(1, out pc, out mc) != 0 || pc == 0) return false;
            Win32.DISPLAYCONFIG_PATH_INFO[] paths = new Win32.DISPLAYCONFIG_PATH_INFO[pc];
            Win32.DISPLAYCONFIG_MODE_INFO[] modes = new Win32.DISPLAYCONFIG_MODE_INFO[mc];
            if (Win32.QueryDisplayConfig(1, ref pc, paths, ref mc, modes, IntPtr.Zero) != 0) return false;

            List<Win32.DISPLAYCONFIG_PATH_INFO> nextPaths = new List<Win32.DISPLAYCONFIG_PATH_INFO>();
            HashSet<string> usedSources = new HashSet<string>();
            bool alreadyActive = false;

            for (int i = 0; i < pc; i++)
            {
                if ((paths[i].flags & 1) != 0)
                {
                    Win32.DISPLAYCONFIG_PATH_INFO p = paths[i];
                    p.sourceInfo.modeInfoIdx = 0xFFFFFFFF;
                    p.targetInfo.modeInfoIdx = 0xFFFFFFFF;
                    nextPaths.Add(p);
                    usedSources.Add(string.Format("{0}:{1}:{2}", p.sourceInfo.adapterId.HighPart, p.sourceInfo.adapterId.LowPart, p.sourceInfo.id));
                    if (p.targetInfo.id == targetId &&
                        p.targetInfo.adapterId.LowPart == adapterLuid.LowPart &&
                        p.targetInfo.adapterId.HighPart == adapterLuid.HighPart)
                    {
                        alreadyActive = true;
                    }
                }
            }
            if (alreadyActive) return true;

            int chosen = -1;
            for (int pass = 0; pass < 2 && chosen < 0; pass++)
            {
                for (int i = 0; i < pc; i++)
                {
                    if ((paths[i].flags & 1) != 0) continue;
                    if (paths[i].targetInfo.id != targetId || paths[i].targetInfo.targetAvailable == 0) continue;
                    if (pass == 0 && (paths[i].targetInfo.adapterId.LowPart != adapterLuid.LowPart || paths[i].targetInfo.adapterId.HighPart != adapterLuid.HighPart))
                        continue;
                    string srcKey = string.Format("{0}:{1}:{2}", paths[i].sourceInfo.adapterId.HighPart, paths[i].sourceInfo.adapterId.LowPart, paths[i].sourceInfo.id);
                    if (usedSources.Contains(srcKey)) continue;
                    chosen = i;
                    break;
                }
            }

            if (chosen < 0) return false;
            Win32.DISPLAYCONFIG_PATH_INFO addP = paths[chosen];
            addP.flags |= 1; // DISPLAYCONFIG_PATH_ACTIVE
            addP.sourceInfo.modeInfoIdx = 0xFFFFFFFF;
            addP.targetInfo.modeInfoIdx = 0xFFFFFFFF;
            nextPaths.Add(addP);

            Win32.DISPLAYCONFIG_PATH_INFO[] arr = nextPaths.ToArray();
            uint fl = Win32.SDC_APPLY | Win32.SDC_USE_SUPPLIED_DISPLAY_CONFIG | Win32.SDC_ALLOW_CHANGES | Win32.SDC_SAVE_TO_DATABASE;
            int err = Win32.SetDisplayConfig((uint)arr.Length, arr, 0, null, fl);
            if (err != 0)
            {
                err = Win32.SetDisplayConfig((uint)arr.Length, arr, 0, null, Win32.SDC_APPLY | Win32.SDC_USE_SUPPLIED_DISPLAY_CONFIG | Win32.SDC_ALLOW_CHANGES);
            }
            return err == 0;
        }

        private static void ApplyExactMode(string gdiName, int w, int h, int hz)
        {
            try
            {
                for (int tries = 0; tries < 2; tries++)
                {
                    Win32.DEVMODE dm = new Win32.DEVMODE();
                    dm.dmSize = (ushort)Marshal.SizeOf(typeof(Win32.DEVMODE));
                    if (!Win32.EnumDisplaySettingsW(gdiName, -1, ref dm))
                    {
                        Thread.Sleep(80);
                        continue;
                    }
                    if (dm.dmPelsWidth == (uint)w && dm.dmPelsHeight == (uint)h && dm.dmDisplayOrientation == 0)
                        return;

                    dm.dmDisplayOrientation = 0;
                    dm.dmPelsWidth = (uint)w;
                    dm.dmPelsHeight = (uint)h;
                    dm.dmDisplayFrequency = (uint)hz;
                    dm.dmFields = 0x00000080 | 0x00080000 | 0x00100000 | 0x00400000;
                    int res = Win32.ChangeDisplaySettingsExW(gdiName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
                    if (res != 0)
                    {
                        dm.dmFields = 0x00000080 | 0x00080000 | 0x00100000;
                        res = Win32.ChangeDisplaySettingsExW(gdiName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
                    }
                    if (res != 0)
                    {
                        dm.dmFields = 0x00080000 | 0x00100000;
                        res = Win32.ChangeDisplaySettingsExW(gdiName, ref dm, IntPtr.Zero, 0, IntPtr.Zero);
                    }
                    Thread.Sleep(110);
                    if (res == 0) return;
                }
            }
            catch { }
        }

        private HashSet<string> CollectOwnedGdiNames(Guid excludeGuid)
        {
            HashSet<string> owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<Guid, VirtualMonitorHandle> kv in _monitors)
            {
                if (kv.Key == excludeGuid) continue;
                if (kv.Value != null && !string.IsNullOrEmpty(kv.Value.GdiDeviceName))
                    owned.Add(kv.Value.GdiDeviceName);
            }
            return owned;
        }

        private unsafe bool RemoveDisplayInternal(Guid guid, bool waitForTeardown)
        {
            VirtualMonitorHandle oldVm;
            _monitors.TryGetValue(guid, out oldVm);
            _monitors.Remove(guid);
            if (oldVm != null) _lastRemoved[guid] = oldVm;

            if (!IsOpen) return false;
            Win32.VIRTUAL_DISPLAY_REMOVE_PARAMS prm = new Win32.VIRTUAL_DISPLAY_REMOVE_PARAMS();
            prm.MonitorGuid = guid;
            uint br;
            bool ok = Win32.DeviceIoControl(
                _handle,
                Win32.IOCTL_REMOVE_VIRTUAL_DISPLAY,
                (IntPtr)(&prm),
                (uint)Marshal.SizeOf(typeof(Win32.VIRTUAL_DISPLAY_REMOVE_PARAMS)),
                IntPtr.Zero,
                0,
                out br,
                IntPtr.Zero);

            if (waitForTeardown)
            {
                VirtualMonitorHandle waitVm = oldVm;
                if (waitVm == null) _lastRemoved.TryGetValue(guid, out waitVm);
                if (waitVm != null)
                {
                    HashSet<string> otherOwned = CollectOwnedGdiNames(guid);
                    for (int wTry = 0; wTry < 30; wTry++)
                    {
                        if (!IsMonitorActive(waitVm, otherOwned)) break;
                        Thread.Sleep(40);
                    }
                    Thread.Sleep(100);
                }
                _lastRemoved.Remove(guid);
            }
            return ok;
        }

        public bool RemoveDisplay(Guid guid)
        {
            lock (_lock)
            {
                return RemoveDisplayInternal(guid, true);
            }
        }

        public bool RemoveDisplay(VirtualMonitorHandle handle)
        {
            if (handle == null) return false;
            lock (_lock)
            {
                VirtualMonitorHandle cur;
                if (!_monitors.TryGetValue(handle.MonitorGuid, out cur) || !ReferenceEquals(cur, handle))
                    return false;
                return RemoveDisplayInternal(handle.MonitorGuid, true);
            }
        }

        public void RemoveAll()
        {
            lock (_lock)
            {
                List<VirtualMonitorHandle> removed = new List<VirtualMonitorHandle>(_monitors.Values);
                List<Guid> guids = new List<Guid>(_monitors.Keys);
                foreach (Guid g in guids)
                {
                    RemoveDisplayInternal(g, false);
                }
                _monitors.Clear();

                if (removed.Count > 0)
                {
                    for (int wTry = 0; wTry < 25; wTry++)
                    {
                        bool anyActive = false;
                        for (int i = 0; i < removed.Count; i++)
                        {
                            if (removed[i] != null && IsMonitorActive(removed[i], null))
                            {
                                anyActive = true;
                                break;
                            }
                        }
                        if (!anyActive) break;
                        Thread.Sleep(40);
                    }
                    Thread.Sleep(80);
                }
                _lastRemoved.Clear();
            }
        }

        public void Dispose()
        {
            RemoveAll();
            _running = false;
            lock (_lock)
            {
                if (IsOpen)
                {
                    Win32.CloseHandle(_handle);
                    _handle = IntPtr.Zero;
                }
            }
        }

        private static string SanitizeAscii(string input, int maxLen, string fallback)
        {
            if (string.IsNullOrEmpty(input)) return fallback;
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < input.Length && sb.Length < maxLen; i++)
            {
                char c = input[i];
                if (c >= 32 && c <= 126) sb.Append(c);
            }
            return sb.Length > 0 ? sb.ToString() : fallback;
        }

        private static string FindDevicePath()
        {
            Guid g = Win32.SUVDA_INTERFACE_GUID;
            IntPtr hDev = Win32.SetupDiGetClassDevsW(ref g, null, IntPtr.Zero, Win32.DIGCF_PRESENT | Win32.DIGCF_DEVICEINTERFACE);
            if (hDev == IntPtr.Zero || hDev == new IntPtr(-1)) return null;
            try
            {
                Win32.SP_DEVICE_INTERFACE_DATA ifc = new Win32.SP_DEVICE_INTERFACE_DATA();
                ifc.cbSize = (uint)Marshal.SizeOf(typeof(Win32.SP_DEVICE_INTERFACE_DATA));
                if (!Win32.SetupDiEnumDeviceInterfaces(hDev, IntPtr.Zero, ref g, 0, ref ifc)) return null;

                uint reqSize;
                Win32.SetupDiGetDeviceInterfaceDetailW(hDev, ref ifc, IntPtr.Zero, 0, out reqSize, IntPtr.Zero);
                if (reqSize < 8) return null;

                IntPtr buf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    // On 64-bit Windows, SP_DEVICE_INTERFACE_DETAIL_DATA_W.cbSize is 8
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!Win32.SetupDiGetDeviceInterfaceDetailW(hDev, ref ifc, buf, reqSize, out reqSize, IntPtr.Zero))
                        return null;
                    return Marshal.PtrToStringUni(new IntPtr(buf.ToInt64() + 4));
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                Win32.SetupDiDestroyDeviceInfoList(hDev);
            }
        }

        private static unsafe bool GetProtocolVersion(IntPtr h, out Win32.SUVDA_PROTOCOL_VERSION ver)
        {
            Win32.SUVDA_PROTOCOL_VERSION tmp = new Win32.SUVDA_PROTOCOL_VERSION();
            uint br;
            bool ok = Win32.DeviceIoControl(h, Win32.IOCTL_GET_PROTOCOL_VERSION, IntPtr.Zero, 0, (IntPtr)(&tmp), 4, out br, IntPtr.Zero);
            ver = tmp;
            return ok && br >= 4;
        }

        private static unsafe bool GetWatchdog(IntPtr h, out Win32.VIRTUAL_DISPLAY_GET_WATCHDOG_OUT wd)
        {
            Win32.VIRTUAL_DISPLAY_GET_WATCHDOG_OUT tmp = new Win32.VIRTUAL_DISPLAY_GET_WATCHDOG_OUT();
            uint br;
            bool ok = Win32.DeviceIoControl(h, Win32.IOCTL_GET_WATCHDOG, IntPtr.Zero, 0, (IntPtr)(&tmp), 8, out br, IntPtr.Zero);
            wd = tmp;
            return ok && br >= 8;
        }

        private static bool IsMonitorActive(VirtualMonitorHandle vm, HashSet<string> otherOwnedGdi)
        {
            if (vm == null) return false;
            uint pc, mc;
            if (Win32.GetDisplayConfigBufferSizes(Win32.QDC_ONLY_ACTIVE_PATHS, out pc, out mc) != 0 || pc == 0)
                return false;
            Win32.DISPLAYCONFIG_PATH_INFO[] paths = new Win32.DISPLAYCONFIG_PATH_INFO[pc];
            Win32.DISPLAYCONFIG_MODE_INFO[] modes = new Win32.DISPLAYCONFIG_MODE_INFO[mc];
            if (Win32.QueryDisplayConfig(Win32.QDC_ONLY_ACTIVE_PATHS, ref pc, paths, ref mc, modes, IntPtr.Zero) != 0)
                return false;

            bool checkGdi = !string.IsNullOrEmpty(vm.GdiDeviceName) && (otherOwnedGdi == null || !otherOwnedGdi.Contains(vm.GdiDeviceName));
            for (int i = 0; i < pc; i++)
            {
                if (paths[i].targetInfo.id == vm.TargetId &&
                    paths[i].targetInfo.adapterId.LowPart == vm.AdapterLuid.LowPart &&
                    paths[i].targetInfo.adapterId.HighPart == vm.AdapterLuid.HighPart)
                {
                    return true;
                }
                if (checkGdi)
                {
                    Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME sn = new Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    sn.header.type = Win32.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    sn.header.size = (uint)Marshal.SizeOf(typeof(Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    sn.header.adapterId = paths[i].sourceInfo.adapterId;
                    sn.header.id = paths[i].sourceInfo.id;
                    if (Win32.DisplayConfigGetDeviceInfo(ref sn) == 0 &&
                        !string.IsNullOrEmpty(sn.viewGdiDeviceName) &&
                        string.Equals(sn.viewGdiDeviceName, vm.GdiDeviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool IsPrimarySourcePath(Win32.DISPLAYCONFIG_PATH_INFO path, Win32.DISPLAYCONFIG_MODE_INFO[] modes, uint mc)
        {
            uint mIdx = path.sourceInfo.modeInfoIdx;
            if (mIdx < mc && modes[mIdx].infoType == Win32.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
            {
                return modes[mIdx].sourceMode.posX == 0 && modes[mIdx].sourceMode.posY == 0;
            }
            return false;
        }

        private static bool IsSourceShared(Win32.DISPLAYCONFIG_PATH_INFO[] paths, uint pc, int idx)
        {
            Win32.LUID sa = paths[idx].sourceInfo.adapterId;
            uint sid = paths[idx].sourceInfo.id;
            for (int j = 0; j < pc; j++)
            {
                if (j == idx) continue;
                if (paths[j].sourceInfo.id == sid &&
                    paths[j].sourceInfo.adapterId.LowPart == sa.LowPart &&
                    paths[j].sourceInfo.adapterId.HighPart == sa.HighPart)
                {
                    return true;
                }
            }
            return false;
        }

        private static string FindDisplayNameByTarget(Win32.LUID adapterLuid, uint targetId, HashSet<string> excludeGdi, out Win32.LUID matchedLuid)
        {
            matchedLuid = adapterLuid;
            uint pc, mc;
            if (Win32.GetDisplayConfigBufferSizes(Win32.QDC_ONLY_ACTIVE_PATHS, out pc, out mc) != 0 || pc == 0)
                return null;
            Win32.DISPLAYCONFIG_PATH_INFO[] paths = new Win32.DISPLAYCONFIG_PATH_INFO[pc];
            Win32.DISPLAYCONFIG_MODE_INFO[] modes = new Win32.DISPLAYCONFIG_MODE_INFO[mc];
            if (Win32.QueryDisplayConfig(Win32.QDC_ONLY_ACTIVE_PATHS, ref pc, paths, ref mc, modes, IntPtr.Zero) != 0)
                return null;

            for (int i = 0; i < pc; i++)
            {
                if (paths[i].targetInfo.id == targetId &&
                    paths[i].targetInfo.adapterId.LowPart == adapterLuid.LowPart &&
                    paths[i].targetInfo.adapterId.HighPart == adapterLuid.HighPart)
                {
                    if (IsSourceShared(paths, pc, i)) return null;
                    Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME sn = new Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    sn.header.type = Win32.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    sn.header.size = (uint)Marshal.SizeOf(typeof(Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    sn.header.adapterId = paths[i].sourceInfo.adapterId;
                    sn.header.id = paths[i].sourceInfo.id;
                    if (Win32.DisplayConfigGetDeviceInfo(ref sn) == 0 && !string.IsNullOrEmpty(sn.viewGdiDeviceName))
                    {
                        if (excludeGdi != null && excludeGdi.Contains(sn.viewGdiDeviceName)) continue;
                        matchedLuid = paths[i].targetInfo.adapterId;
                        return sn.viewGdiDeviceName;
                    }
                }
            }
            // Fallback match by targetId alone if adapter LUID differs from render adapter (never match Primary or another slot's GDI!)
            for (int i = 0; i < pc; i++)
            {
                if (paths[i].targetInfo.id == targetId)
                {
                    if (IsSourceShared(paths, pc, i) || IsPrimarySourcePath(paths[i], modes, mc)) continue;
                    Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME sn = new Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    sn.header.type = Win32.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    sn.header.size = (uint)Marshal.SizeOf(typeof(Win32.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    sn.header.adapterId = paths[i].sourceInfo.adapterId;
                    sn.header.id = paths[i].sourceInfo.id;
                    if (Win32.DisplayConfigGetDeviceInfo(ref sn) == 0 && !string.IsNullOrEmpty(sn.viewGdiDeviceName))
                    {
                        if (excludeGdi != null && excludeGdi.Contains(sn.viewGdiDeviceName)) continue;
                        matchedLuid = paths[i].targetInfo.adapterId;
                        return sn.viewGdiDeviceName;
                    }
                }
            }
            return null;
        }
    }
}
