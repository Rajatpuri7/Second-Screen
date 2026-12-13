// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace SecondScreen
{
    public static class Program
    {
        private static Mutex _mutex;
        private static HubController _hub;
        private static IntPtr _msgHwnd = IntPtr.Zero;
        private static IntPtr _appHwnd = IntPtr.Zero;
        private static Process _browserProc = null;
        private static volatile bool _guiLaunched = false;
        private static volatile bool _shuttingDown = false;
        private static int _cleanupDone = 0;
        private static string _edgeDir;
        private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "SecondScreen.log");

        private static void Log(string msg)
        {
            try
            {
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 262144)
                {
                    File.WriteAllText(LogPath, "", Encoding.UTF8);
                }
                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try { Win32.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log("UNHANDLED: " + (e.ExceptionObject != null ? e.ExceptionObject.ToString() : "unknown"));
                CleanupAll();
            };
            AppDomain.CurrentDomain.ProcessExit += delegate(object s, EventArgs e)
            {
                CleanupAll();
            };

            bool headless = false;
            bool selfTest = false;
            bool benchCodecs = false;
            bool showVersion = false;
            int port = NetServer.DefaultPort;
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            bool explicitBaseDir = false;
            string hostToken = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--headless") headless = true;
                else if (args[i] == "--self-test") selfTest = true;
                else if (args[i] == "--bench-codecs") benchCodecs = true;
                else if (args[i] == "--version" || args[i] == "-v") showVersion = true;
                else if (args[i] == "--port" && i + 1 < args.Length) int.TryParse(args[++i], out port);
                else if (args[i] == "--basedir" && i + 1 < args.Length) { baseDir = args[++i]; explicitBaseDir = true; }
                else if (args[i] == "--host-token" && i + 1 < args.Length) hostToken = args[++i];
            }

            if (showVersion)
            {
                object[] attrs = typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
                string ver = attrs.Length > 0 ? ((System.Reflection.AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion : "1.0.0";
                Console.WriteLine("Second Screen " + ver);
                return 0;
            }

            if (!explicitBaseDir && !File.Exists(Path.Combine(baseDir, "driver", "install-driver.cmd")))
            {
                try
                {
                    string parentDir = Path.GetFullPath(Path.Combine(baseDir, ".."));
                    if (File.Exists(Path.Combine(parentDir, "driver", "install-driver.cmd")))
                    {
                        baseDir = parentDir;
                    }
                }
                catch { }
            }

            EmbeddedAssets.BaseDir = baseDir;

            if (selfTest)
            {
                return RunSelfTest();
            }
            if (benchCodecs)
            {
                return RunCodecBenchmark();
            }

            bool createdNew;
            _mutex = new Mutex(true, "Global\\SecondScreen_App_Mutex", out createdNew);
            if (!createdNew)
            {
                IntPtr existing = FindSecondScreenWindow();
                if (existing != IntPtr.Zero)
                {
                    Win32.ShowWindow(existing, 9);
                    Win32.SetForegroundWindow(existing);
                }
                return 0;
            }

            if (!headless)
            {
                _edgeDir = Path.Combine(Path.GetTempPath(), "SecondScreen_UI");
            }

            try
            {
                _hub = new HubController(baseDir, port, RequestShutdown, hostToken);
                _hub.Start();
                int activePort = _hub.Network.Port;
                Log("Second Screen started on port " + activePort + " (LAN " + _hub.Network.LanIp + ", FW_OK=" + _hub.Network.FirewallOk + ")");

                if (headless)
                {
                    Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e)
                    {
                        e.Cancel = true;
                        RequestShutdown();
                    };
                    while (!_shuttingDown) Thread.Sleep(100);
                    return 0;
                }

                LaunchGuiWindow(activePort, _hub.HostToken);
                RunMessageLoopWithHotkeys();
                return 0;
            }
            catch (Exception ex)
            {
                Log("FATAL STARTUP ERROR: " + ex.ToString());
                if (!headless)
                {
                    try
                    {
                        MessageBox.Show(
                            "Second Screen could not start:\n\n" + ex.Message + "\n\nDiagnostic log saved to:\n" + LogPath,
                            "Second Screen Startup Error",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                    }
                    catch { }
                }
                else
                {
                    Console.Error.WriteLine("SECONDSCREEN_ERROR: " + ex.Message);
                }
                return 1;
            }
            finally
            {
                CleanupAll();
                try { if (_mutex != null) _mutex.ReleaseMutex(); } catch { }
            }
        }

        private static int RunCodecBenchmark()
        {
            bool timerBoosted = false;
            try { timerBoosted = (Win32.timeBeginPeriod(1) == 0); } catch { }
            try
            {
                using (DxgiCapture cap = new DxgiCapture())
                using (DirtyTileEncoder delta = new DirtyTileEncoder())
                using (MfH264Encoder h264 = new MfH264Encoder())
                {
                bool capOk = cap.Initialize(null);
                if (!capOk)
                {
                    Console.WriteLine("{\"ok\":false,\"error\":\"capture_init_failed\"}");
                    return 1;
                }

                CapturedFrame cf = new CapturedFrame();
                Stopwatch sw = new Stopwatch();
                int capCount = 0;
                int deltaCount = 0;
                double capMsSum = 0;
                double deltaFullMsSum = 0;
                long deltaFullBytesSum = 0;
                double deltaSmallMsSum = 0;
                long deltaSmallBytesSum = 0;

                for (int i = 0; i < 14; i++)
                {
                    bool got = cap.Capture(8, cf, true);
                    if (!got || !cf.PixelsChanged) continue;
                    if (cap.LastCopyMs > 0.0)
                    {
                        capCount++;
                        capMsSum += cap.LastCopyMs;
                    }

                    sw.Restart();
                    byte[] fullPkt = delta.Encode(cf, (uint)(i + 1), i, 80);
                    double fullMs = sw.Elapsed.TotalMilliseconds;

                    // Typical typing / UI dirty rect (256x128 changed region)
                    cf.DirtyRects.Clear();
                    cf.DirtyRects.Add(new Win32.RECT(100, 100, Math.Min(cf.Width, 356), Math.Min(cf.Height, 228)));
                    sw.Restart();
                    byte[] smallPkt = delta.Encode(cf, (uint)(i + 100), i, 86);
                    double smallMs = sw.Elapsed.TotalMilliseconds;

                    // Skip 2 JIT/threadpool warmup passes for steady-state measurement
                    if (i >= 2)
                    {
                        deltaCount++;
                        deltaFullMsSum += fullMs;
                        if (fullPkt != null) deltaFullBytesSum += fullPkt.Length;
                        deltaSmallMsSum += smallMs;
                        if (smallPkt != null) deltaSmallBytesSum += smallPkt.Length;
                    }
                }

                bool h264Ok = cap.CanZeroCopyGpu &&
                    h264.InitializeGpu(cap.D3DDevice, cap.D3DContext, cap.AdapterLuidLow, cap.AdapterLuidHigh, cap.Width, cap.Height, 60, 12);
                if (!h264Ok) h264Ok = h264.Initialize(cap.Width, cap.Height, 60, 12);
                int h264Frames = 0;
                double h264MsSum = 0;
                long h264BytesSum = 0;
                int initSegBytes = 0;
                if (h264Ok && cf.Bgra != null)
                {
                    for (int i = 0; i < 20; i++)
                    {
                        bool isKey;
                        byte[] newInit;
                        byte[] frag = null;
                        double ems = 0;
                        if (i == 0) h264.ForceKeyFrame();
                        if (h264.IsGpuZeroCopy && cap.CanZeroCopyGpu && cap.HasValidFrame)
                        {
                            cap.CaptureWithGpuHook(8, cf, true, delegate(IntPtr gpuTex)
                            {
                                sw.Restart();
                                frag = h264.EncodeGpuTexturePacket(gpuTex, 0x03, (uint)(i + 1), i, true, out isKey, out newInit);
                                ems = sw.Elapsed.TotalMilliseconds;
                                return frag != null && frag.Length > 0;
                            });
                        }
                        if (frag == null)
                        {
                            sw.Restart();
                            frag = h264.EncodeCpuPacket(cf.Bgra, cf.Stride, 0x03, (uint)(i + 1), i, true, out isKey, out newInit);
                            ems = sw.Elapsed.TotalMilliseconds;
                        }
                        if (h264.Fmp4InitSegment != null) initSegBytes = h264.Fmp4InitSegment.Length;
                        if (frag != null && frag.Length > 0 && i >= 4)
                        {
                            h264Frames++;
                            h264MsSum += ems;
                            h264BytesSum += Math.Max(0, frag.Length - 14);
                        }
                    }
                }

                int cdiv = Math.Max(1, capCount);
                int ddiv = Math.Max(1, deltaCount);
                int hdiv = Math.Max(1, h264Frames);
                string json = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "{{\"ok\":true,\"width\":{0},\"height\":{1},\"capture_engine\":\"{2}\",\"capture_ms\":{3:F2},\"delta_full_ms\":{4:F2},\"delta_full_kb\":{5:F1},\"delta_tile_ms\":{6:F2},\"delta_tile_kb\":{7:F1},\"h264_ok\":{8},\"h264_hw\":{9},\"h264_name\":\"{10}\",\"h264_avc\":\"{11}\",\"h264_frames\":{12},\"h264_ms\":{13:F2},\"h264_kb\":{14:F1},\"fmp4_init_bytes\":{15}}}",
                    cap.Width, cap.Height, cap.CaptureEngineName,
                    capMsSum / cdiv, deltaFullMsSum / ddiv, (deltaFullBytesSum / (double)ddiv) / 1024.0,
                    deltaSmallMsSum / ddiv, (deltaSmallBytesSum / (double)ddiv) / 1024.0,
                    h264Ok ? "true" : "false", h264.IsHardware ? "true" : "false",
                    (h264.EncoderName ?? "").Replace("\\", "\\\\").Replace("\"", "\\\""),
                    (h264.AvcCodecString ?? "avc1.42E01E"),
                    h264Frames, h264MsSum / hdiv, (h264BytesSum / (double)hdiv) / 1024.0, initSegBytes);
                Console.WriteLine(json);
                try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "secondscreen_bench.json"), json, Encoding.UTF8); } catch { }
                return 0;
                }
            }
            finally
            {
                if (timerBoosted) { try { Win32.timeEndPeriod(1); } catch { } }
            }
        }

        private static int RunSelfTest()
        {
            string st = Win32.SelfTestStructSizes();
            bool driverInstalled = SudoVdaDriver.IsDriverInstalled();
            bool driverOk = false;
            string proto = "N/A";
            using (SudoVdaDriver vda = new SudoVdaDriver())
            {
                driverOk = vda.Open();
                proto = vda.ProtocolVersionString;
            }
            byte[] hostHtml = EmbeddedAssets.Load("host.html");
            byte[] clientHtml = EmbeddedAssets.Load("client.html");
            byte[] ico = EmbeddedAssets.Load("secondscreen.ico");

            bool ok = (st == "OK") && hostHtml.Length > 1000 && clientHtml.Length > 1000 && ico.Length > 1000;
            string report = string.Format(
                "SECONDSCREEN_SELFTEST status={0} structs={1} driver_installed={2} driver_open={3} proto={4} host_bytes={5} client_bytes={6} ico_bytes={7}",
                ok ? "PASS" : "FAIL", st, driverInstalled, driverOk, proto, hostHtml.Length, clientHtml.Length, ico.Length);
            Console.WriteLine(report);
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "secondscreen_selftest.txt"), report, Encoding.UTF8); } catch { }
            return ok ? 0 : 1;
        }

        private static void LaunchGuiWindow(int port, string hostToken)
        {
            _guiLaunched = true;
            string url = string.Format("http://127.0.0.1:{0}/#ht={1}", port, hostToken);
            string browser = null;
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] browserPaths = new string[]
            {
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                Path.Combine(localApp, @"Google\Chrome\Application\chrome.exe"),
                @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe"
            };
            for (int i = 0; i < browserPaths.Length; i++)
            {
                if (File.Exists(browserPaths[i])) { browser = browserPaths[i]; break; }
            }

            if (browser != null)
            {
                Directory.CreateDirectory(_edgeDir);
                // Omit --force-dark-mode so Light & Dark appearance have native OS chrome parity
                string args = string.Format(
                    "--app={0} --window-size=900,620 --user-data-dir=\"{1}\" --no-first-run --no-default-browser-check --disable-extensions --disable-sync --disable-background-networking --disable-background-mode --disable-component-update --disable-default-apps --disk-cache-size=1 --disable-features=msEdgeSidebarV2,EdgeShoppingAssistant,msEdgeWallet,OptimizationHints,MediaRouter",
                    url, _edgeDir);
                ProcessStartInfo psi = new ProcessStartInfo(browser, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                _browserProc = Process.Start(psi);
            }
            else
            {
                _browserProc = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }

            // Watch Chromium app window (class Chrome_WidgetWin_1): apply crisp icon and trigger clean zero-footprint exit on close
            Thread watcher = new Thread(delegate()
            {
                string icoPath = EmbeddedAssets.ExtractTempIcon(_edgeDir);
                IntPtr appHwnd = IntPtr.Zero;
                for (int i = 0; i < 60 && !_shuttingDown; i++)
                {
                    appHwnd = FindSecondScreenWindow();
                    if (appHwnd != IntPtr.Zero)
                    {
                        _appHwnd = appHwnd;
                        if (!string.IsNullOrEmpty(icoPath))
                        {
                            ApplyWindowIcon(appHwnd, icoPath);
                            Thread.Sleep(650);
                            ApplyWindowIcon(appHwnd, icoPath);
                        }
                        break;
                    }
                    if (i >= 20 && _browserProc != null)
                    {
                        bool exitedEarly = false;
                        try { exitedEarly = _browserProc.HasExited; } catch { exitedEarly = false; }
                        if (exitedEarly)
                        {
                            RequestShutdown();
                            return;
                        }
                    }
                    Thread.Sleep(200);
                }

                while (appHwnd != IntPtr.Zero && !_shuttingDown)
                {
                    if (!Win32.IsWindow(appHwnd))
                    {
                        RequestShutdown();
                        break;
                    }
                    Thread.Sleep(300);
                }
            });
            watcher.IsBackground = true;
            watcher.Name = "SecondScreen-UIWatcher";
            watcher.Start();
        }

        private static void ApplyWindowIcon(IntPtr hwnd, string icoPath)
        {
            IntPtr big = Win32.LoadImageW(IntPtr.Zero, icoPath, 1, 256, 256, 0x10);
            IntPtr sml = Win32.LoadImageW(IntPtr.Zero, icoPath, 1, 32, 32, 0x10);
            if (big != IntPtr.Zero) Win32.SendMessageW(hwnd, 0x0080, new UIntPtr(1), big);
            if (sml != IntPtr.Zero) Win32.SendMessageW(hwnd, 0x0080, new UIntPtr(0), sml);
        }

        private static void RunMessageLoopWithHotkeys()
        {
            IntPtr hInst = Win32.GetModuleHandleW(null);
            Win32.WndProcDelegate wp = delegate(IntPtr hw, uint msg, UIntPtr wParam, IntPtr lParam)
            {
                if (msg == 0x0312) // WM_HOTKEY
                {
                    int id = (int)wParam.ToUInt64();
                    if (id == 1 && _hub != null) _hub.Topology.ThrowForegroundWindowToNextMonitor(); // Ctrl+Alt+M
                    else if (id == 2 && _hub != null) _hub.TriggerIdentify();                         // Ctrl+Alt+I
                    else if (id == 3 && _hub != null) _hub.BlankLaptopScreen();                       // Ctrl+Alt+B
                    return IntPtr.Zero;
                }
                if (msg == 0x0002) // WM_DESTROY
                {
                    Win32.UnregisterHotKey(hw, 1);
                    Win32.UnregisterHotKey(hw, 2);
                    Win32.UnregisterHotKey(hw, 3);
                    Win32.PostQuitMessage(0);
                    return IntPtr.Zero;
                }
                return Win32.DefWindowProcW(hw, msg, wParam, lParam);
            };

            Win32.WNDCLASSW wc = new Win32.WNDCLASSW();
            wc.lpfnWndProc = wp;
            wc.hInstance = hInst;
            wc.lpszClassName = "SecondScreenHotkeyWnd";
            Win32.RegisterClassW(ref wc);

            _msgHwnd = Win32.CreateWindowExW(0, "SecondScreenHotkeyWnd", "SecondScreenHotkeyWnd", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            // MOD_ALT(1) | MOD_CONTROL(2) = 3
            Win32.RegisterHotKey(_msgHwnd, 1, 3, 0x4D); // Ctrl+Alt+M
            Win32.RegisterHotKey(_msgHwnd, 2, 3, 0x49); // Ctrl+Alt+I
            Win32.RegisterHotKey(_msgHwnd, 3, 3, 0x42); // Ctrl+Alt+B

            Win32.MSG m;
            while (Win32.GetMessageW(out m, IntPtr.Zero, 0, 0) > 0)
            {
                Win32.TranslateMessage(ref m);
                Win32.DispatchMessageW(ref m);
            }
            GC.KeepAlive(wp);
        }

        private static IntPtr FindSecondScreenWindow()
        {
            IntPtr found = IntPtr.Zero;
            Win32.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (Win32.IsWindowVisible(h))
                {
                    // Check Win32 class name FIRST so Explorer windows titled "second screen" NEVER collide!
                    StringBuilder cls = new StringBuilder(64);
                    Win32.GetClassNameW(h, cls, 64);
                    if (!cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.Ordinal))
                        return true;

                    int n = Win32.GetWindowTextLengthW(h);
                    if (n > 0 && n < 80)
                    {
                        StringBuilder sb = new StringBuilder(n + 1);
                        Win32.GetWindowTextW(h, sb, n + 1);
                        string t = sb.ToString();
                        if (t == "Second Screen" || t.StartsWith("Second Screen —") || t.StartsWith("Second Screen -"))
                        {
                            found = h;
                            return false;
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static void RequestShutdown()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            if (_msgHwnd != IntPtr.Zero)
                Win32.PostMessageW(_msgHwnd, 0x0002, UIntPtr.Zero, IntPtr.Zero);
        }

        private static string GetProcessCommandLine(int pid)
        {
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            const int ProcessCommandLineInformation = 60;
            IntPtr h = Win32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return "";
            try
            {
                int retLen = 0;
                int bufLen = 4096;
                IntPtr buf = Marshal.AllocHGlobal(bufLen);
                try
                {
                    int st = Win32.NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, bufLen, out retLen);
                    if (st != 0 && retLen > bufLen && retLen <= 65536)
                    {
                        Marshal.FreeHGlobal(buf);
                        bufLen = retLen;
                        buf = Marshal.AllocHGlobal(bufLen);
                        st = Win32.NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, bufLen, out retLen);
                    }
                    if (st != 0) return "";
                    ushort byteLen = (ushort)Marshal.ReadInt16(buf, 0);
                    if (byteLen == 0) return "";
                    IntPtr strPtr = Marshal.ReadIntPtr(buf, IntPtr.Size == 8 ? 8 : 4);
                    if (strPtr == IntPtr.Zero) return "";
                    return Marshal.PtrToStringUni(strPtr, byteLen / 2) ?? "";
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            catch
            {
                return "";
            }
            finally
            {
                Win32.CloseHandle(h);
            }
        }

        private static void KillOrphanBrowserProcesses(string edgeDir)
        {
            if (string.IsNullOrEmpty(edgeDir)) return;
            string needle = edgeDir.TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(needle)) return;
            string[] names = new string[] { "msedge", "chrome", "brave", "msedgewebview2" };
            for (int n = 0; n < names.Length; n++)
            {
                Process[] procs = null;
                try { procs = Process.GetProcessesByName(names[n]); } catch { procs = null; }
                if (procs == null) continue;
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        string cmd = GetProcessCommandLine(p.Id);
                        bool match = !string.IsNullOrEmpty(cmd) && (
                            cmd.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (cmd.IndexOf("SecondScreen_UI", StringComparison.OrdinalIgnoreCase) >= 0 &&
                             (cmd.IndexOf("--user-data-dir", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              cmd.IndexOf("Crashpad", StringComparison.OrdinalIgnoreCase) >= 0)));
                        if (match)
                        {
                            try
                            {
                                if (!p.HasExited)
                                {
                                    p.Kill();
                                    p.WaitForExit(300);
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        private static void CleanupAll()
        {
            if (Interlocked.Exchange(ref _cleanupDone, 1) != 0) return;
            _shuttingDown = true;
            Win32.SetThreadExecutionState(Win32.ES_CONTINUOUS);

            if (_guiLaunched)
            {
                IntPtr hwnd = _appHwnd;
                if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
                {
                    try { hwnd = FindSecondScreenWindow(); } catch { hwnd = IntPtr.Zero; }
                }
                if (hwnd != IntPtr.Zero && Win32.IsWindow(hwnd))
                {
                    try { Win32.PostMessageW(hwnd, 0x0010, UIntPtr.Zero, IntPtr.Zero); } catch { } // WM_CLOSE
                }

                Process bp = _browserProc;
                if (bp != null)
                {
                    for (int i = 0; i < 10; i++)
                    {
                        bool exited = false;
                        try { exited = bp.HasExited; } catch { exited = true; }
                        if (exited) break;
                        Thread.Sleep(50);
                    }
                    try
                    {
                        if (!bp.HasExited)
                        {
                            bp.Kill();
                            bp.WaitForExit(500);
                        }
                    }
                    catch { }
                    try { bp.Dispose(); } catch { }
                    _browserProc = null;
                }
                _appHwnd = IntPtr.Zero;
            }

            try { if (_hub != null) _hub.Dispose(); } catch { }
            _hub = null;

            if (_guiLaunched && !string.IsNullOrEmpty(_edgeDir))
            {
                KillOrphanBrowserProcesses(_edgeDir);
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    if (!Directory.Exists(_edgeDir)) break;
                    try
                    {
                        Directory.Delete(_edgeDir, true);
                        if (!Directory.Exists(_edgeDir)) break;
                    }
                    catch
                    {
                        if (attempt == 1 || attempt == 5 || attempt == 10)
                        {
                            KillOrphanBrowserProcesses(_edgeDir);
                        }
                        Thread.Sleep(100);
                    }
                }
            }
        }
    }
}
