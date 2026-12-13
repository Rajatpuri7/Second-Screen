// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SecondScreen
{
    /// <summary>
    /// Zero-Copy D3D11 GPU Hardware H.264 Encoder (Intel QSV / NVIDIA NVENC / AMD AMF via IMFDXGIDeviceManager
    /// + ID3D11VideoProcessor BGRA->NV12 on GPU) with Fast CPU Sync Low-Latency MFT fallback,
    /// plus Single-Allocation Constant-Cadence fMP4 / WebCodecs Wire Packetizer.
    /// </summary>
    internal sealed class MfH264Encoder : IDisposable
    {
        private static readonly Guid MFT_CATEGORY_VIDEO_ENCODER          = new Guid("f79eac7d-e545-4387-bdee-d647d7bde42a");
        private static readonly Guid MFMediaType_Video                   = new Guid("73646976-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFVideoFormat_H264                  = new Guid("34363248-0000-0010-8000-00aa00389b71");
        private static readonly Guid MFVideoFormat_NV12                  = new Guid("3231564e-0000-0010-8000-00aa00389b71");
        private static readonly Guid MF_MT_MAJOR_TYPE                    = new Guid("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        private static readonly Guid MF_MT_SUBTYPE                       = new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        private static readonly Guid MF_MT_AVG_BITRATE                   = new Guid("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
        private static readonly Guid MF_MT_INTERLACE_MODE                = new Guid("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        private static readonly Guid MF_MT_FRAME_SIZE                    = new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
        private static readonly Guid MF_MT_FRAME_RATE                    = new Guid("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO            = new Guid("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
        private static readonly Guid MF_MT_MPEG2_PROFILE                 = new Guid("ad76a80b-2d5c-4e0b-b375-64e520137036");
        private static readonly Guid MF_MT_MPEG2_LEVEL                   = new Guid("96f66574-11c5-4015-8666-bff516436da7");
        private static readonly Guid MF_TRANSFORM_ASYNC                  = new Guid("f81a699a-649a-497d-8c73-29f8fed6ad7a");
        private static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK           = new Guid("e5666d6b-3422-4eb6-a421-da7db1f8e207");
        private static readonly Guid MFSampleExtension_CleanPoint        = new Guid("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");
        private static readonly Guid MFT_FRIENDLY_NAME_Attribute         = new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3");
        private static readonly Guid MFT_ENUM_ADAPTER_LUID               = new Guid("1d39518c-e220-4da8-a07f-ba172552d6b1");

        private static readonly Guid IID_IMFTransform                    = new Guid("bf94c121-5b05-4e6f-8000-ba598961414d");
        private static readonly Guid IID_IMFMediaEventGenerator          = new Guid("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
        private static readonly Guid IID_ICodecAPI                       = new Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
        private static readonly Guid IID_ID3D11Texture2D                 = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        private static readonly Guid IID_ID3D11VideoDevice               = new Guid("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
        private static readonly Guid IID_ID3D11VideoContext              = new Guid("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4");
        private static readonly Guid IID_IMF2DBuffer                     = new Guid("7DC9D5F9-9ED9-44EC-9BBF-0600BB589FBB");

        private static readonly Guid CODECAPI_AVLowLatencyMode           = new Guid("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        private static readonly Guid CODECAPI_AVEncCommonRateControlMode = new Guid("1c0608e9-370c-4710-8a58-cb6181c80263");
        private static readonly Guid CODECAPI_AVEncCommonQualityVsSpeed  = new Guid("98332df8-03cd-476b-89fa-3f9e442dec9f");
        private static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new Guid("8d390aac-dc5c-4200-b57f-814d04babab2");
        private static readonly Guid CODECAPI_AVEncH264CABACEnable       = new Guid("ee6cad62-d305-4248-a50e-e1b255f7caf8");
        private static readonly Guid CODECAPI_AVEncMPVGOPSize            = new Guid("95f31b26-95a4-41aa-9303-246a7fc6eef1");
        private static readonly Guid CODECAPI_AVEncVideoForceKeyFrame    = new Guid("398c1b98-8353-475a-9ef2-8f265d260345");
        private static readonly Guid CODECAPI_AVEncCommonMeanBitRate     = new Guid("f7222374-2144-4815-b550-a37f8e12ee52");
        private static readonly Guid CODECAPI_AVEncCommonMaxBitRate      = new Guid("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
        private static readonly Guid CODECAPI_AVEncCommonBufferSize      = new Guid("0db96574-b6a4-4c8b-8106-3773de0310cd");

        private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
        private const int MF_E_TRANSFORM_STREAM_CHANGE   = unchecked((int)0xC00D6D61);
        private const uint MF_EVENT_FLAG_NO_WAIT         = 1;
        private const uint METransformNeedInput          = 601;
        private const uint METransformHaveOutput         = 602;
        private const uint MFT_ENUM_FLAG_SYNCMFT         = 0x00000001;
        private const uint MFT_ENUM_FLAG_HARDWARE        = 0x00000004;
        private const uint MFT_ENUM_FLAG_SORTANDFILTER   = 0x00000040;
        private const uint MFT_MESSAGE_SET_D3D_MANAGER   = 0x00000002;
        private const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
        private const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

        [StructLayout(LayoutKind.Sequential)] private struct MFT_REGISTER_TYPE_INFO { public Guid guidMajorType, guidSubtype; }
        [StructLayout(LayoutKind.Sequential)] private struct MFT_OUTPUT_STREAM_INFO { public uint dwFlags, cbSize, cbAlignment; }
        [StructLayout(LayoutKind.Sequential)] private struct MFT_OUTPUT_DATA_BUFFER { public uint dwStreamID; public IntPtr pSample; public uint dwStatus; public IntPtr pEvents; }
        [StructLayout(LayoutKind.Sequential)] private struct VARIANT_BOOL_OR_U32 { public ushort vt, r1, r2, r3; public long val, pad; }
        [StructLayout(LayoutKind.Sequential)] private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
            public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            public uint InputFrameFormat;
            public uint InRateNum, InRateDen, InputWidth, InputHeight;
            public uint OutRateNum, OutRateDen, OutputWidth, OutputHeight;
            public uint Usage;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
        {
            public uint FourCC, ViewDimension, MipSlice, ArraySlice;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
        {
            public uint ViewDimension, MipSlice, FirstArraySlice, ArraySize;
        }
        [StructLayout(LayoutKind.Sequential)] private struct D3D11_VIDEO_PROCESSOR_STREAM
        {
            public int Enable;
            public uint OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
            public IntPtr ppPastSurfaces, pInputSurface, ppFutureSurfaces, ppPastSurfacesRight, pInputSurfaceRight, ppFutureSurfacesRight;
        }

        [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint dwFlags);
        [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IntPtr ppMFAttributes, uint cInitialSize);
        [DllImport("mfplat.dll")] private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);
        [DllImport("mfplat.dll")] private static extern int MFCreateDXGISurfaceBuffer(ref Guid riid, IntPtr punkSurface, uint uSubresourceIndex, int fBottomUpWhenLinear, out IntPtr ppBuffer);
        [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr ppMFType);
        [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IntPtr ppIMFSample);
        [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IntPtr ppBuffer);
        [DllImport("mfplat.dll")] private static extern int MFTEnumEx(Guid guidCategory, uint flags, IntPtr pInputType, ref MFT_REGISTER_TYPE_INFO pOutputType, out IntPtr pppMFTActivate, out uint pnumMFTActivate);
        [DllImport("mfplat.dll")] private static extern int MFTEnum2(Guid guidCategory, uint flags, IntPtr pInputType, ref MFT_REGISTER_TYPE_INFO pOutputType, IntPtr pAttributes, out IntPtr pppMFTActivate, out uint pnumMFTActivate);
        [DllImport("ole32.dll")]  private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
        [DllImport("ole32.dll")]  private static extern void CoTaskMemFree(IntPtr pv);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QiDel(IntPtr s, ref Guid g, out IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint RelDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetU32Del(IntPtr s, ref Guid k, out uint v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetU32Del(IntPtr s, ref Guid k, uint v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetU64Del(IntPtr s, ref Guid k, ulong v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetGuidDel(IntPtr s, ref Guid k, ref Guid v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetBlobDel(IntPtr s, ref Guid k, IntPtr pBuf, uint cbBuf);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetStrDel(IntPtr s, ref Guid k, IntPtr buf, uint cch, out uint outCch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ActivateDel(IntPtr s, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAttrsDel(IntPtr s, out IntPtr ppAttrs);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetOutInfoDel(IntPtr s, uint id, out MFT_OUTPUT_STREAM_INFO info);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAvailTypeDel(IntPtr s, uint id, uint idx, out IntPtr mt);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetTypeDel(IntPtr s, uint id, IntPtr mt, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ProcMsgDel(IntPtr s, uint msg, UIntPtr param);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ProcInDel(IntPtr s, uint id, IntPtr sample, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ProcOutDel(IntPtr s, uint flags, uint cSamples, ref MFT_OUTPUT_DATA_BUFFER pSamples, out uint pdwStatus);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetI64Del(IntPtr s, long v);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AddBufDel(IntPtr s, IntPtr buf);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ToContigDel(IntPtr s, out IntPtr buf);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int LockBufDel(IntPtr s, out IntPtr pData, out uint maxLen, out uint curLen);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int UnlockBufDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetCurLenDel(IntPtr s, uint len);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetContigLenDel(IntPtr s, out uint len);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CodecSetValDel(IntPtr s, ref Guid api, ref VARIANT_BOOL_OR_U32 val);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetEventDel(IntPtr s, uint flags, out IntPtr ppEvent);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetEventTypeDel(IntPtr s, out uint met);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ResetDeviceDel(IntPtr mgr, IntPtr pDevice, uint resetToken);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTex2DDel(IntPtr dev, ref D3D11_TEXTURE2D_DESC desc, IntPtr init, out IntPtr tex);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceDel(IntPtr ctx, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UpdateSubresourceDel(IntPtr ctx, IntPtr dst, uint dstSub, IntPtr pDstBox, IntPtr pSrcData, uint srcRowPitch, uint srcDepthPitch);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void FlushDel(IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVpEnumDel(IntPtr vd, ref D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc, out IntPtr ppEnum);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVpDel(IntPtr vd, IntPtr pEnum, uint rateConvIdx, out IntPtr ppVp);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVpInViewDel(IntPtr vd, IntPtr pRes, IntPtr pEnum, ref D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC desc, out IntPtr ppView);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateVpOutViewDel(IntPtr vd, IntPtr pRes, IntPtr pEnum, ref D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC desc, out IntPtr ppView);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int VpBltDel(IntPtr vc, IntPtr vp, IntPtr outView, uint outFrame, uint streamCount, ref D3D11_VIDEO_PROCESSOR_STREAM streams);

        private sealed class QueuedPacket
        {
            public byte[] Packet;
            public bool IsKey;
            public byte[] NewInit;
        }

        private static readonly object _mfLock = new object();
        private static bool _mfStarted = false;

        private IntPtr _mft = IntPtr.Zero;
        private IntPtr _eventGen = IntPtr.Zero;
        private IntPtr _codecApi = IntPtr.Zero;
        private ProcInDel _fnProcIn;
        private ProcOutDel _fnProcOut;
        private GetEventDel _fnGetEvent;
        private CodecSetValDel _fnCodecSet;

        // Zero-Copy D3D11 GPU VideoProcessor + DXGI Device Manager state
        private IntPtr _borrowedDev = IntPtr.Zero;
        private IntPtr _borrowedCtx = IntPtr.Zero;
        private IntPtr _dxgiMgr = IntPtr.Zero;
        private IntPtr _videoDev = IntPtr.Zero;
        private IntPtr _videoCtx = IntPtr.Zero;
        private IntPtr _vpEnum = IntPtr.Zero;
        private IntPtr _vp = IntPtr.Zero;
        private IntPtr _gpuBgraTex = IntPtr.Zero;
        private IntPtr _vpInView = IntPtr.Zero;
        private readonly IntPtr[] _gpuNv12Tex = new IntPtr[3];
        private readonly IntPtr[] _vpOutView = new IntPtr[3];
        private readonly IntPtr[] _gpuSamples = new IntPtr[3];
        private CopyResourceDel _fnGpuCopy;
        private UpdateSubresourceDel _fnGpuUpdateSub;
        private FlushDel _fnGpuFlush;
        private VpBltDel _fnVpBlt;

        // CPU fallback sample ring
        private readonly IntPtr[] _inSamples = new IntPtr[3];
        private readonly IntPtr[] _inBufs = new IntPtr[3];
        private IntPtr _reusableOutSample = IntPtr.Zero;
        private IntPtr _reusableOutBuf = IntPtr.Zero;

        private bool _isAsyncMft = false;
        private int _pendingInputs = 0;
        private readonly Queue<QueuedPacket> _readyPackets = new Queue<QueuedPacket>(4);
        private int _width, _height, _fps, _nv12Size;
        private uint _targetBitrateBps = 12000000u;
        private uint _outBufSize;
        private bool _mftProvidesSamples;
        private long _frameIndex;
        private int _ringIdx = 0;
        private Fmp4Muxer _muxer;

        public bool IsReady { get { return _mft != IntPtr.Zero; } }
        public bool IsGpuZeroCopy { get; private set; }
        public IntPtr BoundD3DDevice { get { return _borrowedDev; } }
        public string EncoderName { get; private set; }
        public bool IsHardware { get; private set; }
        public byte[] Fmp4InitSegment { get { return _muxer != null ? _muxer.InitSegment : null; } }
        public string AvcCodecString { get { return _muxer != null ? _muxer.AvcCodecString : "avc1.42E01E"; } }

        private static T Vt<T>(IntPtr p, int idx) where T : class
        {
            IntPtr vt = Marshal.ReadIntPtr(p);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vt, idx * IntPtr.Size), typeof(T)) as T;
        }

        private static void SafeRel(ref IntPtr p)
        {
            if (p != IntPtr.Zero) { try { Vt<RelDel>(p, 2)(p); } catch { } p = IntPtr.Zero; }
        }

        private static bool EnsureMfStarted()
        {
            try { CoInitializeEx(IntPtr.Zero, 0); } catch { }
            lock (_mfLock)
            {
                if (!_mfStarted)
                {
                    if (MFStartup(0x00020070, 0) != 0) return false;
                    _mfStarted = true;
                }
            }
            return true;
        }

        /// <summary>
        /// Initializes true zero-copy D3D11 GPU hardware H.264 encoding (Intel QSV / NVIDIA NVENC / AMD AMF)
        /// sharing DxgiCapture's D3D11 device via IMFDXGIDeviceManager + GPU ID3D11VideoProcessor BGRA->NV12.
        /// Caller MUST Dispose() this encoder BEFORE releasing the borrowed d3dDevice.
        /// </summary>
        public bool InitializeGpu(IntPtr d3dDevice, IntPtr d3dContext, uint adapterLuidLow, int adapterLuidHigh, int width, int height, int fps, int bitrateMbps)
        {
            Dispose();
            EncoderName = "None";
            IsHardware = false;
            IsGpuZeroCopy = false;
            if (d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero) return false;
            if (!EnsureMfStarted()) return false;

            _width = (width / 2) * 2;
            _height = (height / 2) * 2;
            if (_width < 64 || _height < 64) return false;
            _fps = Math.Max(30, Math.Min(120, fps));
            _frameIndex = 0;
            _ringIdx = 0;
            _nv12Size = _width * _height * 3 / 2;
            _muxer = new Fmp4Muxer(_width, _height, _fps);

            try
            {
                uint resetToken;
                if (MFCreateDXGIDeviceManager(out resetToken, out _dxgiMgr) != 0 || _dxgiMgr == IntPtr.Zero)
                {
                    Dispose(); return false;
                }
                if (Vt<ResetDeviceDel>(_dxgiMgr, 7)(_dxgiMgr, d3dDevice, resetToken) != 0)
                {
                    Dispose(); return false;
                }

                Guid gVd = IID_ID3D11VideoDevice, gVc = IID_ID3D11VideoContext;
                if (Vt<QiDel>(d3dDevice, 0)(d3dDevice, ref gVd, out _videoDev) != 0 || _videoDev == IntPtr.Zero ||
                    Vt<QiDel>(d3dContext, 0)(d3dContext, ref gVc, out _videoCtx) != 0 || _videoCtx == IntPtr.Zero)
                {
                    Dispose(); return false;
                }

                D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC();
                cd.InputFrameFormat = 0;
                cd.InRateNum = (uint)_fps; cd.InRateDen = 1;
                cd.InputWidth = (uint)_width; cd.InputHeight = (uint)_height;
                cd.OutRateNum = (uint)_fps; cd.OutRateDen = 1;
                cd.OutputWidth = (uint)_width; cd.OutputHeight = (uint)_height;
                cd.Usage = 0;

                if (Vt<CreateVpEnumDel>(_videoDev, 10)(_videoDev, ref cd, out _vpEnum) != 0 || _vpEnum == IntPtr.Zero ||
                    Vt<CreateVpDel>(_videoDev, 4)(_videoDev, _vpEnum, 0, out _vp) != 0 || _vp == IntPtr.Zero)
                {
                    Dispose(); return false;
                }

                CreateTex2DDel fnCreateTex = Vt<CreateTex2DDel>(d3dDevice, 5);
                D3D11_TEXTURE2D_DESC bd = new D3D11_TEXTURE2D_DESC();
                bd.Width = (uint)_width; bd.Height = (uint)_height;
                bd.MipLevels = 1; bd.ArraySize = 1;
                bd.Format = 87; // DXGI_FORMAT_B8G8R8A8_UNORM
                bd.SampleCount = 1; bd.Usage = 0; bd.BindFlags = 0x28; // SRV | RTV
                if (fnCreateTex(d3dDevice, ref bd, IntPtr.Zero, out _gpuBgraTex) != 0 || _gpuBgraTex == IntPtr.Zero)
                {
                    Dispose(); return false;
                }

                D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC ivd = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC();
                ivd.ViewDimension = 1; // D3D11_VPIV_DIMENSION_TEXTURE2D
                if (Vt<CreateVpInViewDel>(_videoDev, 8)(_videoDev, _gpuBgraTex, _vpEnum, ref ivd, out _vpInView) != 0 || _vpInView == IntPtr.Zero)
                {
                    Dispose(); return false;
                }

                D3D11_TEXTURE2D_DESC nd = new D3D11_TEXTURE2D_DESC();
                nd.Width = (uint)_width; nd.Height = (uint)_height;
                nd.MipLevels = 1; nd.ArraySize = 1;
                nd.Format = 103; // DXGI_FORMAT_NV12
                nd.SampleCount = 1; nd.Usage = 0; nd.BindFlags = 0x28;
                D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ovd = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC();
                ovd.ViewDimension = 1; // D3D11_VPOV_DIMENSION_TEXTURE2D
                Guid gTex = IID_ID3D11Texture2D, g2d = IID_IMF2DBuffer;

                for (int k = 0; k < _gpuNv12Tex.Length; k++)
                {
                    if (fnCreateTex(d3dDevice, ref nd, IntPtr.Zero, out _gpuNv12Tex[k]) != 0 || _gpuNv12Tex[k] == IntPtr.Zero)
                    {
                        Dispose(); return false;
                    }
                    if (Vt<CreateVpOutViewDel>(_videoDev, 9)(_videoDev, _gpuNv12Tex[k], _vpEnum, ref ovd, out _vpOutView[k]) != 0 || _vpOutView[k] == IntPtr.Zero)
                    {
                        Dispose(); return false;
                    }
                    IntPtr dxBuf = IntPtr.Zero;
                    if (MFCreateDXGISurfaceBuffer(ref gTex, _gpuNv12Tex[k], 0, 0, out dxBuf) != 0 || dxBuf == IntPtr.Zero)
                    {
                        Dispose(); return false;
                    }
                    IntPtr b2d = IntPtr.Zero;
                    if (Vt<QiDel>(dxBuf, 0)(dxBuf, ref g2d, out b2d) == 0 && b2d != IntPtr.Zero)
                    {
                        uint clen;
                        if (Vt<GetContigLenDel>(b2d, 7)(b2d, out clen) == 0 && clen > 0)
                            Vt<SetCurLenDel>(dxBuf, 6)(dxBuf, clen);
                        SafeRel(ref b2d);
                    }
                    IntPtr sample = IntPtr.Zero;
                    if (MFCreateSample(out sample) != 0 || sample == IntPtr.Zero)
                    {
                        SafeRel(ref dxBuf);
                        Dispose(); return false;
                    }
                    Vt<AddBufDel>(sample, 42)(sample, dxBuf);
                    SafeRel(ref dxBuf);
                    _gpuSamples[k] = sample;
                }

                // Try adapter-LUID matched HW MFT via MFTEnum2 first, then generic HW enum
                bool activated = TryActivateEncoder(MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, true, bitrateMbps, _dxgiMgr, true, adapterLuidLow, adapterLuidHigh);
                if (!activated)
                    activated = TryActivateEncoder(MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER, true, bitrateMbps, _dxgiMgr, false, 0, 0);

                if (!activated)
                {
                    Dispose();
                    return false;
                }

                _borrowedDev = d3dDevice;
                _borrowedCtx = d3dContext;
                _fnGpuCopy = Vt<CopyResourceDel>(_borrowedCtx, 47);
                _fnGpuUpdateSub = Vt<UpdateSubresourceDel>(_borrowedCtx, 48);
                _fnGpuFlush = Vt<FlushDel>(_borrowedCtx, 111);
                _fnVpBlt = Vt<VpBltDel>(_videoCtx, 53);
                IsGpuZeroCopy = true;
                IsHardware = true;
                return true;
            }
            catch
            {
                Dispose();
                return false;
            }
        }

        /// <summary>
        /// Initializes CPU/system-memory low-latency H.264 encoder (used when GPU zero-copy is unavailable,
        /// e.g. rotated 180°/270° software-flip, GDI fallback, or virtual GPU).
        /// </summary>
        public bool Initialize(int width, int height, int fps, int bitrateMbps)
        {
            Dispose();
            EncoderName = "None";
            IsHardware = false;
            IsGpuZeroCopy = false;
            if (!EnsureMfStarted()) return false;

            _width = (width / 2) * 2;
            _height = (height / 2) * 2;
            if (_width < 64 || _height < 64) return false;
            _fps = Math.Max(30, Math.Min(120, fps));
            _frameIndex = 0;
            _ringIdx = 0;
            _nv12Size = _width * _height * 3 / 2;
            _muxer = new Fmp4Muxer(_width, _height, _fps);

            for (int i = 0; i < _inSamples.Length; i++)
            {
                IntPtr s = IntPtr.Zero, b = IntPtr.Zero;
                if (MFCreateSample(out s) == 0 && MFCreateMemoryBuffer((uint)_nv12Size, out b) == 0)
                {
                    Vt<AddBufDel>(s, 42)(s, b);
                    _inSamples[i] = s;
                    _inBufs[i] = b;
                }
                else { SafeRel(ref b); SafeRel(ref s); }
            }

            // Without a D3D11 device manager, sync SIMD MFT has 0-frame delay (~3.5 ms) vs system-memory DMA upload (~15 ms).
            bool preferSync = Environment.ProcessorCount >= 4;
            uint firstPass = (preferSync ? MFT_ENUM_FLAG_SYNCMFT : MFT_ENUM_FLAG_HARDWARE) | MFT_ENUM_FLAG_SORTANDFILTER;
            uint secondPass = (preferSync ? MFT_ENUM_FLAG_HARDWARE : MFT_ENUM_FLAG_SYNCMFT) | MFT_ENUM_FLAG_SORTANDFILTER;

            if (TryActivateEncoder(firstPass, !preferSync, bitrateMbps, IntPtr.Zero, false, 0, 0)) return true;
            if (TryActivateEncoder(secondPass, preferSync, bitrateMbps, IntPtr.Zero, false, 0, 0)) return true;
            return false;
        }

        private bool TryActivateEncoder(uint enumFlags, bool isHw, int bitrateMbps, IntPtr dxgiMgr, bool matchLuid, uint luidLow, int luidHigh)
        {
            MFT_REGISTER_TYPE_INFO outType = new MFT_REGISTER_TYPE_INFO();
            outType.guidMajorType = MFMediaType_Video;
            outType.guidSubtype = MFVideoFormat_H264;

            IntPtr ppActivates = IntPtr.Zero;
            uint count = 0;
            if (matchLuid)
            {
                IntPtr enumAttr = IntPtr.Zero;
                IntPtr pLuid = IntPtr.Zero;
                try
                {
                    if (MFCreateAttributes(out enumAttr, 1) != 0 || enumAttr == IntPtr.Zero) return false;
                    pLuid = Marshal.AllocHGlobal(8);
                    Marshal.WriteInt32(pLuid, 0, unchecked((int)luidLow));
                    Marshal.WriteInt32(pLuid, 4, luidHigh);
                    Guid kLuid = MFT_ENUM_ADAPTER_LUID;
                    Vt<SetBlobDel>(enumAttr, 26)(enumAttr, ref kLuid, pLuid, 8);
                    if (MFTEnum2(MFT_CATEGORY_VIDEO_ENCODER, enumFlags, IntPtr.Zero, ref outType, enumAttr, out ppActivates, out count) != 0 || count == 0)
                        return false;
                }
                catch { return false; }
                finally
                {
                    if (pLuid != IntPtr.Zero) Marshal.FreeHGlobal(pLuid);
                    SafeRel(ref enumAttr);
                }
            }
            else
            {
                if (MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, enumFlags, IntPtr.Zero, ref outType, out ppActivates, out count) != 0 || count == 0)
                    return false;
            }

            try
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr act = Marshal.ReadIntPtr(ppActivates, (int)(i * IntPtr.Size));
                    if (act == IntPtr.Zero) continue;

                    string name = ReadFriendlyName(act);
                    IntPtr mft = IntPtr.Zero;
                    Guid gMft = IID_IMFTransform;
                    if (Vt<ActivateDel>(act, 33)(act, ref gMft, out mft) != 0 || mft == IntPtr.Zero) continue;

                    bool isAsync = false;
                    IntPtr attrs = IntPtr.Zero;
                    if (Vt<GetAttrsDel>(mft, 8)(mft, out attrs) == 0 && attrs != IntPtr.Zero)
                    {
                        uint asyncVal = 0;
                        Guid kAsync = MF_TRANSFORM_ASYNC;
                        if (Vt<GetU32Del>(attrs, 7)(attrs, ref kAsync, out asyncVal) == 0 && asyncVal != 0)
                        {
                            isAsync = true;
                            Guid kUnlock = MF_TRANSFORM_ASYNC_UNLOCK;
                            Vt<SetU32Del>(attrs, 21)(attrs, ref kUnlock, 1);
                        }
                        SafeRel(ref attrs);
                    }

                    if (dxgiMgr != IntPtr.Zero)
                    {
                        if (Vt<ProcMsgDel>(mft, 23)(mft, MFT_MESSAGE_SET_D3D_MANAGER, (UIntPtr)(ulong)dxgiMgr.ToInt64()) != 0)
                        {
                            SafeRel(ref mft);
                            continue;
                        }
                    }

                    Guid gApi = IID_ICodecAPI;
                    IntPtr api = IntPtr.Zero;
                    if (Vt<QiDel>(mft, 0)(mft, ref gApi, out api) == 0 && api != IntPtr.Zero)
                    {
                        _codecApi = api;
                        _fnCodecSet = Vt<CodecSetValDel>(_codecApi, 9);
                        ApplyLowLatencyCodecSettings(bitrateMbps);
                    }

                    if (ConfigureMft(mft, bitrateMbps))
                    {
                        // Re-apply after media types for MFTs that reset CodecAPI on SetOutputType
                        ApplyLowLatencyCodecSettings(bitrateMbps);
                        _mft = mft;
                        _fnProcIn = Vt<ProcInDel>(_mft, 24);
                        _fnProcOut = Vt<ProcOutDel>(_mft, 25);
                        _isAsyncMft = isAsync;
                        _pendingInputs = 0;
                        _readyPackets.Clear();
                        if (isAsync)
                        {
                            Guid gEv = IID_IMFMediaEventGenerator;
                            IntPtr evGen;
                            if (Vt<QiDel>(mft, 0)(mft, ref gEv, out evGen) == 0 && evGen != IntPtr.Zero)
                            {
                                _eventGen = evGen;
                                _fnGetEvent = Vt<GetEventDel>(_eventGen, 3);
                            }
                        }
                        if (!_mftProvidesSamples) EnsureReusableOutputSample(_outBufSize);
                        EncoderName = string.IsNullOrEmpty(name) ? (isHw ? "HW H.264" : "H.264 Low-Latency") : name;
                        IsHardware = isHw;
                        return true;
                    }
                    _fnCodecSet = null;
                    SafeRel(ref _codecApi);
                    SafeRel(ref mft);
                }
                return false;
            }
            finally
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr act = Marshal.ReadIntPtr(ppActivates, (int)(i * IntPtr.Size));
                    SafeRel(ref act);
                }
                CoTaskMemFree(ppActivates);
            }
        }

        private void EnsureReusableOutputSample(uint size)
        {
            if (_reusableOutSample != IntPtr.Zero && _reusableOutBuf != IntPtr.Zero && _outBufSize >= size) return;
            SafeRel(ref _reusableOutBuf);
            SafeRel(ref _reusableOutSample);
            IntPtr os = IntPtr.Zero, ob = IntPtr.Zero;
            if (MFCreateSample(out os) == 0 && MFCreateMemoryBuffer(size, out ob) == 0)
            {
                Vt<AddBufDel>(os, 42)(os, ob);
                _reusableOutSample = os;
                _reusableOutBuf = ob;
            }
            else { SafeRel(ref ob); SafeRel(ref os); }
        }

        private bool TrySetOutputType(IntPtr mft, int bitrateMbps, uint profile, uint level)
        {
            IntPtr outMt = IntPtr.Zero;
            try
            {
                if (MFCreateMediaType(out outMt) != 0) return false;
                SetTypeGuid(outMt, MF_MT_MAJOR_TYPE, MFMediaType_Video);
                SetTypeGuid(outMt, MF_MT_SUBTYPE, MFVideoFormat_H264);
                SetTypeU32(outMt, MF_MT_AVG_BITRATE, (uint)(Math.Max(2, Math.Min(30, bitrateMbps)) * 1000000));
                SetTypeU32(outMt, MF_MT_INTERLACE_MODE, 2);
                SetTypeU64(outMt, MF_MT_FRAME_SIZE, PackU64((uint)_width, (uint)_height));
                SetTypeU64(outMt, MF_MT_FRAME_RATE, PackU64((uint)_fps, 1));
                SetTypeU64(outMt, MF_MT_PIXEL_ASPECT_RATIO, PackU64(1, 1));
                if (profile != 0u) SetTypeU32(outMt, MF_MT_MPEG2_PROFILE, profile);
                if (level != 0u) SetTypeU32(outMt, MF_MT_MPEG2_LEVEL, level);
                return Vt<SetTypeDel>(mft, 16)(mft, 0, outMt, 0) == 0;
            }
            finally { SafeRel(ref outMt); }
        }

        private bool ConfigureMft(IntPtr mft, int bitrateMbps)
        {
            IntPtr inMt = IntPtr.Zero;
            try
            {
                // H.264 Level 4.2 ceiling: <= 8,704 macroblocks/frame and <= 522,240 MB/s
                // Keeps 1920x1152@60 (8,640 MBs, 518,400 MB/s) & 1536x1152@60 on Baseline/L4.2 for mobile HW decoders.
                long macroblocks = (long)((_width + 15) / 16) * ((_height + 15) / 16);
                bool fitsLevel42 = (macroblocks <= 8704L && macroblocks * _fps <= 522240L);
                uint targetProfile = (macroblocks <= 8704L) ? 66u : 77u;
                uint targetLevel = fitsLevel42 ? 42u : 0u;

                bool outOk = TrySetOutputType(mft, bitrateMbps, targetProfile, targetLevel);
                if (!outOk && targetProfile == 66u && targetLevel != 0u)
                    outOk = TrySetOutputType(mft, bitrateMbps, 77u, targetLevel);
                if (!outOk && targetLevel != 0u)
                    outOk = TrySetOutputType(mft, bitrateMbps, targetProfile, 0u);
                if (!outOk)
                    outOk = TrySetOutputType(mft, bitrateMbps, 0u, 0u);
                if (!outOk) return false;

                if (MFCreateMediaType(out inMt) != 0) return false;
                SetTypeGuid(inMt, MF_MT_MAJOR_TYPE, MFMediaType_Video);
                SetTypeGuid(inMt, MF_MT_SUBTYPE, MFVideoFormat_NV12);
                SetTypeU32(inMt, MF_MT_INTERLACE_MODE, 2);
                SetTypeU64(inMt, MF_MT_FRAME_SIZE, PackU64((uint)_width, (uint)_height));
                SetTypeU64(inMt, MF_MT_FRAME_RATE, PackU64((uint)_fps, 1));
                SetTypeU64(inMt, MF_MT_PIXEL_ASPECT_RATIO, PackU64(1, 1));

                if (Vt<SetTypeDel>(mft, 15)(mft, 0, inMt, 0) != 0) return false;

                MFT_OUTPUT_STREAM_INFO oInfo;
                if (Vt<GetOutInfoDel>(mft, 7)(mft, 0, out oInfo) != 0) return false;
                _mftProvidesSamples = (oInfo.dwFlags & 0x300) != 0;
                _outBufSize = oInfo.cbSize > 0 ? oInfo.cbSize : (uint)(_width * _height);

                Vt<ProcMsgDel>(mft, 23)(mft, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, UIntPtr.Zero);
                Vt<ProcMsgDel>(mft, 23)(mft, MFT_MESSAGE_NOTIFY_START_OF_STREAM, UIntPtr.Zero);
                return true;
            }
            finally { SafeRel(ref inMt); }
        }

        private void ApplyLowLatencyCodecSettings(int bitrateMbps)
        {
            if (_codecApi == IntPtr.Zero || _fnCodecSet == null) return;
            try
            {
                SetCodecBool(CODECAPI_AVLowLatencyMode, true);
                SetCodecBool(CODECAPI_AVEncH264CABACEnable, false);
                SetCodecU32(CODECAPI_AVEncMPVDefaultBPictureCount, 0);
                SetCodecU32(CODECAPI_AVEncCommonQualityVsSpeed, 0);
                SetCodecU32(CODECAPI_AVEncCommonRateControlMode, 3);
                SetCodecU32(CODECAPI_AVEncMPVGOPSize, (uint)_fps);
                ApplyBitrateSettings((uint)(Math.Max(2, Math.Min(24, bitrateMbps)) * 1000000));
            }
            catch { }
        }

        private void ApplyBitrateSettings(uint meanBps)
        {
            uint clamped = Math.Max(2000000u, Math.Min(24000000u, meanBps));
            _targetBitrateBps = clamped;
            if (_codecApi == IntPtr.Zero || _fnCodecSet == null) return;
            try
            {
                uint maxBps = (uint)Math.Min(30000000UL, ((ulong)clamped * 4UL) / 3UL);
                uint bufBytes = (uint)Math.Max(131072UL, (ulong)clamped / 16UL);
                SetCodecU32(CODECAPI_AVEncCommonMeanBitRate, clamped);
                SetCodecU32(CODECAPI_AVEncCommonMaxBitRate, maxBps);
                SetCodecU32(CODECAPI_AVEncCommonBufferSize, bufBytes);
            }
            catch { }
        }

        public void SetTargetBitrateMbps(double mbps)
        {
            long rawBps = (long)Math.Round(mbps * 1000000.0);
            uint clamped = (uint)Math.Max(2000000L, Math.Min(24000000L, rawBps));
            if (Math.Abs((long)clamped - (long)_targetBitrateBps) < 400000L) return;
            ApplyBitrateSettings(clamped);
        }

        public void ResetMuxerTimeline()
        {
            _readyPackets.Clear();
            if (_muxer != null) _muxer.ResetTimeline();
        }

        public void ForceKeyFrame()
        {
            if (_codecApi == IntPtr.Zero || _fnCodecSet == null) return;
            try { SetCodecU32(CODECAPI_AVEncVideoForceKeyFrame, 1); } catch { }
        }

        /// <summary>
        /// Zero-copy GPU encode directly from DXGI desktop ID3D11Texture2D (BGRA) -> GPU VideoProcessor NV12
        /// -> Hardware H.264 MFT -> single-allocation Second Screen wire packet.
        /// </summary>
        public byte[] EncodeGpuTexturePacket(IntPtr srcBgraTex, byte pktType, uint fid, long tsMs, bool wantFmp4, out bool isKeyFrame, out byte[] newInitSegment)
        {
            isKeyFrame = false;
            newInitSegment = null;
            if (!IsGpuZeroCopy || _mft == IntPtr.Zero || srcBgraTex == IntPtr.Zero) return null;

            int slot = _ringIdx;
            _ringIdx = (_ringIdx + 1) % _gpuSamples.Length;
            IntPtr sample = _gpuSamples[slot];
            if (sample == IntPtr.Zero) return null;

            // Pure VRAM copy + GPU VideoProcessor BGRA->NV12 (0 CPU bytes touched)
            _fnGpuCopy(_borrowedCtx, _gpuBgraTex, srcBgraTex);
            D3D11_VIDEO_PROCESSOR_STREAM strm = new D3D11_VIDEO_PROCESSOR_STREAM();
            strm.Enable = 1;
            strm.pInputSurface = _vpInView;
            if (_fnVpBlt(_videoCtx, _vp, _vpOutView[slot], (uint)_frameIndex, 1, ref strm) != 0) return null;
            _fnGpuFlush(_borrowedCtx);

            return SubmitSampleAndPull(sample, pktType, fid, tsMs, wantFmp4, out isKeyFrame, out newInitSegment);
        }

        /// <summary>
        /// Encodes a CPU BGRA frame directly into a single-allocation Second Screen wire packet.
        /// When GPU zero-copy mode is active (e.g., idle forced-keyframe fallback), uploads once to GPU VideoProcessor.
        /// </summary>
        public unsafe byte[] EncodeCpuPacket(byte[] bgra, int stride, byte pktType, uint fid, long tsMs, bool wantFmp4, out bool isKeyFrame, out byte[] newInitSegment)
        {
            isKeyFrame = false;
            newInitSegment = null;
            if (_mft == IntPtr.Zero || bgra == null) return null;

            if (IsGpuZeroCopy)
            {
                int slot = _ringIdx;
                _ringIdx = (_ringIdx + 1) % _gpuSamples.Length;
                IntPtr sample = _gpuSamples[slot];
                if (sample == IntPtr.Zero) return null;

                fixed (byte* pSrc = bgra)
                {
                    _fnGpuUpdateSub(_borrowedCtx, _gpuBgraTex, 0, IntPtr.Zero, (IntPtr)pSrc, (uint)stride, 0);
                }
                D3D11_VIDEO_PROCESSOR_STREAM strm = new D3D11_VIDEO_PROCESSOR_STREAM();
                strm.Enable = 1;
                strm.pInputSurface = _vpInView;
                if (_fnVpBlt(_videoCtx, _vp, _vpOutView[slot], (uint)_frameIndex, 1, ref strm) != 0) return null;
                _fnGpuFlush(_borrowedCtx);

                return SubmitSampleAndPull(sample, pktType, fid, tsMs, wantFmp4, out isKeyFrame, out newInitSegment);
            }

            int cpuSlot = _ringIdx;
            _ringIdx = (_ringIdx + 1) % _inSamples.Length;
            IntPtr inSample = _inSamples[cpuSlot];
            IntPtr inBuf = _inBufs[cpuSlot];
            if (inSample == IntPtr.Zero || inBuf == IntPtr.Zero) return null;

            IntPtr pData; uint maxLen, curLen;
            if (Vt<LockBufDel>(inBuf, 3)(inBuf, out pData, out maxLen, out curLen) != 0) return null;
            try { ConvertBgraToNv12Direct(bgra, stride, _width, _height, pData); }
            finally { Vt<UnlockBufDel>(inBuf, 4)(inBuf); }
            Vt<SetCurLenDel>(inBuf, 6)(inBuf, (uint)_nv12Size);

            return SubmitSampleAndPull(inSample, pktType, fid, tsMs, wantFmp4, out isKeyFrame, out newInitSegment);
        }

        private byte[] SubmitSampleAndPull(IntPtr inSample, byte pktType, uint fid, long tsMs, bool wantFmp4, out bool isKeyFrame, out byte[] newInitSegment)
        {
            isKeyFrame = false;
            newInitSegment = null;

            long dur100ns = 10000000L / _fps;
            Vt<SetI64Del>(inSample, 36)(inSample, _frameIndex * dur100ns);
            Vt<SetI64Del>(inSample, 38)(inSample, dur100ns);
            _frameIndex++;

            if (!_isAsyncMft || _eventGen == IntPtr.Zero)
            {
                if (_fnProcIn(_mft, 0, inSample, 0) != 0) return null;
                return PullOneOutputPacket(pktType, fid, tsMs, wantFmp4, ref isKeyFrame, out newInitSegment);
            }

            // Bounded non-deadlocking, zero-frame-drop async MFT event loop
            long deadline = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 90L) / 1000L; // 90ms hard watchdog

            // 1. Obtain a NeedInput token before ProcessInput (never dropping any HaveOutput that arrives first)
            while (_pendingInputs == 0 && Stopwatch.GetTimestamp() < deadline)
            {
                uint met;
                if (!TryPollEventUntil(deadline, out met)) break;
                if (met == METransformNeedInput)
                {
                    _pendingInputs++;
                }
                else if (met == METransformHaveOutput)
                {
                    bool qKey = false;
                    byte[] qInit;
                    byte[] qPkt = PullOneOutputPacket(pktType, fid, tsMs, wantFmp4, ref qKey, out qInit);
                    if (qPkt != null)
                        _readyPackets.Enqueue(new QueuedPacket { Packet = qPkt, IsKey = qKey, NewInit = qInit });
                }
            }

            if (_pendingInputs > 0)
            {
                _pendingInputs--;
                if (_fnProcIn(_mft, 0, inSample, 0) != 0)
                    return DequeueReady(out isKeyFrame, out newInitSegment);
            }

            // 2. If we already queued an output before ProcessInput, drain non-blocking events and return in FIFO order
            if (_readyPackets.Count > 0)
            {
                DrainNonBlockingEvents(pktType, fid, tsMs, wantFmp4);
                return DequeueReady(out isKeyFrame, out newInitSegment);
            }

            // 3. Wait (bounded) for METransformHaveOutput for this exact frame (0-frame latency on low-latency QSV!)
            while (Stopwatch.GetTimestamp() < deadline)
            {
                uint met;
                if (!TryPollEventUntil(deadline, out met)) break;
                if (met == METransformHaveOutput)
                {
                    byte[] res = PullOneOutputPacket(pktType, fid, tsMs, wantFmp4, ref isKeyFrame, out newInitSegment);
                    DrainNonBlockingEvents(pktType, fid, tsMs, wantFmp4);
                    return res;
                }
                if (met == METransformNeedInput)
                {
                    _pendingInputs++;
                    // Give hardware up to 12ms for HaveOutput so ~5ms QSV completes synchronously without frame drops
                    long shortEnd = Math.Min(deadline, Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 12L) / 1000L);
                    uint m2;
                    while (TryPollEventUntil(shortEnd, out m2))
                    {
                        if (m2 == METransformNeedInput) _pendingInputs++;
                        else if (m2 == METransformHaveOutput)
                        {
                            return PullOneOutputPacket(pktType, fid, tsMs, wantFmp4, ref isKeyFrame, out newInitSegment);
                        }
                    }
                    break;
                }
            }
            return DequeueReady(out isKeyFrame, out newInitSegment);
        }

        public byte[] TryDrainPendingOutput(byte pktType, uint fid, long tsMs, bool wantFmp4, out bool isKeyFrame, out byte[] newInitSegment)
        {
            isKeyFrame = false;
            newInitSegment = null;
            if (_readyPackets.Count > 0)
            {
                return DequeueReady(out isKeyFrame, out newInitSegment);
            }
            if (_mft == IntPtr.Zero || !_isAsyncMft || _eventGen == IntPtr.Zero || _fnGetEvent == null)
            {
                return null;
            }
            long shortEnd = Stopwatch.GetTimestamp() + (Stopwatch.Frequency * 4L) / 1000L;
            uint met;
            while (TryPollEventUntil(shortEnd, out met))
            {
                if (met == METransformNeedInput)
                {
                    _pendingInputs++;
                }
                else if (met == METransformHaveOutput)
                {
                    byte[] res = PullOneOutputPacket(pktType, fid, tsMs, wantFmp4, ref isKeyFrame, out newInitSegment);
                    DrainNonBlockingEvents(pktType, fid, tsMs, wantFmp4);
                    if (res != null) return res;
                    return DequeueReady(out isKeyFrame, out newInitSegment);
                }
            }
            return DequeueReady(out isKeyFrame, out newInitSegment);
        }

        private byte[] DequeueReady(out bool isKeyFrame, out byte[] newInitSegment)
        {
            if (_readyPackets.Count > 0)
            {
                QueuedPacket q = _readyPackets.Dequeue();
                isKeyFrame = q.IsKey;
                newInitSegment = q.NewInit;
                return q.Packet;
            }
            isKeyFrame = false;
            newInitSegment = null;
            return null;
        }

        private bool TryPollEventUntil(long deadlineTick, out uint met)
        {
            met = 0;
            int spin = 0;
            while (true)
            {
                IntPtr ev;
                if (_fnGetEvent(_eventGen, MF_EVENT_FLAG_NO_WAIT, out ev) == 0 && ev != IntPtr.Zero)
                {
                    Vt<GetEventTypeDel>(ev, 33)(ev, out met);
                    SafeRel(ref ev);
                    return true;
                }
                if (Stopwatch.GetTimestamp() >= deadlineTick) return false;
                spin++;
                if (spin < 32) Thread.SpinWait(64);
                else if (spin < 64) Thread.Sleep(0);
                else Thread.Sleep(1);
            }
        }

        private void DrainNonBlockingEvents(byte pktType, uint fid, long tsMs, bool wantFmp4)
        {
            if (_eventGen == IntPtr.Zero || _fnGetEvent == null) return;
            for (int i = 0; i < 4; i++)
            {
                IntPtr ev;
                if (_fnGetEvent(_eventGen, MF_EVENT_FLAG_NO_WAIT, out ev) != 0 || ev == IntPtr.Zero) break;
                uint met = 0;
                Vt<GetEventTypeDel>(ev, 33)(ev, out met);
                SafeRel(ref ev);
                if (met == METransformNeedInput) _pendingInputs++;
                else if (met == METransformHaveOutput && _readyPackets.Count < 4)
                {
                    bool qKey = false;
                    byte[] qInit;
                    byte[] qPkt = PullOneOutputPacket(pktType, fid, tsMs, wantFmp4, ref qKey, out qInit);
                    if (qPkt != null)
                        _readyPackets.Enqueue(new QueuedPacket { Packet = qPkt, IsKey = qKey, NewInit = qInit });
                }
            }
        }

        private unsafe byte[] PullOneOutputPacket(byte pktType, uint fid, long tsMs, bool wantFmp4, ref bool isKeyFrame, out byte[] newInitSegment)
        {
            newInitSegment = null;
            IntPtr ownedOutSample = IntPtr.Zero;
            try
            {
                MFT_OUTPUT_DATA_BUFFER odb = new MFT_OUTPUT_DATA_BUFFER();
                odb.dwStreamID = 0;
                if (!_mftProvidesSamples)
                {
                    if (_reusableOutSample == IntPtr.Zero) EnsureReusableOutputSample(_outBufSize);
                    if (_reusableOutBuf != IntPtr.Zero) Vt<SetCurLenDel>(_reusableOutBuf, 6)(_reusableOutBuf, 0);
                    odb.pSample = _reusableOutSample;
                }

                uint status;
                int hrOut = _fnProcOut(_mft, 0, 1, ref odb, out status);
                if (hrOut == MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    IntPtr newMt;
                    if (Vt<GetAvailTypeDel>(_mft, 14)(_mft, 0, 0, out newMt) == 0 && newMt != IntPtr.Zero)
                    {
                        Vt<SetTypeDel>(_mft, 16)(_mft, 0, newMt, 0);
                        SafeRel(ref newMt);
                        MFT_OUTPUT_STREAM_INFO oi;
                        if (Vt<GetOutInfoDel>(_mft, 7)(_mft, 0, out oi) == 0 && oi.cbSize > 0)
                        {
                            _outBufSize = oi.cbSize;
                            if (!_mftProvidesSamples)
                            {
                                EnsureReusableOutputSample(_outBufSize);
                                odb.pSample = _reusableOutSample;
                            }
                        }
                        hrOut = _fnProcOut(_mft, 0, 1, ref odb, out status);
                    }
                }
                if (hrOut == MF_E_TRANSFORM_NEED_MORE_INPUT || hrOut != 0 || odb.pSample == IntPtr.Zero) return null;

                IntPtr outSample = odb.pSample;
                if (_mftProvidesSamples) ownedOutSample = outSample;

                uint cleanPt = 0;
                Guid kCp = MFSampleExtension_CleanPoint;
                if (Vt<GetU32Del>(outSample, 7)(outSample, ref kCp, out cleanPt) == 0 && cleanPt != 0)
                    isKeyFrame = true;

                IntPtr contig = IntPtr.Zero;
                if (Vt<ToContigDel>(outSample, 41)(outSample, out contig) != 0 || contig == IntPtr.Zero) return null;
                try
                {
                    IntPtr pOut; uint maxL, curL;
                    if (Vt<LockBufDel>(contig, 3)(contig, out pOut, out maxL, out curL) != 0 || curL == 0) return null;
                    try
                    {
                        return _muxer.MuxPointerToPacket((byte*)pOut.ToPointer(), (int)curL, pktType, fid, tsMs, wantFmp4, ref isKeyFrame, out newInitSegment);
                    }
                    finally { Vt<UnlockBufDel>(contig, 4)(contig); }
                }
                finally { SafeRel(ref contig); }
            }
            finally { SafeRel(ref ownedOutSample); }
        }

        private static unsafe void ConvertBgraToNv12Direct(byte[] bgra, int stride, int w, int h, IntPtr dstNv12)
        {
            int yPlaneSize = w * h;
            int rowPairs = h >> 1;
            int workers = Math.Max(1, Math.Min(Environment.ProcessorCount, 10));
            int rowsPerBand = (rowPairs + workers - 1) / workers;
            GCHandle pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                IntPtr srcBase = pin.AddrOfPinnedObject();
                Parallel.For(0, workers, delegate(int band)
                {
                    int rpStart = band * rowsPerBand;
                    int rpEnd = Math.Min(rowPairs, rpStart + rowsPerBand);
                    if (rpStart >= rpEnd) return;
                    byte* pSrc = (byte*)srcBase.ToPointer();
                    byte* pDst = (byte*)dstNv12.ToPointer();
                    for (int rp = rpStart; rp < rpEnd; rp++)
                    {
                        int y = rp << 1;
                        uint* s0 = (uint*)(pSrc + (long)y * stride);
                        uint* s1 = (uint*)(pSrc + (long)(y + 1) * stride);
                        byte* y0 = pDst + (long)y * w;
                        byte* y1 = y0 + w;
                        byte* uv = pDst + yPlaneSize + (long)rp * w;

                        for (int x = 0; x < w; x += 2)
                        {
                            uint c00 = s0[x], c01 = s0[x + 1];
                            uint c10 = s1[x], c11 = s1[x + 1];
                            int b00 = (int)(c00 & 0xFF), g00 = (int)((c00 >> 8) & 0xFF), r00 = (int)((c00 >> 16) & 0xFF);
                            int b01 = (int)(c01 & 0xFF), g01 = (int)((c01 >> 8) & 0xFF), r01 = (int)((c01 >> 16) & 0xFF);
                            int b10 = (int)(c10 & 0xFF), g10 = (int)((c10 >> 8) & 0xFF), r10 = (int)((c10 >> 16) & 0xFF);
                            int b11 = (int)(c11 & 0xFF), g11 = (int)((c11 >> 8) & 0xFF), r11 = (int)((c11 >> 16) & 0xFF);

                            y0[x]     = (byte)(((66 * r00 + 129 * g00 + 25 * b00 + 128) >> 8) + 16);
                            y0[x + 1] = (byte)(((66 * r01 + 129 * g01 + 25 * b01 + 128) >> 8) + 16);
                            y1[x]     = (byte)(((66 * r10 + 129 * g10 + 25 * b10 + 128) >> 8) + 16);
                            y1[x + 1] = (byte)(((66 * r11 + 129 * g11 + 25 * b11 + 128) >> 8) + 16);

                            int r = (r00 + r01 + r10 + r11) >> 2;
                            int g = (g00 + g01 + g10 + g11) >> 2;
                            int b = (b00 + b01 + b10 + b11) >> 2;
                            uv[x]     = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                            uv[x + 1] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
                        }
                    }
                });
            }
            finally { pin.Free(); }
        }

        private void SetCodecBool(Guid api, bool v)
        {
            VARIANT_BOOL_OR_U32 vr = new VARIANT_BOOL_OR_U32();
            vr.vt = 11; vr.val = v ? -1 : 0;
            _fnCodecSet(_codecApi, ref api, ref vr);
        }

        private void SetCodecU32(Guid api, uint v)
        {
            VARIANT_BOOL_OR_U32 vr = new VARIANT_BOOL_OR_U32();
            vr.vt = 19; vr.val = v;
            _fnCodecSet(_codecApi, ref api, ref vr);
        }

        private static string ReadFriendlyName(IntPtr attrs)
        {
            IntPtr buf = Marshal.AllocHGlobal(512);
            try
            {
                Guid k = MFT_FRIENDLY_NAME_Attribute;
                uint outCch;
                return Vt<GetStrDel>(attrs, 12)(attrs, ref k, buf, 255, out outCch) == 0 ? Marshal.PtrToStringUni(buf) : "";
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        private static void SetTypeGuid(IntPtr mt, Guid k, Guid v) { Vt<SetGuidDel>(mt, 24)(mt, ref k, ref v); }
        private static void SetTypeU32(IntPtr mt, Guid k, uint v) { Vt<SetU32Del>(mt, 21)(mt, ref k, v); }
        private static void SetTypeU64(IntPtr mt, Guid k, ulong v) { Vt<SetU64Del>(mt, 22)(mt, ref k, v); }
        private static ulong PackU64(uint hi, uint lo) { return ((ulong)hi << 32) | lo; }

        public void Dispose()
        {
            _fnProcIn = null; _fnProcOut = null; _fnGetEvent = null; _fnCodecSet = null;
            _fnGpuCopy = null; _fnGpuUpdateSub = null; _fnGpuFlush = null; _fnVpBlt = null;
            _readyPackets.Clear();

            SafeRel(ref _eventGen);
            SafeRel(ref _codecApi);
            SafeRel(ref _mft);

            for (int i = 0; i < _gpuSamples.Length; i++)
            {
                SafeRel(ref _gpuSamples[i]);
                SafeRel(ref _vpOutView[i]);
                SafeRel(ref _gpuNv12Tex[i]);
            }
            SafeRel(ref _vpInView);
            SafeRel(ref _gpuBgraTex);
            SafeRel(ref _vp);
            SafeRel(ref _vpEnum);
            SafeRel(ref _videoCtx);
            SafeRel(ref _videoDev);
            SafeRel(ref _dxgiMgr);
            _borrowedDev = IntPtr.Zero;
            _borrowedCtx = IntPtr.Zero;

            for (int i = 0; i < _inSamples.Length; i++)
            {
                SafeRel(ref _inBufs[i]);
                SafeRel(ref _inSamples[i]);
            }
            SafeRel(ref _reusableOutBuf);
            SafeRel(ref _reusableOutSample);

            IsGpuZeroCopy = false;
            IsHardware = false;
            _isAsyncMft = false;
            _pendingInputs = 0;
        }
    }

    /// <summary>
    /// Single-Allocation Constant-Cadence ISO BMFF fMP4 & WebCodecs Wire Packetizer.
    /// Reads Annex-B directly from MF's locked buffer pointer and writes the 14-byte wire header +
    /// fMP4 moof/mdat (or raw Annex-B) into a single byte[] with zero intermediate copies.
    /// </summary>
    internal sealed class Fmp4Muxer
    {
        private readonly int _w, _h;
        private readonly uint _timescale = 90000;
        private readonly uint _frameDur;
        private uint _seqNum = 1;
        private ulong _decodeTime = 0;
        private bool _awaitingKeyFrame = true;
        private long _lastFrameTick = 0;
        private byte[] _sps, _pps;
        private readonly int[] _nalStarts = new int[32];
        private readonly int[] _nalLens = new int[32];

        public byte[] InitSegment { get; private set; }
        public string AvcCodecString { get; private set; }

        public Fmp4Muxer(int w, int h, int fps)
        {
            _w = w; _h = h;
            _frameDur = (uint)(_timescale / Math.Max(1, fps));
            AvcCodecString = "avc1.42E01E";
        }

        public void ResetTimeline()
        {
            _seqNum = 1;
            _decodeTime = 0;
            _awaitingKeyFrame = true;
            _lastFrameTick = 0;
        }

        public unsafe byte[] MuxPointerToPacket(byte* src, int len, byte pktType, uint fid, long tsMs, bool wantFmp4, ref bool isKeyFrame, out byte[] newInitSegment)
        {
            newInitSegment = null;
            if (src == null || len <= 0) return null;

            int vclCount = 0, mdatPayloadLen = 0;
            int i = 0;
            while (i < len)
            {
                int sc = FindStartCodePtr(src, len, i);
                if (sc < 0) break;
                int start = sc + ((sc + 2 < len && src[sc + 2] == 1) ? 3 : 4);
                int next = FindStartCodePtr(src, len, start);
                int end = next < 0 ? len : next;
                int nlen = end - start;
                if (nlen > 0)
                {
                    int nt = src[start] & 0x1F;
                    if (nt == 7)
                    {
                        _sps = new byte[nlen];
                        Marshal.Copy((IntPtr)(src + start), _sps, 0, nlen);
                        if (nlen >= 4) AvcCodecString = string.Format("avc1.{0:X2}{1:X2}{2:X2}", _sps[1], _sps[2], _sps[3]);
                    }
                    else if (nt == 8)
                    {
                        _pps = new byte[nlen];
                        Marshal.Copy((IntPtr)(src + start), _pps, 0, nlen);
                    }
                    else if ((nt == 1 || nt == 5) && vclCount < _nalStarts.Length)
                    {
                        if (nt == 5) isKeyFrame = true;
                        _nalStarts[vclCount] = start;
                        _nalLens[vclCount] = nlen;
                        vclCount++;
                        mdatPayloadLen += 4 + nlen;
                    }
                }
                i = end;
            }

            const int WireHdr = 14;
            if (!wantFmp4)
            {
                byte[] rawPkt = new byte[WireHdr + len];
                WriteWireHeader(rawPkt, pktType, fid, tsMs, isKeyFrame ? (byte)1 : (byte)0);
                Marshal.Copy((IntPtr)src, rawPkt, WireHdr, len);
                return rawPkt;
            }

            if (InitSegment == null && _sps != null && _pps != null)
            {
                InitSegment = BuildInitSegment(_w, _h, _sps, _pps, _timescale);
                newInitSegment = InitSegment;
            }
            if (InitSegment == null || vclCount == 0) return null;
            if (_awaitingKeyFrame)
            {
                if (!isKeyFrame) return null;
                _awaitingKeyFrame = false;
            }

            long nowTick = Stopwatch.GetTimestamp();
            uint dur = _frameDur;
            if (_lastFrameTick != 0 && !isKeyFrame)
            {
                long elapsed90k = ((nowTick - _lastFrameTick) * (long)_timescale) / Stopwatch.Frequency;
                if (elapsed90k >= 1000L && elapsed90k <= 7650L)
                    dur = (uint)elapsed90k;
            }
            _lastFrameTick = nowTick;

            // Single-allocation [14-byte wire header][100-byte moof][8-byte mdat hdr][AVCC payload]
            const int MoofLen = 100;
            const int Fmp4Hdr = 108;
            byte[] pkt = new byte[WireHdr + Fmp4Hdr + mdatPayloadLen];
            WriteWireHeader(pkt, pktType, fid, tsMs, isKeyFrame ? (byte)1 : (byte)0);

            int o = WireHdr;
            WriteU32BE(pkt, o + 0, MoofLen); WriteTag(pkt, o + 4, 'm', 'o', 'o', 'f');
            WriteU32BE(pkt, o + 8, 16); WriteTag(pkt, o + 12, 'm', 'f', 'h', 'd');
            WriteU32BE(pkt, o + 20, _seqNum++);
            WriteU32BE(pkt, o + 24, 76); WriteTag(pkt, o + 28, 't', 'r', 'a', 'f');
            WriteU32BE(pkt, o + 32, 16); WriteTag(pkt, o + 36, 't', 'f', 'h', 'd');
            pkt[o + 41] = 0x02; WriteU32BE(pkt, o + 44, 1);
            WriteU32BE(pkt, o + 48, 20); WriteTag(pkt, o + 52, 't', 'f', 'd', 't');
            pkt[o + 56] = 1;
            WriteU32BE(pkt, o + 60, (uint)(_decodeTime >> 32));
            WriteU32BE(pkt, o + 64, (uint)(_decodeTime & 0xFFFFFFFF));
            WriteU32BE(pkt, o + 68, 32); WriteTag(pkt, o + 72, 't', 'r', 'u', 'n');
            pkt[o + 78] = 0x07; pkt[o + 79] = 0x01;
            WriteU32BE(pkt, o + 80, 1);
            WriteU32BE(pkt, o + 84, Fmp4Hdr);
            WriteU32BE(pkt, o + 88, dur);
            WriteU32BE(pkt, o + 92, (uint)mdatPayloadLen);
            WriteU32BE(pkt, o + 96, isKeyFrame ? 0x02000000u : 0x01010000u);
            WriteU32BE(pkt, o + 100, (uint)(8 + mdatPayloadLen));
            WriteTag(pkt, o + 104, 'm', 'd', 'a', 't');

            int pos = WireHdr + Fmp4Hdr;
            for (int n = 0; n < vclCount; n++)
            {
                int nl = _nalLens[n];
                WriteU32BE(pkt, pos, (uint)nl);
                Marshal.Copy((IntPtr)(src + _nalStarts[n]), pkt, pos + 4, nl);
                pos += 4 + nl;
            }

            _decodeTime += dur;
            return pkt;
        }

        private static void WriteWireHeader(byte[] pkt, byte type, uint fid, long tsMs, byte flags)
        {
            pkt[0] = type;
            pkt[1] = (byte)(fid & 0xFF);
            pkt[2] = (byte)((fid >> 8) & 0xFF);
            pkt[3] = (byte)((fid >> 16) & 0xFF);
            pkt[4] = (byte)((fid >> 24) & 0xFF);
            ulong u = unchecked((ulong)tsMs);
            for (int k = 0; k < 8; k++) pkt[5 + k] = (byte)((u >> (k * 8)) & 0xFF);
            pkt[13] = flags;
        }

        private static unsafe int FindStartCodePtr(byte* d, int len, int from)
        {
            int limit = len - 3;
            for (int i = from; i <= limit; i++)
            {
                if (d[i] == 0 && d[i + 1] == 0)
                {
                    if (d[i + 2] == 1) return i;
                    if (i + 3 < len && d[i + 2] == 0 && d[i + 3] == 1) return i;
                }
            }
            return -1;
        }

        private static byte[] Box(string type, params byte[][] parts)
        {
            int total = 8;
            for (int i = 0; i < parts.Length; i++) total += parts[i].Length;
            byte[] b = new byte[total];
            WriteU32BE(b, 0, (uint)total);
            Encoding.ASCII.GetBytes(type, 0, 4, b, 4);
            int p = 8;
            for (int i = 0; i < parts.Length; i++)
            {
                Buffer.BlockCopy(parts[i], 0, b, p, parts[i].Length);
                p += parts[i].Length;
            }
            return b;
        }

        private static byte[] FullBox(string type, byte ver, uint flags, params byte[][] parts)
        {
            byte[] hdr = new byte[] { ver, (byte)((flags >> 16) & 0xFF), (byte)((flags >> 8) & 0xFF), (byte)(flags & 0xFF) };
            byte[][] all = new byte[parts.Length + 1][];
            all[0] = hdr;
            Array.Copy(parts, 0, all, 1, parts.Length);
            return Box(type, all);
        }

        private static byte[] BuildInitSegment(int w, int h, byte[] sps, byte[] pps, uint timescale)
        {
            byte[] ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom"), U32(512), Encoding.ASCII.GetBytes("isomiso2avc1mp41"));
            byte[] mvhdBody = new byte[96];
            WriteU32BE(mvhdBody, 8, timescale); WriteU32BE(mvhdBody, 16, 0x00010000); mvhdBody[20] = 1;
            WriteU32BE(mvhdBody, 32, 0x00010000); WriteU32BE(mvhdBody, 48, 0x00010000); WriteU32BE(mvhdBody, 64, 0x40000000); WriteU32BE(mvhdBody, 92, 2);
            byte[] mvhd = FullBox("mvhd", 0, 0, mvhdBody);

            byte[] tkhdBody = new byte[80];
            WriteU32BE(tkhdBody, 8, 1); WriteU32BE(tkhdBody, 36, 0x00010000); WriteU32BE(tkhdBody, 52, 0x00010000); WriteU32BE(tkhdBody, 68, 0x40000000);
            WriteU32BE(tkhdBody, 72, (uint)(w << 16)); WriteU32BE(tkhdBody, 76, (uint)(h << 16));
            byte[] tkhd = FullBox("tkhd", 0, 3, tkhdBody);

            byte[] mdhdBody = new byte[20];
            WriteU32BE(mdhdBody, 8, timescale); mdhdBody[16] = 0x55; mdhdBody[17] = 0xC4;
            byte[] mdhd = FullBox("mdhd", 0, 0, mdhdBody);
            byte[] hdlr = FullBox("hdlr", 0, 0, new byte[4], Encoding.ASCII.GetBytes("vide"), new byte[12], Encoding.ASCII.GetBytes("VideoHandler\0"));
            byte[] vmhd = FullBox("vmhd", 0, 1, new byte[8]);
            byte[] dinf = Box("dinf", FullBox("dref", 0, 0, U32(1), FullBox("url ", 0, 1)));

            using (MemoryStream avcCs = new MemoryStream())
            {
                avcCs.WriteByte(1);
                avcCs.WriteByte(sps.Length > 1 ? sps[1] : (byte)66);
                avcCs.WriteByte(sps.Length > 2 ? sps[2] : (byte)0xE0);
                avcCs.WriteByte(sps.Length > 3 ? sps[3] : (byte)31);
                avcCs.WriteByte(0xFF); avcCs.WriteByte(0xE1);
                avcCs.WriteByte((byte)(sps.Length >> 8)); avcCs.WriteByte((byte)sps.Length);
                avcCs.Write(sps, 0, sps.Length);
                avcCs.WriteByte(1);
                avcCs.WriteByte((byte)(pps.Length >> 8)); avcCs.WriteByte((byte)pps.Length);
                avcCs.Write(pps, 0, pps.Length);

                byte[] avc1Hdr = new byte[78];
                avc1Hdr[7] = 1; avc1Hdr[24] = (byte)(w >> 8); avc1Hdr[25] = (byte)w; avc1Hdr[26] = (byte)(h >> 8); avc1Hdr[27] = (byte)h;
                WriteU32BE(avc1Hdr, 28, 0x00480000); WriteU32BE(avc1Hdr, 32, 0x00480000); avc1Hdr[41] = 1; avc1Hdr[75] = 24; avc1Hdr[76] = 0xFF; avc1Hdr[77] = 0xFF;
                byte[] stbl = Box("stbl", FullBox("stsd", 0, 0, U32(1), Box("avc1", avc1Hdr, Box("avcC", avcCs.ToArray()))),
                    FullBox("stts", 0, 0, U32(0)), FullBox("stsc", 0, 0, U32(0)), FullBox("stsz", 0, 0, U32(0), U32(0)), FullBox("stco", 0, 0, U32(0)));
                byte[] trak = Box("trak", tkhd, Box("mdia", mdhd, hdlr, Box("minf", vmhd, dinf, stbl)));

                byte[] trexBody = new byte[20]; WriteU32BE(trexBody, 0, 1); WriteU32BE(trexBody, 4, 1);
                byte[] moov = Box("moov", mvhd, trak, Box("mvex", FullBox("trex", 0, 0, trexBody)));
                byte[] res = new byte[ftyp.Length + moov.Length];
                Buffer.BlockCopy(ftyp, 0, res, 0, ftyp.Length);
                Buffer.BlockCopy(moov, 0, res, ftyp.Length, moov.Length);
                return res;
            }
        }

        private static byte[] U32(uint v) { return new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v }; }
        private static void WriteU32BE(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
        private static void WriteTag(byte[] b, int o, char c0, char c1, char c2, char c3) { b[o] = (byte)c0; b[o + 1] = (byte)c1; b[o + 2] = (byte)c2; b[o + 3] = (byte)c3; }
    }
}
