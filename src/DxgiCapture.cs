// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SecondScreen
{
    internal sealed class CapturedFrame
    {
        public byte[] Bgra;
        public int Width;
        public int Height;
        public int Stride;
        public List<Win32.RECT> DirtyRects = new List<Win32.RECT>();
        public bool FullFrame;
        public bool Changed;
        public bool PixelsChanged;
        public bool CursorChanged;
        public int CursorX;
        public int CursorY;
        public bool CursorVisible;
    }

    internal sealed class DxgiCapture : IDisposable
    {
        private static readonly Guid IID_IDXGIFactory1    = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        private static readonly Guid IID_IDXGIOutput1     = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        private static readonly Guid IID_ID3D11Texture2D  = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        private static readonly Guid IID_ID3D10Multithread = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0");

        private const int DXGI_ERROR_NOT_FOUND    = unchecked((int)0x887A0002);
        private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        private const uint SRCCOPY = 0x00CC0020u;
        private const uint D3D11_CREATE_DEVICE_VIDEO_BGRA = 0x820u;

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter, int driverType, IntPtr software, uint flags,
            IntPtr pFeatureLevels, uint featureLevels, uint sdkVersion,
            out IntPtr ppDevice, out int pFeatureLevel, out IntPtr ppImmediateContext);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_ADAPTER_DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow;
            public int LuidHigh;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DXGI_OUTPUT_DESC
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            public Win32.RECT DesktopCoordinates;
            public int AttachedToDesktop;
            public uint Rotation;
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
            public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_BOX
        {
            public uint left, top, front, right, bottom, back;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_OUTDUPL_POINTER_POSITION
        {
            public Win32.POINT Position;
            public int Visible;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DXGI_OUTDUPL_FRAME_INFO
        {
            public long LastPresentTime;
            public long LastMouseUpdateTime;
            public uint AccumulatedFrames;
            public int RectsCoalesced;
            public int ProtectedContentMaskedOut;
            public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
            public uint TotalMetadataBufferSize;
            public uint PointerShapeBufferSize;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QiDel(IntPtr self, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint RelDel(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumAdapters1Del(IntPtr factory, uint idx, out IntPtr adapter);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAdapterDesc1Del(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetMultithreadProtectedDel(IntPtr mt, int bProtect);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumOutputsDel(IntPtr adapter, uint idx, out IntPtr output);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetOutputDescDel(IntPtr output, out DXGI_OUTPUT_DESC desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateOutputDel(IntPtr output1, IntPtr device, out IntPtr dupl);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTex2DDel(IntPtr device, ref D3D11_TEXTURE2D_DESC desc, IntPtr initData, out IntPtr tex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void GetTexDescDel(IntPtr tex, out D3D11_TEXTURE2D_DESC desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireNextFrameDel(IntPtr dupl, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDirtyRectsDel(IntPtr dupl, uint bufSize, IntPtr buf, out uint reqSize);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMoveRectsDel(IntPtr dupl, uint bufSize, IntPtr buf, out uint reqSize);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseFrameDel(IntPtr dupl);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopySubresourceRegionDel(IntPtr ctx, IntPtr dst, uint dstSub, uint dstX, uint dstY, uint dstZ, IntPtr src, uint srcSub, ref D3D11_BOX srcBox);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDel(IntPtr ctx, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapDel(IntPtr ctx, IntPtr res, uint sub, uint mapType, uint mapFlags, out D3D11_MAPPED_SUBRESOURCE mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapDel(IntPtr ctx, IntPtr res, uint sub);

        private string _targetGdi;
        private string _resolvedGdi;
        private IntPtr _device = IntPtr.Zero;
        private IntPtr _context = IntPtr.Zero;
        private IntPtr _dupl = IntPtr.Zero;
        private IntPtr _staging = IntPtr.Zero;
        private IntPtr _gpuLastTex = IntPtr.Zero;
        private uint _adapterLuidLow = 0;
        private int _adapterLuidHigh = 0;
        private bool _deviceHasVideoSupport = false;
        private bool _cpuFrameFresh = false;

        // Cached COM delegates (zero per-frame Marshal.GetDelegateForFunctionPointer overhead)
        private AcquireNextFrameDel _fnAcquire;
        private GetDirtyRectsDel _fnGetDirty;
        private GetMoveRectsDel _fnGetMove;
        private ReleaseFrameDel _fnReleaseFrame;
        private CopySubresourceRegionDel _fnCopySub;
        private CopyResourceDel _fnCopyRes;
        private MapDel _fnMap;
        private UnmapDel _fnUnmap;

        // Reusable per-monitor GDI DIBSection (only created if GDI fallback is needed)
        private IntPtr _gdiMemDc = IntPtr.Zero;
        private IntPtr _gdiDib = IntPtr.Zero;
        private IntPtr _gdiOldBmp = IntPtr.Zero;
        private IntPtr _gdiBits = IntPtr.Zero;
        private int _gdiDibW = 0;
        private int _gdiDibH = 0;

        private int _width, _height, _texWidth, _texHeight;
        private uint _rotation = 1; // 1=0°, 2=90°, 3=180°, 4=270°
        private Win32.RECT _bounds;
        private byte[] _frameBuf;
        private byte[] _prevGdiBuf;
        private IntPtr _dirtyBuf = IntPtr.Zero;
        private int _dirtyBufSize = 0;
        private bool _usingGdiFallback = false;
        private bool _hasValidFrame = false;
        private bool _forceFullNext = true;
        private bool _lastSoftwareFlip180 = false;
        private long _initBlackGuardUntilTick = 0;
        private long _nextDxgiRetryTick = 0;
        private int _lastCursorX = -1, _lastCursorY = -1;
        private bool _lastCursorVisible = false;
        private bool _dxgiPointerHidden = false;
        private int _lastWin32CursorX = int.MinValue, _lastWin32CursorY = int.MinValue;

        public volatile bool SoftwareFlip180 = false;
        public int Width { get { return _width; } }
        public int Height { get { return _height; } }
        public Win32.RECT Bounds { get { return _bounds; } }
        public bool UsingGdiFallback { get { return _usingGdiFallback; } }
        public bool HasValidFrame { get { return _hasValidFrame; } }
        public IntPtr D3DDevice { get { return _device; } }
        public IntPtr D3DContext { get { return _context; } }
        public uint AdapterLuidLow { get { return _adapterLuidLow; } }
        public int AdapterLuidHigh { get { return _adapterLuidHigh; } }
        public bool CanZeroCopyGpu
        {
            get
            {
                uint er = EffectiveRotation();
                return _deviceHasVideoSupport && _device != IntPtr.Zero && _context != IntPtr.Zero &&
                       !_usingGdiFallback && (er == 0 || er == 1) && _texWidth == _width && _texHeight == _height;
            }
        }
        public string CaptureEngineName { get { return _usingGdiFallback ? "GDI-Delta" : "DXGI-1.2"; } }
        public double LastCopyMs { get; private set; }

        private uint EffectiveRotation()
        {
            return (SoftwareFlip180 && (_rotation == 0 || _rotation == 1)) ? 3u : _rotation;
        }

        private void ResetAcquireState()
        {
            _hasValidFrame = false;
            _cpuFrameFresh = false;
            _forceFullNext = true;
            _dxgiPointerHidden = false;
            _lastWin32CursorX = int.MinValue;
            _lastWin32CursorY = int.MinValue;
            _initBlackGuardUntilTick = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 2);
        }

        private static bool IsFrameMostlyBlack(byte[] bgra, int w, int h)
        {
            if (bgra == null || w <= 0 || h <= 0) return true;
            int stepX = Math.Max(8, w / 32);
            int stepY = Math.Max(8, h / 18);
            int total = 0, nonBlack = 0, stride = w * 4;
            for (int y = stepY / 2; y < h; y += stepY)
            {
                int rowOff = y * stride;
                for (int x = stepX / 2; x < w; x += stepX)
                {
                    int off = rowOff + x * 4;
                    if (off + 2 < bgra.Length)
                    {
                        total++;
                        if (bgra[off] > 12 || bgra[off + 1] > 12 || bgra[off + 2] > 12) nonBlack++;
                    }
                }
            }
            return total == 0 || (nonBlack * 10 < total);
        }

        private static T Vt<T>(IntPtr comPtr, int index) where T : class
        {
            IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, index * IntPtr.Size), typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr ptr)
        {
            if (ptr != IntPtr.Zero)
            {
                try { Vt<RelDel>(ptr, 2)(ptr); } catch { }
                ptr = IntPtr.Zero;
            }
        }

        private static void EnsureThreadPerMonitorDpi()
        {
            try { Win32.SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }
        }

        public void Release()
        {
            ReleaseDxgi();
            ReleaseGdiDib();
            _usingGdiFallback = false;
            _hasValidFrame = false;
            _prevGdiBuf = null;
        }

        public bool Initialize(string gdiDeviceName)
        {
            EnsureThreadPerMonitorDpi();
            ReleaseDxgi();
            ReleaseGdiDib();
            _targetGdi = gdiDeviceName;
            _resolvedGdi = gdiDeviceName;
            ResetAcquireState();

            if (TryInitDxgi(gdiDeviceName))
            {
                _usingGdiFallback = false;
                _nextDxgiRetryTick = 0;
                return true;
            }
            if (TryInitGdiBounds(gdiDeviceName))
            {
                _usingGdiFallback = true;
                _nextDxgiRetryTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Refreshes physical desktop bounds after DisplayTopology moves a monitor without triggering ACCESS_LOST.
        /// </summary>
        public void RefreshBounds()
        {
            EnsureThreadPerMonitorDpi();
            string target = !string.IsNullOrEmpty(_resolvedGdi) ? _resolvedGdi : _targetGdi;
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hm, IntPtr hdc, ref Win32.RECT rc, IntPtr data)
            {
                Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
                mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                if (Win32.GetMonitorInfoW(hm, ref mi))
                {
                    if (string.IsNullOrEmpty(target)
                        ? ((mi.dwFlags & 1) != 0)
                        : string.Equals(mi.szDevice, target, StringComparison.OrdinalIgnoreCase))
                    {
                        _bounds = mi.rcMonitor;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
        }

        private bool TryInitDxgi(string gdiDeviceName)
        {
            IntPtr factory = IntPtr.Zero;
            try
            {
                Guid fg = IID_IDXGIFactory1;
                if (CreateDXGIFactory1(ref fg, out factory) != 0 || factory == IntPtr.Zero) return false;
                EnumAdapters1Del enumAdapters = Vt<EnumAdapters1Del>(factory, 12);

                for (uint ai = 0; ; ai++)
                {
                    IntPtr adapter;
                    int hrA = enumAdapters(factory, ai, out adapter);
                    if (hrA == DXGI_ERROR_NOT_FOUND || hrA != 0 || adapter == IntPtr.Zero) break;

                    try
                    {
                        EnumOutputsDel enumOutputs = Vt<EnumOutputsDel>(adapter, 7);
                        for (uint oi = 0; ; oi++)
                        {
                            IntPtr output;
                            int hrO = enumOutputs(adapter, oi, out output);
                            if (hrO == DXGI_ERROR_NOT_FOUND || hrO != 0 || output == IntPtr.Zero) break;

                            try
                            {
                                DXGI_OUTPUT_DESC desc;
                                if (Vt<GetOutputDescDel>(output, 7)(output, out desc) != 0 || desc.AttachedToDesktop == 0) continue;
                                bool match = string.IsNullOrEmpty(gdiDeviceName) ||
                                    string.Equals(desc.DeviceName, gdiDeviceName, StringComparison.OrdinalIgnoreCase);
                                if (!match) continue;

                                int featLvl;
                                IntPtr dev, ctx;
                                bool hasVid = true;
                                int hrDev = D3D11CreateDevice(adapter, 0, IntPtr.Zero, D3D11_CREATE_DEVICE_VIDEO_BGRA, IntPtr.Zero, 0, 7, out dev, out featLvl, out ctx);
                                if (hrDev != 0 || dev == IntPtr.Zero)
                                {
                                    hasVid = false;
                                    if (D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out dev, out featLvl, out ctx) != 0 || dev == IntPtr.Zero)
                                        continue;
                                }
                                if (hasVid)
                                {
                                    IntPtr mtPtr;
                                    Guid gMt = IID_ID3D10Multithread;
                                    if (Vt<QiDel>(dev, 0)(dev, ref gMt, out mtPtr) == 0 && mtPtr != IntPtr.Zero)
                                    {
                                        Vt<SetMultithreadProtectedDel>(mtPtr, 5)(mtPtr, 1);
                                        SafeRelease(ref mtPtr);
                                    }
                                }

                                DXGI_ADAPTER_DESC1 adDesc = new DXGI_ADAPTER_DESC1();
                                Vt<GetAdapterDesc1Del>(adapter, 10)(adapter, out adDesc);

                                IntPtr output1 = IntPtr.Zero;
                                Guid gOut1 = IID_IDXGIOutput1;
                                if (Vt<QiDel>(output, 0)(output, ref gOut1, out output1) != 0 || output1 == IntPtr.Zero)
                                {
                                    SafeRelease(ref ctx); SafeRelease(ref dev);
                                    continue;
                                }

                                IntPtr dupl = IntPtr.Zero;
                                int hrDup = Vt<DuplicateOutputDel>(output1, 22)(output1, dev, out dupl);
                                SafeRelease(ref output1);
                                if (hrDup != 0 || dupl == IntPtr.Zero)
                                {
                                    SafeRelease(ref ctx); SafeRelease(ref dev);
                                    continue;
                                }

                                int w = desc.DesktopCoordinates.Width;
                                int h = desc.DesktopCoordinates.Height;
                                if (w <= 0 || h <= 0)
                                {
                                    SafeRelease(ref dupl); SafeRelease(ref ctx); SafeRelease(ref dev);
                                    continue;
                                }

                                uint rot = desc.Rotation;
                                if (rot < 1 || rot > 4) rot = 1;
                                int texW = (rot == 2 || rot == 4) ? h : w;
                                int texH = (rot == 2 || rot == 4) ? w : h;

                                IntPtr staging = CreateStagingTexture(dev, texW, texH);
                                if (staging == IntPtr.Zero)
                                {
                                    SafeRelease(ref dupl); SafeRelease(ref ctx); SafeRelease(ref dev);
                                    continue;
                                }

                                _device = dev;
                                _context = ctx;
                                _dupl = dupl;
                                _staging = staging;
                                _gpuLastTex = hasVid ? CreateDefaultGpuTexture(dev, texW, texH) : IntPtr.Zero;
                                _adapterLuidLow = adDesc.LuidLow;
                                _adapterLuidHigh = adDesc.LuidHigh;
                                _deviceHasVideoSupport = hasVid;
                                _resolvedGdi = desc.DeviceName;
                                _bounds = desc.DesktopCoordinates;
                                _width = w;
                                _height = h;
                                _texWidth = texW;
                                _texHeight = texH;
                                _rotation = rot;

                                // Cache hot-path COM delegates once
                                _fnAcquire      = Vt<AcquireNextFrameDel>(_dupl, 8);
                                _fnGetDirty     = Vt<GetDirtyRectsDel>(_dupl, 9);
                                _fnGetMove      = Vt<GetMoveRectsDel>(_dupl, 10);
                                _fnReleaseFrame = Vt<ReleaseFrameDel>(_dupl, 14);
                                _fnCopySub      = Vt<CopySubresourceRegionDel>(_context, 46);
                                _fnCopyRes      = Vt<CopyResourceDel>(_context, 47);
                                _fnMap          = Vt<MapDel>(_context, 14);
                                _fnUnmap        = Vt<UnmapDel>(_context, 15);

                                EnsureFrameBuffer(w, h);
                                return true;
                            }
                            finally { SafeRelease(ref output); }
                        }
                    }
                    finally { SafeRelease(ref adapter); }
                }
                return false;
            }
            catch { return false; }
            finally { SafeRelease(ref factory); }
        }

        private bool TryInitGdiBounds(string gdiDeviceName)
        {
            bool found = false;
            Win32.RECT rcFound = new Win32.RECT(0, 0, 1920, 1080);
            string foundDev = gdiDeviceName;
            Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hm, IntPtr hdc, ref Win32.RECT rc, IntPtr data)
            {
                Win32.MONITORINFOEX mi = new Win32.MONITORINFOEX();
                mi.cbSize = (uint)Marshal.SizeOf(typeof(Win32.MONITORINFOEX));
                if (Win32.GetMonitorInfoW(hm, ref mi))
                {
                    bool match = string.IsNullOrEmpty(gdiDeviceName)
                        ? ((mi.dwFlags & 1) != 0)
                        : string.Equals(mi.szDevice, gdiDeviceName, StringComparison.OrdinalIgnoreCase);
                    if (match)
                    {
                        rcFound = mi.rcMonitor;
                        foundDev = mi.szDevice;
                        found = true;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);

            if (!found) return false;
            _resolvedGdi = foundDev;
            _bounds = rcFound;
            _width = rcFound.Width;
            _height = rcFound.Height;
            _texWidth = _width;
            _texHeight = _height;
            _rotation = 1;
            EnsureFrameBuffer(_width, _height);
            return _width > 0 && _height > 0;
        }

        private void EnsureFrameBuffer(int w, int h)
        {
            int sz = w * h * 4;
            if (_frameBuf == null || _frameBuf.Length != sz)
            {
                _frameBuf = new byte[sz];
                _prevGdiBuf = null;
                _hasValidFrame = false;
            }
        }

        public bool Capture(int timeoutMs, CapturedFrame target, bool forceFull)
        {
            return CaptureInternal(timeoutMs, target, forceFull, null);
        }

        /// <summary>
        /// Acquires the next DXGI desktop frame and invokes onGpuTexture directly with the live GPU ID3D11Texture2D
        /// (zero CPU staging copy / zero 8-10 MB RAM readback!). If onGpuTexture returns false or zero-copy is
        /// unavailable (e.g., rotated/GDI fallback/first-frame black guard), falls through transparently to CPU readback.
        /// </summary>
        public bool CaptureWithGpuHook(int timeoutMs, CapturedFrame target, bool forceFull, Func<IntPtr, bool> onGpuTexture)
        {
            return CaptureInternal(timeoutMs, target, forceFull, onGpuTexture);
        }

        private unsafe bool CaptureInternal(int timeoutMs, CapturedFrame target, bool forceFull, Func<IntPtr, bool> onGpuTexture)
        {
            bool flipNow = SoftwareFlip180;
            if (flipNow != _lastSoftwareFlip180)
            {
                _lastSoftwareFlip180 = flipNow;
                _prevGdiBuf = null;
                ResetAcquireState();
            }

            long nowTick = Stopwatch.GetTimestamp();
            target.DirtyRects.Clear();
            target.Changed = false;
            target.PixelsChanged = false;
            target.CursorChanged = false;
            target.FullFrame = forceFull || _forceFullNext || (onGpuTexture == null && !_cpuFrameFresh);
            target.Width = _width;
            target.Height = _height;
            target.Stride = _width * 4;
            target.Bgra = _frameBuf;

            // Re-acquire zero-copy DXGI after transient UAC / Win+L secure desktop fallback
            if (_usingGdiFallback && _nextDxgiRetryTick != 0 && nowTick >= _nextDxgiRetryTick)
            {
                _nextDxgiRetryTick = nowTick + (Stopwatch.Frequency * 3 / 2);
                if (TryInitDxgi(_targetGdi))
                {
                    _usingGdiFallback = false;
                    _nextDxgiRetryTick = 0;
                    ResetAcquireState();
                    target.FullFrame = true;
                    target.Width = _width;
                    target.Height = _height;
                    target.Stride = _width * 4;
                    target.Bgra = _frameBuf;
                }
            }

            if (_dupl == IntPtr.Zero && !_usingGdiFallback)
            {
                if (!TryInitDxgi(_targetGdi))
                {
                    if (TryInitGdiBounds(_targetGdi))
                    {
                        _usingGdiFallback = true;
                        _nextDxgiRetryTick = nowTick + Stopwatch.Frequency;
                    }
                    else return false;
                }
                else
                {
                    ResetAcquireState();
                    target.FullFrame = true;
                    target.Width = _width;
                    target.Height = _height;
                    target.Stride = _width * 4;
                    target.Bgra = _frameBuf;
                }
            }

            if (_usingGdiFallback || _dupl == IntPtr.Zero)
                return CapturePerMonitorGdi(target);

            DXGI_OUTDUPL_FRAME_INFO info;
            IntPtr desktopRes = IntPtr.Zero;
            // On the very first frame before DXGI has delivered a valid texture, give DWM up to 60ms
            // to hand over the zero-copy surface instead of immediately stalling in GDI fallback.
            uint waitMs = (target.FullFrame && !_hasValidFrame) ? (uint)Math.Max(timeoutMs, 60) : (uint)timeoutMs;
            int hr = _fnAcquire(_dupl, waitMs, out info, out desktopRes);

            if (hr == DXGI_ERROR_WAIT_TIMEOUT)
            {
                UpdateCursorFromWin32(target);
                if (target.FullFrame && _frameBuf != null)
                {
                    // Fast zero-stall path: if CPU _frameBuf already holds the latest DXGI frame, re-emit in 0.00ms.
                    // If the latest frame was zero-copy GPU-encoded (skipping CPU readback), read back _gpuLastTex once
                    // via pure D3D11 staging so static settle always delivers 100% fresh crisp RGB pixels!
                    if (_hasValidFrame)
                    {
                        if (!_cpuFrameFresh)
                        {
                            if (_gpuLastTex != IntPtr.Zero && _staging != IntPtr.Zero && _fnCopyRes != null && _fnMap != null && _fnUnmap != null)
                            {
                                long t0 = Stopwatch.GetTimestamp();
                                _fnCopyRes(_context, _staging, _gpuLastTex);
                                D3D11_MAPPED_SUBRESOURCE mapped;
                                if (_fnMap(_context, _staging, 0, 1, 0, out mapped) == 0)
                                {
                                    try { CopyMappedToFrameBuffer(mapped.pData, (int)mapped.RowPitch, target); }
                                    finally { _fnUnmap(_context, _staging, 0); }
                                    _cpuFrameFresh = true;
                                    LastCopyMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                                }
                            }
                            if (!_cpuFrameFresh)
                                return CapturePerMonitorGdi(target);
                        }
                        else
                        {
                            LastCopyMs = 0.0;
                        }
                        target.DirtyRects.Add(new Win32.RECT(0, 0, _width, _height));
                        target.PixelsChanged = true;
                        target.Changed = true;
                        _forceFullNext = false;
                        return true;
                    }
                    // Initial idle screen before DXGI's first present: grab once from per-monitor DC (zero cross-monitor bleed)
                    return CapturePerMonitorGdi(target);
                }
                if (target.CursorChanged)
                {
                    target.Changed = true;
                    return true;
                }
                return false;
            }

            if (hr != 0 || desktopRes == IntPtr.Zero)
            {
                ReleaseDxgi();
                ResetAcquireState();
                System.Threading.Thread.Sleep(60);
                if (TryInitDxgi(_targetGdi))
                {
                    _usingGdiFallback = false;
                    _nextDxgiRetryTick = 0;
                }
                else if (TryInitGdiBounds(_targetGdi))
                {
                    _usingGdiFallback = true;
                    _nextDxgiRetryTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    if (target.FullFrame && _frameBuf != null)
                        return CapturePerMonitorGdi(target);
                }
                return false;
            }

            try
            {
                if (info.LastMouseUpdateTime != 0)
                {
                    bool vis = info.PointerPosition.Visible != 0;
                    _dxgiPointerHidden = !vis;
                    UpdateCursorState(target, info.PointerPosition.Position.X, info.PointerPosition.Position.Y, vis);
                }
                else
                {
                    UpdateCursorFromWin32(target);
                }

                bool hasPixelUpdate = (info.LastPresentTime != 0) || (info.AccumulatedFrames > 0) || target.FullFrame;
                if (!hasPixelUpdate)
                {
                    target.Changed = target.CursorChanged;
                    return target.CursorChanged;
                }

                long copyStart = Stopwatch.GetTimestamp();
                IntPtr tex = IntPtr.Zero;
                Guid gTex = IID_ID3D11Texture2D;
                if (Vt<QiDel>(desktopRes, 0)(desktopRes, ref gTex, out tex) != 0 || tex == IntPtr.Zero)
                    return target.CursorChanged;

                try
                {
                    D3D11_TEXTURE2D_DESC actualTd;
                    Vt<GetTexDescDel>(tex, 10)(tex, out actualTd);
                    int actW = (int)actualTd.Width;
                    int actH = (int)actualTd.Height;
                    if (actW > 0 && actH > 0 && (actW != _texWidth || actH != _texHeight))
                    {
                        IntPtr newStaging = CreateStagingTexture(_device, actW, actH);
                        if (newStaging == IntPtr.Zero) return target.CursorChanged;
                        SafeRelease(ref _staging);
                        _staging = newStaging;
                        SafeRelease(ref _gpuLastTex);
                        _gpuLastTex = _deviceHasVideoSupport ? CreateDefaultGpuTexture(_device, actW, actH) : IntPtr.Zero;
                        _cpuFrameFresh = false;
                        _texWidth = actW;
                        _texHeight = actH;
                        bool swapped = (_rotation == 2 || _rotation == 4);
                        int newW = swapped ? actH : actW;
                        int newH = swapped ? actW : actH;
                        if (newW != _width || newH != _height)
                        {
                            _width = newW;
                            _height = newH;
                            EnsureFrameBuffer(_width, _height);
                            RefreshBounds();
                            target.Width = _width;
                            target.Height = _height;
                            target.Stride = _width * 4;
                            target.Bgra = _frameBuf;
                        }
                        target.FullFrame = true;
                    }

                    if (!target.FullFrame && info.TotalMetadataBufferSize > 0)
                    {
                        int need = (int)info.TotalMetadataBufferSize;
                        if (need > _dirtyBufSize)
                        {
                            if (_dirtyBuf != IntPtr.Zero) Marshal.FreeHGlobal(_dirtyBuf);
                            _dirtyBuf = Marshal.AllocHGlobal(need);
                            _dirtyBufSize = need;
                        }
                        bool metaOk = true;
                        uint moveReqSz;
                        int moveStride = sizeof(Win32.DXGI_OUTDUPL_MOVE_RECT);
                        if (_fnGetMove(_dupl, (uint)_dirtyBufSize, _dirtyBuf, out moveReqSz) == 0)
                        {
                            if (moveReqSz >= (uint)moveStride)
                            {
                                int moveCount = (int)(moveReqSz / (uint)moveStride);
                                Win32.DXGI_OUTDUPL_MOVE_RECT* mp = (Win32.DXGI_OUTDUPL_MOVE_RECT*)_dirtyBuf.ToPointer();
                                for (int i = 0; i < moveCount; i++)
                                {
                                    Win32.RECT dstR = mp[i].DestinationRect;
                                    Win32.RECT srcRaw = new Win32.RECT(
                                        mp[i].SourcePoint.X,
                                        mp[i].SourcePoint.Y,
                                        mp[i].SourcePoint.X + dstR.Width,
                                        mp[i].SourcePoint.Y + dstR.Height);
                                    Win32.RECT sr = TransformRawRectToDesktop(srcRaw);
                                    if (sr.Width > 0 && sr.Height > 0) target.DirtyRects.Add(sr);
                                    Win32.RECT dr = TransformRawRectToDesktop(dstR);
                                    if (dr.Width > 0 && dr.Height > 0) target.DirtyRects.Add(dr);
                                }
                            }
                        }
                        else metaOk = false;

                        uint reqSz;
                        if (_fnGetDirty(_dupl, (uint)_dirtyBufSize, _dirtyBuf, out reqSz) == 0)
                        {
                            if (reqSz >= 16)
                            {
                                int count = (int)(reqSz / 16);
                                Win32.RECT* rp = (Win32.RECT*)_dirtyBuf.ToPointer();
                                for (int i = 0; i < count; i++)
                                {
                                    Win32.RECT r = TransformRawRectToDesktop(rp[i]);
                                    if (r.Width > 0 && r.Height > 0) target.DirtyRects.Add(r);
                                }
                            }
                        }
                        else metaOk = false;

                        if (!metaOk) target.DirtyRects.Clear();
                    }

                    if (target.DirtyRects.Count == 0)
                    {
                        target.FullFrame = true;
                        target.DirtyRects.Add(new Win32.RECT(0, 0, _width, _height));
                    }

                    // True Zero-Copy GPU Path: hand acquired ID3D11Texture2D directly to GPU VideoProcessor + HW H.264 MFT
                    // (skips CopyResource to staging, Map, and 8-10 MB CPU RAM copy completely!)
                    if (onGpuTexture != null && CanZeroCopyGpu && _hasValidFrame)
                    {
                        if (_gpuLastTex != IntPtr.Zero) _fnCopyRes(_context, _gpuLastTex, tex);
                        LastCopyMs = (Stopwatch.GetTimestamp() - copyStart) * 1000.0 / Stopwatch.Frequency;
                        if (onGpuTexture(tex))
                        {
                            _cpuFrameFresh = false;
                            _forceFullNext = false;
                            target.PixelsChanged = true;
                            target.Changed = true;
                            return true;
                        }
                    }

                    // Partial GPU->CPU staging transfer for upright dirty regions (< 50% screen area)
                    uint effRot = EffectiveRotation();
                    bool partialCopy = false;
                    int pMinX = 0, pMinY = 0, pMaxX = _width, pMaxY = _height;
                    if (_cpuFrameFresh && (effRot == 1 || effRot == 0) && !target.FullFrame && target.DirtyRects.Count > 0 && _texWidth == _width && _texHeight == _height)
                    {
                        pMinX = _width; pMinY = _height; pMaxX = 0; pMaxY = 0;
                        for (int i = 0; i < target.DirtyRects.Count; i++)
                        {
                            Win32.RECT dr = target.DirtyRects[i];
                            if (dr.Left < pMinX) pMinX = dr.Left;
                            if (dr.Top < pMinY) pMinY = dr.Top;
                            if (dr.Right > pMaxX) pMaxX = dr.Right;
                            if (dr.Bottom > pMaxY) pMaxY = dr.Bottom;
                        }
                        if (pMinX < 0) pMinX = 0;
                        if (pMinY < 0) pMinY = 0;
                        if (pMaxX > _width) pMaxX = _width;
                        if (pMaxY > _height) pMaxY = _height;
                        long boxArea = (long)(pMaxX - pMinX) * (pMaxY - pMinY);
                        if (pMaxX > pMinX && pMaxY > pMinY && boxArea * 2 < (long)_width * _height)
                        {
                            D3D11_BOX box = new D3D11_BOX();
                            box.left = (uint)pMinX;
                            box.top = (uint)pMinY;
                            box.front = 0;
                            box.right = (uint)pMaxX;
                            box.bottom = (uint)pMaxY;
                            box.back = 1;
                            _fnCopySub(_context, _staging, 0, (uint)pMinX, (uint)pMinY, 0, tex, 0, ref box);
                            partialCopy = true;
                        }
                    }

                    if (!partialCopy)
                        _fnCopyRes(_context, _staging, tex);

                    D3D11_MAPPED_SUBRESOURCE mapped;
                    if (_fnMap(_context, _staging, 0, 1, 0, out mapped) == 0)
                    {
                        try
                        {
                            if (partialCopy)
                                CopyPartialUpright(mapped.pData, (int)mapped.RowPitch, pMinX, pMinY, pMaxX, pMaxY);
                            else
                                CopyMappedToFrameBuffer(mapped.pData, (int)mapped.RowPitch, target);
                        }
                        finally { _fnUnmap(_context, _staging, 0); }
                    }
                }
                finally { SafeRelease(ref tex); }

                LastCopyMs = (Stopwatch.GetTimestamp() - copyStart) * 1000.0 / Stopwatch.Frequency;
                _cpuFrameFresh = true;
                bool mostlyBlack = (Stopwatch.GetTimestamp() < _initBlackGuardUntilTick) && IsFrameMostlyBlack(_frameBuf, _width, _height);
                if (!mostlyBlack) _hasValidFrame = true;
                _forceFullNext = mostlyBlack;
                target.PixelsChanged = true;
                target.Changed = true;
                return true;
            }
            finally
            {
                SafeRelease(ref desktopRes);
                _fnReleaseFrame(_dupl);
            }
        }

        private bool EnsureGdiDib(IntPtr srcDc, int w, int h)
        {
            if (_gdiMemDc != IntPtr.Zero && _gdiDib != IntPtr.Zero && _gdiBits != IntPtr.Zero && _gdiDibW == w && _gdiDibH == h)
                return true;
            ReleaseGdiDib();
            _gdiMemDc = Win32.CreateCompatibleDC(srcDc);
            if (_gdiMemDc == IntPtr.Zero) return false;

            Win32.BITMAPINFO bi = new Win32.BITMAPINFO();
            bi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Win32.BITMAPINFOHEADER));
            bi.bmiHeader.biWidth = w;
            bi.bmiHeader.biHeight = -h; // Top-down BGRA
            bi.bmiHeader.biPlanes = 1;
            bi.bmiHeader.biBitCount = 32;
            bi.bmiHeader.biCompression = 0; // BI_RGB

            _gdiDib = Win32.CreateDIBSection(_gdiMemDc, ref bi, 0, out _gdiBits, IntPtr.Zero, 0);
            if (_gdiDib == IntPtr.Zero || _gdiBits == IntPtr.Zero)
            {
                ReleaseGdiDib();
                return false;
            }
            _gdiOldBmp = Win32.SelectObject(_gdiMemDc, _gdiDib);
            _gdiDibW = w;
            _gdiDibH = h;
            return true;
        }

        private void ReleaseGdiDib()
        {
            if (_gdiMemDc != IntPtr.Zero && _gdiOldBmp != IntPtr.Zero)
            {
                Win32.SelectObject(_gdiMemDc, _gdiOldBmp);
                _gdiOldBmp = IntPtr.Zero;
            }
            if (_gdiDib != IntPtr.Zero) { Win32.DeleteObject(_gdiDib); _gdiDib = IntPtr.Zero; }
            if (_gdiMemDc != IntPtr.Zero) { Win32.DeleteDC(_gdiMemDc); _gdiMemDc = IntPtr.Zero; }
            _gdiBits = IntPtr.Zero;
            _gdiDibW = 0;
            _gdiDibH = 0;
        }

        /// <summary>
        /// Per-Monitor GDI fallback using CreateDCW("\\.\DISPLAYx", ...) + reusable DIBSection.
        /// Physically bound to the target display's (0, 0) local origin — NEVER bleeds across adjacent monitors or DPI seams.
        /// </summary>
        private unsafe bool CapturePerMonitorGdi(CapturedFrame target)
        {
            if (_width <= 0 || _height <= 0 || _frameBuf == null) return false;
            target.Width = _width;
            target.Height = _height;
            target.Stride = _width * 4;
            target.Bgra = _frameBuf;

            string devName = !string.IsNullOrEmpty(_resolvedGdi) ? _resolvedGdi : _targetGdi;
            if (string.IsNullOrEmpty(devName)) return false;

            IntPtr monDc = Win32.CreateDCW(devName, null, null, IntPtr.Zero);
            if (monDc == IntPtr.Zero) return false;
            try
            {
                long t0 = Stopwatch.GetTimestamp();
                if (!EnsureGdiDib(monDc, _width, _height)) return false;
                if (!Win32.BitBlt(_gdiMemDc, 0, 0, _width, _height, monDc, 0, 0, SRCCOPY)) return false;

                int stride = _width * 4;
                bool flip180 = SoftwareFlip180 && (_rotation == 0 || _rotation == 1);
                fixed (byte* dst = _frameBuf)
                {
                    byte* src = (byte*)_gdiBits.ToPointer();
                    if (!flip180)
                    {
                        Buffer.MemoryCopy(src, dst, _frameBuf.Length, _frameBuf.Length);
                    }
                    else
                    {
                        int lastX = _width - 1;
                        for (int y = 0; y < _height; y++)
                        {
                            uint* srcRow = (uint*)(src + (long)(_height - 1 - y) * stride);
                            uint* dstRow = (uint*)(dst + (long)y * stride);
                            for (int x = 0; x < _width; x++) dstRow[x] = srcRow[lastX - x];
                        }
                    }
                }
                LastCopyMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

                if (!target.FullFrame && _prevGdiBuf != null && _prevGdiBuf.Length == _frameBuf.Length)
                {
                    const int tile = 64;
                    fixed (byte* cur = _frameBuf)
                    fixed (byte* prv = _prevGdiBuf)
                    {
                        for (int ty = 0; ty < _height; ty += tile)
                        {
                            int th = Math.Min(tile, _height - ty);
                            for (int tx = 0; tx < _width; tx += tile)
                            {
                                int tw = Math.Min(tile, _width - tx);
                                bool diff = false;
                                for (int y = ty; y < ty + th && !diff; y += 4)
                                {
                                    long* p1 = (long*)(cur + (long)y * stride + tx * 4);
                                    long* p2 = (long*)(prv + (long)y * stride + tx * 4);
                                    int longs = tw / 2;
                                    for (int i = 0; i < longs; i++)
                                    {
                                        if (p1[i] != p2[i]) { diff = true; break; }
                                    }
                                }
                                if (diff) target.DirtyRects.Add(new Win32.RECT(tx, ty, tx + tw, ty + th));
                            }
                        }
                    }
                    if (target.DirtyRects.Count == 0)
                    {
                        UpdateCursorFromWin32(target);
                        target.Changed = target.CursorChanged;
                        return target.CursorChanged;
                    }
                }
                else
                {
                    target.FullFrame = true;
                    target.DirtyRects.Add(new Win32.RECT(0, 0, _width, _height));
                }

                if (_prevGdiBuf == null || _prevGdiBuf.Length != _frameBuf.Length)
                    _prevGdiBuf = new byte[_frameBuf.Length];
                Buffer.BlockCopy(_frameBuf, 0, _prevGdiBuf, 0, _frameBuf.Length);

                UpdateCursorFromWin32(target);
                _cpuFrameFresh = true;
                bool mostlyBlack = (Stopwatch.GetTimestamp() < _initBlackGuardUntilTick) && IsFrameMostlyBlack(_frameBuf, _width, _height);
                if (!mostlyBlack) _hasValidFrame = true;
                _forceFullNext = mostlyBlack;
                target.PixelsChanged = true;
                target.Changed = true;
                return true;
            }
            catch { return false; }
            finally { Win32.DeleteDC(monDc); }
        }

        private static IntPtr CreateDefaultGpuTexture(IntPtr dev, int w, int h)
        {
            D3D11_TEXTURE2D_DESC td = new D3D11_TEXTURE2D_DESC();
            td.Width = (uint)w;
            td.Height = (uint)h;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = 87; // DXGI_FORMAT_B8G8R8A8_UNORM
            td.SampleCount = 1;
            td.Usage = 0; // D3D11_USAGE_DEFAULT (pure VRAM)
            td.BindFlags = 0;
            td.CPUAccessFlags = 0;
            IntPtr tex;
            return Vt<CreateTex2DDel>(dev, 5)(dev, ref td, IntPtr.Zero, out tex) == 0 ? tex : IntPtr.Zero;
        }

        private static IntPtr CreateStagingTexture(IntPtr dev, int w, int h)
        {
            D3D11_TEXTURE2D_DESC td = new D3D11_TEXTURE2D_DESC();
            td.Width = (uint)w;
            td.Height = (uint)h;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.Format = 87; // DXGI_FORMAT_B8G8R8A8_UNORM
            td.SampleCount = 1;
            td.Usage = 3; // D3D11_USAGE_STAGING
            td.CPUAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
            IntPtr staging;
            return Vt<CreateTex2DDel>(dev, 5)(dev, ref td, IntPtr.Zero, out staging) == 0 ? staging : IntPtr.Zero;
        }

        private unsafe void CopyPartialUpright(IntPtr srcData, int srcPitch, int minX, int minY, int maxX, int maxY)
        {
            int dstStride = _width * 4;
            int xBytes = minX * 4;
            int copyBytes = (maxX - minX) * 4;
            fixed (byte* dstBase = _frameBuf)
            {
                byte* srcBase = (byte*)srcData.ToPointer();
                for (int y = minY; y < maxY; y++)
                    Buffer.MemoryCopy(srcBase + (long)y * srcPitch + xBytes, dstBase + (long)y * dstStride + xBytes, copyBytes, copyBytes);
            }
        }

        private unsafe void CopyMappedToFrameBuffer(IntPtr srcData, int srcPitch, CapturedFrame target)
        {
            int dstStride = _width * 4;
            uint rot = EffectiveRotation();
            if (rot == 1 || rot == 0)
            {
                if (target.FullFrame && _height >= 720)
                {
                    int h = _height;
                    GCHandle pinFull = GCHandle.Alloc(_frameBuf, GCHandleType.Pinned);
                    try
                    {
                        IntPtr dstFull = pinFull.AddrOfPinnedObject();
                        Parallel.For(0, 4, delegate(int band)
                        {
                            int by0 = band * h / 4;
                            int by1 = (band + 1) * h / 4;
                            byte* sBase = (byte*)srcData.ToPointer();
                            byte* dBase = (byte*)dstFull.ToPointer();
                            if (srcPitch == dstStride)
                            {
                                long off = (long)by0 * dstStride;
                                long len = (long)(by1 - by0) * dstStride;
                                Buffer.MemoryCopy(sBase + off, dBase + off, len, len);
                            }
                            else
                            {
                                for (int y = by0; y < by1; y++)
                                    Buffer.MemoryCopy(sBase + (long)y * srcPitch, dBase + (long)y * dstStride, dstStride, dstStride);
                            }
                        });
                    }
                    finally { pinFull.Free(); }
                    return;
                }
                fixed (byte* dstBase = _frameBuf)
                {
                    byte* srcBase = (byte*)srcData.ToPointer();
                    if (srcPitch == dstStride && target.FullFrame)
                    {
                        Buffer.MemoryCopy(srcBase, dstBase, _frameBuf.Length, _frameBuf.Length);
                    }
                    else if (target.FullFrame)
                    {
                        for (int y = 0; y < _height; y++)
                            Buffer.MemoryCopy(srcBase + (long)y * srcPitch, dstBase + (long)y * dstStride, dstStride, dstStride);
                    }
                    else
                    {
                        int minY = _height, maxY = 0;
                        for (int i = 0; i < target.DirtyRects.Count; i++)
                        {
                            if (target.DirtyRects[i].Top < minY) minY = target.DirtyRects[i].Top;
                            if (target.DirtyRects[i].Bottom > maxY) maxY = target.DirtyRects[i].Bottom;
                        }
                        if (minY < 0) minY = 0;
                        if (maxY > _height) maxY = _height;
                        for (int y = minY; y < maxY; y++)
                            Buffer.MemoryCopy(srcBase + (long)y * srcPitch, dstBase + (long)y * dstStride, dstStride, dstStride);
                    }
                }
                return;
            }

            // Rotated DXGI output (90° / 180° / 270°) or SoftwareFlip180
            int x0 = 0, y0 = 0, x1 = _width, y1 = _height;
            if (!target.FullFrame && target.DirtyRects.Count > 0)
            {
                x0 = _width; y0 = _height; x1 = 0; y1 = 0;
                for (int i = 0; i < target.DirtyRects.Count; i++)
                {
                    Win32.RECT dr = target.DirtyRects[i];
                    if (dr.Left < x0) x0 = dr.Left;
                    if (dr.Top < y0) y0 = dr.Top;
                    if (dr.Right > x1) x1 = dr.Right;
                    if (dr.Bottom > y1) y1 = dr.Bottom;
                }
                if (x0 < 0) x0 = 0;
                if (y0 < 0) y0 = 0;
                if (x1 > _width) x1 = _width;
                if (y1 > _height) y1 = _height;
                if (x0 >= x1 || y0 >= y1) return;
            }

            int texW = _texWidth, texH = _texHeight;
            GCHandle pin = GCHandle.Alloc(_frameBuf, GCHandleType.Pinned);
            try
            {
                IntPtr dstPtr = pin.AddrOfPinnedObject();
                Action<int> copyRow = delegate(int dy)
                {
                    byte* srcBase = (byte*)srcData.ToPointer();
                    uint* dstRow = (uint*)((byte*)dstPtr.ToPointer() + (long)dy * dstStride);
                    if (rot == 2)
                    {
                        if (dy >= texW) return;
                        long sxOff = (long)dy << 2;
                        for (int dx = x0; dx < x1; dx++)
                        {
                            int sy = texH - 1 - dx;
                            if (sy >= 0 && sy < texH) dstRow[dx] = *(uint*)(srcBase + (long)sy * srcPitch + sxOff);
                        }
                    }
                    else if (rot == 3)
                    {
                        int sy = texH - 1 - dy;
                        if (sy < 0 || sy >= texH) return;
                        uint* srcRow = (uint*)(srcBase + (long)sy * srcPitch);
                        for (int dx = x0; dx < x1; dx++)
                        {
                            int sx = texW - 1 - dx;
                            if (sx >= 0 && sx < texW) dstRow[dx] = srcRow[sx];
                        }
                    }
                    else if (rot == 4)
                    {
                        int sx = texW - 1 - dy;
                        if (sx < 0 || sx >= texW) return;
                        long sxOff = (long)sx << 2;
                        for (int dx = x0; dx < x1; dx++)
                        {
                            if (dx < texH) dstRow[dx] = *(uint*)(srcBase + (long)dx * srcPitch + sxOff);
                        }
                    }
                };
                if ((y1 - y0) >= 128)
                {
                    int rows = y1 - y0;
                    int bands = Math.Min(4, rows);
                    Parallel.For(0, bands, delegate(int b)
                    {
                        int sy0 = y0 + (b * rows) / bands;
                        int sy1 = y0 + ((b + 1) * rows) / bands;
                        for (int dy = sy0; dy < sy1; dy++) copyRow(dy);
                    });
                }
                else for (int dy = y0; dy < y1; dy++) copyRow(dy);
            }
            finally { pin.Free(); }
        }

        private Win32.RECT TransformRawRectToDesktop(Win32.RECT r)
        {
            if (r.Left < 0) r.Left = 0;
            if (r.Top < 0) r.Top = 0;
            if (r.Right > _texWidth) r.Right = _texWidth;
            if (r.Bottom > _texHeight) r.Bottom = _texHeight;
            if (r.Width <= 0 || r.Height <= 0) return new Win32.RECT(0, 0, 0, 0);

            uint effRot = EffectiveRotation();
            if (effRot == 2) r = new Win32.RECT(_texHeight - r.Bottom, r.Left, _texHeight - r.Top, r.Right);
            else if (effRot == 3) r = new Win32.RECT(_texWidth - r.Right, _texHeight - r.Bottom, _texWidth - r.Left, _texHeight - r.Top);
            else if (effRot == 4) r = new Win32.RECT(r.Top, _texWidth - r.Right, r.Bottom, _texWidth - r.Left);

            if (r.Left < 0) r.Left = 0;
            if (r.Top < 0) r.Top = 0;
            if (r.Right > _width) r.Right = _width;
            if (r.Bottom > _height) r.Bottom = _height;
            return r;
        }

        private void UpdateCursorFromWin32(CapturedFrame target)
        {
            Win32.POINT pt;
            if (!Win32.GetCursorPos(out pt)) return;
            int lx = pt.X - _bounds.Left;
            int ly = pt.Y - _bounds.Top;
            bool inside = (lx >= 0 && ly >= 0 && lx < _width && ly < _height);
            bool moved = (pt.X != _lastWin32CursorX || pt.Y != _lastWin32CursorY);
            _lastWin32CursorX = pt.X;
            _lastWin32CursorY = pt.Y;
            if (!inside)
            {
                _dxgiPointerHidden = false;
                UpdateCursorState(target, 0, 0, false);
                return;
            }
            if (_dxgiPointerHidden && !moved)
            {
                UpdateCursorState(target, lx, ly, false);
                return;
            }
            if (moved) _dxgiPointerHidden = false;
            UpdateCursorState(target, lx, ly, true);
        }

        private void UpdateCursorState(CapturedFrame target, int x, int y, bool visible)
        {
            if (SoftwareFlip180 && (_rotation == 0 || _rotation == 1))
            {
                x = (_width - 1) - x;
                y = (_height - 1) - y;
            }
            int cx = Math.Max(0, Math.Min(Math.Max(0, _width - 1), x));
            int cy = Math.Max(0, Math.Min(Math.Max(0, _height - 1), y));
            target.CursorX = cx;
            target.CursorY = cy;
            target.CursorVisible = visible;
            if (visible != _lastCursorVisible || (visible && (cx != _lastCursorX || cy != _lastCursorY)))
            {
                _lastCursorX = cx;
                _lastCursorY = cy;
                _lastCursorVisible = visible;
                target.CursorChanged = true;
            }
        }

        private void ReleaseDxgi()
        {
            _fnAcquire = null; _fnGetDirty = null; _fnGetMove = null; _fnReleaseFrame = null;
            _fnCopySub = null; _fnCopyRes = null; _fnMap = null; _fnUnmap = null;
            _adapterLuidLow = 0;
            _adapterLuidHigh = 0;
            _deviceHasVideoSupport = false;
            _cpuFrameFresh = false;
            _dxgiPointerHidden = false;
            SafeRelease(ref _gpuLastTex);
            SafeRelease(ref _staging);
            SafeRelease(ref _dupl);
            SafeRelease(ref _context);
            SafeRelease(ref _device);
        }

        public void Dispose()
        {
            ReleaseDxgi();
            ReleaseGdiDib();
            if (_dirtyBuf != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_dirtyBuf);
                _dirtyBuf = IntPtr.Zero;
                _dirtyBufSize = 0;
            }
        }
    }
}
