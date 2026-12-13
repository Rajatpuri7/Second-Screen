// SPDX-License-Identifier: MIT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace SecondScreen
{
    internal sealed class WsConnection : IDisposable
    {
        public const int MaxInboundMessageBytes = 256 * 1024;

        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly object _writeLock = new object();
        private readonly byte[] _txScratch = new byte[512 * 1024 + 16];
        private readonly byte[] _rxBuf = new byte[4096];
        private readonly byte[] _rxMask = new byte[4];
        private readonly byte[] _rxExt = new byte[8];
        private int _rxPos = 0;
        private int _rxLen = 0;
        private volatile bool _closed = false;
        private volatile int _closeCode = -1;
        private Stopwatch _preAuthSw = null;
        private int _preAuthDeadlineMs = 0;

        public string RemoteIp { get; private set; }
        public IPAddress RemoteAddress { get; private set; }
        public bool IsLoopback { get; private set; }
        public bool IsClosed { get { return _closed; } }
        public int CloseCode { get { return _closeCode; } }

        public WsConnection(TcpClient client, NetworkStream stream, IPAddress remoteAddress, string remoteIp, bool isLoopback)
        {
            _client = client;
            _stream = stream;
            RemoteAddress = remoteAddress;
            RemoteIp = remoteIp;
            IsLoopback = isLoopback;
        }

        public void SetReadTimeout(int timeoutMs)
        {
            if (_closed) return;
            if (timeoutMs == Timeout.Infinite)
            {
                _preAuthDeadlineMs = 0;
                _preAuthSw = null;
            }
            else if (timeoutMs > 0)
            {
                _preAuthDeadlineMs = timeoutMs;
                _preAuthSw = Stopwatch.StartNew();
            }
            try { _stream.ReadTimeout = timeoutMs; } catch { }
        }

        private bool ApplyPreAuthDeadline()
        {
            if (_preAuthDeadlineMs <= 0 || _preAuthSw == null) return true;
            long rem = _preAuthDeadlineMs - _preAuthSw.ElapsedMilliseconds;
            if (rem <= 0)
            {
                Close();
                return false;
            }
            try { _stream.ReadTimeout = (int)rem; } catch { return false; }
            return true;
        }

        public bool IsPeerDisconnected()
        {
            if (_closed) return true;
            try
            {
                Socket s = _client.Client;
                if (s == null || !s.Connected) return true;
                return s.Poll(0, SelectMode.SelectRead) && s.Available == 0;
            }
            catch
            {
                return true;
            }
        }

        public void SendText(string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text ?? "");
            SendFrame(0x81, b, 0, b.Length);
        }

        public void SendBinary(byte[] data)
        {
            if (data == null) return;
            SendFrame(0x82, data, 0, data.Length);
        }

        public void SendPong(byte[] payload)
        {
            SendFrame(0x8A, payload ?? new byte[0], 0, payload != null ? payload.Length : 0);
        }

        private void SendFrame(byte finOp, byte[] data, int offset, int len)
        {
            if (_closed) return;
            lock (_writeLock)
            {
                if (_closed) return;
                try
                {
                    int hLen;
                    if (len < 126)
                    {
                        _txScratch[0] = finOp;
                        _txScratch[1] = (byte)len;
                        hLen = 2;
                    }
                    else if (len <= 65535)
                    {
                        _txScratch[0] = finOp;
                        _txScratch[1] = 126;
                        _txScratch[2] = (byte)((len >> 8) & 0xFF);
                        _txScratch[3] = (byte)(len & 0xFF);
                        hLen = 4;
                    }
                    else
                    {
                        _txScratch[0] = finOp;
                        _txScratch[1] = 127;
                        long l = len;
                        for (int i = 0; i < 8; i++) _txScratch[9 - i] = (byte)((l >> (i * 8)) & 0xFF);
                        hLen = 10;
                    }
                    if (len > 0 && hLen + len <= _txScratch.Length)
                    {
                        // Coalesce header + payload into one TCP segment to minimize Wi-Fi jitter
                        Buffer.BlockCopy(data, offset, _txScratch, hLen, len);
                        _stream.Write(_txScratch, 0, hLen + len);
                    }
                    else
                    {
                        _stream.Write(_txScratch, 0, hLen);
                        if (len > 0) _stream.Write(data, offset, len);
                    }
                }
                catch
                {
                    Close();
                }
            }
        }

        public bool ReadMessage(out byte opcode, out byte[] payload)
        {
            opcode = 0;
            payload = null;
            MemoryStream frag = null;
            try
            {
                byte firstOp = 0;
                while (!_closed)
                {
                    int b0 = ReadNextByte();
                    if (b0 < 0) return false;
                    int b1 = ReadNextByte();
                    if (b1 < 0) return false;

                    bool fin = (b0 & 0x80) != 0;
                    byte op = (byte)(b0 & 0x0F);
                    bool masked = (b1 & 0x80) != 0;
                    long len = b1 & 0x7F;

                    // RFC 6455 section 5.1: client-to-server frames MUST be masked
                    if (!masked)
                    {
                        Close();
                        return false;
                    }

                    if (len == 126)
                    {
                        if (!ReadExactInto(_rxExt, 2)) return false;
                        len = (_rxExt[0] << 8) | _rxExt[1];
                    }
                    else if (len == 127)
                    {
                        if (!ReadExactInto(_rxExt, 8)) return false;
                        if ((_rxExt[0] & 0x80) != 0) { Close(); return false; }
                        len = 0;
                        for (int i = 0; i < 8; i++) len = (len << 8) | _rxExt[i];
                    }

                    // RFC 6455 section 5.5: control frames MUST be unfragmented and <= 125 bytes
                    if (op >= 8 && (!fin || len > 125))
                    {
                        Close();
                        return false;
                    }

                    if (len < 0 || len > MaxInboundMessageBytes)
                    {
                        Close();
                        return false;
                    }

                    if (!ReadExactInto(_rxMask, 4)) return false;

                    byte[] buf = len > 0 ? new byte[(int)len] : new byte[0];
                    if (len > 0 && !ReadExactInto(buf, (int)len)) return false;

                    for (int i = 0; i < buf.Length; i++)
                        buf[i] = (byte)(buf[i] ^ _rxMask[i & 3]);

                    if (op == 8)
                    {
                        _closeCode = (buf.Length >= 2) ? ((buf[0] << 8) | buf[1]) : 1005;
                        Close();
                        return false;
                    }
                    if (op == 9) { SendPong(buf); continue; }
                    if (op == 10) { continue; }

                    if (op != 0) firstOp = op;
                    if (fin && frag == null)
                    {
                        opcode = firstOp;
                        payload = buf;
                        return true;
                    }
                    if (frag == null) frag = new MemoryStream();
                    if (frag.Length + buf.Length > MaxInboundMessageBytes)
                    {
                        Close();
                        return false;
                    }
                    frag.Write(buf, 0, buf.Length);
                    if (fin)
                    {
                        opcode = firstOp;
                        payload = frag.ToArray();
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (frag != null) frag.Dispose();
            }
        }

        private int ReadNextByte()
        {
            if (_rxPos >= _rxLen)
            {
                if (!ApplyPreAuthDeadline()) return -1;
                _rxPos = 0;
                _rxLen = _stream.Read(_rxBuf, 0, _rxBuf.Length);
                if (_rxLen <= 0) return -1;
            }
            return _rxBuf[_rxPos++];
        }

        private bool ReadExactInto(byte[] dst, int n)
        {
            int got = 0;
            while (got < n)
            {
                int avail = _rxLen - _rxPos;
                if (avail > 0)
                {
                    int take = Math.Min(avail, n - got);
                    Buffer.BlockCopy(_rxBuf, _rxPos, dst, got, take);
                    _rxPos += take;
                    got += take;
                }
                else
                {
                    if (!ApplyPreAuthDeadline()) return false;
                    if (n - got >= _rxBuf.Length)
                    {
                        int r = _stream.Read(dst, got, n - got);
                        if (r <= 0) return false;
                        got += r;
                    }
                    else
                    {
                        _rxPos = 0;
                        _rxLen = _stream.Read(_rxBuf, 0, _rxBuf.Length);
                        if (_rxLen <= 0) return false;
                    }
                }
            }
            return true;
        }

        public void Close()
        {
            if (_closed) return;
            _closed = true;
            try { _stream.Close(); } catch { }
            try { _client.Close(); } catch { }
        }

        public void Dispose() { Close(); }
    }

    internal sealed class HttpRequest
    {
        public string Method;
        public string Path;
        public string Query;
        public string RemoteIp;
        public IPAddress RemoteAddress;
        public bool IsLoopback;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
    }

    /// <summary>
    /// Zero-Admin, Zero-WAN Local-Subnet HTTP/1.1 + RFC 6455 Binary WebSocket Server
    /// on dedicated TCP port 47890 (fallback 47890-47899; Port 80 permanently absent).
    /// Enforces Layer-4 local-subnet gating before reading 1 byte, DNS-rebinding Host allowlist,
    /// Chromium-verified 0-violation security headers (zero wildcard CORS), non-admin HKLM firewall probe,
    /// scoped LocalSubnet firewall elevation, mDNS responder, local-subnet UDP beacon, and USB/ADB watcher.
    /// </summary>
    internal sealed class NetServer : IDisposable
    {
        public const int DefaultPort = 47890;
        public const int DiscoveryPort = 47891;

        private const int MaxHttpHeaderBytes = 16384;
        private const int MaxHttpBodyBytes = 256 * 1024;
        private const int MaxConcurrentLanConnections = 24;
        private const int MaxConcurrentLoopbackConnections = 32;

        public const string CspHeaderValue =
            "default-src 'self' 'unsafe-inline' data: blob: ws: wss:; img-src 'self' data: blob:; media-src 'self' blob:; connect-src 'self' ws: wss:; frame-ancestors 'none'";

        private static readonly string[] AllowedLocalDnsSuffixes = new string[]
        {
            ".local", ".lan", ".home", ".home.arpa", ".localdomain", ".internal"
        };

        private int _port;
        private readonly Func<HttpRequest, byte[], Tuple<int, string, byte[]>> _httpHandler;
        private readonly Func<HttpRequest, bool> _wsAuthHandler;
        private readonly Action<string, string, WsConnection> _wsHandler;
        private readonly object _netLock = new object();

        private TcpListener _listener;
        private TcpListener _listenerV6;
        private UdpClient _mdnsUdp;
        private UdpClient _beaconUdp;
        private volatile bool _running;
        private Thread _acceptThread;
        private Thread _acceptThreadV6;
        private Thread _mdnsThread;
        private Thread _beaconThread;
        private Thread _usbThread;

        private int _activeLanConns = 0;
        private int _activeLoopbackConns = 0;
        private int _fwFixInFlight = 0;
        private long _lastOnDemandRefreshTick = 0;

        private HashSet<string> _allowedLocalIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _usbAdapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private List<Tuple<uint, uint>> _usbSubnets = new List<Tuple<uint, uint>>();
        private List<IPAddress> _beaconBroadcasts = new List<IPAddress>();

        public int Port { get { return _port; } }
        public string LanIp { get; private set; }
        public string UsbIp { get; private set; }
        public string HotspotIp { get; private set; }
        public string WifiSsid { get; private set; }
        public string WifiBand { get; private set; }
        public bool NetworkIsPublic { get; private set; }
        public bool UsbNetworkIsPublic { get; private set; }
        public List<string> LanCandidates { get; private set; }
        public string HostName { get; private set; }
        public bool FirewallBlocked { get; private set; }
        public bool FirewallOk { get; private set; }
        public string FirewallReason { get; private set; }

        [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetworkListManager
        {
            [return: MarshalAs(UnmanagedType.Interface)] IEnumerable GetNetworks(int Flags);
            [return: MarshalAs(UnmanagedType.Interface)] INetwork GetNetwork(Guid gdNetworkId);
            [return: MarshalAs(UnmanagedType.Interface)] IEnumerable GetNetworkConnections();
            [return: MarshalAs(UnmanagedType.Interface)] INetworkConnection GetNetworkConnection(Guid gdNetworkConnectionId);
        }

        [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetwork
        {
            [return: MarshalAs(UnmanagedType.BStr)] string GetName();
            void SetName([MarshalAs(UnmanagedType.BStr)] string szNetworkNewName);
            [return: MarshalAs(UnmanagedType.BStr)] string GetDescription();
            void SetDescription([MarshalAs(UnmanagedType.BStr)] string szDescription);
            Guid GetNetworkId();
            int GetDomainType();
            [return: MarshalAs(UnmanagedType.Interface)] IEnumerable GetNetworkConnections();
            void GetTimeCreatedAndConnected(out uint pdwLowDateTimeCreated, out uint pdwHighDateTimeCreated, out uint pdwLowDateTimeConnected, out uint pdwHighDateTimeConnected);
            bool IsConnectedToInternet { get; }
            bool IsConnected { get; }
            int GetConnectivity();
            int GetCategory();
        }

        [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface INetworkConnection
        {
            [return: MarshalAs(UnmanagedType.Interface)] INetwork GetNetwork();
            bool IsConnectedToInternet { get; }
            bool IsConnected { get; }
            int GetConnectivity();
            Guid GetConnectionId();
            Guid GetAdapterId();
            int GetDomainType();
        }

        [DllImport("wlanapi.dll")]
        private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);
        [DllImport("wlanapi.dll")]
        private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);
        [DllImport("wlanapi.dll")]
        private static extern void WlanFreeMemory(IntPtr pMemory);
        [DllImport("wlanapi.dll")]
        private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);
        [DllImport("wlanapi.dll")]
        private static extern uint WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid, int opCode, IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData, out int pWlanOpcodeValueType);

        public NetServer(int port, Func<HttpRequest, byte[], Tuple<int, string, byte[]>> httpHandler, Func<HttpRequest, bool> wsAuthHandler, Action<string, string, WsConnection> wsHandler)
        {
            _port = port;
            _httpHandler = httpHandler;
            _wsAuthHandler = wsAuthHandler;
            _wsHandler = wsHandler;
            HostName = Environment.MachineName ?? "";
            LanCandidates = new List<string>();
            HotspotIp = "";
            WifiSsid = "";
            WifiBand = "";
            FirewallReason = "Checking…";
            RefreshNetworkAddresses();
            RefreshFirewallStatus();
        }

        public void Start()
        {
            Exception lastEx = null;
            bool bound = false;
            for (int tryPort = _port; tryPort < _port + 10; tryPort++)
            {
                TcpListener l = null;
                try
                {
                    // Bind native IPv4 (0.0.0.0) explicitly as primary listener so IPv4 LAN/USB traffic
                    // never depends on IPv4-mapped IPv6 DualMode quirks across Windows Firewall/WFP filters.
                    l = new TcpListener(IPAddress.Any, tryPort);
                    l.Server.ExclusiveAddressUse = true;
                    // Clear HANDLE_FLAG_INHERIT so child processes (e.g. adb.exe / msedge.exe) can NEVER inherit port 47890
                    try { Win32.SetHandleInformation(l.Server.Handle, 1u, 0u); } catch { }
                    l.Start(64);
                    _listener = l;
                    _port = tryPort;
                    bound = true;
                    break;
                }
                catch (Exception ex)
                {
                    if (l != null) { try { l.Stop(); } catch { } }
                    lastEx = ex;
                }
            }
            if (!bound)
                throw new InvalidOperationException("Unable to bind TCP ports " + _port + "-" + (_port + 9) + ": " + (lastEx != null ? lastEx.Message : "unknown error"));

            // Also bind an optional IPv6-only listener on the same port for ::1, fe80::/10, and fc00::/7 peers
            try
            {
                TcpListener l6 = new TcpListener(IPAddress.IPv6Any, _port);
                l6.Server.DualMode = false;
                l6.Server.ExclusiveAddressUse = true;
                try { Win32.SetHandleInformation(l6.Server.Handle, 1u, 0u); } catch { }
                l6.Start(64);
                _listenerV6 = l6;
            }
            catch
            {
                _listenerV6 = null;
            }

            _running = true;
            RefreshFirewallStatus();

            _acceptThread = new Thread(delegate() { AcceptLoopFrom(_listener); });
            _acceptThread.IsBackground = true;
            _acceptThread.Name = "SecondScreen-HTTP-v4";
            _acceptThread.Start();

            if (_listenerV6 != null)
            {
                _acceptThreadV6 = new Thread(delegate() { AcceptLoopFrom(_listenerV6); });
                _acceptThreadV6.IsBackground = true;
                _acceptThreadV6.Name = "SecondScreen-HTTP-v6";
                _acceptThreadV6.Start();
            }

            _mdnsThread = new Thread(MdnsLoop);
            _mdnsThread.IsBackground = true;
            _mdnsThread.Name = "SecondScreen-mDNS";
            _mdnsThread.Start();

            _beaconThread = new Thread(BeaconLoop);
            _beaconThread.IsBackground = true;
            _beaconThread.Name = "SecondScreen-Beacon";
            _beaconThread.Start();

            _usbThread = new Thread(UsbWatcherLoop);
            _usbThread.IsBackground = true;
            _usbThread.Name = "SecondScreen-USB";
            _usbThread.Start();
        }

        /// <summary>
        /// Normalizes IPv4-mapped IPv6 (::ffff:a.b.c.d -> a.b.c.d) and strips IPv6 %scopeId.
        /// </summary>
        public static IPAddress NormalizeAddress(IPAddress addr)
        {
            if (addr == null) return null;
            if (addr.IsIPv4MappedToIPv6) return addr.MapToIPv4();
            if (addr.AddressFamily == AddressFamily.InterNetworkV6 && addr.ScopeId != 0)
                return new IPAddress(addr.GetAddressBytes());
            return addr;
        }

        public static bool IsLoopbackAddress(IPAddress addr)
        {
            IPAddress norm = NormalizeAddress(addr);
            if (norm == null) return false;
            return IPAddress.IsLoopback(norm);
        }

        /// <summary>
        /// SEC-01 Zero-WAN Layer-4 Gate (raw byte CIDR validation, fail-closed):
        /// Accepts ONLY 127/8, RFC1918 (10/8, 172.16/12, 192.168/16), RFC3927 (169.254/16),
        /// ::1, fe80::/10, fc00::/7, and IPv4-mapped IPv6 equivalents.
        /// Rejects public IPv4, CGNAT 100.64/10, IPv6 GUA 2000::/3, 0.0.0.0, ::, multicast, and null.
        /// </summary>
        public static bool IsAllowedLocalPeer(IPAddress addr)
        {
            if (addr == null) return false;
            IPAddress norm = addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr;
            if (norm.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = norm.GetAddressBytes();
                if (b.Length != 4) return false;
                if (b[0] == 127) return true;                                  // 127.0.0.0/8 loopback
                if (b[0] == 10) return true;                                   // 10.0.0.0/8 RFC1918
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;      // 172.16.0.0/12 RFC1918
                if (b[0] == 192 && b[1] == 168) return true;                   // 192.168.0.0/16 RFC1918
                if (b[0] == 169 && b[1] == 254) return true;                   // 169.254.0.0/16 RFC3927 link-local
                return false;
            }
            if (norm.AddressFamily == AddressFamily.InterNetworkV6)
            {
                byte[] b = norm.GetAddressBytes();
                if (b.Length != 16) return false;
                if (IPAddress.IPv6Loopback.Equals(new IPAddress(b))) return true; // ::1
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;           // fe80::/10 link-local
                if ((b[0] & 0xFE) == 0xFC) return true;                           // fc00::/7 ULA (RFC4193)
                return false;
            }
            return false;
        }

        private static bool IsHotspotAdapter(string desc, string ip)
        {
            return desc.Contains("wi-fi direct") ||
                   desc.Contains("wifi direct") ||
                   desc.Contains("hosted network") ||
                   ip.StartsWith("192.168.137.", StringComparison.Ordinal);
        }

        private static bool IsExcludedAdapter(string desc)
        {
            // Allow Windows Mobile Hotspot (Microsoft Wi-Fi Direct Virtual Adapter) so users on
            // AP-isolated or dual-band isolated routers can connect directly PC-to-device with zero hops.
            if (desc.Contains("wi-fi direct") || desc.Contains("wifi direct") || desc.Contains("hosted network"))
                return false;

            string[] bad = new string[]
            {
                "virtual", "vmware", "hyper-v", "wsl", "vethernet",
                "wireguard", "wintun", "tailscale", "zerotier", "openvpn",
                "nordlynx", "docker", "bridge", "bluetooth", "teredo",
                "isatap", "tunnel", "utun", "tap-windows", "tap0", "tun0", "pseudo"
            };
            for (int i = 0; i < bad.Length; i++)
            {
                if (desc.Contains(bad[i])) return true;
            }
            string[] toks = desc.Split(new char[] { ' ', '-', '_', '(', ')', '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < toks.Length; i++)
            {
                if (toks[i] == "tap" || toks[i] == "tun") return true;
            }
            return false;
        }

        private static bool IsPrivateRfc1918(string ip)
        {
            if (ip.StartsWith("192.168.") || ip.StartsWith("10.")) return true;
            if (ip.StartsWith("172."))
            {
                string[] p = ip.Split('.');
                int second;
                if (p.Length == 4 && int.TryParse(p[1], out second) && second >= 16 && second <= 31) return true;
            }
            return false;
        }

        private static bool IsUsbTetheringAdapter(NetworkInterfaceType nicType, string desc, string ip)
        {
            if (nicType == NetworkInterfaceType.Wireless80211) return false;
            if (desc.Contains("wireless") || desc.Contains("wi-fi") || desc.Contains("wifi") ||
                desc.Contains("wlan") || desc.Contains("gbe") || desc.Contains("gigabit") ||
                desc.Contains("dock") || desc.Contains("802.11"))
            {
                return false;
            }
            return desc.Contains("rndis") ||
                   desc.Contains("remote ndis") ||
                   desc.Contains("usb ncm") ||
                   desc.Contains("usbncm") ||
                   desc.Contains("cdc ncm") ||
                   desc.Contains("apple mobile device ethernet") ||
                   desc.Contains("appleusbethernet") ||
                   ip.StartsWith("192.168.42.", StringComparison.Ordinal);
        }

        private static uint Ipv4ToUInt32(IPAddress addr)
        {
            byte[] b = addr.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static IPAddress UInt32ToIpv4(uint v)
        {
            return new IPAddress(new byte[]
            {
                (byte)((v >> 24) & 0xFF),
                (byte)((v >> 16) & 0xFF),
                (byte)((v >> 8) & 0xFF),
                (byte)(v & 0xFF)
            });
        }

        public bool IsUsbPeer(IPAddress addr)
        {
            IPAddress norm = NormalizeAddress(addr);
            if (norm == null || norm.AddressFamily != AddressFamily.InterNetwork) return false;
            if (norm.ToString().StartsWith("192.168.42.", StringComparison.Ordinal)) return true;
            uint ipVal = Ipv4ToUInt32(norm);
            lock (_netLock)
            {
                for (int i = 0; i < _usbSubnets.Count; i++)
                {
                    if ((ipVal & _usbSubnets[i].Item2) == _usbSubnets[i].Item1) return true;
                }
            }
            return false;
        }

        private static string NormalizeAdapterGuid(string rawId)
        {
            string s = (rawId ?? "").Trim();
            if (s.Length == 0) return "";
            if (!s.StartsWith("{", StringComparison.Ordinal)) s = "{" + s + "}";
            return s.ToUpperInvariant();
        }

        public void RefreshNetworkAddresses()
        {
            List<KeyValuePair<int, string>> ranked = new List<KeyValuePair<int, string>>();
            HashSet<string> allowedIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> usbAdapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<Tuple<uint, uint>> usbSubnets = new List<Tuple<uint, uint>>();
            List<IPAddress> beaconBcasts = new List<IPAddress>();
            HashSet<string> seenBcasts = new HashSet<string>(StringComparer.Ordinal);
            allowedIps.Add("127.0.0.1");
            allowedIps.Add("::1");
            string usb = "";
            string hotspot = "";

            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                foreach (NetworkInterface nic in nics)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    string desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                    if (IsExcludedAdapter(desc)) continue;

                    if (IsUsbTetheringAdapter(nic.NetworkInterfaceType, desc, ""))
                    {
                        string aid = NormalizeAdapterGuid(nic.Id);
                        if (aid.Length > 0) usbAdapterIds.Add(aid);
                    }

                    IPInterfaceProperties props = nic.GetIPProperties();
                    bool hasIpv4Gateway = false;
                    foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                    {
                        if (gw.Address != null && gw.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !gw.Address.Equals(IPAddress.Any))
                        {
                            hasIpv4Gateway = true;
                            break;
                        }
                    }

                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address == null) continue;
                        IPAddress norm = NormalizeAddress(ua.Address);
                        if (norm == null || !IsAllowedLocalPeer(norm)) continue;

                        string ip = norm.ToString();
                        allowedIps.Add(ip);

                        if (norm.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;

                        if (IsUsbTetheringAdapter(nic.NetworkInterfaceType, desc, ip))
                        {
                            string aid = NormalizeAdapterGuid(nic.Id);
                            if (aid.Length > 0) usbAdapterIds.Add(aid);
                            if (string.IsNullOrEmpty(usb)) usb = ip;
                            try
                            {
                                IPAddress mask = ua.IPv4Mask;
                                if (mask != null && mask.AddressFamily == AddressFamily.InterNetwork && !mask.Equals(IPAddress.Any))
                                {
                                    uint m = Ipv4ToUInt32(mask);
                                    uint net = Ipv4ToUInt32(norm) & m;
                                    usbSubnets.Add(Tuple.Create(net, m));
                                }
                            }
                            catch { }
                        }
                        else if (IsPrivateRfc1918(ip))
                        {
                            bool isHotspot = IsHotspotAdapter(desc, ip);
                            if (isHotspot && string.IsNullOrEmpty(hotspot)) hotspot = ip;

                            int score = 0;
                            if (hasIpv4Gateway) score += 100;
                            if (isHotspot) score += 40;
                            else if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                                     nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet) score += 20;
                            else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 15;
                            if (ip.StartsWith("192.168.")) score += 5;
                            ranked.Add(new KeyValuePair<int, string>(score, ip));

                            try
                            {
                                IPAddress mask = ua.IPv4Mask;
                                if (mask != null && mask.AddressFamily == AddressFamily.InterNetwork && !mask.Equals(IPAddress.Any))
                                {
                                    uint m = Ipv4ToUInt32(mask);
                                    uint bcastVal = Ipv4ToUInt32(norm) | (~m);
                                    IPAddress bcastAddr = UInt32ToIpv4(bcastVal);
                                    string bs = bcastAddr.ToString();
                                    if (seenBcasts.Add(bs)) beaconBcasts.Add(bcastAddr);
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            ranked.Sort(delegate(KeyValuePair<int, string> a, KeyValuePair<int, string> b)
            {
                return b.Key.CompareTo(a.Key);
            });

            List<string> cands = new List<string>();
            for (int i = 0; i < ranked.Count; i++)
            {
                if (!cands.Contains(ranked[i].Value)) cands.Add(ranked[i].Value);
            }

            lock (_netLock)
            {
                _allowedLocalIps = allowedIps;
                _usbAdapterIds = usbAdapterIds;
                _usbSubnets = usbSubnets;
                _beaconBroadcasts = beaconBcasts;
            }
            LanCandidates = cands;
            LanIp = cands.Count > 0 ? cands[0] : "127.0.0.1";
            UsbIp = usb;
            HotspotIp = hotspot;
            RefreshWifiInfo();
        }

        private void RefreshWifiInfo()
        {
            string ssid = "";
            string band = "";
            IntPtr h = IntPtr.Zero;
            try
            {
                uint neg;
                if (WlanOpenHandle(2, IntPtr.Zero, out neg, out h) == 0 && h != IntPtr.Zero)
                {
                    IntPtr list = IntPtr.Zero;
                    try
                    {
                        if (WlanEnumInterfaces(h, IntPtr.Zero, out list) == 0 && list != IntPtr.Zero)
                        {
                            int count = Marshal.ReadInt32(list, 0);
                            for (int i = 0; i < count; i++)
                            {
                                int off = 8 + i * 532;
                                byte[] gb = new byte[16];
                                Marshal.Copy(IntPtr.Add(list, off), gb, 0, 16);
                                Guid ifGuid = new Guid(gb);
                                int state = Marshal.ReadInt32(list, off + 528);
                                if (state != 1) continue; // wlan_interface_state_connected

                                uint sz;
                                int vt;
                                IntPtr data = IntPtr.Zero;
                                if (WlanQueryInterface(h, ref ifGuid, 7, IntPtr.Zero, out sz, out data, out vt) == 0 && data != IntPtr.Zero)
                                {
                                    try
                                    {
                                        int ssidLen = Marshal.ReadInt32(data, 520);
                                        if (ssidLen > 0 && ssidLen <= 32)
                                        {
                                            byte[] sb = new byte[ssidLen];
                                            Marshal.Copy(IntPtr.Add(data, 524), sb, 0, ssidLen);
                                            ssid = Encoding.UTF8.GetString(sb).Trim();
                                        }
                                    }
                                    finally { WlanFreeMemory(data); }
                                }

                                IntPtr chData = IntPtr.Zero;
                                if (WlanQueryInterface(h, ref ifGuid, 8, IntPtr.Zero, out sz, out chData, out vt) == 0 && chData != IntPtr.Zero)
                                {
                                    try
                                    {
                                        int ch = Marshal.ReadInt32(chData, 0);
                                        if (ch >= 1 && ch <= 14) band = "2.4 GHz";
                                        else if (ch >= 32 && ch <= 177) band = "5 GHz";
                                        else if (ch > 177) band = "6 GHz";
                                    }
                                    finally { WlanFreeMemory(chData); }
                                }

                                if (ssid.Length > 0) break;
                            }
                        }
                    }
                    finally
                    {
                        if (list != IntPtr.Zero) WlanFreeMemory(list);
                        WlanCloseHandle(h, IntPtr.Zero);
                    }
                }
            }
            catch { }
            WifiSsid = ssid;
            WifiBand = band;
        }

        private void QueryNetworkCategories(out bool anyPublic, out bool anyPrivate, out bool usbPublic)
        {
            anyPublic = false;
            anyPrivate = false;
            usbPublic = false;

            HashSet<string> usbIds;
            lock (_netLock) { usbIds = new HashSet<string>(_usbAdapterIds, StringComparer.OrdinalIgnoreCase); }

            INetworkListManager mgr = null;
            try
            {
                Type t = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
                if (t == null) return;
                mgr = Activator.CreateInstance(t) as INetworkListManager;
                if (mgr == null) return;

                try
                {
                    IEnumerable conns = mgr.GetNetworkConnections();
                    if (conns != null)
                    {
                        foreach (object obj in conns)
                        {
                            INetworkConnection conn = obj as INetworkConnection;
                            INetwork net = null;
                            try
                            {
                                if (conn == null) continue;
                                string aid = conn.GetAdapterId().ToString("B").ToUpperInvariant();
                                net = conn.GetNetwork();
                                if (net == null) continue;
                                int cat = net.GetCategory();
                                if (usbIds.Contains(aid))
                                {
                                    if (cat == 0) usbPublic = true;
                                }
                                else
                                {
                                    if (cat == 0) anyPublic = true;
                                    else anyPrivate = true;
                                }
                            }
                            catch { }
                            finally
                            {
                                if (net != null) { try { Marshal.FinalReleaseComObject(net); } catch { } }
                                if (obj != null) { try { Marshal.FinalReleaseComObject(obj); } catch { } }
                            }
                        }
                        return;
                    }
                }
                catch { }

                IEnumerable nets = mgr.GetNetworks(1);
                if (nets != null)
                {
                    foreach (object obj in nets)
                    {
                        INetwork net = obj as INetwork;
                        try
                        {
                            if (net == null) continue;
                            int cat = net.GetCategory();
                            if (cat == 0) anyPublic = true;
                            else anyPrivate = true;
                        }
                        catch { }
                        finally
                        {
                            if (obj != null) { try { Marshal.FinalReleaseComObject(obj); } catch { } }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (mgr != null) { try { Marshal.FinalReleaseComObject(mgr); } catch { } }
            }
        }

        private static bool ParseHostPort(string raw, out string hostPart, out int port, out bool hasPort)
        {
            hostPart = "";
            port = 0;
            hasPort = false;
            if (string.IsNullOrEmpty(raw)) return false;
            string s = raw.Trim();
            if (s.Length == 0 || s.Length > 255) return false;

            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c <= 0x20 || c >= 0x7F || c == '/' || c == '\\' || c == '@' || c == '?' || c == '#')
                    return false;
            }

            if (s[0] == '[')
            {
                int close = s.IndexOf(']');
                if (close <= 1) return false;
                string inner = s.Substring(1, close - 1);
                int pct = inner.IndexOf('%');
                if (pct > 0) inner = inner.Substring(0, pct);
                hostPart = inner;
                if (close + 1 < s.Length)
                {
                    if (s[close + 1] != ':') return false;
                    string pStr = s.Substring(close + 2);
                    if (pStr.Length == 0 || !int.TryParse(pStr, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                        return false;
                    hasPort = true;
                }
                return true;
            }

            int colon = s.IndexOf(':');
            if (colon >= 0)
            {
                if (s.IndexOf(':', colon + 1) >= 0) return false; // Unbracketed IPv6 or malformed multiple colons
                hostPart = s.Substring(0, colon);
                string pStr = s.Substring(colon + 1);
                if (pStr.Length == 0 || !int.TryParse(pStr, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                    return false;
                hasPort = true;
            }
            else
            {
                hostPart = s;
            }
            return hostPart.Length > 0;
        }

        /// <summary>
        /// SEC-04 DNS Rebinding Allowlist:
        /// Allows exact loopback, active local interface IPs (LAN + USB RNDIS/NCM/AppleUSBEthernet + link-local + IPv6 ULA),
        /// built-in mDNS names, and this host's own machine name (+ RFC-reserved local suffixes only).
        /// Rejects all external domains and mismatched ports.
        /// </summary>
        public bool IsAllowedHostName(string rawHost)
        {
            if (string.IsNullOrEmpty(rawHost)) return false;
            string h = rawHost.Trim().TrimEnd('.').ToLowerInvariant();
            if (h.Length == 0) return false;

            if (h == "localhost" || h == "127.0.0.1" || h == "::1") return true;

            IPAddress parsed;
            if (IPAddress.TryParse(h, out parsed))
            {
                IPAddress norm = NormalizeAddress(parsed);
                if (norm == null) return false;
                if (IsLoopbackAddress(norm)) return true;
                if (!IsAllowedLocalPeer(norm)) return false;

                string canon = norm.ToString();
                bool found;
                lock (_netLock) { found = _allowedLocalIps.Contains(canon); }
                if (found) return true;

                // Anti-self-DoS: if user just plugged in USB RNDIS/NCM < 3s ago, allow 1 on-demand NIC refresh per 2s
                long now = Stopwatch.GetTimestamp();
                long last = Interlocked.Read(ref _lastOnDemandRefreshTick);
                if ((now - last) >= 2L * Stopwatch.Frequency &&
                    Interlocked.CompareExchange(ref _lastOnDemandRefreshTick, now, last) == last)
                {
                    RefreshNetworkAddresses();
                    lock (_netLock) { found = _allowedLocalIps.Contains(canon); }
                    if (found) return true;
                }
                return false;
            }

            if (h == "secondscreen.local" || h == "second-screen.local") return true;

            string machine = (HostName ?? "").Trim().ToLowerInvariant();
            if (machine.Length > 0)
            {
                if (h == machine) return true;
                for (int i = 0; i < AllowedLocalDnsSuffixes.Length; i++)
                {
                    if (h == machine + AllowedLocalDnsSuffixes[i]) return true;
                }
            }
            return false;
        }

        public bool IsAllowedHostHeader(string hostHeader)
        {
            string hostPart;
            int port;
            bool hasPort;
            if (!ParseHostPort(hostHeader, out hostPart, out port, out hasPort)) return false;
            if (hasPort && port != _port) return false;
            return IsAllowedHostName(hostPart);
        }

        /// <summary>
        /// SEC-06 Display Plane CSWSH Origin Guard:
        /// Missing Origin header -> allowed for non-browser RFC 6455 clients (still requires L4 + Host + WS auth).
        /// Present Origin header -> MUST be strictly http://&lt;allowed-local-host&gt;:&lt;exact-bound-port&gt;.
        /// Rejects Origin: null, https://*, external domains, and mismatched ports.
        /// </summary>
        public bool IsAllowedDisplayOrigin(string originHeader)
        {
            if (originHeader == null) return true;
            string o = originHeader.Trim();
            if (o.Length == 0 || o.Equals("null", StringComparison.OrdinalIgnoreCase)) return false;
            if (!o.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;
            string authority = o.Substring(7);
            string hostPart;
            int port;
            bool hasPort;
            if (!ParseHostPort(authority, out hostPart, out port, out hasPort)) return false;
            if (!hasPort || port != _port) return false;
            return IsAllowedHostName(hostPart);
        }

        /// <summary>
        /// Zero-admin (<5ms) Windows Defender Firewall policy check directly from HKLM registry.
        /// Detects stale Action=Block rules on powershell.exe / SecondScreen.exe and missing port allow rules
        /// strictly for our bound TCP port (47890-47899).
        /// </summary>
        private void ApplyFirewallState(bool lanPublicBlocked, bool usbPublicBlocked, bool blockedPrivate, bool privateBlocked)
        {
            NetworkIsPublic = lanPublicBlocked;
            UsbNetworkIsPublic = usbPublicBlocked;
            FirewallBlocked = blockedPrivate;
            FirewallOk = !privateBlocked && !lanPublicBlocked && !usbPublicBlocked;

            if (usbPublicBlocked && !lanPublicBlocked && !privateBlocked)
                FirewallReason = "USB cable network is set to Public — click Allow Access so your USB device can connect without Wi-Fi.";
            else if (usbPublicBlocked && lanPublicBlocked && !privateBlocked)
                FirewallReason = "USB and Wi-Fi networks are set to Public — click Allow Access for USB, and switch trusted Wi-Fi to Private in Windows Settings.";
            else if (lanPublicBlocked && !privateBlocked)
                FirewallReason = "This Wi-Fi is set to Public — switch trusted home/office Wi-Fi to Private in Windows Settings so devices can connect.";
            else if (privateBlocked)
                FirewallReason = "Windows Firewall is blocking devices on your network from connecting.";
            else
                FirewallReason = "Ready";
        }

        public void RefreshFirewallStatus()
        {
            bool blockedPrivate = false;
            bool blockedPublic = false;
            bool hasAllowPrivate = false;
            bool hasAllowUsbPublic = false;
            bool anyPublic;
            bool anyPrivate;
            bool usbPublic;
            QueryNetworkCategories(out anyPublic, out anyPrivate, out usbPublic);
            bool lanPublicBlocked = anyPublic && !anyPrivate;

            try
            {
                string currentExe = "";
                try { currentExe = (Process.GetCurrentProcess().MainModule.FileName ?? "").ToLowerInvariant(); } catch { }
                bool isPowershellHost = currentExe.EndsWith("\\powershell.exe");

                using (RegistryKey rk = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules", false))
                {
                    if (rk == null)
                    {
                        ApplyFirewallState(lanPublicBlocked, usbPublic && !string.IsNullOrEmpty(UsbIp), false, false);
                        return;
                    }
                    string[] names = rk.GetValueNames();
                    for (int i = 0; i < names.Length; i++)
                    {
                        string val = rk.GetValue(names[i]) as string;
                        if (string.IsNullOrEmpty(val)) continue;
                        if (val.IndexOf("Active=TRUE", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (val.IndexOf("Dir=In", StringComparison.OrdinalIgnoreCase) < 0) continue;

                        bool isTcp = val.IndexOf("Protocol=6|", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     val.EndsWith("Protocol=6", StringComparison.OrdinalIgnoreCase) ||
                                     val.IndexOf("Protocol=", StringComparison.OrdinalIgnoreCase) < 0;
                        if (!isTcp) continue;

                        bool hasProfileField = val.IndexOf("Profile=", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool appliesPrivate = !hasProfileField || val.IndexOf("Profile=Private", StringComparison.OrdinalIgnoreCase) >= 0;
                        bool appliesPublic = !hasProfileField || val.IndexOf("Profile=Public", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!appliesPrivate && !appliesPublic) continue;

                        string appVal = ExtractRuleField(val, "|App=");
                        bool appMatchesHost = !string.IsNullOrEmpty(appVal) &&
                            (!string.IsNullOrEmpty(currentExe) && appVal.Equals(currentExe, StringComparison.OrdinalIgnoreCase));
                        bool appMatchesPs = !string.IsNullOrEmpty(appVal) &&
                            appVal.EndsWith("\\powershell.exe", StringComparison.OrdinalIgnoreCase);

                        if (val.IndexOf("Action=Block", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            bool coversOurPort = !RuleHasLocalPort(val) || RuleCoversPort(val, _port);
                            if (coversOurPort && (appMatchesHost || (isPowershellHost && appMatchesPs)))
                            {
                                if (appliesPrivate) blockedPrivate = true;
                                if (appliesPublic) blockedPublic = true;
                            }
                        }
                        else if (val.IndexOf("Action=Allow", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            bool allowsPort = RuleCoversPort(val, _port) &&
                                (string.IsNullOrEmpty(appVal) || appMatchesHost || (isPowershellHost && appMatchesPs));
                            bool allowsAppAny = (appMatchesHost || (isPowershellHost && appMatchesPs)) &&
                                val.IndexOf("LPort", StringComparison.OrdinalIgnoreCase) < 0;
                            if (appliesPrivate && (allowsPort || allowsAppAny))
                            {
                                hasAllowPrivate = true;
                            }
                            if (appliesPublic && allowsPort &&
                                (val.IndexOf("IfType=Lan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 val.IndexOf("IfType=Wired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 val.IndexOf("IfType=", StringComparison.OrdinalIgnoreCase) < 0 ||
                                 val.IndexOf("Second Screen TCP (USB Wired)", StringComparison.OrdinalIgnoreCase) >= 0))
                            {
                                hasAllowUsbPublic = true;
                            }
                        }
                    }
                }
            }
            catch
            {
                ApplyFirewallState(lanPublicBlocked, usbPublic && !string.IsNullOrEmpty(UsbIp), false, false);
                return;
            }

            bool usbPublicBlocked = usbPublic && !string.IsNullOrEmpty(UsbIp) && (!hasAllowUsbPublic || blockedPublic);
            ApplyFirewallState(lanPublicBlocked, usbPublicBlocked, blockedPrivate, blockedPrivate || !hasAllowPrivate);
        }

        private static string ExtractRuleField(string rule, string prefix)
        {
            int idx = rule.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return "";
            int start = idx + prefix.Length;
            int end = rule.IndexOf('|', start);
            string raw = end >= 0 ? rule.Substring(start, end - start) : rule.Substring(start);
            return Environment.ExpandEnvironmentVariables(raw).Trim().ToLowerInvariant();
        }

        private static bool RuleHasLocalPort(string rule)
        {
            return rule.IndexOf("|LPort=", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   rule.IndexOf("|LPort2_10=", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool MatchPortSpec(string spec, int port)
        {
            int dash = spec.IndexOf('-');
            if (dash > 0)
            {
                int lo, hi;
                if (int.TryParse(spec.Substring(0, dash), out lo) &&
                    int.TryParse(spec.Substring(dash + 1), out hi) &&
                    port >= lo && port <= hi) return true;
                return false;
            }
            int v;
            return int.TryParse(spec, out v) && v == port;
        }

        private static bool RuleCoversPort(string rule, int port)
        {
            string[] parts = rule.Split('|');
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                if (p.StartsWith("LPort=", StringComparison.OrdinalIgnoreCase))
                {
                    if (MatchPortSpec(p.Substring(6), port)) return true;
                }
                else if (p.StartsWith("LPort2_10=", StringComparison.OrdinalIgnoreCase))
                {
                    if (MatchPortSpec(p.Substring(10), port)) return true;
                }
            }
            return false;
        }

        private static string ResolveFirewallScriptPath(string baseDir)
        {
            if (string.IsNullOrEmpty(baseDir)) return null;
            try
            {
                string direct = Path.Combine(baseDir, "driver", "allow-firewall.cmd");
                if (File.Exists(direct)) return direct;
                string parent = Path.GetFullPath(Path.Combine(baseDir, "..", "driver", "allow-firewall.cmd"));
                if (File.Exists(parent)) return parent;
            }
            catch { }
            return null;
        }

        public bool FixFirewallElevated(string baseDir, out string message)
        {
            // SEC-02: Removes ONLY Private/Domain Query User Block rules for powershell.exe / SecondScreen.exe,
            // cleans duplicate Second Screen rules, adds tightly scoped LocalSubnet allow rules strictly for
            // TCP 47890-47899, UDP 47891, UDP 5353 (Profile Private,Domain) plus wired-only TCP (Profile Public),
            // and sets ONLY active USB tethering adapters to Private + metric 500 so they never disrupt Wi-Fi/LAN internet.
            // NEVER flips Public Wi-Fi or wired LAN adapters to Private and NEVER touches Port 80 or personal rules.
            if (Interlocked.CompareExchange(ref _fwFixInFlight, 1, 0) != 0)
            {
                message = "Firewall setup is already waiting for approval.";
                return false;
            }

            string tempCmd = null;
            try
            {
                string cmdPath = ResolveFirewallScriptPath(baseDir);
                if (string.IsNullOrEmpty(cmdPath))
                {
                    tempCmd = Path.Combine(Path.GetTempPath(), "SecondScreen-AllowFirewall.cmd");
                    string inlinePs =
                        "$ErrorActionPreference='SilentlyContinue'; " +
                        "Get-NetFirewallRule | Where-Object { ($_.Name -like '*Query User*powershell.exe' -or $_.Name -like '*Query User*SecondScreen.exe') -and $_.Action -eq 'Block' -and $_.Direction -eq 'Inbound' -and ($_.Profile -eq 'Private' -or $_.Profile -eq 'Domain') } | Remove-NetFirewallRule -ErrorAction SilentlyContinue; " +
                        "$key='HKLM:\\SYSTEM\\CurrentControlSet\\Services\\SharedAccess\\Parameters\\FirewallPolicy\\FirewallRules'; " +
                        "$props=Get-ItemProperty -Path $key; " +
                        "foreach($p in $props.PSObject.Properties){ if(($p.Name -like '*Query User*powershell.exe' -or $p.Name -like '*Query User*SecondScreen.exe') -and ($p.Value -is [string]) -and $p.Value -match 'Action=Block' -and ($p.Value -match 'Profile=Private' -or $p.Value -match 'Profile=Domain') -and ($p.Value -notmatch 'Profile=Public')){ Remove-ItemProperty -Path $key -Name $p.Name -ErrorAction SilentlyContinue } }; " +
                        "Get-NetFirewallRule -DisplayName 'Second Screen*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue; " +
                        "New-NetFirewallRule -DisplayName 'Second Screen TCP (LAN)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 47890-47899 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; " +
                        "New-NetFirewallRule -DisplayName 'Second Screen TCP (USB Wired)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 47890-47899 -RemoteAddress LocalSubnet -InterfaceType Wired -Profile Public | Out-Null; " +
                        "New-NetFirewallRule -DisplayName 'Second Screen Discovery UDP (LAN)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 47891 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; " +
                        "New-NetFirewallRule -DisplayName 'Second Screen mDNS UDP (LAN)' -Direction Inbound -Action Allow -Protocol UDP -LocalPort 5353 -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null; " +
                        "Get-NetAdapter | Where-Object { $_.Status -eq 'Up' -and ($_.InterfaceDescription -match 'Remote NDIS|RNDIS|USB NCM|USBNCM|CDC NCM|Apple Mobile Device Ethernet') -and ($_.InterfaceDescription -notmatch 'Wireless|Wi-Fi|WiFi|WLAN|GbE|Gigabit|Dock|802\\.11') } | ForEach-Object { Set-NetConnectionProfile -InterfaceIndex $_.ifIndex -NetworkCategory Private -ErrorAction SilentlyContinue; Set-NetIPInterface -InterfaceIndex $_.ifIndex -InterfaceMetric 500 -ErrorAction SilentlyContinue }";
                    string cmdBody =
                        "@echo off\r\nsetlocal\r\n\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -ExecutionPolicy Bypass -Command \"" +
                        inlinePs + "\" >nul 2>&1\r\nexit /b 0\r\n";
                    File.WriteAllText(tempCmd, cmdBody, new UTF8Encoding(false));
                    cmdPath = tempCmd;
                }

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                psi.Arguments = "/c \"\"" + cmdPath + "\"\"";
                psi.WorkingDirectory = Path.GetDirectoryName(cmdPath);
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                Process p = Process.Start(psi);
                if (p != null) p.WaitForExit(15000);
                RefreshNetworkAddresses();
                RefreshFirewallStatus();
                if (FirewallOk)
                {
                    message = "Network access allowed for Second Screen.";
                    return true;
                }
                if (NetworkIsPublic)
                {
                    message = "Private/Domain rules added. Switch trusted home/office Wi-Fi from Public to Private in Windows Settings so devices can connect.";
                    return true;
                }
                message = "Firewall update did not complete — check Windows prompt.";
                return false;
            }
            catch (Exception ex)
            {
                message = "Firewall setup cancelled: " + ex.Message;
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempCmd))
                {
                    try { if (File.Exists(tempCmd)) File.Delete(tempCmd); } catch { }
                }
                Interlocked.Exchange(ref _fwFixInFlight, 0);
            }
        }

        private void UsbWatcherLoop()
        {
            while (_running)
            {
                RefreshNetworkAddresses();
                RefreshFirewallStatus();
                for (int i = 0; i < 30 && _running; i++) Thread.Sleep(100);
            }
        }

        private sealed class AcceptedClientState
        {
            public TcpClient Client;
            public IPAddress RemoteAddress;
            public string RemoteIp;
            public bool IsLoopback;
        }

        private void AcceptLoopFrom(TcpListener listener)
        {
            while (_running && listener != null)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    IPEndPoint ep = null;
                    try { ep = client.Client.RemoteEndPoint as IPEndPoint; } catch { }

                    // SEC-01: Fail-closed Layer-4 gate BEFORE reading 1 byte or queuing a thread
                    if (ep == null || ep.Address == null || !IsAllowedLocalPeer(ep.Address))
                    {
                        try { client.Close(); } catch { }
                        continue;
                    }

                    IPAddress norm = NormalizeAddress(ep.Address);
                    if (norm == null)
                    {
                        try { client.Close(); } catch { }
                        continue;
                    }

                    bool isLoopback = IsLoopbackAddress(norm);
                    bool slotAcquired = false;
                    try
                    {
                        client.NoDelay = true;
                        try { client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { }
                        client.SendBufferSize = 131072;
                        client.ReceiveBufferSize = 65536;
                        try { Win32.SetHandleInformation(client.Client.Handle, 1u, 0u); } catch { }

                        if (isLoopback)
                        {
                            if (Interlocked.Increment(ref _activeLoopbackConns) > MaxConcurrentLoopbackConnections)
                            {
                                Interlocked.Decrement(ref _activeLoopbackConns);
                                try { client.Close(); } catch { }
                                continue;
                            }
                        }
                        else
                        {
                            if (Interlocked.Increment(ref _activeLanConns) > MaxConcurrentLanConnections)
                            {
                                Interlocked.Decrement(ref _activeLanConns);
                                try { client.Close(); } catch { }
                                continue;
                            }
                        }
                        slotAcquired = true;

                        AcceptedClientState st = new AcceptedClientState();
                        st.Client = client;
                        st.RemoteAddress = norm;
                        st.RemoteIp = norm.ToString();
                        st.IsLoopback = isLoopback;

                        if (!ThreadPool.QueueUserWorkItem(delegate(object obj) { HandleClient((AcceptedClientState)obj); }, st))
                        {
                            slotAcquired = false;
                            if (isLoopback) Interlocked.Decrement(ref _activeLoopbackConns);
                            else Interlocked.Decrement(ref _activeLanConns);
                            try { client.Close(); } catch { }
                        }
                    }
                    catch
                    {
                        if (slotAcquired)
                        {
                            if (isLoopback) Interlocked.Decrement(ref _activeLoopbackConns);
                            else Interlocked.Decrement(ref _activeLanConns);
                        }
                        try { client.Close(); } catch { }
                    }
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(20);
                }
            }
        }

        private static string GetStatusText(int status)
        {
            if (status == 200) return "OK";
            if (status == 400) return "Bad Request";
            if (status == 403) return "Forbidden";
            if (status == 404) return "Not Found";
            if (status == 405) return "Method Not Allowed";
            if (status == 413) return "Payload Too Large";
            if (status == 429) return "Too Many Requests";
            return "Internal Server Error";
        }

        private static void WriteHttpResponse(NetworkStream ns, int status, string contentType, byte[] body)
        {
            byte[] outBytes = body ?? new byte[0];
            string ctype = string.IsNullOrEmpty(contentType) ? "application/octet-stream" : contentType;
            string hOut = string.Format(
                CultureInfo.InvariantCulture,
                "HTTP/1.1 {0} {1}\r\n" +
                "Content-Type: {2}\r\n" +
                "Content-Length: {3}\r\n" +
                "Cache-Control: no-store\r\n" +
                "Content-Security-Policy: {4}\r\n" +
                "X-Frame-Options: DENY\r\n" +
                "X-Content-Type-Options: nosniff\r\n" +
                "Referrer-Policy: no-referrer\r\n" +
                "Connection: close\r\n\r\n",
                status, GetStatusText(status), ctype, outBytes.Length, CspHeaderValue);
            byte[] hb = Encoding.ASCII.GetBytes(hOut);
            ns.Write(hb, 0, hb.Length);
            if (outBytes.Length > 0) ns.Write(outBytes, 0, outBytes.Length);
        }

        private void HandleClient(AcceptedClientState st)
        {
            TcpClient client = st.Client;
            bool keepOpenForWs = false;
            NetworkStream ns = null;
            try
            {
                ns = client.GetStream();
                const int HandshakeDeadlineMs = 10000;
                Stopwatch reqSw = Stopwatch.StartNew();
                ns.ReadTimeout = HandshakeDeadlineMs;

                byte[] hdrBuf = new byte[MaxHttpHeaderBytes];
                int total = 0;
                int hdrEnd = -1;
                while (total < hdrBuf.Length)
                {
                    int rem = HandshakeDeadlineMs - (int)reqSw.ElapsedMilliseconds;
                    if (rem <= 0) return;
                    ns.ReadTimeout = rem;
                    int r = ns.Read(hdrBuf, total, hdrBuf.Length - total);
                    if (r <= 0) return;
                    total += r;
                    hdrEnd = FindHeaderEnd(hdrBuf, total);
                    if (hdrEnd >= 0) break;
                }
                if (hdrEnd < 0)
                {
                    WriteHttpResponse(ns, 400, "application/json; charset=utf-8",
                        Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Request headers too large or malformed\"}"));
                    return;
                }

                string hdrStr = Encoding.ASCII.GetString(hdrBuf, 0, hdrEnd);
                string[] lines = hdrStr.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return;
                string[] reqLine = lines[0].Split(' ');
                if (reqLine.Length < 2) return;

                HttpRequest req = new HttpRequest();
                req.Method = reqLine[0].ToUpperInvariant();
                req.RemoteIp = st.RemoteIp;
                req.RemoteAddress = st.RemoteAddress;
                req.IsLoopback = st.IsLoopback;

                string rawPath = reqLine[1];
                int qIdx = rawPath.IndexOf('?');
                if (qIdx >= 0)
                {
                    req.Path = rawPath.Substring(0, qIdx);
                    req.Query = rawPath.Substring(qIdx + 1);
                }
                else
                {
                    req.Path = rawPath;
                    req.Query = "";
                }

                bool seenHost = false;
                string firstContentLength = null;
                for (int i = 1; i < lines.Length; i++)
                {
                    int col = lines[i].IndexOf(':');
                    if (col > 0)
                    {
                        string k = lines[i].Substring(0, col).Trim();
                        string v = lines[i].Substring(col + 1).Trim();
                        if (k.Equals("Host", StringComparison.OrdinalIgnoreCase))
                        {
                            if (seenHost)
                            {
                                WriteHttpResponse(ns, 400, "application/json; charset=utf-8",
                                    Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Duplicate Host header\"}"));
                                return;
                            }
                            seenHost = true;
                        }
                        else if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        {
                            if (firstContentLength != null && !firstContentLength.Equals(v, StringComparison.Ordinal))
                            {
                                WriteHttpResponse(ns, 400, "application/json; charset=utf-8",
                                    Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Conflicting Content-Length header\"}"));
                                return;
                            }
                            firstContentLength = v;
                        }
                        req.Headers[k] = v;
                    }
                }

                // SEC-04: DNS Rebinding Host Header Allowlist (applies to ALL HTTP & WebSocket requests)
                string hostHdr;
                if (!req.Headers.TryGetValue("Host", out hostHdr) || !IsAllowedHostHeader(hostHdr))
                {
                    WriteHttpResponse(ns, 403, "application/json; charset=utf-8",
                        Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Forbidden: invalid Host header\"}"));
                    return;
                }

                // WebSocket Upgrade (RFC 6455) with pre-upgrade authorization & Origin CSWSH check
                string upgrade;
                string wsKey;
                if (req.Method == "GET" &&
                    req.Headers.TryGetValue("Upgrade", out upgrade) &&
                    upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase) &&
                    req.Headers.TryGetValue("Sec-WebSocket-Key", out wsKey) &&
                    !string.IsNullOrEmpty(wsKey.Trim()))
                {
                    if (_wsAuthHandler != null && !_wsAuthHandler(req))
                    {
                        WriteHttpResponse(ns, 403, "application/json; charset=utf-8",
                            Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Forbidden\"}"));
                        return;
                    }
                    string accept;
                    using (SHA1 sha = SHA1.Create())
                    {
                        byte[] h = sha.ComputeHash(Encoding.ASCII.GetBytes(wsKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
                        accept = Convert.ToBase64String(h);
                    }
                    string resp = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
                    byte[] rb = Encoding.ASCII.GetBytes(resp);
                    ns.Write(rb, 0, rb.Length);
                    // SEC-09: Keep 10s read timeout until handler authenticates the session (then upgrades to Timeout.Infinite)
                    ns.ReadTimeout = 10000;
                    keepOpenForWs = true;
                    WsConnection ws = new WsConnection(client, ns, st.RemoteAddress, st.RemoteIp, st.IsLoopback);
                    ws.SetReadTimeout(10000);
                    _wsHandler(req.Path, req.Query, ws);
                    return;
                }

                // SEC-09: Strict Content-Length validation (bounded to 256 KB)
                int contentLen = 0;
                string clStr;
                if (req.Headers.TryGetValue("Content-Length", out clStr))
                {
                    if (!int.TryParse(clStr.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out contentLen) || contentLen < 0)
                    {
                        WriteHttpResponse(ns, 400, "application/json; charset=utf-8",
                            Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Invalid Content-Length\"}"));
                        return;
                    }
                    if (contentLen > MaxHttpBodyBytes)
                    {
                        WriteHttpResponse(ns, 413, "application/json; charset=utf-8",
                            Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Request body too large\"}"));
                        return;
                    }
                }

                if (contentLen > 0)
                {
                    byte[] body = new byte[contentLen];
                    int bodyStart = hdrEnd + 4;
                    int already = Math.Min(contentLen, Math.Max(0, total - bodyStart));
                    if (already > 0) Buffer.BlockCopy(hdrBuf, bodyStart, body, 0, already);
                    int got = already;
                    while (got < contentLen)
                    {
                        int rem = HandshakeDeadlineMs - (int)reqSw.ElapsedMilliseconds;
                        if (rem <= 0)
                        {
                            WriteHttpResponse(ns, 408, "application/json; charset=utf-8",
                                Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Request timeout\"}"));
                            return;
                        }
                        ns.ReadTimeout = rem;
                        int r = ns.Read(body, got, contentLen - got);
                        if (r <= 0)
                        {
                            WriteHttpResponse(ns, 400, "application/json; charset=utf-8",
                                Encoding.UTF8.GetBytes("{\"ok\":false,\"message\":\"Incomplete request body\"}"));
                            return;
                        }
                        got += r;
                    }
                    req.Body = body;
                }

                Tuple<int, string, byte[]> res = _httpHandler(req, req.Body);
                WriteHttpResponse(ns, res.Item1, res.Item2, res.Item3);
            }
            catch { }
            finally
            {
                if (st.IsLoopback) Interlocked.Decrement(ref _activeLoopbackConns);
                else Interlocked.Decrement(ref _activeLanConns);

                if (!keepOpenForWs)
                {
                    try { if (ns != null) ns.Close(); } catch { }
                    try { client.Close(); } catch { }
                }
            }
        }

        private static int FindHeaderEnd(byte[] b, int len)
        {
            for (int i = 0; i <= len - 4; i++)
            {
                if (b[i] == 13 && b[i + 1] == 10 && b[i + 2] == 13 && b[i + 3] == 10) return i;
            }
            return -1;
        }

        // Lightweight RFC 6762 mDNS Responder answering A-record queries for "secondscreen.local" and "second-screen.local"
        private void MdnsLoop()
        {
            try
            {
                _mdnsUdp = new UdpClient();
                try { Win32.SetHandleInformation(_mdnsUdp.Client.Handle, 1u, 0u); } catch { }
                _mdnsUdp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _mdnsUdp.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));

                IPAddress mcastGroup = IPAddress.Parse("224.0.0.251");
                IPAddress lanAddr;
                if (IPAddress.TryParse(LanIp, out lanAddr) && lanAddr.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(lanAddr))
                {
                    try
                    {
                        _mdnsUdp.JoinMulticastGroup(mcastGroup, lanAddr);
                        _mdnsUdp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, lanAddr.GetAddressBytes());
                    }
                    catch
                    {
                        _mdnsUdp.JoinMulticastGroup(mcastGroup);
                    }
                }
                else
                {
                    _mdnsUdp.JoinMulticastGroup(mcastGroup);
                }
                _mdnsUdp.Client.ReceiveTimeout = 1000;

                IPEndPoint mcast = new IPEndPoint(mcastGroup, 5353);
                while (_running)
                {
                    try
                    {
                        IPEndPoint src = new IPEndPoint(IPAddress.Any, 0);
                        byte[] pkt = _mdnsUdp.Receive(ref src);
                        // SEC-01: Ignore any mDNS packet not originating from a local peer
                        if (src == null || src.Address == null || !IsAllowedLocalPeer(src.Address)) continue;
                        if (pkt != null && pkt.Length > 12 && (pkt[2] & 0x80) == 0)
                        {
                            string s = Encoding.ASCII.GetString(pkt).ToLowerInvariant();
                            if (s.Contains("local"))
                            {
                                if (s.Contains("second-screen"))
                                {
                                    byte[] resp = BuildMdnsARecord("second-screen", LanIp);
                                    if (resp != null) _mdnsUdp.Send(resp, resp.Length, mcast);
                                }
                                else if (s.Contains("secondscreen"))
                                {
                                    byte[] resp = BuildMdnsARecord("secondscreen", LanIp);
                                    if (resp != null) _mdnsUdp.Send(resp, resp.Length, mcast);
                                }
                            }
                        }
                    }
                    catch (SocketException) { }
                }
            }
            catch { }
        }

        private static byte[] BuildMdnsARecord(string host, string ipStr)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(ipStr, out ip)) return null;
            byte[] ipb = ip.GetAddressBytes();
            if (ipb.Length != 4) return null;

            using (MemoryStream ms = new MemoryStream())
            {
                // DNS Header: ID=0, Flags=0x8400 (Response, Authoritative), QD=0, AN=1, NS=0, AR=0
                ms.Write(new byte[] { 0, 0, 0x84, 0x00, 0, 0, 0, 1, 0, 0, 0, 0 }, 0, 12);
                byte[] hb = Encoding.ASCII.GetBytes(host);
                ms.WriteByte((byte)hb.Length); ms.Write(hb, 0, hb.Length);
                byte[] lb = Encoding.ASCII.GetBytes("local");
                ms.WriteByte((byte)lb.Length); ms.Write(lb, 0, lb.Length);
                ms.WriteByte(0);
                // Type A (1), Class IN + CacheFlush (0x8001), TTL=120, RDLength=4
                ms.Write(new byte[] { 0, 1, 0x80, 0x01, 0, 0, 0, 120, 0, 4 }, 0, 10);
                ms.Write(ipb, 0, 4);
                return ms.ToArray();
            }
        }

        // UDP LAN Discovery Beacon on port 47891 (SEC-01: directed RFC1918 subnet broadcasts ONLY; zero tokens/PINs)
        private void BeaconLoop()
        {
            try
            {
                _beaconUdp = new UdpClient();
                try { Win32.SetHandleInformation(_beaconUdp.Client.Handle, 1u, 0u); } catch { }
                _beaconUdp.EnableBroadcast = true;
                while (_running)
                {
                    try
                    {
                        List<IPAddress> targets;
                        lock (_netLock) { targets = new List<IPAddress>(_beaconBroadcasts); }
                        if (targets.Count > 0)
                        {
                            string msg = string.Format(
                                CultureInfo.InvariantCulture,
                                "{{\"service\":\"second-screen\",\"host\":\"{0}\",\"ip\":\"{1}\",\"port\":{2}}}",
                                (HostName ?? "").Replace("\\", "").Replace("\"", ""), LanIp, _port);
                            byte[] b = Encoding.UTF8.GetBytes(msg);
                            for (int i = 0; i < targets.Count; i++)
                            {
                                try { _beaconUdp.Send(b, b.Length, new IPEndPoint(targets[i], DiscoveryPort)); } catch { }
                            }
                        }
                    }
                    catch { }
                    for (int i = 0; i < 25 && _running; i++) Thread.Sleep(100);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            try { if (_listenerV6 != null) _listenerV6.Stop(); } catch { }
            try { if (_mdnsUdp != null) _mdnsUdp.Close(); } catch { }
            try { if (_beaconUdp != null) _beaconUdp.Close(); } catch { }
        }
    }
}
