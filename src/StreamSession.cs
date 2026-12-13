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

        private sealed class DisplayFitRequest
        {
            public int Width;
            public int Height;
            public Dictionary<string, string> Labels;
            public Dictionary<string, int> Slots;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public bool Ok;
            public string Message = "";
            public bool WorkerDone;
            public bool CallerDone;
        }

        private sealed class TopologyRequest
        {
            public bool Mirror;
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
        public double RttJitterMs { get; private set; }
        public double ClientLagMs { get; private set; }
        public double BitrateMbps { get; private set; }
        public int AbrQuality { get; private set; }
        public long FramesSent { get; private set; }
        public long FramesDropped { get; private set; }

        private readonly SudoVdaDriver _vda;
        private readonly DisplayTopology _topo;
        private volatile Action<byte[]> _sendBinary;
        private volatile Action<string> _sendText;
        private readonly Action<StreamSession> _onClosed;
        private readonly Action _onStateChanged;

        private readonly object _stateLock = new object();
        private readonly object _rotCallLock = new object();
        private readonly object _fitCallLock = new object();
        private readonly object _topoCallLock = new object();
        private readonly ManualResetEventSlim _wakeEvent = new ManualResetEventSlim(false);
        private bool _eventDisposed = false;

        private Thread _thread;
        private bool _disposed = false;
        private volatile bool _running = false;
        private volatile bool _suspendedGrace = false;
        private volatile bool _standby = false;
        private volatile bool _mirrorMode = false;
        private bool _graceExpired = false;
        private bool _resumePending = false;
        private long _graceDeadlineTick = 0;

        private RotationRequest _pendingRotation = null;
        private DisplayFitRequest _pendingDisplayFit = null;
        private TopologyRequest _pendingTopology = null;
        private int _baseWidth = 1920;
        private int _baseHeight = 1080;
        private volatile int _streamWidth = 1920;
        private volatile int _streamHeight = 1080;
        private string _savedExtendSide = "right";
        private bool _usingRotatedVirtualMode = false;
        private bool _wddmRotationUnsupported = false;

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
        public bool IsStandby { get { return _standby; } }
        public bool IsMirrored { get { return _mirrorMode; } }
        public int StreamWidth { get { return _streamWidth; } }
        public int StreamHeight { get { return _streamHeight; } }
        public bool AudioSubscribed { get { return _audioSubscribed; } set { _audioSubscribed = value; } }

        public StreamSession(int slotId, ClientCapabilities caps, SudoVdaDriver vda, DisplayTopology topo, Action<byte[]> sendBinary, Action<string> sendText, Action<StreamSession> onClosed, Action onStateChanged)
        {
            SlotId = slotId;
            Caps = caps;
            _vda = vda;
            _topo = topo;
            _sendBinary = sendBinary ?? NoOpBinary;
            _sendText = sendText ?? NoOpText;
            _onClosed = onClosed;
            _onStateChanged = onStateChanged;
            ActiveCodec = "Delta-Tile";
            CaptureEngine = "DXGI-1.2";
            AbrQuality = caps.Transport == "USB-C" ? 88 : 84;
            RequestedCodec = string.IsNullOrEmpty(caps.PreferredCodec) ? "auto" : caps.PreferredCodec;
            _streamWidth = caps.Width > 0 ? caps.Width : 1920;
            _streamHeight = caps.Height > 0 ? caps.Height : 1080;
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
            string defaultSide = SlotId == 1 ? "right" : (SlotId == 2 ? "left" : "above");
            _savedExtendSide = defaultSide;

            if (string.Equals(_topo.CurrentTopologyMode, "clone", StringComparison.OrdinalIgnoreCase))
            {
                lock (_stateLock)
                {
                    if (_disposed) return false;
                    Monitor = null;
                    _mirrorMode = true;
                    _baseWidth = Math.Max(640, Math.Min(3840, (Caps.Width / 2) * 2));
                    _baseHeight = Math.Max(480, Math.Min(2160, (Caps.Height / 2) * 2));
                    _usingRotatedVirtualMode = false;
                    OrientationDegrees = 0;
                    IsInputFlipped180 = false;
                    _running = true;
                    _thread = new Thread(StreamLoop);
                    _thread.IsBackground = true;
                    _thread.Priority = ThreadPriority.AboveNormal;
                    _thread.Name = "SecondScreen-Stream-Slot" + SlotId;
                    _thread.Start();
                }
                return true;
            }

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
                    _mirrorMode = false;
                    _baseWidth = mon.Width > 0 ? mon.Width : Caps.Width;
                    _baseHeight = mon.Height > 0 ? mon.Height : Caps.Height;
                    _streamWidth = _baseWidth;
                    _streamHeight = _baseHeight;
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
                    if (_disposed || !_running)
                    {
                        req.Done.Dispose();
                        message = "Display not connected";
                        return false;
                    }
                    if (_mirrorMode)
                    {
                        req.Done.Dispose();
                        message = "Switch to Extend mode to rotate individual displays.";
                        return false;
                    }
                    if (Monitor == null)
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

        public bool QueueDisplayFit(int width, int height, Dictionary<string, string> labels, Dictionary<string, int> slots, out string message)
        {
            int w = Math.Max(640, Math.Min(2560, ((width + 4) / 8) * 8));
            int h = Math.Max(480, Math.Min(2160, ((height + 4) / 8) * 8));

            lock (_fitCallLock)
            {
                DisplayFitRequest req = new DisplayFitRequest();
                req.Width = w;
                req.Height = h;
                req.Labels = labels ?? _labelsRef;
                req.Slots = slots ?? _slotsRef;

                lock (_stateLock)
                {
                    if (_disposed || !_running)
                    {
                        req.Done.Dispose();
                        message = "Display not connected";
                        return false;
                    }
                    if (_mirrorMode)
                    {
                        req.Done.Dispose();
                        message = "Switch to Extend mode to resize individual displays.";
                        return false;
                    }
                    if (Monitor == null)
                    {
                        req.Done.Dispose();
                        message = "Display not connected";
                        return false;
                    }
                    if (_standby)
                    {
                        req.Done.Dispose();
                        message = "Display is paused";
                        return false;
                    }
                    if (_suspendedGrace || _graceExpired)
                    {
                        req.Done.Dispose();
                        message = "Display is reconnecting";
                        return false;
                    }
                    _pendingDisplayFit = req;
                    SignalWakeLocked();
                }

                bool signaled = req.Done.Wait(8000);
                bool ok;
                lock (_stateLock)
                {
                    if (!signaled && _pendingDisplayFit == req)
                    {
                        _pendingDisplayFit = null;
                        req.WorkerDone = true;
                        req.Ok = false;
                        req.Message = "Display fit timed out";
                    }
                    ok = signaled && req.Ok;
                    message = string.IsNullOrEmpty(req.Message)
                        ? (ok ? ("Fitted to " + w + "x" + h) : "Display fit failed")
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

        public bool QueueTopologyMode(bool mirror, Dictionary<string, string> labels, Dictionary<string, int> slots, out string message)
        {
            lock (_topoCallLock)
            {
                TopologyRequest req = new TopologyRequest();
                req.Mirror = mirror;
                req.Labels = labels ?? _labelsRef;
                req.Slots = slots ?? _slotsRef;

                bool graceDetachMon = false;
                lock (_stateLock)
                {
                    if (_disposed || !_running || _graceExpired)
                    {
                        req.Done.Dispose();
                        message = "Display not connected";
                        return false;
                    }
                    if (_standby)
                    {
                        _mirrorMode = mirror;
                        req.Done.Dispose();
                        message = mirror ? "Mirror Screens" : "Extended Desktop";
                        return true;
                    }
                    if (_suspendedGrace)
                    {
                        _mirrorMode = mirror;
                        graceDetachMon = mirror && (Monitor != null);
                        req.Done.Dispose();
                        message = mirror ? "Mirror Screens" : "Extended Desktop";
                    }
                    else if (_mirrorMode == mirror && (mirror || Monitor != null))
                    {
                        req.Done.Dispose();
                        message = mirror ? "Mirror Screens" : "Extended Desktop";
                        return true;
                    }
                    else
                    {
                        _pendingTopology = req;
                        SignalWakeLocked();
                    }
                }

                if (_suspendedGrace)
                {
                    if (graceDetachMon) RemoveCurrentMonitor();
                    message = mirror ? "Mirror Screens" : "Extended Desktop";
                    return true;
                }

                bool signaled = req.Done.Wait(8000);
                bool ok;
                lock (_stateLock)
                {
                    if (!signaled && _pendingTopology == req)
                    {
                        _pendingTopology = null;
                        req.WorkerDone = true;
                        req.Ok = false;
                        req.Message = "Topology switch timed out";
                    }
                    ok = signaled && req.Ok;
                    message = string.IsNullOrEmpty(req.Message)
                        ? (ok ? (mirror ? "Mirror Screens" : "Extended Desktop") : "Topology switch failed")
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
        public bool SetStandby(bool standby, out string message)
        {
            lock (_stateLock)
            {
                if (_disposed || !_running || _graceExpired)
                {
                    message = "Display not connected";
                    return false;
                }
                if (_suspendedGrace)
                {
                    message = "Display is reconnecting";
                    return false;
                }
                _standby = standby;
                SignalWakeLocked();
            }
            message = standby ? "Display paused" : "Resuming display…";
            return true;
        }

        public void DetachClientForGrace(int graceSeconds)
        {
            int secs = Math.Max(1, Math.Min(60, graceSeconds));
            lock (_stateLock)
            {
                if (_disposed || !_running || _graceExpired) return;
                _sendBinary = NoOpBinary;
                _sendText = NoOpText;
                _audioSubscribed = false;
                _standby = false;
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
                if (_disposed || !_running || !_suspendedGrace || _graceExpired || (!_mirrorMode && Monitor == null))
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
                double lag = (double)decodeMs;
                ClientLagMs = ClientLagMs <= 0.1 ? lag : (ClientLagMs * 0.7 + lag * 0.3);
                long sent;
                if (_sentTicks.TryGetValue(frameId, out sent))
                {
                    double rtt = (now - sent) * 1000.0 / Stopwatch.Frequency;
                    double prev = RttMs;
                    RttMs = prev <= 0.1 ? rtt : (prev * 0.7 + rtt * 0.3);
                    double diff = Math.Abs(rtt - (prev > 0.1 ? prev : rtt));
                    RttJitterMs = RttJitterMs <= 0.05 ? diff : (RttJitterMs * 0.75 + diff * 0.25);
                    _sentTicks.Remove(frameId);
                }
                if (_sentTicks.Count > 64) _sentTicks.Clear();
            }
        }

        public void SendAudioPacket(byte[] pkt)
        {
            if (!_running || _suspendedGrace || _standby || !_audioSubscribed || pkt == null) return;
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
            _streamWidth = width;
            _streamHeight = height;
            string gdi = _mirrorMode
                ? (_topo.GetPrimaryGdiName() ?? "PRIMARY")
                : (Monitor != null ? (Monitor.GdiDeviceName ?? "") : "");
            string rtok = ResumeToken ?? "";
            string json = string.Format(
                "{{\"type\":\"ready\",\"slot\":{0},\"width\":{1},\"height\":{2},\"fps\":{3},\"gdi\":\"{4}\",\"codec\":\"{5}\",\"capture\":\"{6}\",\"orient\":{7},\"mirrored\":{8},\"resume_token\":\"{9}\"}}",
                SlotId, width, height, Caps.RefreshRate,
                EscapeJson(gdi),
                EscapeJson(codecTag),
                EscapeJson(CaptureEngine ?? "DXGI-1.2"),
                _mirrorMode ? 0 : OrientationDegrees,
                _mirrorMode ? "true" : "false",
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

        private void CompleteDisplayFitRequest(DisplayFitRequest req, bool ok, string message)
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

        private void FailPendingDisplayFit(string reason)
        {
            DisplayFitRequest req = null;
            lock (_stateLock)
            {
                req = _pendingDisplayFit;
                _pendingDisplayFit = null;
            }
            if (req != null) CompleteDisplayFitRequest(req, false, reason);
        }

        private void CompleteTopologyRequest(TopologyRequest req, bool ok, string message)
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

        private void FailPendingTopology(string reason)
        {
            TopologyRequest req = null;
            lock (_stateLock)
            {
                req = _pendingTopology;
                _pendingTopology = null;
            }
            if (req != null) CompleteTopologyRequest(req, false, reason);
        }

        private void PrimeInitialFrame(DxgiCapture cap, CapturedFrame frame, int maxMs)
        {
            long primeDeadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * (long)maxMs) / 1000L;
            while (_running && !_suspendedGrace && !cap.HasValidFrame && Stopwatch.GetTimestamp() < primeDeadline)
            {
                cap.Capture(40, frame, true);
                if (!cap.HasValidFrame) Thread.Sleep(25);
            }
            _forceFull = true;
        }

        private static int TargetH264BitrateMbps(ClientCapabilities caps)
        {
            return (caps != null && caps.Transport == "USB-C") ? 14 : 11;
        }

        private static bool InitH264Best(MfH264Encoder enc, DxgiCapture cap, int width, int height, int fps, int bitrateMbps)
        {
            if (cap != null && cap.CanZeroCopyGpu &&
                enc.InitializeGpu(cap.D3DDevice, cap.D3DContext, cap.AdapterLuidLow, cap.AdapterLuidHigh, width, height, fps, bitrateMbps))
                return true;
            return enc.Initialize(width, height, fps, bitrateMbps);
        }

        private bool EmitH264Packet(
            MfH264Encoder h264Enc,
            byte[] pkt,
            uint fid,
            long tsMs,
            bool useFmp4,
            bool isKey,
            double capMs,
            double encMs,
            ref string lastAnnouncedStream,
            ref string lastAnnouncedAvc,
            ref bool sentFmp4Init,
            ref int h264NullStreak,
            ref bool h264FrameBuffered,
            ref long statBytes,
            ref int statFrames)
        {
            if (pkt == null || pkt.Length == 0) return false;
            h264NullStreak = 0;
            h264FrameBuffered = false;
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
                if (!isKey) return false;
                byte[] initPkt = WrapVideoPacket(0x03, 0, tsMs, 2, h264Enc.Fmp4InitSegment);
                Action<byte[]> sendBinInit = _sendBinary;
                if (sendBinInit != null) sendBinInit(initPkt);
                sentFmp4Init = true;
            }
            lock (_ackLock) { _sentTicks[fid] = Stopwatch.GetTimestamp(); }
            Action<byte[]> sendBin = _sendBinary;
            if (sendBin != null) sendBin(pkt);
            ActiveCodec = (h264Enc.IsHardware ? "H.264 HW (" : "H.264 LL (") + (useFmp4 ? "MSE" : "WebCodecs") + ")";
            if (FramesSent > 1)
            {
                CaptureMs = CaptureMs <= 0.05 ? capMs : (CaptureMs * 0.7 + capMs * 0.3);
                EncodeMs = EncodeMs <= 0.05 ? encMs : (EncodeMs * 0.7 + encMs * 0.3);
            }
            FramesSent++;
            statFrames++;
            statBytes += pkt.Length;
            return true;
        }

        private void HandleIdleH264OrSettle(
            MfH264Encoder h264Enc,
            bool useH264Active,
            long lastMotionTick,
            long staticSettleTicks,
            ref bool h264FrameBuffered,
            ref int h264NullStreak,
            ref bool autoUsingH264,
            ref int highMotionStreak,
            ref int lowMotionStreak,
            ref string lastAnnouncedStream,
            ref string lastAnnouncedAvc,
            ref bool sentFmp4Init,
            ref long lastPixelSendTick,
            ref long statBytes,
            ref int statFrames,
            Stopwatch statSw,
            out bool connectionBroken)
        {
            connectionBroken = false;
            if (useH264Active && h264FrameBuffered)
            {
                bool useFmp4 = !Caps.SupportsWebCodecs;
                byte pktType = useFmp4 ? (byte)0x03 : (byte)0x01;
                uint dfid = ++_frameSeq;
                long dtsMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                bool dKey;
                byte[] dInit;
                long ds = Stopwatch.GetTimestamp();
                byte[] dPkt = h264Enc.TryDrainPendingOutput(pktType, dfid, dtsMs, useFmp4, out dKey, out dInit);
                double dEncMs = (Stopwatch.GetTimestamp() - ds) * 1000.0 / Stopwatch.Frequency;
                bool emitted = false;
                if (dPkt != null && dPkt.Length > 0)
                {
                    try
                    {
                        emitted = EmitH264Packet(
                            h264Enc, dPkt, dfid, dtsMs, useFmp4, dKey, 0.0, dEncMs,
                            ref lastAnnouncedStream, ref lastAnnouncedAvc, ref sentFmp4Init,
                            ref h264NullStreak, ref h264FrameBuffered, ref statBytes, ref statFrames);
                        if (emitted) lastPixelSendTick = Stopwatch.GetTimestamp();
                    }
                    catch
                    {
                        if (!_suspendedGrace) { connectionBroken = true; return; }
                    }
                }
                if (!emitted)
                {
                    _frameSeq--;
                    if (lastPixelSendTick == 0 || (Stopwatch.GetTimestamp() - lastPixelSendTick) >= (Stopwatch.Frequency * 50L) / 1000L)
                    {
                        h264FrameBuffered = false;
                        _forceFull = true;
                    }
                }
            }
            else if (RequestedCodec == "auto" && autoUsingH264 && (Stopwatch.GetTimestamp() - lastMotionTick) >= staticSettleTicks)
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

            bool prevAutoH264 = autoUsingH264;

            // Step 1: Attempt in-place WDDM SetOrientation when supported on native upright mode
            if (!_usingRotatedVirtualMode && !_wddmRotationUnsupported)
            {
                string wddmMsg;
                if (_topo.SetOrientation(curMon.GdiDeviceName, deg, out wddmMsg))
                {
                    int mw = 0, mh = 0;
                    uint mo = 0;
                    bool verified = false;
                    for (int t = 0; t < 4 && _running && !_suspendedGrace; t++)
                    {
                        if (_topo.GetDisplayMode(curMon.GdiDeviceName, out mw, out mh, out mo) &&
                            mw == tw && mh == th && mo == expectedOrient)
                        {
                            verified = true;
                            break;
                        }
                        Thread.Sleep(15);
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
                        for (int tries = 0; tries < 60 && _running && !_suspendedGrace; tries++)
                        {
                            if (cap.Initialize(curMon.GdiDeviceName)) { capOk = true; break; }
                            Thread.Sleep(25);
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
                        if (clientCanH264 && RequestedCodec != "delta")
                        {
                            try
                            {
                                h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, TargetH264BitrateMbps(Caps));
                                if (!h264Ready) h264FailedPermanently = true;
                            }
                            catch (Exception ex)
                            {
                                LastStreamError = "H264Rot:" + ex.Message;
                                h264Ready = false;
                                h264FailedPermanently = true;
                            }
                        }

                        bool startActive = h264Ready && (RequestedCodec == "h264" || (RequestedCodec == "auto" && prevAutoH264));
                        autoUsingH264 = h264Ready && RequestedCodec == "auto" && prevAutoH264;
                        lastAnnouncedStream = startActive ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                        _forceFull = true;
                        EmitReady(boundW, boundH, lastAnnouncedStream);
                        CompleteRotationRequest(req, true, "Rotated to " + deg + "°");
                        return true;
                    }
                    else
                    {
                        _wddmRotationUnsupported = true;
                    }
                }
                else
                {
                    _wddmRotationUnsupported = true;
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
                h264NullStreak = 0;
                highMotionStreak = 0;
                lowMotionStreak = 0;
                sentFmp4Init = false;
                lastAnnouncedAvc = "";
                if (h264Ready)
                {
                    h264Enc.ResetMuxerTimeline();
                    h264Enc.ForceKeyFrame();
                }
                else if (clientCanH264 && RequestedCodec != "delta" && !h264FailedPermanently)
                {
                    try
                    {
                        h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, TargetH264BitrateMbps(Caps));
                        if (!h264Ready) h264FailedPermanently = true;
                    }
                    catch (Exception ex)
                    {
                        LastStreamError = "H264Flip:" + ex.Message;
                        h264Ready = false;
                        h264FailedPermanently = true;
                    }
                }

                ResetAckWindow();
                bool startActiveFlip = h264Ready && (RequestedCodec == "h264" || (RequestedCodec == "auto" && prevAutoH264));
                autoUsingH264 = h264Ready && RequestedCodec == "auto" && prevAutoH264;
                lastAnnouncedStream = startActiveFlip ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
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
            for (int tries = 0; tries < 140 && _running && !_suspendedGrace; tries++)
            {
                if (cap.Initialize(newMon.GdiDeviceName)) { reCapOk = true; break; }
                Thread.Sleep(25);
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
            if (clientCanH264 && RequestedCodec != "delta")
            {
                try
                {
                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, TargetH264BitrateMbps(Caps));
                    if (!h264Ready) h264FailedPermanently = true;
                }
                catch (Exception ex)
                {
                    LastStreamError = "H264RotVda:" + ex.Message;
                    h264Ready = false;
                    h264FailedPermanently = true;
                }
            }

            bool startActiveRot = h264Ready && (RequestedCodec == "h264" || (RequestedCodec == "auto" && prevAutoH264));
            autoUsingH264 = h264Ready && RequestedCodec == "auto" && prevAutoH264;
            lastAnnouncedStream = startActiveRot ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
            _forceFull = true;
            EmitReady(boundW, boundH, lastAnnouncedStream);
            CompleteRotationRequest(req, true, "Rotated to " + deg + "°");
            return true;
        }

        private bool ExecuteDisplayFitOnStreamLoop(
            DisplayFitRequest req,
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
                CompleteDisplayFitRequest(req, false, "Display not connected");
                return false;
            }

            int tw = Math.Max(640, Math.Min(2560, ((req.Width + 4) / 8) * 8));
            int th = Math.Max(480, Math.Min(2160, ((req.Height + 4) / 8) * 8));
            if (Math.Abs(boundW - tw) <= 8 && Math.Abs(boundH - th) <= 8)
            {
                EmitReady(boundW, boundH, lastAnnouncedStream);
                CompleteDisplayFitRequest(req, true, "Matched " + boundW + "x" + boundH);
                return true;
            }

            bool prevAutoH264 = autoUsingH264;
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
                CompleteDisplayFitRequest(req, false, "Display disconnected");
                return false;
            }

            string serial = "SSSLOT" + SlotId;
            VirtualMonitorHandle newMon = _vda.AddDisplay(SlotId, tw, th, Caps.RefreshRate, Caps.DeviceName, serial);
            if (newMon == null || string.IsNullOrEmpty(newMon.GdiDeviceName))
            {
                LastStreamError = "FitVdaFail:" + (_vda.LastError ?? "unavailable");
                CompleteDisplayFitRequest(req, false, "Display fit failed: " + (_vda.LastError ?? "virtual display unavailable"));
                _running = false;
                return false;
            }

            bool abortedMidFit = false;
            lock (_stateLock)
            {
                if (!_running || _disposed) abortedMidFit = true;
                else Monitor = newMon;
            }
            if (abortedMidFit)
            {
                RemoveMonitorInstance(newMon);
                CompleteDisplayFitRequest(req, false, "Display disconnected");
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

            cap.SoftwareFlip180 = _usingRotatedVirtualMode && (OrientationDegrees == 180 || OrientationDegrees == 270);
            IsInputFlipped180 = cap.SoftwareFlip180;

            bool reCapOk = false;
            for (int tries = 0; tries < 140 && _running && !_suspendedGrace; tries++)
            {
                if (cap.Initialize(newMon.GdiDeviceName)) { reCapOk = true; break; }
                Thread.Sleep(25);
            }
            if (!reCapOk)
            {
                LastStreamError = "FitCapInitFail";
                CompleteDisplayFitRequest(req, false, "Capture re-init failed after display fit");
                if (!_suspendedGrace) _running = false;
                return false;
            }

            boundW = cap.Width;
            boundH = cap.Height;
            Caps.Width = boundW;
            Caps.Height = boundH;
            bool swapped = (OrientationDegrees == 90 || OrientationDegrees == 270);
            _baseWidth = swapped ? boundH : boundW;
            _baseHeight = swapped ? boundW : boundH;
            _captureBounds = cap.Bounds;
            CaptureEngine = cap.CaptureEngineName;

            ResetAckWindow();
            if (clientCanH264 && RequestedCodec != "delta")
            {
                try
                {
                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, TargetH264BitrateMbps(Caps));
                    if (!h264Ready) h264FailedPermanently = true;
                }
                catch (Exception ex)
                {
                    LastStreamError = "H264FitVda:" + ex.Message;
                    h264Ready = false;
                    h264FailedPermanently = true;
                }
            }

            bool startActiveFit = h264Ready && (RequestedCodec == "h264" || (RequestedCodec == "auto" && prevAutoH264));
            autoUsingH264 = h264Ready && RequestedCodec == "auto" && prevAutoH264;
            lastAnnouncedStream = startActiveFit ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
            _forceFull = true;
            EmitReady(boundW, boundH, lastAnnouncedStream);
            CompleteDisplayFitRequest(req, true, "Fitted to " + boundW + "x" + boundH);
            return true;
        }

        private bool ExecuteTopologyOnStreamLoop(
            TopologyRequest req,
            DxgiCapture cap,
            MfH264Encoder h264Enc,
            CapturedFrame frame,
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
            if (req.Mirror)
            {
                if (_mirrorMode && Monitor == null && cap.Width > 0)
                {
                    CompleteTopologyRequest(req, true, "Mirror Screens");
                    return true;
                }
                if (Monitor != null && !string.IsNullOrEmpty(Monitor.GdiDeviceName))
                    _savedExtendSide = _topo.GetDisplaySide(Monitor.GdiDeviceName, req.Labels, req.Slots, _savedExtendSide);
            }
            else if (!_mirrorMode && Monitor != null)
            {
                CompleteTopologyRequest(req, true, "Extended Desktop");
                return true;
            }

            bool prevAutoH264 = autoUsingH264;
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

            if (req.Mirror)
            {
                RemoveCurrentMonitor();
                _mirrorMode = true;
                _usingRotatedVirtualMode = false;
                OrientationDegrees = 0;
                cap.SoftwareFlip180 = false;
                IsInputFlipped180 = false;

                string primGdi = _topo.GetPrimaryGdiName();
                bool mirCapOk = false;
                for (int tries = 0; tries < 80 && _running && !_suspendedGrace; tries++)
                {
                    if (cap.Initialize(primGdi)) { mirCapOk = true; break; }
                    Thread.Sleep(25);
                }
                if (!mirCapOk)
                {
                    CompleteTopologyRequest(req, false, "Could not capture primary PC display");
                    if (!_suspendedGrace) _running = false;
                    return false;
                }
            }
            else
            {
                int extW = Math.Max(640, _baseWidth);
                int extH = Math.Max(480, _baseHeight);
                string serial = "SSSLOT" + SlotId;
                VirtualMonitorHandle newMon = _vda.AddDisplay(SlotId, extW, extH, Caps.RefreshRate, Caps.DeviceName, serial);
                if (newMon == null || string.IsNullOrEmpty(newMon.GdiDeviceName))
                {
                    CompleteTopologyRequest(req, false, "Could not restore virtual display: " + (_vda.LastError ?? "unavailable"));
                    _running = false;
                    return false;
                }

                bool abortedMid = false;
                lock (_stateLock)
                {
                    if (!_running || _disposed) abortedMid = true;
                    else Monitor = newMon;
                }
                if (abortedMid)
                {
                    RemoveMonitorInstance(newMon);
                    CompleteTopologyRequest(req, false, "Display disconnected");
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
                _topo.ArrangeDisplay(newMon.GdiDeviceName, _savedExtendSide, null, null, false, req.Labels, req.Slots, out arrMsg);
                _mirrorMode = false;
                _usingRotatedVirtualMode = false;
                OrientationDegrees = 0;
                cap.SoftwareFlip180 = false;
                IsInputFlipped180 = false;

                bool extCapOk = false;
                for (int tries = 0; tries < 140 && _running && !_suspendedGrace; tries++)
                {
                    if (cap.Initialize(newMon.GdiDeviceName)) { extCapOk = true; break; }
                    Thread.Sleep(25);
                }
                if (!extCapOk)
                {
                    CompleteTopologyRequest(req, false, "Virtual display capture re-init failed");
                    if (!_suspendedGrace) _running = false;
                    return false;
                }
            }

            PrimeInitialFrame(cap, frame, 600);
            boundW = cap.Width;
            boundH = cap.Height;
            _streamWidth = boundW;
            _streamHeight = boundH;
            _captureBounds = cap.Bounds;
            CaptureEngine = cap.CaptureEngineName;
            if (!req.Mirror)
            {
                Caps.Width = boundW;
                Caps.Height = boundH;
                _baseWidth = boundW;
                _baseHeight = boundH;
            }

            ResetAckWindow();
            if (clientCanH264 && RequestedCodec != "delta")
            {
                try
                {
                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, TargetH264BitrateMbps(Caps));
                    if (!h264Ready) h264FailedPermanently = true;
                }
                catch (Exception ex)
                {
                    LastStreamError = "H264Topo:" + ex.Message;
                    h264Ready = false;
                    h264FailedPermanently = true;
                }
            }

            bool startActiveTopo = h264Ready && (RequestedCodec == "h264" || (RequestedCodec == "auto" && prevAutoH264));
            autoUsingH264 = h264Ready && RequestedCodec == "auto" && prevAutoH264;
            lastAnnouncedStream = startActiveTopo ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
            _forceFull = true;
            EmitReady(boundW, boundH, lastAnnouncedStream);
            CompleteTopologyRequest(req, true, req.Mirror ? "Mirror Screens" : "Extended Desktop");
            if (_onStateChanged != null) { try { _onStateChanged(); } catch { } }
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
                    for (int tries = 0; tries < 200 && _running; tries++)
                    {
                        if (_mirrorMode ? cap.Initialize(_topo.GetPrimaryGdiName()) : (Monitor != null && cap.Initialize(Monitor.GdiDeviceName)))
                        {
                            capReady = true;
                            break;
                        }
                        Thread.Sleep(25);
                    }
                    if (!capReady) return;

                    CaptureEngine = cap.CaptureEngineName;
                    _captureBounds = cap.Bounds;
                    int boundW = cap.Width;
                    int boundH = cap.Height;
                    _streamWidth = boundW;
                    _streamHeight = boundH;

                    // Pre-warm Hardware H.264 encoder when client supports it so first motion promotes in 0ms
                    bool clientCanH264 = Caps.SupportsWebCodecs || Caps.SupportsMse;
                    bool h264Ready = false;
                    bool h264FailedPermanently = false;
                    bool autoUsingH264 = false;
                    int highMotionStreak = 0;
                    int lowMotionStreak = 0;

                    bool wantH264Warm = (RequestedCodec != "delta") && clientCanH264;
                    double targetH264Mbps = (double)TargetH264BitrateMbps(Caps);
                    if (wantH264Warm)
                    {
                        try
                        {
                            h264Ready = InitH264Best(h264Enc, cap, cap.Width, cap.Height, Caps.RefreshRate, (int)Math.Round(targetH264Mbps));
                            if (!h264Ready) h264FailedPermanently = true;
                        }
                        catch (Exception ex)
                        {
                            LastStreamError = "H264Init:" + ex.Message;
                            h264Ready = false;
                            h264FailedPermanently = true;
                        }
                    }

                    bool useInitialH264 = h264Ready && (RequestedCodec == "h264");
                    string lastAnnouncedStream = useInitialH264 ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                    string lastAnnouncedAvc = "";
                    bool sentFmp4Init = false;
                    int h264NullStreak = 0;
                    bool h264FrameBuffered = false;

                    CapturedFrame frame = new CapturedFrame();

                    // Bounded DWM warm-up (<= 1.5s): wait for Windows DWM to paint the newly attached
                    // virtual monitor before firing ready so the client sees a crisp desktop immediately.
                    PrimeInitialFrame(cap, frame, 1500);

                    // Inform client of exact bound virtual display & ready stream (with scoped resume_token)
                    EmitReady(cap.Width, cap.Height, lastAnnouncedStream);

                    Stopwatch statSw = Stopwatch.StartNew();
                    long statBytes = 0;
                    int statFrames = 0;
                    int targetHz = Math.Max(30, Caps.RefreshRate);
                    int targetIntervalMs = Math.Max(8, 1000 / targetHz);
                    int acquireTimeoutMs = Math.Min(8, targetIntervalMs);
                    long minFrameTicks = Stopwatch.Frequency / targetHz;
                    int pacerHz = (targetHz <= 60) ? Math.Min(64, targetHz + 4) : targetHz;
                    long dxgiMinTicks = Stopwatch.Frequency / pacerHz;
                    long staticSettleTicks = (Stopwatch.Frequency * 15L) / 10L;
                    long motionSuppressTicks = (Stopwatch.Frequency * 15L) / 100L;
                    long lastMotionTick = Stopwatch.GetTimestamp();
                    long suppressMotionUntilTick = lastMotionTick + motionSuppressTicks;
                    long lastPixelSendTick = 0;
                    long lastAbrTick = Stopwatch.GetTimestamp();
                    long abrIntervalTicks = Stopwatch.Frequency / 2L;
                    long lastAbrDrops = 0;
                    int cleanAbrStreak = 0;
                    int quality = Caps.Transport == "USB-C" ? 88 : 84;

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
                            h264FrameBuffered = false;
                            highMotionStreak = 0;
                            lowMotionStreak = 0;
                            LiveFps = 0;
                            BitrateMbps = 0;

                            FailPendingRotation("Display is reconnecting");
                            FailPendingDisplayFit("Display is reconnecting");
                            FailPendingTopology("Display is reconnecting");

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
                            cap.SoftwareFlip180 = !_mirrorMode && _usingRotatedVirtualMode && (OrientationDegrees == 180 || OrientationDegrees == 270);
                            IsInputFlipped180 = cap.SoftwareFlip180;

                            bool reInitCap = false;
                            for (int tries = 0; tries < 80 && _running && !_suspendedGrace; tries++)
                            {
                                if (_mirrorMode ? cap.Initialize(_topo.GetPrimaryGdiName()) : (Monitor != null && cap.Initialize(Monitor.GdiDeviceName))) { reInitCap = true; break; }
                                Thread.Sleep(25);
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
                            _streamWidth = boundW;
                            _streamHeight = boundH;
                            if (!_mirrorMode)
                            {
                                Caps.Width = boundW;
                                Caps.Height = boundH;
                            }

                            ResetAckWindow();

                            bool wantH264Resume = (RequestedCodec != "delta") && clientCanH264;
                            targetH264Mbps = (double)TargetH264BitrateMbps(Caps);
                            lastAbrDrops = FramesDropped;
                            lastAbrTick = Stopwatch.GetTimestamp();
                            cleanAbrStreak = 0;
                            if (wantH264Resume)
                            {
                                try
                                {
                                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, (int)Math.Round(targetH264Mbps));
                                    if (!h264Ready) h264FailedPermanently = true;
                                }
                                catch (Exception ex)
                                {
                                    LastStreamError = "H264Resume:" + ex.Message;
                                    h264Ready = false;
                                    h264FailedPermanently = true;
                                }
                            }

                            bool useResumeH264 = h264Ready && (RequestedCodec == "h264");
                            lastAnnouncedStream = useResumeH264 ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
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

                        // 1b. Handle PC Master Extend / Pause Standby toggle (zero GPU/CPU & virtual monitor detached while paused)
                        if (_standby)
                        {
                            h264Enc.Dispose();
                            cap.Release();
                            h264Ready = false;
                            autoUsingH264 = false;
                            sentFmp4Init = false;
                            lastAnnouncedAvc = "";
                            h264NullStreak = 0;
                            h264FrameBuffered = false;
                            highMotionStreak = 0;
                            lowMotionStreak = 0;
                            LiveFps = 0;
                            BitrateMbps = 0;

                            FailPendingRotation("Display is paused");
                            FailPendingDisplayFit("Display is paused");
                            FailPendingTopology("Display is paused");

                            if (!_mirrorMode && Monitor != null && !string.IsNullOrEmpty(Monitor.GdiDeviceName))
                                _savedExtendSide = _topo.GetDisplaySide(Monitor.GdiDeviceName, _labelsRef, _slotsRef, _savedExtendSide);

                            RemoveCurrentMonitor();
                            SendTextSafe("{\"type\":\"standby\",\"enabled\":true}");
                            if (_onStateChanged != null) { try { _onStateChanged(); } catch { } }

                            while (_running && _standby && !_suspendedGrace)
                            {
                                lock (_stateLock)
                                {
                                    if (!_running || !_standby || _suspendedGrace) break;
                                    if (!_eventDisposed) _wakeEvent.Reset();
                                }
                                if (!_eventDisposed)
                                {
                                    try { _wakeEvent.Wait(200); } catch { Thread.Sleep(200); }
                                }
                                else
                                {
                                    Thread.Sleep(200);
                                }
                            }

                            if (!_running || _suspendedGrace) continue;

                            bool wakeMirrored = _mirrorMode || string.Equals(_topo.CurrentTopologyMode, "clone", StringComparison.OrdinalIgnoreCase);
                            _mirrorMode = wakeMirrored;

                            if (wakeMirrored)
                            {
                                _usingRotatedVirtualMode = false;
                                OrientationDegrees = 0;
                                cap.SoftwareFlip180 = false;
                                IsInputFlipped180 = false;
                                bool wakeMirOk = false;
                                for (int tries = 0; tries < 80 && _running && !_suspendedGrace && !_standby; tries++)
                                {
                                    if (cap.Initialize(_topo.GetPrimaryGdiName())) { wakeMirOk = true; break; }
                                    Thread.Sleep(25);
                                }
                                if (!wakeMirOk)
                                {
                                    if (_suspendedGrace || _standby) continue;
                                    LastStreamError = "WakeMirCapInitFail";
                                    break;
                                }
                            }
                            else
                            {
                                int wakeW = Math.Max(640, _baseWidth);
                                int wakeH = Math.Max(480, _baseHeight);
                                VirtualMonitorHandle wakeMon = _vda.AddDisplay(SlotId, wakeW, wakeH, Caps.RefreshRate, Caps.DeviceName, "SSSLOT" + SlotId);
                                if (wakeMon == null || string.IsNullOrEmpty(wakeMon.GdiDeviceName))
                                {
                                    LastStreamError = "WakeVdaFail";
                                    _standby = false;
                                    SendTextSafe("{\"type\":\"standby\",\"enabled\":false}");
                                    break;
                                }

                                lock (_stateLock)
                                {
                                    if (_disposed || !_running) { RemoveMonitorInstance(wakeMon); continue; }
                                    Monitor = wakeMon;
                                }

                                if (_labelsRef != null)
                                {
                                    lock (_labelsRef)
                                    {
                                        _labelsRef[wakeMon.GdiDeviceName] = Caps.DeviceName;
                                        if (_slotsRef != null) _slotsRef[wakeMon.GdiDeviceName] = SlotId;
                                    }
                                }

                                string wakeArrMsg;
                                _topo.ArrangeDisplay(wakeMon.GdiDeviceName, _savedExtendSide, null, null, false, _labelsRef, _slotsRef, out wakeArrMsg);
                                OrientationDegrees = 0;
                                _usingRotatedVirtualMode = false;
                                cap.SoftwareFlip180 = false;
                                IsInputFlipped180 = false;

                                bool wakeCapOk = false;
                                for (int tries = 0; tries < 80 && _running && !_suspendedGrace && !_standby; tries++)
                                {
                                    if (cap.Initialize(wakeMon.GdiDeviceName)) { wakeCapOk = true; break; }
                                    Thread.Sleep(25);
                                }
                                if (!wakeCapOk)
                                {
                                    if (_suspendedGrace || _standby) continue;
                                    LastStreamError = "WakeCapInitFail";
                                    break;
                                }
                            }

                            CaptureEngine = cap.CaptureEngineName;
                            _captureBounds = cap.Bounds;
                            boundW = cap.Width;
                            boundH = cap.Height;
                            _streamWidth = boundW;
                            _streamHeight = boundH;
                            if (!wakeMirrored)
                            {
                                Caps.Width = boundW;
                                Caps.Height = boundH;
                            }

                            ResetAckWindow();
                            targetH264Mbps = (double)TargetH264BitrateMbps(Caps);
                            lastAbrDrops = FramesDropped;
                            lastAbrTick = Stopwatch.GetTimestamp();
                            cleanAbrStreak = 0;

                            bool wantH264Wake = (RequestedCodec != "delta") && clientCanH264;
                            if (wantH264Wake)
                            {
                                try
                                {
                                    h264Ready = InitH264Best(h264Enc, cap, boundW, boundH, Caps.RefreshRate, (int)Math.Round(targetH264Mbps));
                                    if (!h264Ready) h264FailedPermanently = true;
                                }
                                catch { h264Ready = false; h264FailedPermanently = true; }
                            }

                            bool useWakeH264 = h264Ready && (RequestedCodec == "h264");
                            lastAnnouncedStream = useWakeH264 ? (Caps.SupportsWebCodecs ? "h264-raw" : "fmp4-mse") : "delta";
                            lastAnnouncedAvc = "";
                            sentFmp4Init = false;
                            _forceFull = true;
                            lastMotionTick = Stopwatch.GetTimestamp();
                            suppressMotionUntilTick = lastMotionTick + motionSuppressTicks;
                            lastPixelSendTick = 0;
                            statFrames = 0; statBytes = 0; statSw.Restart();

                            SendTextSafe("{\"type\":\"standby\",\"enabled\":false}");
                            EmitReady(boundW, boundH, lastAnnouncedStream);
                            if (_onStateChanged != null) { try { _onStateChanged(); } catch { } }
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
                            h264FrameBuffered = false;
                            if (!rotOk && !_running) break;
                            continue;
                        }

                        DisplayFitRequest fitReq = null;
                        lock (_stateLock)
                        {
                            if (_pendingDisplayFit != null)
                            {
                                fitReq = _pendingDisplayFit;
                                _pendingDisplayFit = null;
                            }
                        }
                        if (fitReq != null)
                        {
                            bool fitOk = ExecuteDisplayFitOnStreamLoop(
                                fitReq, cap, h264Enc, clientCanH264,
                                ref boundW, ref boundH, ref h264Ready, ref h264FailedPermanently,
                                ref autoUsingH264, ref highMotionStreak, ref lowMotionStreak,
                                ref sentFmp4Init, ref h264NullStreak, ref lastAnnouncedStream, ref lastAnnouncedAvc);
                            lastMotionTick = Stopwatch.GetTimestamp();
                            suppressMotionUntilTick = lastMotionTick + motionSuppressTicks;
                            lastPixelSendTick = 0;
                            h264FrameBuffered = false;
                            if (!fitOk && !_running) break;
                            continue;
                        }

                        TopologyRequest topoReq = null;
                        lock (_stateLock)
                        {
                            if (_pendingTopology != null)
                            {
                                topoReq = _pendingTopology;
                                _pendingTopology = null;
                            }
                        }
                        if (topoReq != null)
                        {
                            bool topoOk = ExecuteTopologyOnStreamLoop(
                                topoReq, cap, h264Enc, frame, clientCanH264,
                                ref boundW, ref boundH, ref h264Ready, ref h264FailedPermanently,
                                ref autoUsingH264, ref highMotionStreak, ref lowMotionStreak,
                                ref sentFmp4Init, ref h264NullStreak, ref lastAnnouncedStream, ref lastAnnouncedAvc);
                            lastMotionTick = Stopwatch.GetTimestamp();
                            suppressMotionUntilTick = lastMotionTick + motionSuppressTicks;
                            lastPixelSendTick = 0;
                            h264FrameBuffered = false;
                            if (!topoOk && !_running) break;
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
                                    targetH264Mbps = (double)TargetH264BitrateMbps(Caps);
                                    lastAbrDrops = FramesDropped;
                                    lastAbrTick = Stopwatch.GetTimestamp();
                                    cleanAbrStreak = 0;
                                    h264Ready = InitH264Best(h264Enc, cap, cap.Width, cap.Height, Caps.RefreshRate, (int)Math.Round(targetH264Mbps));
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
                                h264FrameBuffered = false;
                                _forceFull = true;
                            }
                            else if (lastAnnouncedStream == "delta")
                            {
                                // Re-activating warm encoder after static settle: keep fMP4 timeline warm if already initialized
                                if (!sentFmp4Init)
                                    h264Enc.ResetMuxerTimeline();
                                h264Enc.ForceKeyFrame();
                                h264NullStreak = 0;
                                h264FrameBuffered = false;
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
                                h264FrameBuffered = false;
                                _forceFull = true;
                            }
                            else if (lastAnnouncedStream != "delta")
                            {
                                // Settled from H.264 to Delta: keep MFT and MSE timeline warm, send one crisp full-RGB frame
                                h264NullStreak = 0;
                                h264FrameBuffered = false;
                                _forceFull = true;
                            }
                        }

                        // 4. Congestion-aware anti-bufferbloat backpressure + dynamic H.264 bitrate control
                        uint maxInFlight = useH264Active
                            ? (Caps.Transport == "USB-C" ? 2u : ((RttMs > 25.0 || ClientLagMs > 60.0) ? 2u : 3u))
                            : 2u;
                        uint inFlight;
                        double sinceAckMs;
                        long nowTick = Stopwatch.GetTimestamp();
                        if (useH264Active && h264Ready && (nowTick - lastAbrTick) >= abrIntervalTicks)
                        {
                            lastAbrTick = nowTick;
                            long dropDelta = FramesDropped - lastAbrDrops;
                            lastAbrDrops = FramesDropped;
                            bool isUsbTr = (Caps.Transport == "USB-C");
                            double minMbps = isUsbTr ? 6.0 : 2.5;
                            double maxMbps = isUsbTr ? 18.0 : 14.0;
                            bool congested = isUsbTr
                                ? (ClientLagMs > 65.0 || dropDelta > 1)
                                : (RttMs > 28.0 || RttJitterMs > 15.0 || ClientLagMs > 70.0 || dropDelta > 0);
                            if (congested)
                            {
                                cleanAbrStreak = 0;
                                targetH264Mbps = Math.Max(minMbps, targetH264Mbps * 0.72);
                                h264Enc.SetTargetBitrateMbps(targetH264Mbps);
                            }
                            else if (isUsbTr ? (ClientLagMs < 45.0) : (RttMs < 18.0 && RttJitterMs < 8.0 && ClientLagMs < 50.0))
                            {
                                cleanAbrStreak++;
                                if (cleanAbrStreak >= 3)
                                {
                                    cleanAbrStreak = 0;
                                    targetH264Mbps = Math.Min(maxMbps, targetH264Mbps + 1.2);
                                    h264Enc.SetTargetBitrateMbps(targetH264Mbps);
                                }
                            }
                        }
                        lock (_ackLock)
                        {
                            inFlight = _frameSeq >= _lastAckedSeq ? (_frameSeq - _lastAckedSeq) : 0;
                            sinceAckMs = (nowTick - _lastAckTick) * 1000.0 / Stopwatch.Frequency;
                            if (inFlight > maxInFlight && sinceAckMs > 1200.0)
                            {
                                _lastAckedSeq = _frameSeq;
                                _lastAckTick = nowTick;
                                inFlight = 0;
                                _forceFull = true;
                            }
                        }
                        if (inFlight > maxInFlight && !_forceFull)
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
                            bool broken;
                            HandleIdleH264OrSettle(
                                h264Enc, useH264Active, lastMotionTick, staticSettleTicks,
                                ref h264FrameBuffered, ref h264NullStreak, ref autoUsingH264,
                                ref highMotionStreak, ref lowMotionStreak, ref lastAnnouncedStream,
                                ref lastAnnouncedAvc, ref sentFmp4Init, ref lastPixelSendTick,
                                ref statBytes, ref statFrames, statSw, out broken);
                            if (broken) break;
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
                            bool broken;
                            HandleIdleH264OrSettle(
                                h264Enc, useH264Active, lastMotionTick, staticSettleTicks,
                                ref h264FrameBuffered, ref h264NullStreak, ref autoUsingH264,
                                ref highMotionStreak, ref lowMotionStreak, ref lastAnnouncedStream,
                                ref lastAnnouncedAvc, ref sentFmp4Init, ref lastPixelSendTick,
                                ref statBytes, ref statFrames, statSw, out broken);
                            if (broken) break;
                            continue;
                        }

                        // 7. Detect external Windows Display Settings resolution/orientation change and adapt cleanly
                        if (cap.Width != boundW || cap.Height != boundH)
                        {
                            boundW = cap.Width;
                            boundH = cap.Height;
                            _streamWidth = boundW;
                            _streamHeight = boundH;
                            if (!_mirrorMode)
                            {
                                Caps.Width = boundW;
                                Caps.Height = boundH;
                            }
                            full = true;
                            h264Enc.Dispose();
                            h264Ready = false;
                            autoUsingH264 = false;
                            h264FailedPermanently = false;
                            sentFmp4Init = false;
                            lastAnnouncedAvc = "";
                            h264NullStreak = 0;
                            h264FrameBuffered = false;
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

                        // 8. Smart Auto motion hysteresis: promote to low-latency HW H.264 quickly (>=4% motion for 2 frames),
                        //    and only refine back to crisp RGB Dirty-Tile on calm text/UI editing (>=90 low frames or 1.5s stillness)
                        double dirtyRatio = ComputeDirtyRatio(frame);
                        if (RequestedCodec == "auto" && clientCanH264 && !h264FailedPermanently)
                        {
                            long motionNow = Stopwatch.GetTimestamp();
                            bool canTrackMotion = !full && !frame.FullFrame && (motionNow >= suppressMotionUntilTick);
                            if (dirtyRatio >= 0.02 && canTrackMotion)
                            {
                                lastMotionTick = motionNow;
                            }
                            if (dirtyRatio >= 0.04 && canTrackMotion)
                            {
                                highMotionStreak++;
                                lowMotionStreak = 0;
                                if (highMotionStreak >= 2 && !autoUsingH264)
                                {
                                    autoUsingH264 = true;
                                    lastMotionTick = motionNow;
                                }
                            }
                            else if (dirtyRatio < 0.02)
                            {
                                lowMotionStreak++;
                                highMotionStreak = 0;
                                if (autoUsingH264 && (lowMotionStreak >= 90 || (motionNow - lastMotionTick) >= staticSettleTicks))
                                {
                                    autoUsingH264 = false;
                                    highMotionStreak = 0;
                                    lowMotionStreak = 0;
                                    _forceFull = true;
                                }
                            }
                        }

                        // 9. Real-time RTT + Jitter + Dirty-Area Adaptive Quality (crisp text on small tiles, lean bytes on congestion)
                        int targetQ = Caps.Transport == "USB-C" ? 88 : ((dirtyRatio < 0.25 && RttMs < 20.0) ? 88 : 78);
                        if (RttMs > 45 || RttJitterMs > 20) targetQ -= 20;
                        else if (RttMs > 28) targetQ -= 12;
                        else if (RttMs > 15) targetQ -= 5;
                        if (targetQ < 55) targetQ = 55;
                        quality = (quality * 3 + targetQ) / 4;
                        AbrQuality = quality;

                        long encStart = Stopwatch.GetTimestamp();
                        uint fid = gpuAttempted ? gpuPreFid : ++_frameSeq;
                        long tsMs = gpuAttempted ? gpuPreTsMs : (DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
                        byte[] payload = null;
                        bool sentH264Already = false;

                        if (useH264Active)
                        {
                            try
                            {
                                bool isKey = gpuPreKey;
                                byte[] newInit = null;
                                bool useFmp4 = !Caps.SupportsWebCodecs;
                                byte pktType = useFmp4 ? (byte)0x03 : (byte)0x01;
                                byte[] pkt = gpuPreEncoded;
                                double h264EncMs;
                                if (pkt != null && pkt.Length > 0)
                                {
                                    h264EncMs = gpuPreEncMs;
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
                                    h264EncMs = (Stopwatch.GetTimestamp() - encStart) * 1000.0 / Stopwatch.Frequency;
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
                                    bool okEmit = EmitH264Packet(
                                        h264Enc, pkt, fid, tsMs, useFmp4, isKey, capMs, h264EncMs,
                                        ref lastAnnouncedStream, ref lastAnnouncedAvc, ref sentFmp4Init,
                                        ref h264NullStreak, ref h264FrameBuffered, ref statBytes, ref statFrames);
                                    if (okEmit)
                                    {
                                        sentH264Already = true;
                                    }
                                    else
                                    {
                                        h264Enc.ForceKeyFrame();
                                        _forceFull = true;
                                        _frameSeq--;
                                        continue;
                                    }
                                }
                                else
                                {
                                    h264NullStreak++;
                                    h264FrameBuffered = true;
                                    if (lastPixelSendTick == 0) lastPixelSendTick = Stopwatch.GetTimestamp();
                                    if (h264NullStreak < 8)
                                    {
                                        _frameSeq--;
                                        continue;
                                    }
                                    h264FrameBuffered = false;
                                    // If GPU zero-copy MFT stalled, fall back cleanly to CPU sync MFT before giving up on H.264
                                    bool wasGpu = h264Enc.IsGpuZeroCopy;
                                    h264Enc.Dispose();
                                    h264Ready = false;
                                    sentFmp4Init = false;
                                    lastAnnouncedAvc = "";
                                    h264NullStreak = 0;
                                    if (wasGpu)
                                    {
                                        h264Ready = h264Enc.Initialize(cap.Width, cap.Height, Caps.RefreshRate, TargetH264BitrateMbps(Caps));
                                        if (!h264Ready) { autoUsingH264 = false; h264FailedPermanently = true; }
                                        else { _forceFull = true; continue; }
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
                                if (_suspendedGrace) continue;
                                if (ex is System.IO.IOException || ex is System.Net.Sockets.SocketException) break;
                                LastStreamError = "H264Enc:" + ex.Message;
                                h264Enc.Dispose();
                                h264Ready = false;
                                autoUsingH264 = false;
                                h264FailedPermanently = true;
                                sentFmp4Init = false;
                                lastAnnouncedAvc = "";
                            }
                        }

                        if (!sentH264Already)
                        {
                            payload = deltaEnc.Encode(frame, fid, tsMs, quality);
                            ActiveCodec = "Delta-Tile";
                            if (payload != null && lastAnnouncedStream != "delta")
                            {
                                lastAnnouncedStream = "delta";
                                SendTextSafe("{\"type\":\"codec_config\",\"stream\":\"delta\"}");
                            }

                            double encMs = (Stopwatch.GetTimestamp() - encStart) * 1000.0 / Stopwatch.Frequency;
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
                            }
                        }

                        if (sentH264Already || payload != null)
                        {
                            // 10. DXGI-aware Stopwatch frame pacer (REG-05): prevents >64fps bursts while letting DWM 60Hz flow smoothly
                            long afterSendTick = Stopwatch.GetTimestamp();
                            long activeMinTicks = (cap.CaptureEngineName == "DXGI-1.2") ? dxgiMinTicks : minFrameTicks;
                            if (lastPixelSendTick != 0 && _running && !_suspendedGrace && _pendingRotation == null && _pendingDisplayFit == null && _pendingTopology == null)
                            {
                                long elapsedTicks = afterSendTick - lastPixelSendTick;
                                if (elapsedTicks < activeMinTicks)
                                {
                                    double remMs = (activeMinTicks - elapsedTicks) * 1000.0 / Stopwatch.Frequency;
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
            FailPendingDisplayFit("Display disconnected");
            FailPendingTopology("Display disconnected");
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
            FailPendingDisplayFit("Display disconnected");
            FailPendingTopology("Display disconnected");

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
