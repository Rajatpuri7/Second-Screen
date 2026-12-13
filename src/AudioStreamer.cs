// SPDX-License-Identifier: MIT
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace SecondScreen
{
    /// <summary>
    /// Pure-COM WASAPI Loopback Audio Streamer (eRender ONLY — NEVER touches Microphone/Capture!).
    /// Captures default playback audio at native sample rate, compresses via ultra-fast IMA-ADPCM (4:1),
    /// and cleanly mutes/restores laptop speaker in "screen" mode.
    /// </summary>
    internal sealed class AudioStreamer : IDisposable
    {
        private static readonly Guid CLSID_MMDeviceEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IID_IMMDeviceEnumerator  = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
        private static readonly Guid IID_IAudioClient         = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient  = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        private static readonly Guid IID_IAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        private static readonly Guid SUBTYPE_IEEE_FLOAT       = new Guid("00000003-0000-0010-8000-00aa00389b71");
        private static readonly Guid SUBTYPE_PCM              = new Guid("00000001-0000-0010-8000-00aa00389b71");

        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;

        [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
        [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
        [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr pv);

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint RelDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetDefEpDel(IntPtr s, int flow, int role, out IntPtr dev);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ActivateDel(IntPtr s, ref Guid iid, uint clsCtx, IntPtr actParams, out IntPtr iface);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetMuteDel(IntPtr s, int mute, IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMuteDel(IntPtr s, out int mute);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMixFmtDel(IntPtr s, out IntPtr ppFmt);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int InitAcDel(IntPtr s, int shareMode, uint flags, long bufDur, long periodicity, IntPtr fmt, IntPtr sessGuid);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetSvcDel(IntPtr s, ref Guid riid, out IntPtr ppv);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int StartAcDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int StopAcDel(IntPtr s);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetNextPktDel(IntPtr s, out uint frames);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetBufDel(IntPtr s, out IntPtr pData, out uint numFrames, out uint flags, out ulong devPos, out ulong qpcPos);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int RelBufDel(IntPtr s, uint numFrames);

        // Standard IMA-ADPCM step tables
        private static readonly int[] IndexTable = new int[] { -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8 };
        private static readonly int[] StepTable = new int[]
        {
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230,
            253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963,
            1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024, 3327,
            3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487,
            12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        };

        private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        private readonly object _stateLock = new object();
        private volatile string _mode = "laptop"; // "laptop", "screen", "both"
        private volatile int _targetSlot = 1;
        private volatile bool _running = false;
        private bool _wasMutedByUs = false;
        private Thread _thread;
        private Action<int, byte[]> _onAudioPacket;
        private uint _seq = 0;

        public string Mode { get { return _mode; } }
        public int TargetSlot { get { return _targetSlot; } }
        public bool LoopbackReady { get; private set; }
        public int SampleRate { get; private set; }

        private static T Vt<T>(IntPtr p, int idx) where T : class
        {
            IntPtr vt = Marshal.ReadIntPtr(p);
            return Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vt, idx * IntPtr.Size), typeof(T)) as T;
        }

        private static void SafeRel(ref IntPtr p)
        {
            if (p != IntPtr.Zero) { try { Vt<RelDel>(p, 2)(p); } catch { } p = IntPtr.Zero; }
        }

        public AudioStreamer(Action<int, byte[]> onAudioPacket)
        {
            _onAudioPacket = onAudioPacket;
            SampleRate = 48000;
        }

        public string SetMode(string mode, int targetSlot)
        {
            string m = (mode ?? "laptop").ToLowerInvariant();
            if (m != "laptop" && m != "screen" && m != "both") m = "laptop";
            _mode = m;
            if (targetSlot >= 1 && targetSlot <= 3) _targetSlot = targetSlot;

            if (m == "laptop")
            {
                StopLoopback();
                RestoreSpeakerMute();
                return "Sound: This PC";
            }
            if (m == "screen")
            {
                SetSpeakerMute(true);
                StartLoopback();
                return "Sound: Display " + _targetSlot + " (PC muted)";
            }
            RestoreSpeakerMute();
            StartLoopback();
            return "Sound: This PC + Display " + _targetSlot;
        }

        public bool ProbeLoopbackAvailable()
        {
            IntPtr en = IntPtr.Zero, dev = IntPtr.Zero, ac = IntPtr.Zero, fmt = IntPtr.Zero;
            try
            {
                CoInitializeEx(IntPtr.Zero, 0);
                Guid cl = CLSID_MMDeviceEnumerator, ii = IID_IMMDeviceEnumerator;
                if (CoCreateInstance(ref cl, IntPtr.Zero, 23, ref ii, out en) != 0 || en == IntPtr.Zero) return false;
                // eRender = 0, eConsole = 0 (NEVER eCapture!)
                if (Vt<GetDefEpDel>(en, 4)(en, 0, 0, out dev) != 0 || dev == IntPtr.Zero) return false;
                Guid gAc = IID_IAudioClient;
                if (Vt<ActivateDel>(dev, 3)(dev, ref gAc, 23, IntPtr.Zero, out ac) != 0 || ac == IntPtr.Zero) return false;
                if (Vt<GetMixFmtDel>(ac, 8)(ac, out fmt) == 0 && fmt != IntPtr.Zero)
                {
                    WAVEFORMATEX wf = (WAVEFORMATEX)Marshal.PtrToStructure(fmt, typeof(WAVEFORMATEX));
                    SampleRate = (int)wf.nSamplesPerSec;
                    LoopbackReady = true;
                    return true;
                }
                return false;
            }
            catch { return false; }
            finally
            {
                if (fmt != IntPtr.Zero) CoTaskMemFree(fmt);
                SafeRel(ref ac);
                SafeRel(ref dev);
                SafeRel(ref en);
            }
        }

        private void StartLoopback()
        {
            lock (_stateLock)
            {
                if (_running && _thread != null && _thread.IsAlive) return;
                _running = true;
                _thread = new Thread(LoopbackThread);
                _thread.IsBackground = true;
                _thread.Priority = ThreadPriority.Highest;
                _thread.Name = "SecondScreen-WASAPI";
                _thread.Start();
            }
        }

        private void StopLoopback()
        {
            Thread t;
            lock (_stateLock)
            {
                _running = false;
                t = _thread;
                _thread = null;
            }
            if (t != null && t.IsAlive && Thread.CurrentThread != t)
            {
                try { t.Join(500); } catch { }
            }
        }

        private unsafe void LoopbackThread()
        {
            bool timerBoosted = false;
            try { timerBoosted = (Win32.timeBeginPeriod(1) == 0); } catch { }
            try
            {
                try { CoInitializeEx(IntPtr.Zero, 0); } catch { }
                int[] pred = new int[2];
                int[] stepIdx = new int[2];

                while (_running)
                {
                    IntPtr en = IntPtr.Zero, dev = IntPtr.Zero, ac = IntPtr.Zero, cap = IntPtr.Zero, fmt = IntPtr.Zero;
                    bool deviceInvalidated = false;
                    try
                    {
                        Guid cl = CLSID_MMDeviceEnumerator, ii = IID_IMMDeviceEnumerator;
                        if (CoCreateInstance(ref cl, IntPtr.Zero, 23, ref ii, out en) != 0 || en == IntPtr.Zero) { Thread.Sleep(400); continue; }
                        if (Vt<GetDefEpDel>(en, 4)(en, 0, 0, out dev) != 0 || dev == IntPtr.Zero) { Thread.Sleep(400); continue; }

                        Guid gAc = IID_IAudioClient;
                        if (Vt<ActivateDel>(dev, 3)(dev, ref gAc, 23, IntPtr.Zero, out ac) != 0 || ac == IntPtr.Zero) { Thread.Sleep(400); continue; }
                        if (Vt<GetMixFmtDel>(ac, 8)(ac, out fmt) != 0 || fmt == IntPtr.Zero) { Thread.Sleep(400); continue; }

                        WAVEFORMATEX wf = (WAVEFORMATEX)Marshal.PtrToStructure(fmt, typeof(WAVEFORMATEX));
                        int srcRate = (int)wf.nSamplesPerSec;
                        int decimate = srcRate > 96000 ? 4 : (srcRate > 65535 ? 2 : 1);
                        int outRate = srcRate / decimate;
                        int sampleFmt = DetectSampleFormat(fmt, wf);
                        int bytesPerFrame = wf.nBlockAlign > 0 ? wf.nBlockAlign : wf.nChannels * Math.Max(1, wf.wBitsPerSample / 8);
                        SampleRate = outRate;
                        Array.Clear(pred, 0, pred.Length);
                        Array.Clear(stepIdx, 0, stepIdx.Length);

                        // AUDCLNT_SHAREMODE_SHARED = 0, tight 15ms buffer (150000 * 100ns) for low-echo Both-mode sync
                        if (Vt<InitAcDel>(ac, 3)(ac, 0, AUDCLNT_STREAMFLAGS_LOOPBACK, 150000, 0, fmt, IntPtr.Zero) != 0) { Thread.Sleep(400); continue; }

                        Guid gCap = IID_IAudioCaptureClient;
                        if (Vt<GetSvcDel>(ac, 14)(ac, ref gCap, out cap) != 0 || cap == IntPtr.Zero) { Thread.Sleep(400); continue; }
                        if (Vt<StartAcDel>(ac, 10)(ac) != 0) { Thread.Sleep(400); continue; }
                        LoopbackReady = true;

                        while (_running)
                        {
                            uint pktFrames;
                            int hrNext = Vt<GetNextPktDel>(cap, 5)(cap, out pktFrames);
                            if (hrNext == AUDCLNT_E_DEVICE_INVALIDATED) { deviceInvalidated = true; break; }
                            if (hrNext != 0 || pktFrames == 0)
                            {
                                Thread.Sleep(2);
                                continue;
                            }

                            while (pktFrames > 0 && _running)
                            {
                                IntPtr pData; uint numFrames, flags; ulong devPos, qpcPos;
                                int hrBuf = Vt<GetBufDel>(cap, 3)(cap, out pData, out numFrames, out flags, out devPos, out qpcPos);
                                if (hrBuf == AUDCLNT_E_DEVICE_INVALIDATED) { deviceInvalidated = true; break; }
                                if (hrBuf != 0) break;
                                try
                                {
                                    bool silent = (flags & 0x2) != 0;
                                    if (!silent && numFrames > 0 && _onAudioPacket != null)
                                    {
                                        int offset = 0;
                                        int totalFrames = (int)numFrames;
                                        int maxChunk = 480 * decimate;
                                        while (offset < totalFrames && _running)
                                        {
                                            int chunk = Math.Min(maxChunk, totalFrames - offset);
                                            IntPtr chunkPtr = new IntPtr(pData.ToInt64() + (long)offset * bytesPerFrame);
                                            byte[] pkt = EncodeImaAdpcmPacket(chunkPtr, chunk, wf.nChannels, bytesPerFrame, sampleFmt, decimate, outRate, pred, stepIdx, ++_seq);
                                            if (pkt != null) _onAudioPacket(_targetSlot, pkt);
                                            offset += chunk;
                                        }
                                    }
                                }
                                finally
                                {
                                    Vt<RelBufDel>(cap, 4)(cap, numFrames);
                                }
                                hrNext = Vt<GetNextPktDel>(cap, 5)(cap, out pktFrames);
                                if (hrNext == AUDCLNT_E_DEVICE_INVALIDATED) { deviceInvalidated = true; break; }
                                if (hrNext != 0) break;
                            }
                            if (deviceInvalidated) break;
                        }
                        try { Vt<StopAcDel>(ac, 11)(ac); } catch { }
                    }
                    catch { }
                    finally
                    {
                        if (fmt != IntPtr.Zero) CoTaskMemFree(fmt);
                        SafeRel(ref cap);
                        SafeRel(ref ac);
                        SafeRel(ref dev);
                        SafeRel(ref en);
                    }

                    if (_running && deviceInvalidated)
                    {
                        // Bluetooth headset / speaker hot-swap: brief pause then cleanly re-bind default eRender
                        Thread.Sleep(300);
                    }
                    else if (_running)
                    {
                        Thread.Sleep(300);
                    }
                }
            }
            finally
            {
                if (timerBoosted) { try { Win32.timeEndPeriod(1); } catch { } }
            }
        }

        private static int DetectSampleFormat(IntPtr fmtPtr, WAVEFORMATEX wf)
        {
            if (wf.wFormatTag == 3 && wf.wBitsPerSample == 32) return 1; // IEEE float
            if (wf.wFormatTag == 0xFFFE && wf.cbSize >= 22)
            {
                Guid sub = (Guid)Marshal.PtrToStructure(new IntPtr(fmtPtr.ToInt64() + 24), typeof(Guid));
                if (sub == SUBTYPE_IEEE_FLOAT && wf.wBitsPerSample == 32) return 1;
                if (sub == SUBTYPE_PCM)
                {
                    if (wf.wBitsPerSample == 32) return 2;
                    if (wf.wBitsPerSample == 24) return 3;
                    return 0;
                }
            }
            if (wf.wBitsPerSample == 32) return 2;
            if (wf.wBitsPerSample == 24) return 3;
            return 0;
        }

        // Packet 0x04: [u8=4][u32 seq][u16 rate][u8 ch=2][i16 predL][u8 idxL][i16 predR][u8 idxR][u16 frames][adpcmBytes...]
        private static unsafe byte[] EncodeImaAdpcmPacket(IntPtr pData, int srcFrames, int srcCh, int bytesPerFrame, int sampleFmt, int decimate, int rate, int[] pred, int[] idx, uint seq)
        {
            int n = Math.Min(srcFrames / Math.Max(1, decimate), 2048);
            if (n <= 0) return null;
            byte[] pkt = new byte[16 + n]; // 1 byte = 2 nibbles (L + R) per stereo frame!
            pkt[0] = 0x04;
            pkt[1] = (byte)(seq & 0xFF); pkt[2] = (byte)((seq >> 8) & 0xFF);
            pkt[3] = (byte)((seq >> 16) & 0xFF); pkt[4] = (byte)((seq >> 24) & 0xFF);
            pkt[5] = (byte)(rate & 0xFF); pkt[6] = (byte)((rate >> 8) & 0xFF);
            pkt[7] = 2;
            short p0 = (short)pred[0], p1 = (short)pred[1];
            pkt[8] = (byte)(p0 & 0xFF); pkt[9] = (byte)((p0 >> 8) & 0xFF);
            pkt[10] = (byte)idx[0];
            pkt[11] = (byte)(p1 & 0xFF); pkt[12] = (byte)((p1 >> 8) & 0xFF);
            pkt[13] = (byte)idx[1];
            pkt[14] = (byte)(n & 0xFF); pkt[15] = (byte)((n >> 8) & 0xFF);

            byte* bp = (byte*)pData.ToPointer();

            for (int i = 0; i < n; i++)
            {
                byte* framePtr = bp + (long)(i * decimate) * bytesPerFrame;
                int sL, sR;
                if (sampleFmt == 1)
                {
                    float* fp = (float*)framePtr;
                    float fl = fp[0];
                    float fr = srcCh > 1 ? fp[1] : fl;
                    sL = Math.Max(-32768, Math.Min(32767, (int)(fl * 32767f)));
                    sR = Math.Max(-32768, Math.Min(32767, (int)(fr * 32767f)));
                }
                else if (sampleFmt == 2)
                {
                    int* ip = (int*)framePtr;
                    sL = ip[0] >> 16;
                    sR = srcCh > 1 ? (ip[1] >> 16) : sL;
                }
                else if (sampleFmt == 3)
                {
                    sL = unchecked((sbyte)framePtr[2]) << 8 | framePtr[1];
                    sR = srcCh > 1 ? (unchecked((sbyte)framePtr[5]) << 8 | framePtr[4]) : sL;
                }
                else
                {
                    short* sp = (short*)framePtr;
                    sL = sp[0];
                    sR = srcCh > 1 ? sp[1] : sL;
                }
                int nibL = EncodeNibble(sL, ref pred[0], ref idx[0]);
                int nibR = EncodeNibble(sR, ref pred[1], ref idx[1]);
                pkt[16 + i] = (byte)((nibL & 0x0F) | ((nibR & 0x0F) << 4));
            }
            return pkt;
        }

        private static int EncodeNibble(int sample, ref int pred, ref int idx)
        {
            int step = StepTable[idx];
            int diff = sample - pred;
            int nib = 0;
            if (diff < 0) { nib = 8; diff = -diff; }
            int vpdiff = step >> 3;
            if (diff >= step) { nib |= 4; diff -= step; vpdiff += step; }
            if (diff >= (step >> 1)) { nib |= 2; diff -= (step >> 1); vpdiff += (step >> 1); }
            if (diff >= (step >> 2)) { nib |= 1; vpdiff += (step >> 2); }
            pred = ((nib & 8) != 0) ? (pred - vpdiff) : (pred + vpdiff);
            if (pred > 32767) pred = 32767; else if (pred < -32768) pred = -32768;
            idx += IndexTable[nib];
            if (idx < 0) idx = 0; else if (idx > 88) idx = 88;
            return nib;
        }

        private void SetSpeakerMute(bool mute)
        {
            IntPtr en = IntPtr.Zero, dev = IntPtr.Zero, vol = IntPtr.Zero;
            try
            {
                CoInitializeEx(IntPtr.Zero, 0);
                Guid cl = CLSID_MMDeviceEnumerator, ii = IID_IMMDeviceEnumerator;
                if (CoCreateInstance(ref cl, IntPtr.Zero, 23, ref ii, out en) != 0 || en == IntPtr.Zero) return;
                if (Vt<GetDefEpDel>(en, 4)(en, 0, 0, out dev) != 0 || dev == IntPtr.Zero) return;
                Guid gVol = IID_IAudioEndpointVolume;
                if (Vt<ActivateDel>(dev, 3)(dev, ref gVol, 23, IntPtr.Zero, out vol) != 0 || vol == IntPtr.Zero) return;
                if (mute)
                {
                    int cur;
                    if (Vt<GetMuteDel>(vol, 15)(vol, out cur) == 0 && cur == 0)
                    {
                        Vt<SetMuteDel>(vol, 14)(vol, 1, IntPtr.Zero);
                        _wasMutedByUs = true;
                    }
                }
                else if (_wasMutedByUs)
                {
                    Vt<SetMuteDel>(vol, 14)(vol, 0, IntPtr.Zero);
                    _wasMutedByUs = false;
                }
            }
            catch { }
            finally
            {
                SafeRel(ref vol);
                SafeRel(ref dev);
                SafeRel(ref en);
            }
        }

        public void RestoreSpeakerMute()
        {
            SetSpeakerMute(false);
        }

        public void Dispose()
        {
            StopLoopback();
            RestoreSpeakerMute();
        }
    }
}
