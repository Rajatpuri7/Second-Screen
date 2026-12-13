// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace SecondScreen
{
    /// <summary>
    /// Parallel Strip-Sliced Dirty-Rect Delta Tile Encoder.
    /// Small dirty updates encode in < 0.4 ms single-threaded; large regions and full frames slice into
    /// 16px MCU-aligned horizontal strips encoded concurrently across CPU cores (~2.2 ms for full 1080p).
    /// Wire Packet (Type 0x02):
    /// [u8 type=2][u32 frameId][u64 tsMs][u16 fullW][u16 fullH][u16 rectCount]
    /// Per rect: [u16 x][u16 y][u16 w][u16 h][u32 jpegLen][jpegBytes...]
    /// </summary>
    internal sealed class DirtyTileEncoder : IDisposable
    {
        private const int MaxSlots = 16;

        private readonly ImageCodecInfo _jpegCodec;
        private readonly int _maxParallel;
        private readonly MemoryStream[] _slotStreams = new MemoryStream[MaxSlots];
        private readonly EncoderParameters[] _slotEp = new EncoderParameters[MaxSlots];
        private readonly int[] _slotEpQ = new int[MaxSlots];
        private readonly List<Win32.RECT> _merged = new List<Win32.RECT>(32);
        private readonly List<Win32.RECT> _work = new List<Win32.RECT>(MaxSlots);

        public DirtyTileEncoder()
        {
            _maxParallel = Math.Max(1, Math.Min(4, Environment.ProcessorCount));
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].MimeType == "image/jpeg") { _jpegCodec = codecs[i]; break; }
            }
            for (int i = 0; i < MaxSlots; i++)
            {
                _slotStreams[i] = new MemoryStream(65536);
                _slotEpQ[i] = -1;
            }
        }

        private EncoderParameters GetSlotEp(int slot, int q)
        {
            if (_slotEpQ[slot] != q || _slotEp[slot] == null)
            {
                if (_slotEp[slot] != null) { try { _slotEp[slot].Dispose(); } catch { } }
                EncoderParameters ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)q);
                _slotEp[slot] = ep;
                _slotEpQ[slot] = q;
            }
            return _slotEp[slot];
        }

        public byte[] Encode(CapturedFrame frame, uint frameId, long timestampMs, int quality)
        {
            if (_jpegCodec == null || frame == null || frame.Bgra == null || frame.DirtyRects.Count == 0)
                return null;

            MergeDirtyRects(frame.DirtyRects, frame.Width, frame.Height, _merged);
            if (_merged.Count == 0) return null;

            // Build work list: slice large rects / full frames into MCU-aligned parallel strips
            _work.Clear();
            if (_merged.Count == 1 && _maxParallel >= 2)
            {
                Win32.RECT r = _merged[0];
                int rw = r.Width, rh = r.Height;
                long area = (long)rw * rh;
                if (area >= 480000 && rh >= 384)
                {
                    int strips = Math.Min(_maxParallel, Math.Max(2, rh / 220));
                    int step = ((rh / strips) + 15) & ~15;
                    if (step < 64) step = 64;
                    int y = r.Top;
                    while (y < r.Bottom && _work.Count < MaxSlots - 1)
                    {
                        int ny = Math.Min(r.Bottom, y + step);
                        if (r.Bottom - ny < 64) ny = r.Bottom;
                        _work.Add(new Win32.RECT(r.Left, y, r.Right, ny));
                        y = ny;
                    }
                    if (y < r.Bottom) _work.Add(new Win32.RECT(r.Left, y, r.Right, r.Bottom));
                }
                else
                {
                    _work.Add(r);
                }
            }
            else
            {
                int limit = Math.Min(_merged.Count, MaxSlots);
                for (int i = 0; i < limit; i++) _work.Add(_merged[i]);
            }

            int count = _work.Count;
            if (count == 0) return null;

            int q = Math.Max(45, Math.Min(95, quality));
            int stride = frame.Stride;
            GCHandle pin = GCHandle.Alloc(frame.Bgra, GCHandleType.Pinned);
            try
            {
                long baseAddr = pin.AddrOfPinnedObject().ToInt64();
                if (count == 1)
                {
                    EncodeSlot(0, _work[0], baseAddr, stride, q);
                }
                else
                {
                    Parallel.For(0, count, delegate(int idx)
                    {
                        EncodeSlot(idx, _work[idx], baseAddr, stride, q);
                    });
                }
            }
            finally
            {
                pin.Free();
            }

            // Assemble exact-sized wire packet in one allocation
            int totalBytes = 19;
            int validCount = 0;
            for (int i = 0; i < count; i++)
            {
                int len = (int)_slotStreams[i].Length;
                if (len > 0)
                {
                    totalBytes += 12 + len;
                    validCount++;
                }
            }
            if (validCount == 0) return null;

            byte[] pkt = new byte[totalBytes];
            pkt[0] = 0x02;
            WriteU32LE(pkt, 1, frameId);
            WriteI64LE(pkt, 5, timestampMs);
            WriteU16LE(pkt, 13, (ushort)frame.Width);
            WriteU16LE(pkt, 15, (ushort)frame.Height);
            WriteU16LE(pkt, 17, (ushort)validCount);

            int pos = 19;
            for (int i = 0; i < count; i++)
            {
                int len = (int)_slotStreams[i].Length;
                if (len <= 0) continue;
                Win32.RECT r = _work[i];
                WriteU16LE(pkt, pos, (ushort)r.Left);
                WriteU16LE(pkt, pos + 2, (ushort)r.Top);
                WriteU16LE(pkt, pos + 4, (ushort)r.Width);
                WriteU16LE(pkt, pos + 6, (ushort)r.Height);
                WriteU32LE(pkt, pos + 8, (uint)len);
                Buffer.BlockCopy(_slotStreams[i].GetBuffer(), 0, pkt, pos + 12, len);
                pos += 12 + len;
            }
            return pkt;
        }

        private void EncodeSlot(int slot, Win32.RECT r, long baseAddr, int stride, int q)
        {
            MemoryStream ms = _slotStreams[slot];
            ms.SetLength(0);
            int rw = r.Width, rh = r.Height;
            if (rw <= 0 || rh <= 0) return;

            IntPtr slicePtr = new IntPtr(baseAddr + (long)r.Top * stride + (long)r.Left * 4);
            EncoderParameters ep = GetSlotEp(slot, q);
            using (Bitmap tileBmp = new Bitmap(rw, rh, stride, PixelFormat.Format32bppRgb, slicePtr))
            {
                tileBmp.Save(ms, _jpegCodec, ep);
            }
        }

        private static void MergeDirtyRects(List<Win32.RECT> src, int fullW, int fullH, List<Win32.RECT> dst)
        {
            dst.Clear();
            long totalArea = 0;
            long fullArea = (long)fullW * fullH;

            for (int i = 0; i < src.Count; i++)
            {
                Win32.RECT r = src[i];
                if (r.Left < 0) r.Left = 0;
                if (r.Top < 0) r.Top = 0;
                if (r.Right > fullW) r.Right = fullW;
                if (r.Bottom > fullH) r.Bottom = fullH;
                if (r.Width <= 0 || r.Height <= 0) continue;

                bool merged = false;
                for (int j = 0; j < dst.Count; j++)
                {
                    Win32.RECT e = dst[j];
                    if (r.Left <= e.Right + 32 && r.Right >= e.Left - 32 &&
                        r.Top <= e.Bottom + 32 && r.Bottom >= e.Top - 32)
                    {
                        int nl = Math.Min(e.Left, r.Left);
                        int nt = Math.Min(e.Top, r.Top);
                        int nr = Math.Max(e.Right, r.Right);
                        int nb = Math.Max(e.Bottom, r.Bottom);
                        long unionArea = (long)(nr - nl) * (nb - nt);
                        long sumArea = (long)e.Width * e.Height + (long)r.Width * r.Height;
                        if (unionArea <= sumArea + 24576)
                        {
                            dst[j] = new Win32.RECT(nl, nt, nr, nb);
                            merged = true;
                            break;
                        }
                    }
                }
                if (!merged) dst.Add(r);
            }

            for (int i = 0; i < dst.Count; i++) totalArea += (long)dst[i].Width * dst[i].Height;
            if (dst.Count > 12 || totalArea > (fullArea * 70) / 100)
            {
                dst.Clear();
                dst.Add(new Win32.RECT(0, 0, fullW, fullH));
            }
        }

        private static void WriteU16LE(byte[] b, int o, ushort v)
        {
            b[o] = (byte)(v & 0xFF);
            b[o + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static void WriteU32LE(byte[] b, int o, uint v)
        {
            b[o] = (byte)(v & 0xFF);
            b[o + 1] = (byte)((v >> 8) & 0xFF);
            b[o + 2] = (byte)((v >> 16) & 0xFF);
            b[o + 3] = (byte)((v >> 24) & 0xFF);
        }

        private static void WriteI64LE(byte[] b, int o, long v)
        {
            ulong u = unchecked((ulong)v);
            for (int i = 0; i < 8; i++) b[o + i] = (byte)((u >> (i * 8)) & 0xFF);
        }

        public void Dispose()
        {
            for (int i = 0; i < MaxSlots; i++)
            {
                if (_slotEp[i] != null) { try { _slotEp[i].Dispose(); } catch { } _slotEp[i] = null; }
                if (_slotStreams[i] != null) { try { _slotStreams[i].Dispose(); } catch { } _slotStreams[i] = null; }
            }
        }
    }
}
