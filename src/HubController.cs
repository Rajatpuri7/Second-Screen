// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SecondScreen
{
    /// <summary>
    /// Central Control Plane managing up to 3 simultaneous independent displays,
    /// loopback-isolated host APIs with 128-bit X-Host-Token + Origin CSWSH guards,
    /// ADB-safe smart root routing, per-IP PIN brute-force rate limiting,
    /// Smart TV 1-click PC approval with 4-digit match code, per-slot grace-window resume tokens,
    /// live WebSocket telemetry, two-sided eRender audio routing, bidirectional clipboard, and zero-footprint teardown.
    /// </summary>
    internal sealed class HubController : IDisposable
    {
        public const int MaxSlots = 3;

        private const int PinMaxFailures = 5;
        private const int PinGlobalMaxFailures = 12;
        private const int PinWindowSeconds = 60;
        private const int MaxTrackedRateLimitIps = 256;

        private const int PairMaxRequestsPerIpPerMin = 3;
        private const int PairMaxPendingGlobal = 3;
        private const int PairExpirySeconds = 60;

        private const int ReconnectGraceSeconds = 20;
        private const int MaxClipboardTextChars = 65536;
        private static readonly TimeSpan JsonRegexTimeout = TimeSpan.FromMilliseconds(100);

        private sealed class PinRateEntry
        {
            public readonly List<long> FailTicks = new List<long>();
            public long LockoutUntilTick = 0;
        }

        private sealed class PendingPairRequest : IDisposable
        {
            public string Id;
            public string Code;
            public string DeviceName;
            public string FormFactor;
            public string RemoteIp;
            public long ExpiresAtTick;
            public volatile int Decision; // 0 = Pending, 1 = Approved, 2 = Declined, 3 = Expired
            public readonly ManualResetEventSlim Signal = new ManualResetEventSlim(false);

            public void Dispose()
            {
                try { Signal.Dispose(); } catch { }
            }
        }

        private readonly SudoVdaDriver _vda;
        private readonly DisplayTopology _topo;
        private readonly InputInjector _input;
        private readonly AudioStreamer _audio;
        private readonly NetServer _net;
        private readonly Action _onShutdownRequested;
        private readonly string _baseDir;

        private readonly object _slotLock = new object();
        private readonly object _attachLock = new object();
        private readonly StreamSession[] _slots = new StreamSession[MaxSlots];
        private readonly WsConnection[] _slotWs = new WsConnection[MaxSlots];
        private readonly Dictionary<string, string> _gdiLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _gdiSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private readonly object _ctrlWsLock = new object();
        private readonly List<WsConnection> _ctrlClients = new List<WsConnection>();

        private readonly object _authLock = new object();
        private readonly Dictionary<string, PinRateEntry> _pinFailures = new Dictionary<string, PinRateEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly List<long> _globalPinFailures = new List<long>();

        private readonly object _pairLock = new object();
        private readonly List<PendingPairRequest> _pendingPairs = new List<PendingPairRequest>();
        private readonly Dictionary<string, List<long>> _pairRateTicks = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);

        private volatile bool _running = false;
        private Thread _clipThread;
        private uint _lastClipSeq = 0;
        private string _lastClipText = "";
        private readonly object _clipLock = new object();
        private bool _cachedDriverInstalled = false;
        private long _driverCheckTick = 0;

        public string SessionPin { get; private set; }
        public string SessionToken { get; private set; }
        public string HostToken { get; private set; }
        public volatile bool RequirePin = true;
        public volatile bool ClipboardSyncEnabled = true;

        public HubController(string baseDir, int port, Action onShutdownRequested, string explicitHostToken)
        {
            _baseDir = baseDir;
            _onShutdownRequested = onShutdownRequested;
            _vda = new SudoVdaDriver();
            _topo = new DisplayTopology();
            _input = new InputInjector();
            _audio = new AudioStreamer(BroadcastAudioToSlot);

            SessionPin = GenerateCryptoPin();
            SessionToken = GenerateCryptoTokenUrlSafe(12); // 96-bit cryptographic session token (16 base64url chars)
            HostToken = !string.IsNullOrEmpty(explicitHostToken) ? explicitHostToken : GenerateCryptoHex(16); // 128-bit host token

            _vda.Open();
            _audio.ProbeLoopbackAvailable();
            _net = new NetServer(port, HandleHttp, AuthorizeWebSocket, HandleWebSocket);
        }

        public DisplayTopology Topology { get { return _topo; } }
        public SudoVdaDriver Driver { get { return _vda; } }
        public NetServer Network { get { return _net; } }

        public void Start()
        {
            _running = true;
            _net.Start();
            _topo.StartWindowFollowHook();
            _lastClipSeq = Win32.GetClipboardSequenceNumber();
            _clipThread = new Thread(ClipboardWatcherLoop);
            _clipThread.IsBackground = true;
            _clipThread.Name = "SecondScreen-Clipboard";
            _clipThread.Start();
        }

        private void ClipboardWatcherLoop()
        {
            while (_running)
            {
                try
                {
                    if (ClipboardSyncEnabled)
                    {
                        uint seq = Win32.GetClipboardSequenceNumber();
                        if (seq != _lastClipSeq)
                        {
                            _lastClipSeq = seq;
                            bool hasClients = false;
                            lock (_slotLock)
                            {
                                for (int i = 0; i < MaxSlots; i++)
                                {
                                    if (_slots[i] != null && _slots[i].IsRunning && !_slots[i].IsSuspendedGrace)
                                    {
                                        hasClients = true;
                                        break;
                                    }
                                }
                            }
                            if (hasClients)
                            {
                                string txt = InputInjector.GetClipboardTextSafe();
                                if (!string.IsNullOrEmpty(txt) && txt.Length <= MaxClipboardTextChars)
                                {
                                    bool changed = false;
                                    lock (_clipLock)
                                    {
                                        if (txt != _lastClipText)
                                        {
                                            _lastClipText = txt;
                                            changed = true;
                                        }
                                    }
                                    if (changed)
                                    {
                                        string payload = "{\"type\":\"clip\",\"text\":\"" + Esc(txt) + "\"}";
                                        BroadcastTextToAllClients(payload);
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
                for (int i = 0; i < 7 && _running; i++) Thread.Sleep(50);
            }
        }

        private void BroadcastTextToAllClients(string json)
        {
            List<StreamSession> snap = new List<StreamSession>();
            lock (_slotLock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    if (_slots[i] != null && _slots[i].IsRunning && !_slots[i].IsSuspendedGrace) snap.Add(_slots[i]);
                }
            }
            for (int i = 0; i < snap.Count; i++)
            {
                snap[i].SendTextSafe(json);
            }
        }

        public void TriggerIdentify()
        {
            lock (_slotLock)
            {
                lock (_gdiLabels)
                {
                    _topo.IdentifyScreens(2200, _gdiLabels, _gdiSlots);
                }
            }
        }

        public void BlankLaptopScreen()
        {
            ThreadPool.QueueUserWorkItem(delegate(object _)
            {
                Thread.Sleep(250);
                Win32.PostMessageW(new IntPtr(0xFFFF), 0x0112, new UIntPtr(0xF170), new IntPtr(2));
            });
        }

        private void BroadcastAudioToSlot(int targetSlot, byte[] pkt)
        {
            lock (_slotLock)
            {
                int idx = targetSlot - 1;
                if (idx >= 0 && idx < MaxSlots && _slots[idx] != null && !_slots[idx].IsSuspendedGrace && _slots[idx].AudioSubscribed)
                {
                    _slots[idx].SendAudioPacket(pkt);
                    return;
                }
                for (int i = 0; i < MaxSlots; i++)
                {
                    if (_slots[i] != null && !_slots[i].IsSuspendedGrace && _slots[i].AudioSubscribed)
                    {
                        _slots[i].SendAudioPacket(pkt);
                        break;
                    }
                }
            }
        }

        private static string ExtractQueryParam(string query, string key)
        {
            if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(key)) return "";
            string[] parts = query.Split('&');
            string prefix = key + "=";
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i].StartsWith(prefix, StringComparison.Ordinal))
                {
                    try { return Uri.UnescapeDataString(parts[i].Substring(prefix.Length)); }
                    catch { return ""; }
                }
            }
            return "";
        }

        private bool IsAllowedLoopbackOrigin(HttpRequest req)
        {
            string origin;
            if (!req.Headers.TryGetValue("Origin", out origin))
                return true; // Non-browser local callers (still require X-Host-Token)
            string o = (origin ?? "").Trim().ToLowerInvariant();
            if (o.Length == 0 || o == "null") return false;
            string p = _net != null ? _net.Port.ToString(CultureInfo.InvariantCulture) : "47890";
            return o == ("http://127.0.0.1:" + p) || o == ("http://localhost:" + p) || o == ("http://[::1]:" + p);
        }

        /// <summary>
        /// SEC-06: Pre-upgrade WebSocket authorization & CSWSH Origin defense on BOTH /ws/control and /ws/display.
        /// </summary>
        private bool AuthorizeWebSocket(HttpRequest req)
        {
            if (req == null) return false;
            if (req.Path == "/ws/display")
            {
                string origin;
                if (req.Headers.TryGetValue("Origin", out origin))
                {
                    if (_net == null || !_net.IsAllowedDisplayOrigin(origin)) return false;
                }
                return true;
            }
            if (req.Path == "/ws/control")
            {
                if (!req.IsLoopback) return false;
                if (!IsAllowedLoopbackOrigin(req)) return false;
                string ht = ExtractQueryParam(req.Query, "ht");
                if (string.IsNullOrEmpty(ht))
                {
                    string hdr;
                    if (req.Headers.TryGetValue("X-Host-Token", out hdr)) ht = hdr;
                }
                return !string.IsNullOrEmpty(ht) && ConstantTimeEquals(ht, HostToken);
            }
            return false;
        }

        private bool VerifyHostToken(HttpRequest req)
        {
            string provided;
            if (!req.Headers.TryGetValue("X-Host-Token", out provided) || string.IsNullOrEmpty(provided))
                return false;
            return ConstantTimeEquals(provided, HostToken);
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= (a[i] ^ b[i]);
            return diff == 0;
        }

        private static Tuple<int, string, byte[]> ForbiddenJson(string message)
        {
            return Tuple.Create(403, "application/json; charset=utf-8",
                Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"" + Esc(message) + "\"}"));
        }

        private Tuple<int, string, byte[]> HandleHttp(HttpRequest req, byte[] body)
        {
            string p = req.Path;
            bool isLocal = req.IsLoopback;

            // SEC-03: ADB-safe Smart Root Routing + Control Plane Isolation
            if (req.Method == "GET")
            {
                // Explicit client routes (Loopback + LAN + USB + Smart TV)
                if (p == "/screen" || p == "/screen/" || p == "/client.html" || p == "/tv" || p == "/tv/")
                    return Tuple.Create(200, "text/html; charset=utf-8", EmbeddedAssets.Load("client.html"));

                // Smart Root "/" (REG-04 fixed):
                // - LAN/USB (!isLocal): client.html
                // - Loopback WITH ?token=... (ADB USB-C reverse): client.html
                // - Loopback WITHOUT ?token=... (#ht=... fragment stays client-side): host.html
                if (p == "/")
                {
                    bool hasTokenParam = !string.IsNullOrEmpty(ExtractQueryParam(req.Query, "token"));
                    if (!isLocal || hasTokenParam)
                        return Tuple.Create(200, "text/html; charset=utf-8", EmbeddedAssets.Load("client.html"));
                    return Tuple.Create(200, "text/html; charset=utf-8", EmbeddedAssets.Load("host.html"));
                }

                // Public static client assets (hardcoded allowlist; zero path traversal)
                if (p == "/manifest.json")
                    return Tuple.Create(200, "application/manifest+json", EmbeddedAssets.Load("manifest.json"));
                if (p == "/icon-192.png")
                    return Tuple.Create(200, "image/png", EmbeddedAssets.Load("icon-192.png"));
                if (p == "/icon-512.png")
                    return Tuple.Create(200, "image/png", EmbeddedAssets.Load("icon-512.png"));
                if (p == "/secondscreen.ico" || p == "/favicon.ico")
                    return Tuple.Create(200, "image/x-icon", EmbeddedAssets.Load("secondscreen.ico"));

                // Host UI & Control Plane APIs: strictly loopback only
                if (!isLocal)
                    return ForbiddenJson("Host controls are available on this PC only.");

                if (p == "/index.html")
                    return Tuple.Create(200, "text/html; charset=utf-8", EmbeddedAssets.Load("host.html"));

                // SEC-06: GET /api/* requires Loopback + Origin + 128-bit X-Host-Token (protects SessionToken, PIN & Clipboard)
                if (p.StartsWith("/api/", StringComparison.Ordinal))
                {
                    if (!IsAllowedLoopbackOrigin(req))
                        return ForbiddenJson("Forbidden: invalid Origin");
                    if (!VerifyHostToken(req))
                        return ForbiddenJson("Forbidden: missing or invalid X-Host-Token");

                    if (p == "/api/status")
                        return JsonOk(BuildStatusJson());
                    if (p == "/api/clipboard")
                        return JsonOk("{\"ok\":true,\"text\":\"" + Esc(InputInjector.GetClipboardTextSafe()) + "\"}");
                    return Tuple.Create(404, "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Unknown endpoint\"}"));
                }

                return Tuple.Create(404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
            }

            if (req.Method == "POST")
            {
                if (!isLocal)
                    return ForbiddenJson("Host controls are available on this PC only.");
                if (!IsAllowedLoopbackOrigin(req))
                    return ForbiddenJson("Forbidden: invalid Origin");
                if (!VerifyHostToken(req))
                    return ForbiddenJson("Forbidden: missing or invalid X-Host-Token");

                string j = Encoding.UTF8.GetString(body ?? new byte[0]);
                if (p == "/api/identify")
                {
                    TriggerIdentify();
                    return JsonMsg(true, "Identifying active displays…");
                }
                if (p == "/api/arrange")
                {
                    if (string.Equals(_topo.CurrentTopologyMode, "clone", StringComparison.OrdinalIgnoreCase))
                        return JsonMsg(false, "Switch to Extend mode to arrange displays.");
                    string gdi = JsonStr(j, "gdi");
                    int slotNum = JsonInt(j, "slot", 0);
                    if (string.IsNullOrEmpty(gdi) && slotNum >= 1 && slotNum <= MaxSlots)
                    {
                        lock (_slotLock)
                        {
                            StreamSession ss = _slots[slotNum - 1];
                            if (ss != null && ss.Monitor != null) gdi = ss.Monitor.GdiDeviceName;
                        }
                    }
                    string side = JsonStr(j, "side");
                    int? cx = JsonHas(j, "x") ? (int?)JsonInt(j, "x", 0) : null;
                    int? cy = JsonHas(j, "y") ? (int?)JsonInt(j, "y", 0) : null;
                    bool flash = JsonBool(j, "identify", true);
                    string msg;
                    bool ok;
                    lock (_slotLock)
                    {
                        lock (_gdiLabels)
                        {
                            ok = _topo.ArrangeDisplay(gdi, side, cx, cy, flash, _gdiLabels, _gdiSlots, out msg);
                        }
                        if (ok)
                        {
                            for (int i = 0; i < MaxSlots; i++)
                                if (_slots[i] != null) _slots[i].NotifyBoundsChanged();
                        }
                    }
                    PushStatusToHostUi();
                    return JsonMsg(ok, msg);
                }
                if (p == "/api/topology")
                {
                    string msg;
                    bool ok = SwitchTopologyMode(JsonStr(j, "mode"), out msg);
                    PushStatusToHostUi();
                    return JsonMsg(ok, msg);
                }
                if (p == "/api/rotate")
                {
                    string gdi = JsonStr(j, "gdi");
                    int slotNum = JsonInt(j, "slot", 0);
                    int deg = JsonInt(j, "degrees", -1);
                    StreamSession ss = null;
                    lock (_slotLock)
                    {
                        if (slotNum >= 1 && slotNum <= MaxSlots)
                        {
                            ss = _slots[slotNum - 1];
                            if (ss != null && ss.Monitor != null && string.IsNullOrEmpty(gdi))
                                gdi = ss.Monitor.GdiDeviceName;
                        }
                        else if (!string.IsNullOrEmpty(gdi))
                        {
                            for (int i = 0; i < MaxSlots; i++)
                            {
                                StreamSession cand = _slots[i];
                                if (cand != null && cand.Monitor != null &&
                                    gdi.Equals(cand.Monitor.GdiDeviceName, StringComparison.OrdinalIgnoreCase))
                                {
                                    ss = cand;
                                    break;
                                }
                            }
                        }
                    }
                    if (deg < 0)
                    {
                        deg = ss != null ? ((ss.OrientationDegrees + 90) % 360) : 90;
                    }
                    deg = ((deg % 360) + 360) % 360;
                    if (deg != 0 && deg != 90 && deg != 180 && deg != 270) deg = 0;

                    string msg;
                    bool ok;
                    if (ss != null)
                    {
                        // Single-writer StreamLoop ownership: invoke QueueRotation OUTSIDE _slotLock
                        ok = ss.QueueRotation(deg, _gdiLabels, _gdiSlots, out msg);
                    }
                    else
                    {
                        ok = _topo.SetOrientation(gdi, deg, out msg);
                    }
                    PushStatusToHostUi();
                    return JsonMsg(ok, msg);
                }
                if (p == "/api/pair/respond")
                {
                    string id = JsonStr(j, "id");
                    bool approve = JsonBool(j, "approve", false);
                    string msg;
                    bool ok = RespondToPairRequest(id, approve, out msg);
                    PushStatusToHostUi();
                    return JsonMsg(ok, msg);
                }
                if (p == "/api/preset")
                {
                    string preset = (JsonStr(j, "preset") ?? "").ToLowerInvariant();
                    string msg = ApplyLayoutPreset(preset);
                    PushStatusToHostUi();
                    return JsonMsg(true, msg);
                }
                if (p == "/api/audio")
                {
                    string mode = (JsonStr(j, "mode") ?? "laptop").ToLowerInvariant();
                    int slot = JsonInt(j, "slot", _audio.TargetSlot);
                    lock (_slotLock)
                    {
                        bool slotActive = slot >= 1 && slot <= MaxSlots && _slots[slot - 1] != null && _slots[slot - 1].IsRunning && !_slots[slot - 1].IsSuspendedGrace;
                        if (!slotActive)
                        {
                            for (int i = 0; i < MaxSlots; i++)
                            {
                                if (_slots[i] != null && _slots[i].IsRunning && !_slots[i].IsSuspendedGrace)
                                {
                                    slot = i + 1;
                                    break;
                                }
                            }
                        }
                    }
                    string msg = _audio.SetMode(mode, slot);
                    SyncAudioSubscriptionsFromHost(mode, _audio.TargetSlot);
                    PushStatusToHostUi();
                    return JsonMsg(true, msg);
                }
                if (p == "/api/follow")
                {
                    _topo.FollowCursor = JsonBool(j, "enabled", true);
                    PushStatusToHostUi();
                    return JsonMsg(true, _topo.FollowCursor ? "Open apps on active display" : "Default Windows placement");
                }
                if (p == "/api/security")
                {
                    RequirePin = JsonBool(j, "require_pin", true);
                    if (JsonBool(j, "rotate_pin", false))
                    {
                        lock (_authLock)
                        {
                            SessionPin = RotatePinDifferentFrom(SessionPin);
                        }
                    }
                    PushStatusToHostUi();
                    return JsonMsg(true, RequirePin ? ("Room Code active: " + SessionPin) : "Room Code disabled");
                }
                if (p == "/api/clipboard")
                {
                    if (JsonHas(j, "enabled"))
                    {
                        ClipboardSyncEnabled = JsonBool(j, "enabled", true);
                        PushStatusToHostUi();
                        return JsonMsg(true, ClipboardSyncEnabled ? "Clipboard Sync on" : "Clipboard Sync off");
                    }
                    string txt = JsonStr(j, "text");
                    if (txt != null && txt.Length > MaxClipboardTextChars)
                        txt = txt.Substring(0, MaxClipboardTextChars);
                    lock (_clipLock) { _lastClipText = txt ?? ""; }
                    bool ok = InputInjector.SetClipboardTextSafe(txt);
                    _lastClipSeq = Win32.GetClipboardSequenceNumber();
                    if (ok && ClipboardSyncEnabled && !string.IsNullOrEmpty(txt))
                    {
                        BroadcastTextToAllClients("{\"type\":\"clip\",\"text\":\"" + Esc(txt) + "\"}");
                    }
                    return JsonMsg(ok, ok ? "Clipboard updated" : "Clipboard busy");
                }
                if (p == "/api/slot/codec")
                {
                    int slot = JsonInt(j, "slot", 1);
                    string codec = JsonStr(j, "codec");
                    bool updated = false;
                    lock (_slotLock)
                    {
                        if (slot >= 1 && slot <= MaxSlots && _slots[slot - 1] != null)
                        {
                            _slots[slot - 1].SetCodecPreference(codec);
                            updated = true;
                        }
                    }
                    if (updated)
                    {
                        PushStatusToHostUi();
                        return JsonMsg(true, "Display " + slot + " mode updated");
                    }
                    return JsonMsg(false, "Display not connected");
                }
                if (p == "/api/slot/touch")
                {
                    int slot = JsonInt(j, "slot", 1);
                    bool en = JsonBool(j, "enabled", true);
                    bool updated = false;
                    lock (_slotLock)
                    {
                        if (slot >= 1 && slot <= MaxSlots && _slots[slot - 1] != null)
                        {
                            _slots[slot - 1].TouchEnabled = en;
                            updated = true;
                        }
                    }
                    if (updated)
                    {
                        PushStatusToHostUi();
                        return JsonMsg(true, en ? "Touch input on" : "Touch input off");
                    }
                    return JsonMsg(false, "Display not connected");
                }
                if (p == "/api/slot/disconnect")
                {
                    int slot = JsonInt(j, "slot", 1);
                    DisconnectSlot(slot);
                    PushStatusToHostUi();
                    return JsonMsg(true, "Disconnected display " + slot);
                }
                if (p == "/api/slot/standby")
                {
                    int slot = JsonInt(j, "slot", 1);
                    bool standby = JsonBool(j, "standby", true);
                    StreamSession ss = null;
                    lock (_slotLock)
                    {
                        if (slot >= 1 && slot <= MaxSlots) ss = _slots[slot - 1];
                    }
                    string msg = "Display not connected";
                    bool ok = ss != null && ss.SetStandby(standby, out msg);
                    PushStatusToHostUi();
                    return JsonMsg(ok, msg);
                }
                if (p == "/api/blank")
                {
                    BlankLaptopScreen();
                    return JsonMsg(true, "Blanking PC display…");
                }
                if (p == "/api/driver/install")
                {
                    string msg;
                    bool ok = SudoVdaDriver.InstallDriverElevated(_baseDir, out msg);
                    _driverCheckTick = 0;
                    if (ok) _vda.Open();
                    _net.RefreshFirewallStatus();
                    PushStatusToHostUi();
                    return JsonMsg(ok, msg);
                }
                if (p == "/api/firewall/fix")
                {
                    string msg;
                    bool ok = _net.FixFirewallElevated(_baseDir, out msg);
                    PushStatusToHostUi();
                    return JsonMsg(ok, msg);
                }
                if (p == "/api/shutdown")
                {
                    ThreadPool.QueueUserWorkItem(delegate(object _)
                    {
                        Thread.Sleep(80);
                        if (_onShutdownRequested != null) _onShutdownRequested();
                    });
                    return JsonMsg(true, "Closing Second Screen…");
                }

                return Tuple.Create(404, "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Unknown endpoint\"}"));
            }

            // Fail closed on OPTIONS / PUT / DELETE / PATCH / HEAD / TRACE (zero CORS preflight allowed)
            return Tuple.Create(405, "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Method not allowed\"}"));
        }

        private void SyncAudioSubscriptionsFromHost(string mode, int targetSlot)
        {
            bool enableTarget = (mode == "screen" || mode == "both");
            List<KeyValuePair<StreamSession, bool>> updates = new List<KeyValuePair<StreamSession, bool>>();
            lock (_slotLock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    StreamSession s = _slots[i];
                    if (s == null || !s.IsRunning || s.IsSuspendedGrace) continue;
                    bool sub = enableTarget && (s.SlotId == targetSlot);
                    s.AudioSubscribed = sub;
                    updates.Add(new KeyValuePair<StreamSession, bool>(s, sub));
                }
            }
            for (int i = 0; i < updates.Count; i++)
            {
                updates[i].Key.SendTextSafe(string.Format(
                    "{{\"type\":\"audio_state\",\"enabled\":{0},\"mode\":\"{1}\"}}",
                    updates[i].Value ? "true" : "false", Esc(mode)));
            }
        }

        // =========================================================================
        // SEC-07: Per-IP PIN Brute-Force Rate Limiting (5 failures / 60s -> RATE_LIMIT + single PIN auto-rotate)
        // =========================================================================
        private bool IsIpRateLimited(string ip, out int retryAfterSec)
        {
            retryAfterSec = 0;
            if (string.IsNullOrEmpty(ip)) return false;
            long now = Stopwatch.GetTimestamp();
            long windowTicks = PinWindowSeconds * Stopwatch.Frequency;
            lock (_authLock)
            {
                PinRateEntry entry;
                if (!_pinFailures.TryGetValue(ip, out entry)) return false;
                PruneTicks(entry.FailTicks, now - windowTicks);
                if (now < entry.LockoutUntilTick)
                {
                    long rem = (entry.LockoutUntilTick - now + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
                    retryAfterSec = Math.Max(1, (int)rem);
                    return true;
                }
                if (entry.FailTicks.Count >= PinMaxFailures)
                {
                    long oldest = entry.FailTicks[0];
                    long rem = (oldest + windowTicks - now + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
                    retryAfterSec = Math.Max(1, (int)rem);
                    return true;
                }
                return false;
            }
        }

        private bool RecordAuthFailure(string ip, out int retryAfterSec)
        {
            retryAfterSec = 0;
            long now = Stopwatch.GetTimestamp();
            long windowTicks = PinWindowSeconds * Stopwatch.Frequency;
            lock (_authLock)
            {
                if (_pinFailures.Count >= MaxTrackedRateLimitIps && !_pinFailures.ContainsKey(ip))
                    PruneRateLimitMapLocked(now, windowTicks);

                PinRateEntry entry;
                if (!_pinFailures.TryGetValue(ip, out entry))
                {
                    entry = new PinRateEntry();
                    _pinFailures[ip] = entry;
                }
                PruneTicks(entry.FailTicks, now - windowTicks);
                entry.FailTicks.Add(now);

                PruneTicks(_globalPinFailures, now - windowTicks);
                _globalPinFailures.Add(now);

                bool rotatedGlobal = false;
                if (_globalPinFailures.Count >= PinGlobalMaxFailures)
                {
                    SessionPin = RotatePinDifferentFrom(SessionPin);
                    _globalPinFailures.Clear();
                    rotatedGlobal = true;
                }

                if (entry.FailTicks.Count >= PinMaxFailures)
                {
                    // Rotate SessionPin ONCE when entering lockout (prevents rotation-spam DoS)
                    if (!rotatedGlobal && now >= entry.LockoutUntilTick)
                    {
                        SessionPin = RotatePinDifferentFrom(SessionPin);
                    }
                    entry.LockoutUntilTick = now + windowTicks;
                    retryAfterSec = PinWindowSeconds;
                    return true;
                }
                if (rotatedGlobal)
                {
                    retryAfterSec = 0;
                    PushStatusToHostUi();
                }
            }
            return false;
        }

        private void ClearAuthFailures(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return;
            lock (_authLock) { _pinFailures.Remove(ip); }
        }

        private void PruneRateLimitMapLocked(long now, long windowTicks)
        {
            List<string> toRemove = new List<string>();
            foreach (KeyValuePair<string, PinRateEntry> kv in _pinFailures)
            {
                PruneTicks(kv.Value.FailTicks, now - windowTicks);
                if (kv.Value.FailTicks.Count == 0 && now >= kv.Value.LockoutUntilTick)
                    toRemove.Add(kv.Key);
            }
            for (int i = 0; i < toRemove.Count; i++) _pinFailures.Remove(toRemove[i]);
            if (_pinFailures.Count >= MaxTrackedRateLimitIps)
            {
                foreach (string k in new List<string>(_pinFailures.Keys))
                {
                    _pinFailures.Remove(k);
                    if (_pinFailures.Count < MaxTrackedRateLimitIps / 2) break;
                }
            }
        }

        private static void PruneTicks(List<long> ticks, long cutoff)
        {
            int keep = 0;
            while (keep < ticks.Count && ticks[keep] < cutoff) keep++;
            if (keep > 0) ticks.RemoveRange(0, keep);
        }

        private static string RotatePinDifferentFrom(string previous)
        {
            string next = GenerateCryptoPin();
            for (int i = 0; i < 8 && next == previous; i++) next = GenerateCryptoPin();
            return next;
        }

        // =========================================================================
        // SEC-08: Smart TV 1-Click Pairing Protocol (4-digit match code, 60s expiry, rate-limited)
        // =========================================================================
        private void PruneExpiredPairsLocked(long now)
        {
            for (int i = _pendingPairs.Count - 1; i >= 0; i--)
            {
                PendingPairRequest req = _pendingPairs[i];
                if (now >= req.ExpiresAtTick || req.Decision != 0)
                {
                    if (req.Decision == 0) req.Decision = 3; // Expired
                    try { req.Signal.Set(); } catch { }
                    _pendingPairs.RemoveAt(i);
                }
            }
        }

        private bool RespondToPairRequest(string id, bool approve, out string message)
        {
            if (string.IsNullOrEmpty(id))
            {
                message = "Connection request has expired.";
                return false;
            }
            long now = Stopwatch.GetTimestamp();
            PendingPairRequest match = null;
            lock (_pairLock)
            {
                PruneExpiredPairsLocked(now);
                for (int i = 0; i < _pendingPairs.Count; i++)
                {
                    if (ConstantTimeEquals(_pendingPairs[i].Id, id))
                    {
                        match = _pendingPairs[i];
                        _pendingPairs.RemoveAt(i);
                        break;
                    }
                }
                if (match != null)
                {
                    match.Decision = approve ? 1 : 2;
                    try { match.Signal.Set(); } catch { }
                }
            }
            if (match == null)
            {
                message = "Connection request has expired.";
                return false;
            }
            message = approve ? ("Approved " + match.DeviceName) : ("Declined " + match.DeviceName);
            return true;
        }

        private bool TryStartPairRequest(ClientCapabilities caps, WsConnection ws, out PendingPairRequest pending, out string errCode, out string errMsg, out int retryAfter)
        {
            pending = null;
            errCode = "";
            errMsg = "";
            retryAfter = 0;

            // Pre-flight check: do not bother host user if all 3 slots are actively occupied
            bool hasCapacity = false;
            lock (_slotLock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    if (_slots[i] == null || _slots[i].IsSuspendedGrace) { hasCapacity = true; break; }
                }
            }
            if (!hasCapacity)
            {
                errCode = "FULL";
                errMsg = "All 3 display slots are in use. Disconnect one on your PC first.";
                return false;
            }

            long now = Stopwatch.GetTimestamp();
            long windowTicks = 60L * Stopwatch.Frequency;

            lock (_pairLock)
            {
                PruneExpiredPairsLocked(now);

                // Per-IP rate limit: max 3 pairing requests per 60 seconds
                List<long> ipTicks;
                if (!_pairRateTicks.TryGetValue(ws.RemoteIp, out ipTicks))
                {
                    if (_pairRateTicks.Count >= MaxTrackedRateLimitIps)
                    {
                        List<string> staleKeys = new List<string>();
                        string oldestKey = null;
                        long oldestTs = long.MaxValue;
                        foreach (KeyValuePair<string, List<long>> kv in _pairRateTicks)
                        {
                            PruneTicks(kv.Value, now - windowTicks);
                            if (kv.Value.Count == 0) staleKeys.Add(kv.Key);
                            else if (kv.Value[0] < oldestTs) { oldestTs = kv.Value[0]; oldestKey = kv.Key; }
                        }
                        for (int i = 0; i < staleKeys.Count; i++) _pairRateTicks.Remove(staleKeys[i]);
                        if (_pairRateTicks.Count >= MaxTrackedRateLimitIps && oldestKey != null)
                            _pairRateTicks.Remove(oldestKey);
                    }
                    ipTicks = new List<long>();
                    _pairRateTicks[ws.RemoteIp] = ipTicks;
                }
                PruneTicks(ipTicks, now - windowTicks);
                if (ipTicks.Count >= PairMaxRequestsPerIpPerMin)
                {
                    long oldest = ipTicks[0];
                    long rem = (oldest + windowTicks - now + Stopwatch.Frequency - 1) / Stopwatch.Frequency;
                    retryAfter = Math.Max(1, (int)rem);
                    errCode = "PAIR_RATE_LIMIT";
                    errMsg = "Too many pairing requests. Wait a moment and try again.";
                    return false;
                }

                // Per-IP active pending limit (1) + Global pending cap (3)
                for (int i = 0; i < _pendingPairs.Count; i++)
                {
                    if (_pendingPairs[i].RemoteIp == ws.RemoteIp)
                    {
                        errCode = "PAIR_BUSY";
                        errMsg = "Too many pairing requests are waiting on your PC. Try again.";
                        return false;
                    }
                }
                if (_pendingPairs.Count >= PairMaxPendingGlobal)
                {
                    errCode = "PAIR_BUSY";
                    errMsg = "Too many pairing requests are waiting on your PC. Try again.";
                    return false;
                }

                ipTicks.Add(now);
                pending = new PendingPairRequest();
                pending.Id = GenerateCryptoHex(8);
                pending.Code = GenerateCryptoPin();
                pending.DeviceName = caps.DeviceName;
                pending.FormFactor = caps.FormFactor;
                pending.RemoteIp = ws.RemoteIp;
                pending.ExpiresAtTick = now + PairExpirySeconds * Stopwatch.Frequency;
                _pendingPairs.Add(pending);
            }
            return true;
        }

        private int FinalizePendingPair(PendingPairRequest pending, bool timedOut)
        {
            if (pending == null) return 0;
            int finalDecision;
            bool removed;
            lock (_pairLock)
            {
                removed = _pendingPairs.Remove(pending);
                if (pending.Decision == 0 && timedOut)
                    pending.Decision = 3; // Expired
                finalDecision = pending.Decision;
            }
            if (removed) PushStatusToHostUi();
            return finalDecision;
        }

        private static string SanitizeDeviceName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "External Display";
            StringBuilder sb = new StringBuilder(Math.Min(40, raw.Length));
            for (int i = 0; i < raw.Length && sb.Length < 40; i++)
            {
                char c = raw[i];
                if (c < 0x20 || c == 0x7F || c == '<' || c == '>' || c == '"' || c == '\'' || c == '\\')
                    continue;
                sb.Append(c);
            }
            string s = sb.ToString().Trim();
            return s.Length > 0 ? s : "External Display";
        }

        private static string SanitizeFormFactor(string raw)
        {
            string f = (raw ?? "").Trim().ToLowerInvariant();
            if (f == "tv" || f == "tablet" || f == "phone" || f == "desktop") return f;
            return "tablet";
        }

        private static string SanitizePreferredCodec(string raw)
        {
            string c = (raw ?? "").Trim().ToLowerInvariant();
            if (c == "auto" || c == "h264" || c == "delta") return c;
            return "auto";
        }

        private ClientCapabilities ParseClientCapabilities(string json, WsConnection ws)
        {
            ClientCapabilities caps = new ClientCapabilities();
            caps.DeviceName = SanitizeDeviceName(JsonStr(json, "name"));
            caps.FormFactor = SanitizeFormFactor(JsonStr(json, "form"));
            caps.Width = Math.Max(640, Math.Min(3840, JsonInt(json, "width", 1920)));
            caps.Height = Math.Max(480, Math.Min(2160, JsonInt(json, "height", 1080)));
            caps.RefreshRate = Math.Max(30, Math.Min(120, JsonInt(json, "fps", 60)));
            caps.SupportsWebCodecs = JsonBool(json, "webcodecs", false);
            caps.SupportsMse = JsonBool(json, "mse", false);
            caps.PreferredCodec = SanitizePreferredCodec(JsonStr(json, "codec"));
            caps.RemoteIp = ws.RemoteIp;
            bool isUsb = ws.IsLoopback || (_net != null && _net.IsUsbPeer(ws.RemoteAddress));
            caps.Transport = isUsb ? "USB-C" : "Wi-Fi";
            return caps;
        }

        private void HandleWebSocket(string path, string query, WsConnection ws)
        {
            if (path == "/ws/control")
            {
                if (!ws.IsLoopback)
                {
                    ws.Dispose();
                    return;
                }
                ws.SetReadTimeout(Timeout.Infinite);
                lock (_ctrlWsLock) { _ctrlClients.Add(ws); }
                try
                {
                    ws.SendText(BuildStatusJson());
                    byte op; byte[] data;
                    while (ws.ReadMessage(out op, out data)) { }
                }
                finally
                {
                    lock (_ctrlWsLock) { _ctrlClients.Remove(ws); }
                    ws.Dispose();
                }
                return;
            }

            if (path == "/ws/display")
            {
                HandleDisplayClient(query, ws);
                return;
            }

            ws.Dispose();
        }

        private void HandleDisplayClient(string query, WsConnection ws)
        {
            StreamSession session = null;
            bool explicitDisconnect = false;
            try
            {
                // SEC-09: First message MUST arrive within 10s read timeout (already set by NetServer)
                byte op; byte[] payload;
                if (!ws.ReadMessage(out op, out payload) || op != 1 || payload == null)
                {
                    ws.Dispose();
                    return;
                }

                string firstMsg = Encoding.UTF8.GetString(payload);
                string firstType = (JsonStr(firstMsg, "type") ?? "").Trim().ToLowerInvariant();
                ClientCapabilities caps = ParseClientCapabilities(firstMsg, ws);

                bool authedByMaster = false;
                StreamSession resumeCandidate = null;

                if (firstType == "pair_request")
                {
                    // SEC-08: Smart TV 1-click PC Approve flow
                    PendingPairRequest pending;
                    string errCode;
                    string errMsg;
                    int retryAfter;
                    if (!TryStartPairRequest(caps, ws, out pending, out errCode, out errMsg, out retryAfter))
                    {
                        if (retryAfter > 0)
                            ws.SendText(string.Format(CultureInfo.InvariantCulture,
                                "{{\"type\":\"error\",\"code\":\"{0}\",\"retry_after\":{1},\"message\":\"{2}\"}}",
                                Esc(errCode), retryAfter, Esc(errMsg)));
                        else
                            ws.SendText(string.Format(
                                "{{\"type\":\"error\",\"code\":\"{0}\",\"message\":\"{1}\"}}",
                                Esc(errCode), Esc(errMsg)));
                        ws.Dispose();
                        return;
                    }

                    int decision = 0;
                    bool timedOut = false;
                    try
                    {
                        ws.SendText(string.Format(CultureInfo.InvariantCulture,
                            "{{\"type\":\"pair_pending\",\"id\":\"{0}\",\"code\":\"{1}\",\"expires_in\":{2}}}",
                            Esc(pending.Id), Esc(pending.Code), PairExpirySeconds));
                        PushStatusToHostUi();

                        while (_running && pending.Decision == 0)
                        {
                            long now = Stopwatch.GetTimestamp();
                            if (now >= pending.ExpiresAtTick)
                            {
                                timedOut = true;
                                break;
                            }
                            if (ws.IsPeerDisconnected()) break;
                            pending.Signal.Wait(250);
                        }
                    }
                    finally
                    {
                        decision = FinalizePendingPair(pending, timedOut);
                        pending.Dispose();
                    }

                    if (decision == 1)
                    {
                        ws.SendText(string.Format("{{\"type\":\"pair_approved\",\"id\":\"{0}\"}}", Esc(pending.Id)));
                    }
                    else if (decision == 2)
                    {
                        ws.SendText("{\"type\":\"error\",\"code\":\"DECLINED\",\"message\":\"Connection declined on PC.\"}");
                        ws.Dispose();
                        return;
                    }
                    else if (decision == 3)
                    {
                        ws.SendText("{\"type\":\"error\",\"code\":\"PAIR_TIMEOUT\",\"message\":\"Approval timed out. Try again.\"}");
                        ws.Dispose();
                        return;
                    }
                    else
                    {
                        ws.Dispose();
                        return;
                    }
                }
                else if (firstType == "hello" || string.IsNullOrEmpty(firstType))
                {
                    string token = JsonStr(firstMsg, "token");
                    string pin = JsonStr(firstMsg, "pin");
                    string resumeTok = JsonStr(firstMsg, "resume_token");

                    if (RequirePin)
                    {
                        int retryAfter;
                        if (IsIpRateLimited(ws.RemoteIp, out retryAfter))
                        {
                            ws.SendText(string.Format(CultureInfo.InvariantCulture,
                                "{{\"type\":\"error\",\"code\":\"RATE_LIMIT\",\"retry_after\":{0},\"message\":\"Too many incorrect codes. A new code is now shown on your PC.\"}}",
                                retryAfter));
                            ws.Dispose();
                            return;
                        }

                        string curPin;
                        lock (_authLock) { curPin = SessionPin; }

                        authedByMaster = (!string.IsNullOrEmpty(token) && ConstantTimeEquals(token, SessionToken)) ||
                                         (!string.IsNullOrEmpty(pin) && ConstantTimeEquals(pin, curPin));

                        // CTO Addendum #1: Scoped per-slot resume_token valid ONLY during 20s grace from same canonical IP
                        if (!string.IsNullOrEmpty(resumeTok))
                        {
                            lock (_slotLock)
                            {
                                for (int i = 0; i < MaxSlots; i++)
                                {
                                    StreamSession s = _slots[i];
                                    if (s != null && s.IsSuspendedGrace && s.Caps != null &&
                                        string.Equals(s.Caps.RemoteIp, ws.RemoteIp, StringComparison.OrdinalIgnoreCase) &&
                                        !string.IsNullOrEmpty(s.ResumeToken) &&
                                        ConstantTimeEquals(s.ResumeToken, resumeTok))
                                    {
                                        resumeCandidate = s;
                                        break;
                                    }
                                }
                            }
                        }

                        // SEC-06: NO loopback auth bypass on /ws/display (blocks CSWSH & untrusted local/ADB apps)
                        if (!authedByMaster && resumeCandidate == null)
                        {
                            int lockRetry;
                            bool hitLockout = RecordAuthFailure(ws.RemoteIp, out lockRetry);
                            if (hitLockout)
                            {
                                PushStatusToHostUi();
                                ws.SendText(string.Format(CultureInfo.InvariantCulture,
                                    "{{\"type\":\"error\",\"code\":\"RATE_LIMIT\",\"retry_after\":{0},\"message\":\"Too many incorrect codes. A new code is now shown on your PC.\"}}",
                                    lockRetry));
                            }
                            else
                            {
                                ws.SendText("{\"type\":\"error\",\"code\":\"PIN_REQUIRED\",\"message\":\"Incorrect code. Check the 4-digit code on your PC.\"}");
                            }
                            ws.Dispose();
                            return;
                        }

                        ClearAuthFailures(ws.RemoteIp);
                    }
                    else
                    {
                        authedByMaster = true;
                    }

                    // If authenticated with QR/PIN (or Open mode) and no explicit resume_token match yet,
                    // allow seamless resume of an existing suspended grace slot for the same IP + DeviceName.
                    if (resumeCandidate == null && authedByMaster)
                    {
                        lock (_slotLock)
                        {
                            for (int i = 0; i < MaxSlots; i++)
                            {
                                StreamSession s = _slots[i];
                                if (s != null && s.IsSuspendedGrace && s.Caps != null &&
                                    string.Equals(s.Caps.RemoteIp, ws.RemoteIp, StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(s.Caps.DeviceName, caps.DeviceName, StringComparison.OrdinalIgnoreCase))
                                {
                                    resumeCandidate = s;
                                    break;
                                }
                            }
                        }
                    }
                }
                else
                {
                    ws.Dispose();
                    return;
                }

                // Authenticated: switch WebSocket to infinite read timeout for live streaming
                ws.SetReadTimeout(Timeout.Infinite);

                // Generate fresh per-slot 96-bit resume_token (emitted inside ready, rotated on every resume)
                caps.ResumeToken = GenerateCryptoTokenUrlSafe(12);

                // Attempt grace-window slot resume atomically under _slotLock (zero TOCTOU vs DisconnectSlot/eviction)
                if (resumeCandidate != null)
                {
                    bool resumed = false;
                    lock (_slotLock)
                    {
                        int idx = resumeCandidate.SlotId - 1;
                        if (idx >= 0 && idx < MaxSlots && _slots[idx] == resumeCandidate)
                        {
                            resumed = resumeCandidate.TryResumeClient(
                                caps,
                                delegate(byte[] bin) { ws.SendBinary(bin); },
                                delegate(string txt) { ws.SendText(txt); });
                            if (resumed)
                            {
                                _slotWs[idx] = ws;
                                session = resumeCandidate;
                            }
                        }
                    }
                    if (!resumed && RequirePin && !authedByMaster)
                    {
                        // Grace window expired or slot disconnected concurrently while attempting resume_token-only reconnect
                        ws.SendText("{\"type\":\"error\",\"code\":\"PIN_REQUIRED\",\"message\":\"Incorrect code. Check the 4-digit code on your PC.\"}");
                        ws.Dispose();
                        return;
                    }
                }

                // Allocate fresh virtual monitor slot if not resumed
                if (session == null)
                {
                    if (!_vda.IsOpen && !_vda.Open())
                    {
                        ws.SendText("{\"type\":\"error\",\"code\":\"NO_DRIVER\",\"message\":\"Virtual display driver isn't installed. Click Install Driver on your PC.\"}");
                        ws.Dispose();
                        return;
                    }

                    int slotIdx = -1;
                    StreamSession evictSession = null;
                    WsConnection evictWs = null;
                    lock (_slotLock)
                    {
                        for (int i = 0; i < MaxSlots; i++)
                        {
                            if (_slots[i] == null) { slotIdx = i; break; }
                        }
                        if (slotIdx < 0)
                        {
                            for (int i = 0; i < MaxSlots; i++)
                            {
                                if (_slots[i] != null && _slots[i].IsSuspendedGrace)
                                {
                                    evictSession = _slots[i];
                                    evictWs = _slotWs[i];
                                    _slots[i] = null;
                                    _slotWs[i] = null;
                                    slotIdx = i;
                                    break;
                                }
                            }
                        }
                        if (slotIdx < 0)
                        {
                            ws.SendText("{\"type\":\"error\",\"code\":\"FULL\",\"message\":\"All 3 display slots are in use. Disconnect one on your PC first.\"}");
                            ws.Dispose();
                            return;
                        }

                        session = new StreamSession(
                            slotIdx + 1,
                            caps,
                            _vda,
                            _topo,
                            delegate(byte[] bin) { ws.SendBinary(bin); },
                            delegate(string txt) { ws.SendText(txt); },
                            delegate(StreamSession s) { ReleaseSlot(s); },
                            delegate() { PushStatusToHostUi(); });
                        _slots[slotIdx] = session;
                        _slotWs[slotIdx] = ws;
                    }

                    if (evictSession != null)
                    {
                        evictSession.ResumeToken = "";
                        if (evictSession.Caps != null) evictSession.Caps.ResumeToken = "";
                        CleanupSlotLabels(evictSession);
                        evictSession.Dispose();
                        if (evictWs != null) evictWs.Close();
                    }

                    bool started;
                    lock (_attachLock)
                    {
                        started = session.Start(_gdiLabels, _gdiSlots);
                    }
                    if (!started)
                    {
                        ws.SendText("{\"type\":\"error\",\"code\":\"VDA_FAIL\",\"message\":\"Couldn't start the virtual display. Disconnect and try again.\"}");
                        ReleaseSlot(session);
                        session = null;
                        ws.Dispose();
                        return;
                    }
                }

                // If host already has audio routing targeting this slot, inform client right away
                if ((_audio.Mode == "screen" || _audio.Mode == "both") && _audio.TargetSlot == session.SlotId)
                {
                    session.AudioSubscribed = true;
                    session.SendTextSafe(string.Format("{{\"type\":\"audio_state\",\"enabled\":true,\"mode\":\"{0}\"}}", Esc(_audio.Mode)));
                }

                PushStatusToHostUi();

                // Main client receive loop (ACKs, bounds-clamped input, audio toggle, explicit rotation, clipboard, explicit disconnect)
                // NOTE: Deliberately ignores client viewport resize and unsupported input opcodes.
                while (ws.ReadMessage(out op, out payload))
                {
                    if (op == 2 && payload != null && payload.Length >= 1)
                    {
                        byte ptype = payload[0];
                        if (ptype == 0x20 && payload.Length >= 7) // Frame ACK: [0x20][u32 fid][u16 decMs]
                        {
                            uint fid = BitConverter.ToUInt32(payload, 1);
                            ushort decMs = BitConverter.ToUInt16(payload, 5);
                            session.HandleAck(fid, decMs);
                        }
                        else if ((ptype == 0x10 || ptype == 0x11 || ptype == 0x12) && session.TouchEnabled && !session.IsStandby)
                        {
                            _input.HandleBinaryInput(payload, session.Bounds, session.IsInputFlipped180);
                        }
                    }
                    else if (op == 1 && payload != null)
                    {
                        string msg = Encoding.UTF8.GetString(payload);
                        string mt = JsonStr(msg, "type");
                        if (mt == "disconnect")
                        {
                            explicitDisconnect = true;
                            break;
                        }
                        else if (mt == "standby")
                        {
                            bool en = JsonBool(msg, "enabled", false);
                            string smsg;
                            session.SetStandby(en, out smsg);
                            PushStatusToHostUi();
                        }
                        else if (mt == "keyframe") session.RequestKeyFrame();
                        else if (mt == "codec") { session.SetCodecPreference(JsonStr(msg, "codec")); PushStatusToHostUi(); }
                        else if (mt == "audio")
                        {
                            bool en = JsonBool(msg, "enabled", false);
                            session.AudioSubscribed = en;
                            if (en && _audio.Mode == "laptop")
                            {
                                _audio.SetMode("both", session.SlotId);
                            }
                            else if (!en)
                            {
                                bool anyOther = false;
                                lock (_slotLock)
                                {
                                    for (int i = 0; i < MaxSlots; i++)
                                    {
                                        if (_slots[i] != null && _slots[i].IsRunning && !_slots[i].IsSuspendedGrace && _slots[i].AudioSubscribed)
                                        {
                                            anyOther = true;
                                            break;
                                        }
                                    }
                                }
                                if (!anyOther && _audio.Mode != "laptop") _audio.SetMode("laptop", _audio.TargetSlot);
                            }
                            PushStatusToHostUi();
                        }
                        else if (mt == "orient")
                        {
                            int deg = JsonInt(msg, "degrees", -1);
                            if ((deg == 0 || deg == 90 || deg == 180 || deg == 270) && deg != session.OrientationDegrees)
                            {
                                string rmsg;
                                if (session.QueueRotation(deg, _gdiLabels, _gdiSlots, out rmsg))
                                    PushStatusToHostUi();
                            }
                        }
                        else if (mt == "fit_screen" && !session.IsStandby)
                        {
                            int fw = JsonInt(msg, "width", 0);
                            int fh = JsonInt(msg, "height", 0);
                            if (fw >= 480 && fw <= 2560 && fh >= 480 && fh <= 2160)
                            {
                                string fmsg;
                                if (session.QueueDisplayFit(fw, fh, _gdiLabels, _gdiSlots, out fmsg))
                                    PushStatusToHostUi();
                            }
                        }
                        else if (mt == "clip_set" && ClipboardSyncEnabled)
                        {
                            string txt = JsonStr(msg, "text");
                            if (!string.IsNullOrEmpty(txt))
                            {
                                if (txt.Length > MaxClipboardTextChars) txt = txt.Substring(0, MaxClipboardTextChars);
                                lock (_clipLock) { _lastClipText = txt; }
                                InputInjector.SetClipboardTextSafe(txt);
                                _lastClipSeq = Win32.GetClipboardSequenceNumber();
                            }
                        }
                        else if (mt == "clip_get" && ClipboardSyncEnabled)
                        {
                            ws.SendText("{\"type\":\"clip\",\"text\":\"" + Esc(InputInjector.GetClipboardTextSafe()) + "\"}");
                        }
                        else if (mt == "shortcut" && session.TouchEnabled)
                        {
                            string sk = JsonStr(msg, "key");
                            ushort vk = 0;
                            if (sk == "copy") vk = 0x43;
                            else if (sk == "paste") vk = 0x56;
                            else if (sk == "undo") vk = 0x5A;
                            else if (sk == "redo") vk = 0x59;
                            if (vk != 0) _input.InjectCtrlShortcut(vk);
                        }
                        else if (mt == "gesture" && session.TouchEnabled && !session.IsStandby)
                        {
                            string gk = JsonStr(msg, "name");
                            if (!string.IsNullOrEmpty(gk)) _input.InjectSystemGesture(gk);
                        }
                    }
                }
            }
            catch { }
            finally
            {
                _input.ClearActiveTouches();
                if (session != null)
                {
                    bool stillOwned = false;
                    lock (_slotLock)
                    {
                        int idx = session.SlotId - 1;
                        if (idx >= 0 && idx < MaxSlots && _slots[idx] == session && _slotWs[idx] == ws)
                        {
                            stillOwned = true;
                            _slotWs[idx] = null;
                        }
                    }
                    if (stillOwned)
                    {
                        bool doImmediate = explicitDisconnect || !_running || (ws.CloseCode == 1000);
                        if (doImmediate)
                        {
                            ReleaseSlot(session);
                        }
                        else
                        {
                            // REQ-04 / REQ-06: Unexpected drop enters 20s grace window, then force-detaches SudoVDA
                            session.DetachClientForGrace(ReconnectGraceSeconds);
                            ReconcileAudioAfterDisconnect();
                            ReconcileTopologyAfterDisconnect();
                            PushStatusToHostUi();
                        }
                    }
                }
                ws.Dispose();
            }
        }

        private void ReconcileTopologyAfterDisconnect()
        {
            bool anySlot = false;
            lock (_slotLock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    StreamSession s = _slots[i];
                    if (s != null && s.IsRunning)
                    {
                        anySlot = true;
                        break;
                    }
                }
            }
            if (!anySlot && !string.Equals(_topo.CurrentTopologyMode, "extend", StringComparison.OrdinalIgnoreCase))
            {
                string ignored;
                _topo.SetTopologyMode("extend", out ignored);
            }
        }

        private bool SwitchTopologyMode(string mode, out string message)
        {
            string m = (mode ?? "extend").ToLowerInvariant();
            if (m != "extend" && m != "clone" && m != "external" && m != "internal")
            {
                message = "Unknown topology mode: " + mode;
                return false;
            }

            List<StreamSession> active = new List<StreamSession>();
            int nonStandby = 0;
            lock (_slotLock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    StreamSession s = _slots[i];
                    if (s != null && s.IsRunning)
                    {
                        active.Add(s);
                        if (!s.IsStandby) nonStandby++;
                    }
                }
            }

            if (m == "clone")
            {
                if (active.Count == 0)
                {
                    message = "Connect a display first to mirror your screen.";
                    return false;
                }
                if (!_topo.SetTopologyMode("clone", out message)) return false;
                string firstErr = null;
                for (int i = 0; i < active.Count; i++)
                {
                    string sm;
                    if (!active[i].QueueTopologyMode(true, _gdiLabels, _gdiSlots, out sm) && firstErr == null)
                        firstErr = sm;
                }
                if (firstErr != null)
                {
                    string ignored;
                    _topo.SetTopologyMode("extend", out ignored);
                    for (int i = 0; i < active.Count; i++)
                        active[i].QueueTopologyMode(false, _gdiLabels, _gdiSlots, out ignored);
                    message = firstErr;
                    return false;
                }
                message = "Mirroring This PC";
                return true;
            }

            if (m == "extend")
            {
                if (!_topo.SetTopologyMode("extend", out message)) return false;
                string firstErr = null;
                for (int i = 0; i < active.Count; i++)
                {
                    if (active[i].IsMirrored)
                    {
                        string sm;
                        if (!active[i].QueueTopologyMode(false, _gdiLabels, _gdiSlots, out sm) && firstErr == null)
                            firstErr = sm;
                    }
                    else
                    {
                        active[i].NotifyBoundsChanged();
                    }
                }
                if (firstErr != null)
                {
                    message = firstErr;
                    return false;
                }
                message = "Extended Desktop";
                return true;
            }

            if (m == "external")
            {
                if (nonStandby == 0)
                {
                    message = "Connect an active display first for External Only.";
                    return false;
                }
                if (string.Equals(_topo.CurrentTopologyMode, "clone", StringComparison.OrdinalIgnoreCase))
                {
                    string em;
                    if (!_topo.SetTopologyMode("extend", out em))
                    {
                        message = em;
                        return false;
                    }
                    for (int i = 0; i < active.Count; i++)
                    {
                        if (active[i].IsMirrored && !active[i].QueueTopologyMode(false, _gdiLabels, _gdiSlots, out em))
                        {
                            message = em;
                            return false;
                        }
                    }
                }
            }

            bool ok = _topo.SetTopologyMode(m, out message);
            if (ok)
            {
                for (int i = 0; i < active.Count; i++)
                    active[i].NotifyBoundsChanged();
            }
            return ok;
        }

        private void ReconcileAudioAfterDisconnect()
        {
            if (_audio.Mode == "laptop") return;
            bool anyAudioSlot = false;
            lock (_slotLock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    StreamSession s = _slots[i];
                    if (s != null && s.IsRunning && !s.IsSuspendedGrace && s.AudioSubscribed)
                    {
                        anyAudioSlot = true;
                        break;
                    }
                }
            }
            if (!anyAudioSlot)
            {
                _audio.SetMode("laptop", _audio.TargetSlot);
            }
        }

        private void DisconnectSlot(int slotNum)
        {
            StreamSession s = null;
            WsConnection w = null;
            lock (_slotLock)
            {
                int i = slotNum - 1;
                if (i >= 0 && i < MaxSlots)
                {
                    s = _slots[i];
                    w = _slotWs[i];
                    _slots[i] = null;
                    _slotWs[i] = null;
                }
            }
            if (w != null) w.Close();
            if (s != null)
            {
                s.ResumeToken = "";
                if (s.Caps != null) s.Caps.ResumeToken = "";
                CleanupSlotLabels(s);
                s.Dispose();
            }
            ReconcileAudioAfterDisconnect();
            ReconcileTopologyAfterDisconnect();
        }

        private void ReleaseSlot(StreamSession s)
        {
            if (s == null) return;
            bool removed = false;
            WsConnection w = null;
            lock (_slotLock)
            {
                int i = s.SlotId - 1;
                if (i >= 0 && i < MaxSlots && _slots[i] == s)
                {
                    _slots[i] = null;
                    w = _slotWs[i];
                    _slotWs[i] = null;
                    removed = true;
                }
            }
            if (!removed) return;
            if (w != null) w.Close();
            s.ResumeToken = "";
            if (s.Caps != null) s.Caps.ResumeToken = "";
            CleanupSlotLabels(s);
            s.Dispose();
            ReconcileAudioAfterDisconnect();
            ReconcileTopologyAfterDisconnect();
            PushStatusToHostUi();
        }

        private void CleanupSlotLabels(StreamSession s)
        {
            if (s.Monitor != null && !string.IsNullOrEmpty(s.Monitor.GdiDeviceName))
            {
                lock (_slotLock)
                {
                    lock (_gdiLabels)
                    {
                        _gdiLabels.Remove(s.Monitor.GdiDeviceName);
                        _gdiSlots.Remove(s.Monitor.GdiDeviceName);
                    }
                }
            }
        }

        public void PushStatusToHostUi()
        {
            string json = BuildStatusJson();
            List<WsConnection> snap;
            lock (_ctrlWsLock) { snap = new List<WsConnection>(_ctrlClients); }
            for (int i = 0; i < snap.Count; i++)
            {
                try { snap[i].SendText(json); } catch { }
            }
        }

        public string BuildStatusJson()
        {
            List<DisplayInfo> displays;
            StringBuilder slotsJson = new StringBuilder("[");
            int activeCount = 0;

            lock (_slotLock)
            {
                lock (_gdiLabels)
                {
                    displays = _topo.QueryActiveDisplays(_gdiLabels, _gdiSlots);
                }
                for (int i = 0; i < MaxSlots; i++)
                {
                    if (i > 0) slotsJson.Append(",");
                    StreamSession s = _slots[i];
                    if (s == null || !s.IsRunning || s.IsSuspendedGrace)
                    {
                        slotsJson.Append("{\"slot\":").Append(i + 1).Append(",\"connected\":false}");
                    }
                    else
                    {
                        activeCount++;
                        slotsJson.AppendFormat(CultureInfo.InvariantCulture,
                            "{{\"slot\":{0},\"connected\":true,\"name\":\"{1}\",\"form\":\"{2}\",\"gdi\":\"{3}\",\"width\":{4},\"height\":{5},\"fps_target\":{6},\"fps\":{7:F1},\"cap_ms\":{8:F1},\"enc_ms\":{9:F1},\"rtt_ms\":{10:F1},\"mbps\":{11:F2},\"codec\":\"{12}\",\"req_codec\":\"{13}\",\"capture\":\"{14}\",\"transport\":\"{15}\",\"ip\":\"{16}\",\"touch\":{17},\"frames\":{18},\"dropped\":{19},\"err\":\"{20}\",\"abr_q\":{21},\"orient\":{22},\"standby\":{23},\"mirrored\":{24}}}",
                            s.SlotId, Esc(s.Caps.DeviceName), Esc(s.Caps.FormFactor),
                            Esc(s.Monitor != null ? s.Monitor.GdiDeviceName : ""),
                            s.StreamWidth > 0 ? s.StreamWidth : s.Caps.Width,
                            s.StreamHeight > 0 ? s.StreamHeight : s.Caps.Height,
                            s.Caps.RefreshRate,
                            s.LiveFps, s.CaptureMs, s.EncodeMs, s.RttMs, s.BitrateMbps,
                            Esc(s.ActiveCodec), Esc(s.RequestedCodec), Esc(s.CaptureEngine),
                            Esc(s.Caps.Transport), Esc(s.Caps.RemoteIp),
                            s.TouchEnabled ? "true" : "false", s.FramesSent, s.FramesDropped, Esc(s.LastStreamError),
                            s.AbrQuality, s.IsMirrored ? 0 : s.OrientationDegrees,
                            s.IsStandby ? "true" : "false", s.IsMirrored ? "true" : "false");
                    }
                }
            }
            slotsJson.Append("]");

            StringBuilder dispJson = new StringBuilder("[");
            for (int i = 0; i < displays.Count; i++)
            {
                if (i > 0) dispJson.Append(",");
                DisplayInfo d = displays[i];
                dispJson.AppendFormat(CultureInfo.InvariantCulture,
                    "{{\"id\":\"{0}\",\"gdi\":\"{1}\",\"num\":{2},\"name\":\"{3}\",\"primary\":{4},\"x\":{5},\"y\":{6},\"w\":{7},\"h\":{8},\"side\":\"{9}\"}}",
                    Esc(d.Id), Esc(d.GdiName), d.Number, Esc(d.Name), d.IsPrimary ? "true" : "false",
                    d.X, d.Y, d.Width, d.Height, Esc(d.Side));
            }
            dispJson.Append("]");

            StringBuilder pairsJson = new StringBuilder("[");
            long nowTick = Stopwatch.GetTimestamp();
            lock (_pairLock)
            {
                PruneExpiredPairsLocked(nowTick);
                for (int i = 0; i < _pendingPairs.Count; i++)
                {
                    if (i > 0) pairsJson.Append(",");
                    PendingPairRequest pr = _pendingPairs[i];
                    long remSec = Math.Max(1, (pr.ExpiresAtTick - nowTick + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
                    pairsJson.AppendFormat(CultureInfo.InvariantCulture,
                        "{{\"id\":\"{0}\",\"code\":\"{1}\",\"name\":\"{2}\",\"form\":\"{3}\",\"ip\":\"{4}\",\"expires_in\":{5}}}",
                        Esc(pr.Id), Esc(pr.Code), Esc(pr.DeviceName), Esc(pr.FormFactor), Esc(pr.RemoteIp), remSec);
                }
            }
            pairsJson.Append("]");

            StringBuilder candJson = new StringBuilder("[");
            List<string> cands = _net.LanCandidates;
            if (cands != null)
            {
                for (int i = 0; i < cands.Count; i++)
                {
                    if (i > 0) candJson.Append(",");
                    candJson.Append("\"").Append(Esc(cands[i])).Append("\"");
                }
            }
            candJson.Append("]");

            int boundPort = _net.Port;
            string curPin;
            lock (_authLock) { curPin = SessionPin; }

            string baseUrl = string.Format(CultureInfo.InvariantCulture, "http://{0}:{1}", _net.LanIp, boundPort);
            string qrUrl = baseUrl + "/?token=" + SessionToken;
            string mdnsUrl = string.Format(CultureInfo.InvariantCulture, "http://secondscreen.local:{0}", boundPort);
            string usbUrl = !string.IsNullOrEmpty(_net.UsbIp) ? string.Format(CultureInfo.InvariantCulture, "http://{0}:{1}", _net.UsbIp, boundPort) : "";
            string usbQrUrl = !string.IsNullOrEmpty(_net.UsbIp) ? string.Format(CultureInfo.InvariantCulture, "http://{0}:{1}/?token={2}", _net.UsbIp, boundPort, SessionToken) : "";

            string hotspotUrl = !string.IsNullOrEmpty(_net.HotspotIp)
                ? string.Format(CultureInfo.InvariantCulture, "http://{0}:{1}", _net.HotspotIp, boundPort)
                : "";

            return string.Format(CultureInfo.InvariantCulture,
                "{{\"host\":\"{0}\",\"lan_ip\":\"{1}\",\"lan_candidates\":{2},\"usb_ip\":\"{3}\",\"usb_url\":\"{4}\",\"usb_qr_url\":\"{5}\",\"adb_usb\":{6},\"port\":{7},\"url\":\"{8}\",\"mdns_url\":\"{9}\",\"qr_url\":\"{10}\",\"pin\":\"{11}\",\"require_pin\":{12},\"firewall_blocked\":{13},\"firewall_ok\":{14},\"firewall_reason\":\"{15}\",\"driver_installed\":{16},\"driver_open\":{17},\"driver_proto\":\"{18}\",\"active_clients\":{19},\"monitor_count\":{20},\"topology\":\"{21}\",\"follow_cursor\":{22},\"clipboard_sync\":{23},\"audio_mode\":\"{24}\",\"audio_slot\":{25},\"audio_ready\":{26},\"pending_pairs\":{27},\"slots\":{28},\"displays\":{29},\"wifi_ssid\":\"{30}\",\"wifi_band\":\"{31}\",\"network_public\":{32},\"hotspot_ip\":\"{33}\",\"hotspot_url\":\"{34}\",\"usb_network_public\":{35},\"touch_ok\":{36},\"touch_fail\":{37},\"touch_err\":{38}}}",
                Esc(_net.HostName), Esc(_net.LanIp), candJson.ToString(), Esc(_net.UsbIp), Esc(usbUrl), Esc(usbQrUrl),
                "false",
                boundPort, Esc(baseUrl), Esc(mdnsUrl), Esc(qrUrl), Esc(curPin),
                RequirePin ? "true" : "false",
                _net.FirewallBlocked ? "true" : "false",
                _net.FirewallOk ? "true" : "false",
                Esc(_net.FirewallReason),
                GetDriverInstalledCached() ? "true" : "false",
                _vda.IsOpen ? "true" : "false", Esc(_vda.ProtocolVersionString),
                activeCount, displays.Count, Esc(_topo.CurrentTopologyMode),
                _topo.FollowCursor ? "true" : "false",
                ClipboardSyncEnabled ? "true" : "false",
                Esc(_audio.Mode), _audio.TargetSlot, _audio.LoopbackReady ? "true" : "false",
                pairsJson.ToString(), slotsJson.ToString(), dispJson.ToString(),
                Esc(_net.WifiSsid), Esc(_net.WifiBand),
                _net.NetworkIsPublic ? "true" : "false",
                Esc(_net.HotspotIp), Esc(hotspotUrl),
                _net.UsbNetworkIsPublic ? "true" : "false",
                _input.TouchInjectOkCount, _input.TouchInjectFailCount, _input.LastTouchError);
        }

        private bool GetDriverInstalledCached()
        {
            long now = Stopwatch.GetTimestamp();
            if (_driverCheckTick == 0 || (now - _driverCheckTick) >= 5L * Stopwatch.Frequency)
            {
                _cachedDriverInstalled = SudoVdaDriver.IsDriverInstalled();
                _driverCheckTick = now;
            }
            return _cachedDriverInstalled;
        }

        private string ApplyLayoutPreset(string preset)
        {
            if (string.Equals(_topo.CurrentTopologyMode, "clone", StringComparison.OrdinalIgnoreCase))
                return "Switch to Extend mode to arrange displays.";
            List<StreamSession> active = new List<StreamSession>();
            lock (_slotLock)
            {
                for (int i = 0; i < MaxSlots; i++)
                {
                    if (_slots[i] != null && _slots[i].IsRunning && !_slots[i].IsSuspendedGrace && _slots[i].Monitor != null)
                        active.Add(_slots[i]);
                }
            }
            if (active.Count == 0) return "Connect a display first to auto-arrange.";
            string[] sides;
            string label;
            if (preset == "stacked") { sides = new string[] { "above", "below", "right" }; label = "Stacked"; }
            else if (preset == "left_focus") { sides = new string[] { "left", "above", "right" }; label = "Left Focus"; }
            else { sides = new string[] { "right", "left", "above" }; label = "Auto-Arranged"; }

            lock (_slotLock)
            {
                lock (_gdiLabels)
                {
                    for (int i = 0; i < active.Count; i++)
                    {
                        string m;
                        _topo.ArrangeDisplay(active[i].Monitor.GdiDeviceName, sides[i % sides.Length], null, null, false, _gdiLabels, _gdiSlots, out m);
                        active[i].NotifyBoundsChanged();
                    }
                    _topo.IdentifyScreens(1600, _gdiLabels, _gdiSlots);
                }
            }
            return label + " displays around This PC";
        }

        private static string GenerateCryptoPin()
        {
            // Uniform [1000..9999] inclusive (9000 values) with rejection sampling via RNGCryptoServiceProvider
            const int range = 9000;
            const int limit = (65536 / range) * range;
            byte[] b = new byte[2];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                while (true)
                {
                    rng.GetBytes(b);
                    int v = (b[0] << 8) | b[1];
                    if (v < limit) return (1000 + (v % range)).ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        private static string GenerateCryptoTokenUrlSafe(int numBytes)
        {
            byte[] b = new byte[numBytes];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(b);
            }
            return Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        private static string GenerateCryptoHex(int numBytes)
        {
            byte[] b = new byte[numBytes];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(b);
            }
            StringBuilder sb = new StringBuilder(numBytes * 2);
            for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
            return sb.ToString();
        }

        private static Tuple<int, string, byte[]> JsonOk(string json)
        {
            return Tuple.Create(200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));
        }

        private static Tuple<int, string, byte[]> JsonMsg(bool ok, string msg)
        {
            return JsonOk(string.Format("{{\"ok\":{0},\"message\":\"{1}\"}}", ok ? "true" : "false", Esc(msg)));
        }

        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        // SEC-09: Linear-time non-backtracking JSON field extractors with 100ms timeout (zero ReDoS)
        private static bool JsonHas(string j, string key)
        {
            if (string.IsNullOrEmpty(j)) return false;
            try
            {
                return Regex.IsMatch(j, "\"" + Regex.Escape(key) + "\"\\s*:", RegexOptions.None, JsonRegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }

        private static string JsonStr(string j, string key)
        {
            if (string.IsNullOrEmpty(j)) return "";
            try
            {
                // Strictly disjoint alternatives (\\. vs [^"\\]) eliminate exponential backtracking completely
                Match m = Regex.Match(j, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"", RegexOptions.None, JsonRegexTimeout);
                return m.Success ? UnescapeJsonString(m.Groups[1].Value) : "";
            }
            catch (RegexMatchTimeoutException)
            {
                return "";
            }
        }

        private static string UnescapeJsonString(string raw)
        {
            if (string.IsNullOrEmpty(raw) || raw.IndexOf('\\') < 0) return raw ?? "";
            StringBuilder sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c != '\\' || i + 1 >= raw.Length) { sb.Append(c); continue; }
                char n = raw[++i];
                if (n == '"') sb.Append('"');
                else if (n == '\\') sb.Append('\\');
                else if (n == '/') sb.Append('/');
                else if (n == 'b') sb.Append('\b');
                else if (n == 'f') sb.Append('\f');
                else if (n == 'n') sb.Append('\n');
                else if (n == 'r') sb.Append('\r');
                else if (n == 't') sb.Append('\t');
                else if (n == 'u' && i + 4 < raw.Length)
                {
                    int code;
                    if (int.TryParse(raw.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                    {
                        sb.Append((char)code);
                        i += 4;
                    }
                    else sb.Append('u');
                }
                else sb.Append(n);
            }
            return sb.ToString();
        }

        private static int JsonInt(string j, string key, int def)
        {
            if (string.IsNullOrEmpty(j)) return def;
            try
            {
                Match m = Regex.Match(j, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(-?\\d+)", RegexOptions.None, JsonRegexTimeout);
                int v;
                return (m.Success && int.TryParse(m.Groups[1].Value, out v)) ? v : def;
            }
            catch (RegexMatchTimeoutException)
            {
                return def;
            }
        }

        private static bool JsonBool(string j, string key, bool def)
        {
            if (string.IsNullOrEmpty(j)) return def;
            try
            {
                Match m = Regex.Match(j, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase, JsonRegexTimeout);
                return m.Success ? m.Groups[1].Value.Equals("true", StringComparison.OrdinalIgnoreCase) : def;
            }
            catch (RegexMatchTimeoutException)
            {
                return def;
            }
        }

        public void Dispose()
        {
            _running = false;
            _topo.StopWindowFollowHook();

            // Wake and decline any waiting Smart TV pairing threads so shutdown never blocks
            lock (_pairLock)
            {
                for (int i = 0; i < _pendingPairs.Count; i++)
                {
                    _pendingPairs[i].Decision = 2;
                    try { _pendingPairs[i].Signal.Set(); } catch { }
                }
                _pendingPairs.Clear();
            }

            for (int i = 1; i <= MaxSlots; i++) DisconnectSlot(i);
            try { _input.Dispose(); } catch { }
            _audio.Dispose();
            _net.Dispose();
            _vda.Dispose();
            lock (_ctrlWsLock)
            {
                foreach (WsConnection c in _ctrlClients) c.Dispose();
                _ctrlClients.Clear();
            }
        }
    }
}
