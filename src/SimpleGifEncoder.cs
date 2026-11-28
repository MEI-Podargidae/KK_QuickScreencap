// Pure C# 5 streaming GIF89a encoder with Bayer 4x4 dithering and zero-allocation LZW.
// Used as a zero-dependency fallback when FFmpeg is not present.

using System;
using System.IO;
using System.Text;

namespace MeiJiang.KKQuickScreencap
{
    internal sealed class SimpleGifEncoder : IDisposable
    {
        private const int TableSize = 5003;
        private const int MaxLzwCode = 4096;

        private static readonly int[] Bayer4x4 = new int[]
        {
            -15,   1, -11,   5,
              9,  -7,  13,  -3,
             -9,   7, -13,   3,
             15,  -1,  11,  -5
        };

        private static readonly byte[] PaletteLut = BuildPalette();

        private readonly FileStream _fs;
        private readonly int _width;
        private readonly int _height;
        private readonly int _delayCs;
        private readonly byte[] _indexBuf;
        private readonly byte[] _subBlock = new byte[256];
        private int _subLen;

        private readonly int[] _keys = new int[TableSize];
        private readonly short[] _vals = new short[TableSize];
        private readonly int[] _gen = new int[TableSize];
        private int _curGen = 1;

        private int _bitBuf;
        private int _bitCount;
        private bool _finished;
        private bool _disposed;

        public SimpleGifEncoder(string outputPath, int width, int height, int fps)
        {
            if (width <= 0 || height <= 0 || width > 65535 || height > 65535)
                throw new ArgumentOutOfRangeException("Invalid GIF dimensions.");

            _width = width;
            _height = height;
            _delayCs = Math.Max(2, (int)Math.Round(100.0 / Math.Max(1, fps)));
            _indexBuf = new byte[width * height];
            _fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536);

            WriteHeader();
            WriteNetscapeLoopExtension();
        }

        private static byte[] BuildPalette()
        {
            byte[] pal = new byte[256 * 3];
            int idx = 0;

            // 0..215: 6x6x6 uniform RGB cube
            for (int r = 0; r < 6; r++)
            {
                for (int g = 0; g < 6; g++)
                {
                    for (int b = 0; b < 6; b++)
                    {
                        pal[idx++] = (byte)(r * 51);
                        pal[idx++] = (byte)(g * 51);
                        pal[idx++] = (byte)(b * 51);
                    }
                }
            }

            // 216..247: 32-step grayscale ramp (avoids gray cast in skin/bg gradients)
            for (int i = 0; i < 32; i++)
            {
                int v = (int)Math.Round((i + 1) * 255.0 / 33.0);
                if (v < 0) v = 0;
                if (v > 255) v = 255;
                pal[idx++] = (byte)v;
                pal[idx++] = (byte)v;
                pal[idx++] = (byte)v;
            }

            // 248..255: 8 anime skin & warm pastel tones
            byte[] extras = new byte[]
            {
                255, 224, 204,
                250, 204, 180,
                240, 184, 160,
                224, 160, 136,
                255, 210, 220,
                255, 240, 218,
                192, 138, 120,
                128, 192, 240
            };
            for (int i = 0; i < extras.Length; i++)
                pal[idx++] = extras[i];

            return pal;
        }

        private void WriteHeader()
        {
            byte[] hdr = Encoding.ASCII.GetBytes("GIF89a");
            _fs.Write(hdr, 0, hdr.Length);

            // Logical Screen Descriptor: 7 bytes
            WriteU16(_width);
            WriteU16(_height);
            _fs.WriteByte(0xF7); // GCT present (1), 8-bit color res (7), unsorted (0), 256 entries (7)
            _fs.WriteByte(0x00); // Background color index
            _fs.WriteByte(0x00); // Pixel aspect ratio

            // Global Color Table: 768 bytes
            _fs.Write(PaletteLut, 0, PaletteLut.Length);
        }

        private void WriteNetscapeLoopExtension()
        {
            _fs.WriteByte(0x21);
            _fs.WriteByte(0xFF);
            _fs.WriteByte(0x0B);
            byte[] app = Encoding.ASCII.GetBytes("NETSCAPE2.0");
            _fs.Write(app, 0, app.Length);
            _fs.WriteByte(0x03);
            _fs.WriteByte(0x01);
            _fs.WriteByte(0x00);
            _fs.WriteByte(0x00);
            _fs.WriteByte(0x00);
        }

        private void WriteU16(int val)
        {
            _fs.WriteByte((byte)(val & 0xFF));
            _fs.WriteByte((byte)((val >> 8) & 0xFF));
        }

        public void WriteFrameBottomUpRgb24(byte[] rgb24)
        {
            if (_disposed || _finished)
                throw new ObjectDisposedException("SimpleGifEncoder");
            int expected = _width * _height * 3;
            if (rgb24 == null || rgb24.Length < expected)
                throw new ArgumentException("RGB24 buffer smaller than expected frame size.");

            QuantizeBottomUpRgb24(rgb24);

            // Graphic Control Extension
            _fs.WriteByte(0x21);
            _fs.WriteByte(0xF9);
            _fs.WriteByte(0x04);
            _fs.WriteByte(0x04); // Disposal method = 1 (do not dispose), no transparent index
            WriteU16(_delayCs);
            _fs.WriteByte(0x00);
            _fs.WriteByte(0x00);

            // Image Descriptor
            _fs.WriteByte(0x2C);
            WriteU16(0);
            WriteU16(0);
            WriteU16(_width);
            WriteU16(_height);
            _fs.WriteByte(0x00);

            EncodeLzwImageData();
        }

        private void QuantizeBottomUpRgb24(byte[] rgb24)
        {
            int w = _width;
            int h = _height;
            int stride = w * 3;
            int dstIdx = 0;

            for (int y = 0; y < h; y++)
            {
                int srcRow = (h - 1 - y) * stride;
                int bayerRow = (y & 3) << 2;

                for (int x = 0; x < w; x++)
                {
                    int si = srcRow + x * 3;
                    int r = rgb24[si];
                    int g = rgb24[si + 1];
                    int b = rgb24[si + 2];

                    int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                    int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                    int d = Bayer4x4[bayerRow | (x & 3)];

                    if (maxC - minC <= 10)
                    {
                        int gray = ((r + g + b) / 3) + (d >> 2);
                        if (gray <= 4)
                        {
                            _indexBuf[dstIdx++] = 0;
                        }
                        else if (gray >= 251)
                        {
                            _indexBuf[dstIdx++] = 215;
                        }
                        else
                        {
                            int gi = (gray * 33 + 127) / 255 - 1;
                            if (gi < 0) gi = 0;
                            if (gi > 31) gi = 31;
                            _indexBuf[dstIdx++] = (byte)(216 + gi);
                        }
                    }
                    else
                    {
                        int rd = r + d;
                        int gd = g + d;
                        int bd = b + d;
                        if (rd < 0) rd = 0; else if (rd > 255) rd = 255;
                        if (gd < 0) gd = 0; else if (gd > 255) gd = 255;
                        if (bd < 0) bd = 0; else if (bd > 255) bd = 255;

                        int ri = (rd * 5 + 127) / 255;
                        int gi = (gd * 5 + 127) / 255;
                        int bi = (bd * 5 + 127) / 255;
                        _indexBuf[dstIdx++] = (byte)(ri * 36 + gi * 6 + bi);
                    }
                }
            }
        }

        private void EncodeLzwImageData()
        {
            const int minCodeSize = 8;
            const int clearCode = 256;
            const int eoiCode = 257;

            _fs.WriteByte((byte)minCodeSize);

            _bitBuf = 0;
            _bitCount = 0;
            _subLen = 0;
            _curGen++;
            if (_curGen == int.MaxValue)
            {
                Array.Clear(_gen, 0, _gen.Length);
                _curGen = 1;
            }

            int codeSize = minCodeSize + 1;
            int nextCode = eoiCode + 1;
            int maxCode = 1 << codeSize;

            WriteBits(clearCode, codeSize);

            int len = _indexBuf.Length;
            int prefix = _indexBuf[0];

            for (int i = 1; i < len; i++)
            {
                int k = _indexBuf[i];
                int key = (prefix << 8) | k;

                int slot = (int)(((uint)key * 2654435761u) % (uint)TableSize);
                bool found = false;
                while (_gen[slot] == _curGen)
                {
                    if (_keys[slot] == key)
                    {
                        prefix = _vals[slot];
                        found = true;
                        break;
                    }
                    slot++;
                    if (slot >= TableSize) slot = 0;
                }

                if (found) continue;

                WriteBits(prefix, codeSize);

                if (nextCode < MaxLzwCode)
                {
                    _gen[slot] = _curGen;
                    _keys[slot] = key;
                    _vals[slot] = (short)nextCode;
                    nextCode++;
                    if (nextCode > maxCode && codeSize < 12)
                    {
                        codeSize++;
                        maxCode = 1 << codeSize;
                    }
                }
                else
                {
                    WriteBits(clearCode, codeSize);
                    _curGen++;
                    if (_curGen == int.MaxValue)
                    {
                        Array.Clear(_gen, 0, _gen.Length);
                        _curGen = 1;
                    }
                    codeSize = minCodeSize + 1;
                    nextCode = eoiCode + 1;
                    maxCode = 1 << codeSize;
                }

                prefix = k;
            }

            WriteBits(prefix, codeSize);
            WriteBits(eoiCode, codeSize);
            FlushBits();
            FlushSubBlock();
            _fs.WriteByte(0x00); // Block terminator
        }

        private void WriteBits(int code, int bitLen)
        {
            _bitBuf |= (code << _bitCount);
            _bitCount += bitLen;
            while (_bitCount >= 8)
            {
                _subBlock[_subLen++] = (byte)(_bitBuf & 0xFF);
                if (_subLen == 255) FlushSubBlock();
                _bitBuf >>= 8;
                _bitCount -= 8;
            }
        }

        private void FlushBits()
        {
            if (_bitCount > 0)
            {
                _subBlock[_subLen++] = (byte)(_bitBuf & 0xFF);
                if (_subLen == 255) FlushSubBlock();
                _bitBuf = 0;
                _bitCount = 0;
            }
        }

        private void FlushSubBlock()
        {
            if (_subLen > 0)
            {
                _fs.WriteByte((byte)_subLen);
                _fs.Write(_subBlock, 0, _subLen);
                _subLen = 0;
            }
        }

        public void Finish()
        {
            if (_finished || _disposed) return;
            _finished = true;
            _fs.WriteByte(0x3B); // GIF trailer
            _fs.Flush();
        }

        public void Dispose()
        {
            if (_disposed) return;
            try
            {
                Finish();
            }
            catch { }
            _disposed = true;
            try { _fs.Close(); } catch { }
            try { _fs.Dispose(); } catch { }
        }
    }
}
