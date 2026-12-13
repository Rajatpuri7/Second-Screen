// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace SecondScreen
{
    internal sealed class ClientCapabilities
    {
        public string DeviceName = "External Screen";
        public string FormFactor = "tablet"; // tablet, tv, phone, desktop
        public int Width = 1920;
        public int Height = 1080;
        public int RefreshRate = 60;
        public bool SupportsWebCodecs = false;
        public bool SupportsMse = false;
        public string Transport = "Wi-Fi";
        public string RemoteIp = "";
        public string PreferredCodec = "auto"; // auto, delta, h264
        public string ResumeToken = "";
    }

    internal sealed class StreamSession : IDisposable
    {
        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        private sealed class RotationRequest
        {
            public int Degrees;
            public Dictionary<string, string> Labels;
            public Dictionary<string, int> Slots;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public bool Ok;
            public string Message = "";
            public bool WorkerDone;
            public bool CallerDone;
        }

        private static readonly Action<byte[]> NoOpBinary = delegate(byte[] _) { };
        private static readonly Action<string> NoOpText = delegate(string _) { };

        public int SlotId { get; private set; }
        public ClientCapabilities Caps { get; private set; }
        public VirtualMonitorHandle Monitor { get; private set; }
        public string ActiveCodec { get; private set; }
        public string CaptureEngine { get; private set; }
        public string LastStreamError { get; private set; }
        public bool TouchEnabled = true;
        public string RequestedCodec = "auto"; // auto, delta, h264
        public int OrientationDegrees { get; set; }
        public bool IsInputFlipped180 { get; private set; }

        public string ResumeToken
        {
            get { return Caps != null ? (Caps.ResumeToken ?? "") : ""; }
            set { if (Caps != null) Caps.ResumeToken = value ?? ""; }
        }

        // Live Real-Time Telemetry
        public double LiveFps { get; private set; }
        public double CaptureMs { get; private set; }
        public double EncodeMs { get; private set; }
        public double RttMs { get; private set; }
        public double BitrateMbps { get; private set; }
        public int AbrQuality { get; private set; }
        public long FramesSent { get; private set; }
        public long FramesDropped { get; private set; }

        private readonly SudoVdaDriver _vda;
        private readonly DisplayTopology _topo;
        private volatile Action<byte[]> _sendBinary;
        private volatile Action<string> _sendText;
        private readonly Action<StreamSession> _onClosed;

        private readonly object _stateLock = new object();
        private readonly object _rotCallLock = new object();
        private readonly ManualResetEventSlim _wakeEvent = new ManualResetEventSlim(false);
        private bool _eventDisposed = false;

        private Thread _thread;
        private bool _disposed = false;
        private volatile bool _running = false;
        private volatile bool _suspendedGrace = false;
        private bool _graceExpired = false;
        private bool _resumePending = false;
        private long _graceDeadlineTick = 0;

        private RotationRequest _pendingRotation = null;
        private int _baseWidth = 1920;
        private int _baseHeight = 1080;
        private bool _usingRotatedVirtualMode = false;

        private Dictionary<string, string> _labelsRef = null;
        private Dictionary<string, int> _slotsRef = null;
        private int _closedSignaled = 0;

        private volatile bool _forceFull = true;
        private volatile bool _resetH264Failure = false;
        private volatile bool _audioSubscribed = false;
        private volatile bool _refreshBoundsPending = false;
        private uint _frameSeq = 0;
        private uint _lastAckedSeq = 0;
        private long _lastAckTick = 0;
        private readonly object _ackLock = new object();
        private readonly Dictionary<uint, long> _sentTicks = new Dictionary<uint, long>();
        private Win32.RECT _captureBounds;

        public Win32.RECT Bounds { get { return _captureBounds; } }
        public bool IsRunning { get { return _running; } }
        public bool IsSuspendedGrace { get { return _suspendedGrace; } }
        public bool AudioSubscribed { get { return _audioSubscribed; } set { _audioSubscribed = value; } }

        public StreamSession(int slotId, ClientCapabilities caps, SudoVdaDriver vda, DisplayTopology topo, Action<byte[]> sendBinary, Action<string> sendText, Action<StreamSession> onClosed)
        {
            SlotId = slotId;
            Caps = caps;
            _vda = vda;
            _topo = topo;
            _sendBinary = sendBinary ?? NoOpBinary;
            _sendText = sendText ?? NoOpText;
            _onClosed = onClosed;
            ActiveCodec = "Delta-Tile";
            CaptureEngine = "DXGI-1.2";
            AbrQuality = caps.Transport == "USB-C" ? 88 : 83;
            RequestedCodec = string.IsNullOrEmpty(caps.PreferredCodec) ? "auto" : caps.PreferredCodec;
            _lastAckTick = Stopwatch.GetTimestamp();
        }

        public bool Start(Dictionary<string, string> labels, Dictionary<string, int> slots)
        {
            lock (_stateLock)
            {
                if (_disposed) return false;
            }

            _labelsRef = labels;
            _slotsRef = slots;

            // Dynamically create an independent virtual monitor matched to the connecting device
            string serial = "SSSLOT" + SlotId;
            VirtualMonitorHandle mon = _vda.AddDisplay(SlotId, Caps.Width, Caps.Height, Caps.RefreshRate, Caps.DeviceName, serial);
            if (mon == null || string.IsNullOrEmpty(mon.GdiDeviceName))
            {
                return false;
            }

            bool aborted = false;
            lock (_stateLock)
            {
                if (_disposed)
                {
                    aborted = true;
                }
                else
                {
                    Monitor = mon;
                    _baseWidth = mon.Width > 0 ? mon.Width : Caps.Width;
                    _baseHeight = mon.Height > 0 ? mon.Height : Caps.Height;
                    _usingRotatedVirtualMode = false;
                    OrientationDegrees = 0;
                    IsInputFlipped180 = false;
                }
            }
            if (aborted)
            {
                RemoveMonitorInstance(mon);
                return false;
            }

            // Register friendly label & slot for topology + Identify HUD
            if (labels != null)
            {
                lock (labels)
                {
                    labels[mon.GdiDeviceName] = Caps.DeviceName;
                    if (slots != null) slots[mon.GdiDeviceName] = SlotId;
                }
            }

            // Auto-place cleanly around PC (Slot 1 -> Right, Slot 2 -> Left, Slot 3 -> Above)
            string defaultSide = SlotId == 1 ? "right" : (SlotId == 2 ? "left" : "above");
            string arrMsg;
            _topo.ArrangeDisplay(mon.GdiDeviceName, defaultSide, null, null, false, labels, slots, out arrMsg);

            lock (_stateLock)
            {
                if (_disposed || Monitor == null)
                {
                    aborted = true;
                }
                else
                {
                    _running = true;
                    _thread = new Thread(StreamLoop);
                    _thread.IsBackground = true;
                    _thread.Priority = ThreadPriority.AboveNormal;
                    _thread.Name = "SecondScreen-Stream-Slot" + SlotId;
                    _thread.Start();
                }
            }
            if (aborted)
            {
                RemoveCurrentMonitor();
                return false;
            }
            return true;
        }

        public void RequestKeyFrame()
        {
            _forceFull = true;
        }

        public void NotifyBoundsChanged()
        {
            _refreshBoundsPending = true;
        }

        public void SetCodecPreference(string codec)
        {
            string c = (codec ?? "auto").ToLowerInvariant();
            if (c != "auto" && c != "delta" && c != "h264") c = "auto";
            RequestedCodec = c;
            _resetH264Failure = true;
            _forceFull = true;
        }

        /// <summary>
        /// Single-writer rotation contract (REG-02): enqueues an atomic rotation command executed
        /// synchronously by StreamLoop (the exclusive owner of Monitor, DxgiCapture, and MfH264Encoder).
        /// Callers MUST invoke this outside HubController._slotLock.
        /// </summary>
        public bool QueueRotation(int degrees, Dictionary<string, string> labels, Dictionary<string, int> slots, out string message)
        {
            int deg = ((degrees % 360) + 360) % 360;
            if (deg != 0 && deg != 90 && deg != 180 && deg != 270)
                deg = (((deg + 45) / 90) % 4) * 90;

            lock (_rotCallLock)
            {
                RotationRequest req = new RotationRequest();
                req.Degrees = deg;
                req.Labels = labels ?? _labelsRef;
                req.Slots = slots ?? _slotsRef;

                lock (_stateLock)
                {
                    if (_disposed || !_running || Monitor == null)
                    {
                        req.Done.Dispose();
                        message = "Display not connected";
                        return false;
                    }
                    if (_suspendedGrace || _graceExpired)
                    {
                        req.Done.Dispose();
                        message = "Display is reconnecting";
                        return false;
                    }
                    _pendingRotation = req;
                    SignalWakeLocked();
                }

                bool signaled = req.Done.Wait(8000);
                bool ok;
                lock (_stateLock)
                {
                    if (!signaled && _pendingRotation == req)
                    {
                        _pendingRotation = null;
                        req.WorkerDone = true;
                        req.Ok = false;
                        req.Message = "Rotation timed out";
                    }
                    ok = signaled && req.Ok;
                    message = string.IsNullOrEmpty(req.Message)
                        ? (ok ? ("Rotated to " + deg + "°") : "Rotation failed")
                        : req.Message;
                    req.CallerDone = true;
                    if (req.WorkerDone)
                    {
                        try { req.Done.Dispose(); } catch { }
                    }
                }
                return ok;
            }
        }

        /// <summary>
        /// Enters the bounded reconnect grace window on unexpected Wi-Fi / sleep disconnect.
        /// Releases capture/encoder immediately (0 GPU/CPU) while keeping the SudoVDA virtual monitor
        /// alive so Windows does not evict user windows; force-detaches on expiry.
        /// </summary>
        public void DetachClientForGrace(int graceSeconds)
        {
            int secs = Math.Max(1, Math.Min(60, graceSeconds));
            lock (_stateLock)
            {
                if (_disposed || !_running || _graceExpired) return;
                _sendBinary = NoOpBinary;
                _sendText = NoOpText;
                _audioSubscribed = false;
                _suspendedGrace = true;
                _resumePending = false;
                _graceDeadlineTick = Stopwatch.GetTimestamp() + (long)secs * Stopwatch.Frequency;
                SignalWakeLocked();
            }
        }

        /// <summary>
        /// Atomically cancels an active grace window and rebinds the client transport onto the
        /// existing virtual monitor with zero window eviction.
        /// </summary>
        public bool TryResumeClient(ClientCapabilities caps, Action<byte[]> sendBinary, Action<string> sendText)
        {
            if (caps == null || sendBinary == null || sendText == null) return false;
            lock (_stateLock)
            {
                if (_disposed || !_running || !_suspendedGrace || _graceExpired || Monitor == null)
                    return false;

                long now = Stopwatch.GetTimestamp();
                if (now >= _graceDeadlineTick)
                {
                    _graceExpired = true;
                    _suspendedGrace = false;
                    if (Caps != null) Caps.ResumeToken = "";
                    _running = false;
                    SignalWakeLocked();
                    return false;
                }

                _suspendedGrace = false;
                _graceDeadlineTick = 0;
                _sendBinary = sendBinary;
                _sendText = sendText;

                if (Caps != null)
                {
                    Caps.SupportsWebCodecs = caps.SupportsWebCodecs;
                    Caps.SupportsMse = caps.SupportsMse;
                    if (!string.IsNullOrEmpty(caps.PreferredCodec))
                    {
                        Caps.PreferredCodec = caps.PreferredCodec;
                        RequestedCodec = caps.PreferredCodec;
                    }
                    if (!string.IsNullOrEmpty(caps.Transport)) Caps.Transport = caps.Transport;
                    if (!string.IsNullOrEmpty(caps.RemoteIp)) Caps.RemoteIp = caps.RemoteIp;
                    if (!string.IsNullOrEmpty(caps.DeviceName)) Caps.DeviceName = caps.DeviceName;
                    if (!string.IsNullOrEmpty(caps.ResumeToken)) Caps.ResumeToken = caps.ResumeToken;
                }

                _resumePending = true;
                _resetH264Failure = true;
                _forceFull = true;
                SignalWakeLocked();
                return true;
            }
        }

        private void SignalWakeLocked()
        {
            if (!_eventDisposed)
            {
                try { _wakeEvent.Set(); } catch { }
            }
        }

        public void HandleAck(uint frameId, ushort decodeMs)
        {
            long now = Stopwatch.GetTimestamp();
            lock (_ackLock)
            {
                if (frameId > _lastAckedSeq) _lastAckedSeq = frameId;
                _lastAckTick = now;
                long sent;
                if (_sentTicks.TryGetValue(frameId, out sent))
                {
                    double rtt = (now - sent) * 1000.0 / Stopwatch.Frequency;
                    RttMs = RttMs <= 0.1 ? rtt : (RttMs * 0.7 + rtt * 0.3);
                    _sentTicks.Remove(frameId);
                }
                if (_sentTicks.Count > 64) _sentTicks.Clear();
            }
        }

        public void SendAudioPacket(byte[] pkt)
        {
            if (!_running || _suspendedGrace || !_audioSubscribed || pkt == null) return;
            Action<byte[]> fn = _sendBinary;
            if (fn == null) return;
            try { fn(pkt); } catch { }
        }

        public void SendTextSafe(string text)
        {
            if (!_running || _suspendedGrace || string.IsNullOrEmpty(text)) return;
            Action<string> fn = _sendText;
            if (fn == null) return;
            try { fn(text); } catch { }
        }

        private void EmitReady(int width, int height, string codecTag)
        {
            string gdi = Monitor != null ? (Monitor.GdiDeviceName ?? "") : "";
            string rtok = ResumeToken ?? "";
            string json = string.Format(
                "{{\"type\":\"ready\",\"slot\":{0},\"width\":{1},\"height\":{2},\"fps\":{3},\"gdi\":\"{4}\",\"codec\":\"{5}\",\"capture\":\"{6}\",\"orient\":{7},\"resume_token\":\"{8}\"}}",
                SlotId, width, height, Caps.RefreshRate,
                EscapeJson(gdi),
                EscapeJson(codecTag),
                EscapeJson(CaptureEngine ?? "DXGI-1.2"),
                OrientationDegrees,
                EscapeJson(rtok));
            SendTextSafe(json);
        }

        private static byte[] BuildCursorPacket(int x, int y, bool visible)
        {
            ushort ux = (ushort)Math.Max(0, Math.Min(65535, x));
            ushort uy = (ushort)Math.Max(0, Math.Min(65535, y));
            byte[] p = new byte[6];
            p[0] = 0x05;
            p[1] = (byte)(ux & 0xFF);
            p[2] = (byte)((ux >> 8) & 0xFF);
            p[3] = (byte)(uy & 0xFF);
            p[4] = (byte)((uy >> 8) & 0xFF);
            p[5] = visible ? (byte)1 : (byte)0;
            return p;
        }

        private static double ComputeDirtyRatio(CapturedFrame frame)
        {
            if (frame == null || frame.Width <= 0 || frame.Height <= 0) return 0.0;
            if (frame.FullFrame) return 1.0;
            long total = (long)frame.Width * frame.Height;
            long dirty = 0;
            for (int i = 0; i < frame.DirtyRects.Count; i++)
            {
                Win32.RECT r = frame.DirtyRects[i];
                int w = Math.Max(0, r.Right - r.Left);
                int h = Math.Max(0, r.Bottom - r.Top);
                dirty += (long)w * h;
            }
            return Math.Min(1.0, (double)dirty / (double)total);
        }

        private void CompleteRotationRequest(RotationRequest req, bool ok, string message)
        {
            if (req == null) return;
            lock (_stateLock)
            {
                req.Ok = ok;
                req.Message = message ?? "";
                req.WorkerDone = true;
                try { req.Done.Set(); } catch { }
                if (req.CallerDone)
                {
                    try { req.Done.Dispose(); } catch { }
                }
            }
        }

        private void FailPendingRotation(string reason)
        {
            RotationRequest req = null;
            lock (_stateLock)
            {
                req = _pendingRotation;
                _pendingRotation = null;
            }
            if (req != null) CompleteRotationRequest(req, false, reason);
        }

        private static bool InitH264Best(MfH264Encoder enc, DxgiCapture cap, int width, int height, int fps, int bitrateMbps)
        {
            if (cap != null && cap.CanZeroCopyGpu &&
                enc.InitializeGpu(cap.D3DDevice, cap.D3DContext, cap.AdapterLuidLow, cap.AdapterLuidHigh, width, height, fps, bitrateMbps))
                return true;
            return enc.Initialize(width, height, fps, bitrateMbps);
        }

        private bool ExecuteRotationOnStreamLoop(
            RotationRequest req,
            DxgiCapture cap,
            MfH264Encoder h264Enc,
            bool clientCanH264,
            ref int boundW,
            ref int boundH,
            ref bool h264Ready,
            ref bool h264FailedPermanently,
            ref bool autoUsingH264,
            ref int highMotionStreak,
            ref int lowMotionStreak,
            ref bool sentFmp4Init,
            ref int h264NullStreak,
            ref string lastAnnouncedStream,
            ref string lastAnnouncedAvc)
        {
            VirtualMonitorHandle curMon = Monitor;
            if (curMon == null || string.IsNullOrEmpty(curMon.GdiDeviceName))
            {
                CompleteRotationRequest(req, false, "Display not connected");
                return false;
            }

            int deg = req.Degrees;
            bool wantSwapped = (deg == 90 || deg == 270);
            int tw = wantSwapped ? _baseHeight : _baseWidth;
            int th = wantSwapped ? _baseWidth : _baseHeight;
            uint expectedOrient = (uint)(deg / 90);

            // Already at exact requested orientation and dimensions
            if (deg == OrientationDegrees && boundW == tw && boundH == th)
            {
                CompleteRotationRequest(req, true, "Rotated to " + deg + "°");
                return true;
            }

            // Step 1: Attempt in-place WDDM SetOrientation when on native upright mode
            if (!_usingRotatedVirtualMode)
            {
                string wddmMsg;
                if (_topo.SetOrientation(curMon.GdiDeviceName, deg, out wddmMsg))
                {
                    int mw = 0, mh = 0;
                    uint mo = 0;
                    bool verified = false;
                    for (int t = 0; t < 10 && _running && !_suspendedGrace; t++)
                    {
                        if (_topo.GetDisplayMode(curMon.GdiDeviceName, out mw, out mh, out mo) &&
                            mw == tw && mh == th && mo == expectedOrient)
                        {
                            verified = true;
                            break;
                        }
                        Thread.Sleep(30);
                    }

                    if (verified)
                    {
                        h264Enc.Dispose();
                        cap.Release();
                        cap.SoftwareFlip180 = false;
                        IsInputFlipped180 = false;
                        h264Ready = false;
                        autoUsingH264 = false;
                        h264FailedPermanently = false;
                        sentFmp4Init = false;
                        lastAnnouncedAvc = "";
                        h264NullStreak = 0;
                        highMotionStreak = 0;
                        lowMotionStreak = 0;

                        bool capOk = false;
                        for (int tries = 0; tries < 20 && _running && !_suspendedGrace; tries++)
                        {
                            if (cap.Initialize(curMon.GdiDeviceName)) { capOk = true; break; }
                            Thread.Sleep(60);
                        }
                        if (!capOk)
                        {
                            CompleteRotationRequest(req, false, "Capture re-init failed after rotation");
                            return false;
                        }

                        OrientationDegrees = deg;
                        boundW = cap.Width;
                        boundH = cap.Height;
                        Caps.Width = boundW;
                        Caps.Height = boundH;
                        _captureBounds = cap.Bounds;
                        CaptureEngine = cap.CaptureEngineName;

                        ResetAckWindow();
                        if (RequestedCodec == "h264" && clientCanH264)
                        {
                            try
                            {
                                h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, Caps.Transport == "USB-C" ? 18 : 10);
                                if (!h264Ready) h264FailedPermanently = true;
                            }
                            catch (Exception ex)
                            {
                                LastStreamError = "H264Rot:" + ex.Message;
                                h264Ready = false;
                                h264FailedPermanently = true;
                            }
                        }

                        lastAnnouncedStream = h264Ready ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                        _forceFull = true;
                        EmitReady(boundW, boundH, lastAnnouncedStream);
                        CompleteRotationRequest(req, true, "Rotated to " + deg + "°");
                        return true;
                    }
                }
            }

            // Step 2: Fast zero-flicker 180° flip when active upright monitor already has target (tw, th)
            int curW, curH;
            uint curOrient;
            if (_topo.GetDisplayMode(curMon.GdiDeviceName, out curW, out curH, out curOrient) &&
                curOrient == 0 && curW == tw && curH == th)
            {
                _usingRotatedVirtualMode = (deg != 0);
                cap.SoftwareFlip180 = (deg == 180 || deg == 270);
                IsInputFlipped180 = cap.SoftwareFlip180;
                OrientationDegrees = deg;
                boundW = cap.Width;
                boundH = cap.Height;
                Caps.Width = boundW;
                Caps.Height = boundH;
                _captureBounds = cap.Bounds;

                // Reset encoder stream cleanly to match single-ready contract (prevents stale MSE SourceBuffer)
                h264Enc.Dispose();
                h264Ready = false;
                autoUsingH264 = false;
                h264FailedPermanently = false;
                sentFmp4Init = false;
                lastAnnouncedAvc = "";
                h264NullStreak = 0;
                highMotionStreak = 0;
                lowMotionStreak = 0;

                ResetAckWindow();
                if (RequestedCodec == "h264" && clientCanH264)
                {
                    try
                    {
                        h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, Caps.Transport == "USB-C" ? 18 : 10);
                        if (!h264Ready) h264FailedPermanently = true;
                    }
                    catch (Exception ex)
                    {
                        LastStreamError = "H264Flip:" + ex.Message;
                        h264Ready = false;
                        h264FailedPermanently = true;
                    }
                }

                lastAnnouncedStream = h264Ready ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                _forceFull = true;
                EmitReady(boundW, boundH, lastAnnouncedStream);
                CompleteRotationRequest(req, true, "Rotated to " + deg + "°");
                return true;
            }

            // Step 3: SudoVDA dimension-swap recreate — ALWAYS release DXGI + H.264 BEFORE AddDisplay!
            string oldGdi = curMon.GdiDeviceName;
            string defaultSide = SlotId == 1 ? "right" : (SlotId == 2 ? "left" : "above");
            string keepSide = _topo.GetDisplaySide(oldGdi, req.Labels, req.Slots, defaultSide);

            h264Enc.Dispose();
            cap.Release();
            h264Ready = false;
            autoUsingH264 = false;
            h264FailedPermanently = false;
            sentFmp4Init = false;
            lastAnnouncedAvc = "";
            h264NullStreak = 0;
            highMotionStreak = 0;
            lowMotionStreak = 0;

            if (req.Labels != null && !string.IsNullOrEmpty(oldGdi))
            {
                lock (req.Labels)
                {
                    req.Labels.Remove(oldGdi);
                    if (req.Slots != null) req.Slots.Remove(oldGdi);
                }
            }

            bool abortedBeforeAdd = false;
            lock (_stateLock)
            {
                if (!_running || _disposed) abortedBeforeAdd = true;
                else Monitor = null;
            }
            if (abortedBeforeAdd)
            {
                CompleteRotationRequest(req, false, "Display disconnected");
                return false;
            }

            string serial = "SSSLOT" + SlotId;
            VirtualMonitorHandle newMon = _vda.AddDisplay(SlotId, tw, th, Caps.RefreshRate, Caps.DeviceName, serial);
            if (newMon == null || string.IsNullOrEmpty(newMon.GdiDeviceName))
            {
                LastStreamError = "RotVdaFail:" + (_vda.LastError ?? "unavailable");
                CompleteRotationRequest(req, false, "Rotation failed: " + (_vda.LastError ?? "virtual display unavailable"));
                _running = false;
                return false;
            }

            bool abortedMidRot = false;
            lock (_stateLock)
            {
                if (!_running || _disposed)
                {
                    abortedMidRot = true;
                }
                else
                {
                    Monitor = newMon;
                }
            }
            if (abortedMidRot)
            {
                RemoveMonitorInstance(newMon);
                CompleteRotationRequest(req, false, "Display disconnected");
                return false;
            }

            if (req.Labels != null)
            {
                lock (req.Labels)
                {
                    req.Labels[newMon.GdiDeviceName] = Caps.DeviceName;
                    if (req.Slots != null) req.Slots[newMon.GdiDeviceName] = SlotId;
                }
            }

            string arrMsg;
            _topo.ArrangeDisplay(newMon.GdiDeviceName, keepSide, null, null, false, req.Labels, req.Slots, out arrMsg);

            _usingRotatedVirtualMode = (deg != 0);
            cap.SoftwareFlip180 = (deg == 180 || deg == 270);
            IsInputFlipped180 = cap.SoftwareFlip180;

            bool reCapOk = false;
            for (int tries = 0; tries < 35 && _running && !_suspendedGrace; tries++)
            {
                if (cap.Initialize(newMon.GdiDeviceName)) { reCapOk = true; break; }
                Thread.Sleep(100);
            }
            if (!reCapOk)
            {
                LastStreamError = "RotCapInitFail";
                CompleteRotationRequest(req, false, "Capture re-init failed after rotation");
                if (!_suspendedGrace) _running = false;
                return false;
            }

            OrientationDegrees = deg;
            boundW = cap.Width;
            boundH = cap.Height;
            Caps.Width = boundW;
            Caps.Height = boundH;
            _captureBounds = cap.Bounds;
            CaptureEngine = cap.CaptureEngineName;

            ResetAckWindow();
            if (RequestedCodec == "h264" && clientCanH264)
            {
                try
                {
                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, Caps.Transport == "USB-C" ? 18 : 10);
                    if (!h264Ready) h264FailedPermanently = true;
                }
                catch (Exception ex)
                {
                    LastStreamError = "H264RotVda:" + ex.Message;
                    h264Ready = false;
                    h264FailedPermanently = true;
                }
            }

            lastAnnouncedStream = h264Ready ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
            _forceFull = true;
            EmitReady(boundW, boundH, lastAnnouncedStream);
            CompleteRotationRequest(req, true, "Rotated to " + deg + "°");
            return true;
        }

        private void ResetAckWindow()
        {
            lock (_ackLock)
            {
                _lastAckedSeq = _frameSeq;
                _lastAckTick = Stopwatch.GetTimestamp();
                _sentTicks.Clear();
            }
        }

        private void StreamLoop()
        {
            bool timerBoosted = false;
            try
            {
                try { Win32.SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }
                try { CoInitializeEx(IntPtr.Zero, 0); } catch { }
                try { timerBoosted = (Win32.timeBeginPeriod(1) == 0); } catch { }

                // Note declaration order: h264Enc MUST dispose BEFORE cap so borrowed D3D11 device stays valid until MFT releases
                using (DxgiCapture cap = new DxgiCapture())
                using (DirtyTileEncoder deltaEnc = new DirtyTileEncoder())
                using (MfH264Encoder h264Enc = new MfH264Encoder())
                {
                    // Wait cleanly for Windows DWM to attach DXGI output (safe during concurrent 3-screen hot-plug)
                    bool capReady = false;
                    for (int tries = 0; tries < 40 && _running; tries++)
                    {
                        if (Monitor != null && cap.Initialize(Monitor.GdiDeviceName)) { capReady = true; break; }
                        Thread.Sleep(125);
                    }
                    if (!capReady) return;

                    CaptureEngine = cap.CaptureEngineName;
                    _captureBounds = cap.Bounds;
                    int boundW = cap.Width;
                    int boundH = cap.Height;

                    // Hardware H.264 capability check
                    bool clientCanH264 = Caps.SupportsWebCodecs || Caps.SupportsMse;
                    bool h264Ready = false;
                    bool h264FailedPermanently = false;
                    bool autoUsingH264 = false;
                    int highMotionStreak = 0;
                    int lowMotionStreak = 0;

                    bool wantH264Initial = (RequestedCodec == "h264") && clientCanH264;
                    if (wantH264Initial)
                    {
                        try
                        {
                            h264Ready = InitH264Best(h264Enc, cap, cap.Width, cap.Height, Caps.RefreshRate, Caps.Transport == "USB-C" ? 18 : 10);
                            if (!h264Ready) h264FailedPermanently = true;
                        }
                        catch (Exception ex)
                        {
                            LastStreamError = "H264Init:" + ex.Message;
                            h264Ready = false;
                            h264FailedPermanently = true;
                        }
                    }

                    string lastAnnouncedStream = h264Ready ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                    string lastAnnouncedAvc = "";
                    bool sentFmp4Init = false;
                    int h264NullStreak = 0;

                    CapturedFrame frame = new CapturedFrame();

                    // Bounded DWM warm-up (<= 1.5s): wait for Windows DWM to paint the newly attached
                    // virtual monitor before firing ready so the client sees a crisp desktop immediately.
                    long primeDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 15L) / 10L;
                    while (_running && !_suspendedGrace && !cap.HasValidFrame && Stopwatch.GetTimestamp() < primeDeadline)
                    {
                        cap.Capture(40, frame, true);
                        if (!cap.HasValidFrame) Thread.Sleep(35);
                    }
                    _forceFull = true;

                    // Inform client of exact bound virtual display & ready stream (with scoped resume_token)
                    EmitReady(cap.Width, cap.Height, lastAnnouncedStream);

                    Stopwatch statSw = Stopwatch.StartNew();
                    long statBytes = 0;
                    int statFrames = 0;
                    int targetHz = Math.Max(30, Caps.RefreshRate);
                    int targetIntervalMs = Math.Max(8, 1000 / targetHz);
                    int acquireTimeoutMs = Math.Min(8, targetIntervalMs);
                    long minFrameTicks = Stopwatch.Frequency / targetHz;
                    long staticSettleTicks = (Stopwatch.Frequency * 15L) / 10L;
                    long motionSuppressTicks = (Stopwatch.Frequency * 5L) / 10L;
                    long lastMotionTick = Stopwatch.GetTimestamp();
                    long suppressMotionUntilTick = lastMotionTick + motionSuppressTicks;
                    long lastPixelSendTick = 0;
                    int quality = Caps.Transport == "USB-C" ? 88 : 82;

                    while (_running)
                    {
                        // 1. Handle unexpected-disconnect 20s grace wait (zero GPU/CPU while paused, zero window eviction on resume)
                        if (_suspendedGrace)
                        {
                            h264Enc.Dispose();
                            cap.Release();
                            h264Ready = false;
                            autoUsingH264 = false;
                            sentFmp4Init = false;
                            lastAnnouncedAvc = "";
                            h264NullStreak = 0;
                            highMotionStreak = 0;
                            lowMotionStreak = 0;
                            LiveFps = 0;
                            BitrateMbps = 0;

                            FailPendingRotation("Display is reconnecting");

                            bool resumed = false;
                            while (_running)
                            {
                                int waitMs = 100;
                                lock (_stateLock)
                                {
                                    if (!_running) break;
                                    if (!_suspendedGrace && _resumePending)
                                    {
                                        resumed = true;
                                        break;
                                    }
                                    long now = Stopwatch.GetTimestamp();
                                    if (now >= _graceDeadlineTick)
                                    {
                                        _graceExpired = true;
                                        _suspendedGrace = false;
                                        if (Caps != null) Caps.ResumeToken = "";
                                        _running = false;
                                        break;
                                    }
                                    long remMs = ((_graceDeadlineTick - now) * 1000L) / Stopwatch.Frequency;
                                    waitMs = (int)Math.Max(15L, Math.Min(200L, remMs));
                                    if (!_eventDisposed) _wakeEvent.Reset();
                                }
                                if (!_eventDisposed)
                                {
                                    try { _wakeEvent.Wait(waitMs); } catch { Thread.Sleep(waitMs); }
                                }
                                else
                                {
                                    Thread.Sleep(waitMs);
                                }
                            }

                            if (!_running || !resumed) break;

                            lock (_stateLock) { _resumePending = false; }

                            clientCanH264 = Caps.SupportsWebCodecs || Caps.SupportsMse;
                            h264FailedPermanently = false;
                            cap.SoftwareFlip180 = _usingRotatedVirtualMode && (OrientationDegrees == 180 || OrientationDegrees == 270);
                            IsInputFlipped180 = cap.SoftwareFlip180;

                            bool reInitCap = false;
                            for (int tries = 0; tries < 25 && _running && !_suspendedGrace; tries++)
                            {
                                if (Monitor != null && cap.Initialize(Monitor.GdiDeviceName)) { reInitCap = true; break; }
                                Thread.Sleep(80);
                            }
                            if (!reInitCap)
                            {
                                if (_suspendedGrace) continue;
                                LastStreamError = "ResumeCapInitFailed";
                                break;
                            }

                            CaptureEngine = cap.CaptureEngineName;
                            _captureBounds = cap.Bounds;
                            boundW = cap.Width;
                            boundH = cap.Height;
                            Caps.Width = boundW;
                            Caps.Height = boundH;

                            ResetAckWindow();

                            bool wantH264Resume = (RequestedCodec == "h264") && clientCanH264;
                            if (wantH264Resume)
                            {
                                try
                                {
                                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, Caps.Transport == "USB-C" ? 18 : 10);
                                    if (!h264Ready) h264FailedPermanently = true;
                                }
                                catch (Exception ex)
                                {
                                    LastStreamError = "H264Resume:" + ex.Message;
                                    h264Ready = false;
                                    h264FailedPermanently = true;
                                }
                            }

                            lastAnnouncedStream = h264Ready ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                            lastAnnouncedAvc = "";
                            sentFmp4Init = false;
                            _forceFull = true;
                            lastMotionTick = Stopwatch.GetTimestamp();
                            suppressMotionUntilTick = lastMotionTick + motionSuppressTicks;
                            lastPixelSendTick = 0;
                            statFrames = 0;
                            statBytes = 0;
                            statSw.Restart();

                            EmitReady(boundW, boundH, lastAnnouncedStream);
                            continue;
                        }

                        // 2. Execute any queued single-writer rotation command synchronously on StreamLoop
                        RotationRequest rotReq = null;
                        lock (_stateLock)
                        {
                            if (_pendingRotation != null)
                            {
                                rotReq = _pendingRotation;
                                _pendingRotation = null;
                            }
                        }
                        if (rotReq != null)
                        {
                            bool rotOk = ExecuteRotationOnStreamLoop(
                                rotReq, cap, h264Enc, clientCanH264,
                                ref boundW, ref boundH, ref h264Ready, ref h264FailedPermanently,
                                ref autoUsingH264, ref highMotionStreak, ref lowMotionStreak,
                                ref sentFmp4Init, ref h264NullStreak, ref lastAnnouncedStream, ref lastAnnouncedAvc);
                            lastMotionTick = Stopwatch.GetTimestamp();
                            suppressMotionUntilTick = lastMotionTick + motionSuppressTicks;
                            lastPixelSendTick = 0;
                            if (!rotOk && !_running) break;
                            continue;
                        }

                        if (_refreshBoundsPending)
                        {
                            _refreshBoundsPending = false;
                            cap.RefreshBounds();
                            _captureBounds = cap.Bounds;
                        }

                        if (_resetH264Failure)
                        {
                            _resetH264Failure = false;
                            h264FailedPermanently = false;
                        }

                        // 3. Smart Hybrid Auto Codec decision (starts Delta-Tile -> promotes to H.264 on sustained motion;
                        //    keeps MFT warm when refining back to Delta in auto mode so re-promotion has zero init stall!)
                        bool wantH264Now = false;
                        if (clientCanH264 && !h264FailedPermanently)
                        {
                            if (RequestedCodec == "h264") wantH264Now = true;
                            else if (RequestedCodec == "auto") wantH264Now = autoUsingH264;
                        }

                        bool useH264Active = false;
                        if (wantH264Now)
                        {
                            // Re-bind if DXGI recreated its D3D11 device (e.g. after UAC/Win+L recovery)
                            if (h264Ready && h264Enc.IsGpuZeroCopy && (!cap.CanZeroCopyGpu || h264Enc.BoundD3DDevice != cap.D3DDevice))
                            {
                                h264Enc.Dispose();
                                h264Ready = false;
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                            }
                            if (!h264Ready)
                            {
                                try
                                {
                                    int mbps = Caps.Transport == "USB-C" ? 18 : (RttMs > 28 ? 6 : 11);
                                    h264Ready = InitH264Best(h264Enc, cap, cap.Width, cap.Height, Caps.RefreshRate, mbps);
                                    if (!h264Ready) h264FailedPermanently = true;
                                }
                                catch (Exception ex)
                                {
                                    LastStreamError = "H264Switch:" + ex.Message;
                                    h264Ready = false;
                                    h264FailedPermanently = true;
                                }
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                                h264NullStreak = 0;
                                _forceFull = true;
                            }
                            else if (lastAnnouncedStream == "delta")
                            {
                                // Re-activating warm encoder after static settle: reset fMP4 timeline, force IDR + re-send init
                                h264Enc.ResetMuxerTimeline();
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                                h264NullStreak = 0;
                                _forceFull = true;
                            }
                            useH264Active = h264Ready;
                        }
                        else if (h264Ready)
                        {
                            if (RequestedCodec == "delta")
                            {
                                h264Ready = false;
                                h264Enc.Dispose();
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                                h264NullStreak = 0;
                                _forceFull = true;
                            }
                            else if (lastAnnouncedStream != "delta")
                            {
                                // Settled from H.264 to Delta: keep MFT warm and send one crisp full-RGB frame
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                                h264NullStreak = 0;
                                _forceFull = true;
                            }
                        }

                        // 4. Tight anti-bufferbloat backpressure (max 2 frames in flight, 1ms wake) + 1200ms ACK watchdog
                        uint inFlight;
                        double sinceAckMs;
                        long nowTick = Stopwatch.GetTimestamp();
                        lock (_ackLock)
                        {
                            inFlight = _frameSeq >= _lastAckedSeq ? (_frameSeq - _lastAckedSeq) : 0;
                            sinceAckMs = (nowTick - _lastAckTick) * 1000.0 / Stopwatch.Frequency;
                            if (inFlight > 2 && sinceAckMs > 1200.0)
                            {
                                _lastAckedSeq = _frameSeq;
                                _lastAckTick = nowTick;
                                inFlight = 0;
                                _forceFull = true;
                            }
                        }
                        if (inFlight > 2 && !_forceFull)
                        {
                            FramesDropped++;
                            Thread.Sleep(1);
                            continue;
                        }

                        // 5. Capture next frame (zero-copy GPU direct-to-HW-H.264 when active, 0 CPU pixel readback!)
                        bool full = _forceFull;
                        if (full) _forceFull = false;
                        bool got = false;
                        byte[] gpuPreEncoded = null;
                        bool gpuPreKey = false;
                        uint gpuPreFid = 0;
                        long gpuPreTsMs = 0;
                        double gpuPreEncMs = 0.0;
                        bool gpuAttempted = false;

                        bool tryGpuDirect = useH264Active && h264Enc.IsGpuZeroCopy && cap.CanZeroCopyGpu &&
                                            cap.HasValidFrame && h264Enc.BoundD3DDevice == cap.D3DDevice;
                        try
                        {
                            if (tryGpuDirect)
                            {
                                bool useFmp4Direct = !Caps.SupportsWebCodecs;
                                byte directType = useFmp4Direct ? (byte)0x03 : (byte)0x01;
                                got = cap.CaptureWithGpuHook(acquireTimeoutMs, frame, full, delegate(IntPtr gpuTex)
                                {
                                    gpuAttempted = true;
                                    long gEncStart = Stopwatch.GetTimestamp();
                                    gpuPreFid = ++_frameSeq;
                                    gpuPreTsMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                                    if (full || !sentFmp4Init) h264Enc.ForceKeyFrame();
                                    byte[] gInit;
                                    gpuPreEncoded = h264Enc.EncodeGpuTexturePacket(gpuTex, directType, gpuPreFid, gpuPreTsMs, useFmp4Direct, out gpuPreKey, out gInit);
                                    if ((gpuPreEncoded == null || (useFmp4Direct && !sentFmp4Init && !gpuPreKey)) && (full || !sentFmp4Init))
                                    {
                                        for (int p = 0; p < 3 && (gpuPreEncoded == null || (useFmp4Direct && !sentFmp4Init && !gpuPreKey)) && _running && !_suspendedGrace; p++)
                                        {
                                            h264Enc.ForceKeyFrame();
                                            gpuPreEncoded = h264Enc.EncodeGpuTexturePacket(gpuTex, directType, gpuPreFid, gpuPreTsMs, useFmp4Direct, out gpuPreKey, out gInit);
                                        }
                                    }
                                    gpuPreEncMs = (Stopwatch.GetTimestamp() - gEncStart) * 1000.0 / Stopwatch.Frequency;
                                    return gpuPreEncoded != null && gpuPreEncoded.Length > 0 && (!useFmp4Direct || sentFmp4Init || gpuPreKey);
                                });
                            }
                            else
                            {
                                got = cap.Capture(acquireTimeoutMs, frame, full);
                            }
                        }
                        catch (Exception ex) { LastStreamError = "Cap:" + ex.Message; got = false; }
                        double capMs = cap.LastCopyMs;
                        if (!got)
                        {
                            if (full) _forceFull = true;
                            if (RequestedCodec == "auto" && autoUsingH264 && (Stopwatch.GetTimestamp() - lastMotionTick) >= staticSettleTicks)
                            {
                                autoUsingH264 = false;
                                highMotionStreak = 0;
                                lowMotionStreak = 0;
                                _forceFull = true;
                            }
                            if (statSw.ElapsedMilliseconds >= 1000)
                            {
                                LiveFps = statFrames * 1000.0 / statSw.ElapsedMilliseconds;
                                BitrateMbps = (statBytes * 8.0) / (statSw.ElapsedMilliseconds * 1000.0);
                                statFrames = 0; statBytes = 0; statSw.Restart();
                            }
                            continue;
                        }

                        // 6. Emit 6-byte hardware-decoupled cursor update packet immediately (0x05)
                        if (frame.CursorChanged)
                        {
                            try
                            {
                                byte[] curPkt = BuildCursorPacket(frame.CursorX, frame.CursorY, frame.CursorVisible);
                                Action<byte[]> sendBin = _sendBinary;
                                if (sendBin != null) sendBin(curPkt);
                                statBytes += curPkt.Length;
                            }
                            catch
                            {
                                if (_suspendedGrace) continue;
                                break;
                            }
                        }

                        // Mouse-only update: skip pixel/video encoding completely
                        if (!frame.PixelsChanged)
                        {
                            if (full) _forceFull = true;
                            if (RequestedCodec == "auto" && autoUsingH264 && (Stopwatch.GetTimestamp() - lastMotionTick) >= staticSettleTicks)
                            {
                                autoUsingH264 = false;
                                highMotionStreak = 0;
                                lowMotionStreak = 0;
                                _forceFull = true;
                            }
                            if (statSw.ElapsedMilliseconds >= 1000)
                            {
                                LiveFps = statFrames * 1000.0 / statSw.ElapsedMilliseconds;
                                BitrateMbps = (statBytes * 8.0) / (statSw.ElapsedMilliseconds * 1000.0);
                                statFrames = 0; statBytes = 0; statSw.Restart();
                            }
                            continue;
                        }

                        // 7. Detect external Windows Display Settings resolution/orientation change and adapt cleanly
                        if (cap.Width != boundW || cap.Height != boundH)
                        {
                            boundW = cap.Width;
                            boundH = cap.Height;
                            Caps.Width = boundW;
                            Caps.Height = boundH;
                            full = true;
                            h264Enc.Dispose();
                            h264Ready = false;
                            autoUsingH264 = false;
                            h264FailedPermanently = false;
                            sentFmp4Init = false;
                            lastAnnouncedAvc = "";
                            h264NullStreak = 0;
                            if (RequestedCodec == "h264" && clientCanH264)
                            {
                                try
                                {
                                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, Caps.Transport == "USB-C" ? 18 : 10);
                                    if (!h264Ready) h264FailedPermanently = true;
                                }
                                catch
                                {
                                    h264Ready = false;
                                    h264FailedPermanently = true;
                                }
                            }
                            lastAnnouncedStream = h264Ready ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                            EmitReady(boundW, boundH, lastAnnouncedStream);
                        }

                        _captureBounds = cap.Bounds;
                        CaptureEngine = cap.CaptureEngineName;

                        // 8. Smart Auto motion hysteresis: promote to low-latency HW H.264 on sustained >=35% motion (4 frames),
                        //    and refine back to crisp full-chroma RGB Dirty-Tile on calm text/UI editing or >=1.5s stillness
                        double dirtyRatio = ComputeDirtyRatio(frame);
                        if (RequestedCodec == "auto" && clientCanH264 && !h264FailedPermanently)
                        {
                            long motionNow = Stopwatch.GetTimestamp();
                            bool canTrackMotion = !full && (motionNow >= suppressMotionUntilTick);
                            if (dirtyRatio >= 0.20 && canTrackMotion)
                            {
                                lastMotionTick = motionNow;
                            }
                            if (dirtyRatio >= 0.35 && canTrackMotion)
                            {
                                highMotionStreak++;
                                lowMotionStreak = 0;
                                if (highMotionStreak >= 4 && !autoUsingH264)
                                {
                                    autoUsingH264 = true;
                                    lastMotionTick = motionNow;
                                }
                            }
                            else if (dirtyRatio < 0.20)
                            {
                                lowMotionStreak++;
                                highMotionStreak = 0;
                                if (autoUsingH264 && (lowMotionStreak >= 60 || (motionNow - lastMotionTick) >= staticSettleTicks))
                                {
                                    autoUsingH264 = false;
                                    highMotionStreak = 0;
                                    lowMotionStreak = 0;
                                    _forceFull = true;
                                }
                            }
                        }

                        // 9. Real-time RTT + Dirty-Area Adaptive Quality (crisp text on small tiles, lean bytes on full frames)
                        int targetQ = Caps.Transport == "USB-C" ? 88 : (dirtyRatio < 0.25 ? 86 : 76);
                        if (RttMs > 40) targetQ -= 16;
                        else if (RttMs > 24) targetQ -= 10;
                        else if (RttMs > 12) targetQ -= 4;
                        if (targetQ < 55) targetQ = 55;
                        quality = (quality * 3 + targetQ) / 4;
                        AbrQuality = quality;

                        long encStart = Stopwatch.GetTimestamp();
                        uint fid = gpuAttempted ? gpuPreFid : ++_frameSeq;
                        long tsMs = gpuAttempted ? gpuPreTsMs : (DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
                        byte[] payload = null;
                        double encMsOverride = -1.0;

                        if (useH264Active)
                        {
                            try
                            {
                                bool isKey = gpuPreKey;
                                byte[] newInit = null;
                                bool useFmp4 = !Caps.SupportsWebCodecs;
                                byte pktType = useFmp4 ? (byte)0x03 : (byte)0x01;
                                byte[] pkt = gpuPreEncoded;
                                if (pkt != null && pkt.Length > 0)
                                {
                                    encMsOverride = gpuPreEncMs;
                                }
                                else
                                {
                                    if (full || !sentFmp4Init) h264Enc.ForceKeyFrame();
                                    pkt = h264Enc.EncodeCpuPacket(frame.Bgra, frame.Stride, pktType, fid, tsMs, useFmp4, out isKey, out newInit);
                                    if (pkt == null && (full || !sentFmp4Init))
                                    {
                                        for (int p = 0; p < 4 && pkt == null && _running && !_suspendedGrace; p++)
                                        {
                                            pkt = h264Enc.EncodeCpuPacket(frame.Bgra, frame.Stride, pktType, fid, tsMs, useFmp4, out isKey, out newInit);
                                        }
                                    }
                                }

                                // Guard warm re-activation: never send a non-IDR frame immediately after a fresh fMP4 init
                                if (pkt != null && useFmp4 && !sentFmp4Init && !isKey)
                                {
                                    h264Enc.ForceKeyFrame();
                                    byte[] retryPkt = h264Enc.EncodeCpuPacket(frame.Bgra, frame.Stride, pktType, fid, tsMs, useFmp4, out isKey, out newInit);
                                    if (retryPkt != null && retryPkt.Length > 0) pkt = retryPkt;
                                }

                                if (pkt != null && pkt.Length > 0)
                                {
                                    h264NullStreak = 0;
                                    string streamTag = useFmp4 ? "fmp4-mse" : "h264-raw";
                                    string avcStr = h264Enc.AvcCodecString ?? "avc1.42E01E";
                                    if (lastAnnouncedStream != streamTag || lastAnnouncedAvc != avcStr)
                                    {
                                        lastAnnouncedStream = streamTag;
                                        lastAnnouncedAvc = avcStr;
                                        SendTextSafe(string.Format("{{\"type\":\"codec_config\",\"stream\":\"{0}\",\"avc\":\"{1}\"}}", streamTag, avcStr));
                                    }
                                    if (useFmp4 && !sentFmp4Init && h264Enc.Fmp4InitSegment != null)
                                    {
                                        // Never reuse frame fid for fMP4 init segment (fid=0, flags=2)
                                        byte[] initPkt = WrapVideoPacket(0x03, 0, tsMs, 2, h264Enc.Fmp4InitSegment);
                                        Action<byte[]> sendBinInit = _sendBinary;
                                        if (sendBinInit != null) sendBinInit(initPkt);
                                        sentFmp4Init = true;
                                    }
                                    payload = pkt;
                                    ActiveCodec = (h264Enc.IsHardware ? "H.264 HW (" : "H.264 LL (") + (useFmp4 ? "MSE" : "WebCodecs") + ")";
                                }
                                else
                                {
                                    h264NullStreak++;
                                    if (h264NullStreak < 8)
                                    {
                                        _frameSeq--;
                                        continue;
                                    }
                                    // If GPU zero-copy MFT stalled, fall back cleanly to CPU sync MFT before giving up on H.264
                                    bool wasGpu = h264Enc.IsGpuZeroCopy;
                                    h264Enc.Dispose();
                                    h264Ready = false;
                                    sentFmp4Init = false;
                                    lastAnnouncedAvc = "";
                                    h264NullStreak = 0;
                                    if (wasGpu)
                                    {
                                        int mbps = Caps.Transport == "USB-C" ? 18 : 10;
                                        h264Ready = h264Enc.Initialize(cap.Width, cap.Height, Caps.RefreshRate, mbps);
                                        if (!h264Ready) { autoUsingH264 = false; h264FailedPermanently = true; }
                                    }
                                    else
                                    {
                                        autoUsingH264 = false;
                                        h264FailedPermanently = true;
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                LastStreamError = "H264Enc:" + ex.Message;
                                h264Enc.Dispose();
                                h264Ready = false;
                                autoUsingH264 = false;
                                h264FailedPermanently = true;
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                            }
                        }

                        if (payload == null)
                        {
                            payload = deltaEnc.Encode(frame, fid, tsMs, quality);
                            ActiveCodec = "Delta-Tile";
                            if (payload != null && lastAnnouncedStream != "delta")
                            {
                                lastAnnouncedStream = "delta";
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                                SendTextSafe("{\"type\":\"codec_config\",\"stream\":\"delta\"}");
                            }
                        }

                        double encMs = encMsOverride >= 0.0 ? encMsOverride : ((Stopwatch.GetTimestamp() - encStart) * 1000.0 / Stopwatch.Frequency);
                        if (FramesSent > 1)
                        {
                            CaptureMs = CaptureMs <= 0.05 ? capMs : (CaptureMs * 0.7 + capMs * 0.3);
                            EncodeMs = EncodeMs <= 0.05 ? encMs : (EncodeMs * 0.7 + encMs * 0.3);
                        }

                        if (payload != null)
                        {
                            lock (_ackLock) { _sentTicks[fid] = Stopwatch.GetTimestamp(); }
                            try
                            {
                                Action<byte[]> sendBin = _sendBinary;
                                if (sendBin != null) sendBin(payload);
                            }
                            catch
                            {
                                if (_suspendedGrace) continue;
                                break;
                            }
                            FramesSent++;
                            statFrames++;
                            statBytes += payload.Length;

                            // 10. Monotonic Stopwatch frame pacer (REG-05): prevents 107-142 fps bursts on GDI/fast commits
                            long afterSendTick = Stopwatch.GetTimestamp();
                            if (lastPixelSendTick != 0 && _running && !_suspendedGrace && _pendingRotation == null)
                            {
                                long elapsedTicks = afterSendTick - lastPixelSendTick;
                                if (elapsedTicks < minFrameTicks)
                                {
                                    double remMs = (minFrameTicks - elapsedTicks) * 1000.0 / Stopwatch.Frequency;
                                    int sleepMs = (int)(remMs - 0.5);
                                    if (sleepMs > 0)
                                    {
                                        if (sleepMs > targetIntervalMs) sleepMs = targetIntervalMs;
                                        Thread.Sleep(sleepMs);
                                    }
                                }
                            }
                            lastPixelSendTick = Stopwatch.GetTimestamp();
                        }

                        if (statSw.ElapsedMilliseconds >= 1000)
                        {
                            LiveFps = statFrames * 1000.0 / statSw.ElapsedMilliseconds;
                            BitrateMbps = (statBytes * 8.0) / (statSw.ElapsedMilliseconds * 1000.0);
                            statFrames = 0; statBytes = 0; statSw.Restart();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LastStreamError = "Loop:" + ex.Message;
            }
            finally
            {
                if (timerBoosted)
                {
                    try { Win32.timeEndPeriod(1); } catch { }
                }
                StopInternal();
            }
        }

        private static byte[] WrapVideoPacket(byte type, uint fid, long tsMs, byte flags, byte[] data)
        {
            byte[] pkt = new byte[14 + data.Length];
            pkt[0] = type;
            BitConverter.GetBytes(fid).CopyTo(pkt, 1);
            BitConverter.GetBytes(tsMs).CopyTo(pkt, 5);
            pkt[13] = flags;
            Buffer.BlockCopy(data, 0, pkt, 14, data.Length);
            return pkt;
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private void RemoveMonitorInstance(VirtualMonitorHandle mon)
        {
            if (mon == null) return;
            if (_labelsRef != null && !string.IsNullOrEmpty(mon.GdiDeviceName))
            {
                lock (_labelsRef)
                {
                    _labelsRef.Remove(mon.GdiDeviceName);
                    if (_slotsRef != null) _slotsRef.Remove(mon.GdiDeviceName);
                }
            }
            try { _vda.RemoveDisplay(mon); } catch { }
        }

        private void RemoveCurrentMonitor()
        {
            VirtualMonitorHandle mon = null;
            lock (_stateLock)
            {
                mon = Monitor;
                Monitor = null;
            }
            if (mon != null) RemoveMonitorInstance(mon);
        }

        private void StopInternal()
        {
            lock (_stateLock)
            {
                _running = false;
                _suspendedGrace = false;
                _graceExpired = true;
                _sendBinary = NoOpBinary;
                _sendText = NoOpText;
                if (Caps != null) Caps.ResumeToken = "";
                SignalWakeLocked();
            }

            FailPendingRotation("Display disconnected");
            RemoveCurrentMonitor();

            if (Interlocked.Exchange(ref _closedSignaled, 1) == 0 && _onClosed != null)
            {
                try { _onClosed(this); } catch { }
            }
        }

        public void Dispose()
        {
            Thread t;
            lock (_stateLock)
            {
                _disposed = true;
                _running = false;
                _suspendedGrace = false;
                _graceExpired = true;
                _sendBinary = NoOpBinary;
                _sendText = NoOpText;
                if (Caps != null) Caps.ResumeToken = "";
                t = _thread;
                SignalWakeLocked();
            }

            FailPendingRotation("Display disconnected");

            bool joined = true;
            if (t != null && t.IsAlive && Thread.CurrentThread != t)
            {
                joined = t.Join(5000);
            }

            RemoveCurrentMonitor();

            if (joined && Thread.CurrentThread != t)
            {
                lock (_stateLock)
                {
                    if (!_eventDisposed)
                    {
                        _eventDisposed = true;
                        try { _wakeEvent.Dispose(); } catch { }
                    }
                }
            }
        }
    }
}
