// KK_QuickScreencap —— 简易后期滤镜模块（v1.4.0）
// 编译目标：C# 5（/langversion:5），兼容 KK (Unity 5.6 / Mono 2.0) 与 KKS (Unity 2019.4)
// 设计原则：
//   1. 关闭或参数全为 0 时零开销短路（HasActivePostFx() == false），完全不拖累原截图与录制流程。
//   2. 纯 C# 5 CPU 像素管线，零 AssetBundle / 自定义 Shader 依赖，KK 与 KKS 单 DLL 通用；
//      录制期间在后台写入线程执行，不阻塞工作室主线程帧率；PNG 导出完整保留 Alpha 通道。

using System;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace MeiJiang.KKQuickScreencap
{
    internal struct PostFxParams
    {
        public bool Enabled;
        public float GaussStrength;
        public float RadialStrength;
        public float RadialCenterX;
        public float RadialCenterY;
        public float RadialClearRadius;
        public float ChromaticStrength;
        public bool EyelidEnabled;
        public float EyelidOpen;
        public float EyelidSoftness;
        public int EyelidAnimMode; // 0=静态, 1=缓慢睁眼, 2=周期眨眼

        public bool HasAnyEffect()
        {
            if (!Enabled) return false;
            return GaussStrength > 0.001f
                || RadialStrength > 0.001f
                || ChromaticStrength > 0.001f
                || EyelidEnabled;
        }

        public float EvaluateEyelidOpenForTime(float timeSec, bool allowAnim)
        {
            float baseOpen = Clamp01(EyelidOpen);
            if (baseOpen < 0.04f) baseOpen = 0.04f;
            if (!allowAnim || EyelidAnimMode == 0)
                return baseOpen;

            float t = timeSec < 0f ? 0f : timeSec;
            if (EyelidAnimMode == 1)
            {
                // 缓慢睁眼：0 -> 2.8s 内从微睁到目标开合度，中间带一次自然轻眨停顿
                float target = Math.Max(0.25f, baseOpen);
                if (t >= 2.8f) return target;

                float u = t / 2.8f;
                float openCurve = SmoothStep(0f, 1f, u);
                float val = 0.04f + (target - 0.04f) * openCurve;

                // 0.85s ~ 1.40s 处轻眨回落一下，模拟刚醒来的眼皮沉重感
                if (t > 0.85f && t < 1.40f)
                {
                    float b = (t - 0.85f) / 0.55f;
                    float dip = (float)Math.Sin(b * Math.PI);
                    val = Math.Max(0.04f, val * (1f - 0.58f * dip));
                }
                return val;
            }

            // 周期眨眼：每 3.2 秒自然眨一次眼
            float period = 3.2f;
            float phase = t % period;
            if (phase >= 0.45f && phase <= 0.85f)
            {
                float b = (phase - 0.45f) / 0.40f;
                float dip = (float)Math.Sin(b * Math.PI);
                dip = dip * dip;
                return 0.035f + (baseOpen - 0.035f) * (1f - dip);
            }
            return baseOpen;
        }

        private static float Clamp01(float v)
        {
            if (v < 0f) return 0f;
            if (v > 1f) return 1f;
            return v;
        }

        private static float SmoothStep(float e0, float e1, float x)
        {
            float t = Clamp01((x - e0) / Math.Max(0.0001f, e1 - e0));
            return t * t * (3f - 2f * t);
        }
    }

    internal sealed class PostFxWorkspace
    {
        public byte[] Scratch;
        public byte[] BlurBuf;
        public byte[] BlurTmp;
        public float[] ColInner;
        public float[] ColOuter;

        public byte[] EnsureScratch(int needBytes)
        {
            if (Scratch == null || Scratch.Length < needBytes)
                Scratch = new byte[needBytes];
            return Scratch;
        }

        public byte[] EnsureBlurBuf(int needBytes)
        {
            if (BlurBuf == null || BlurBuf.Length < needBytes)
                BlurBuf = new byte[needBytes];
            return BlurBuf;
        }

        public byte[] EnsureBlurTmp(int needBytes)
        {
            if (BlurTmp == null || BlurTmp.Length < needBytes)
                BlurTmp = new byte[needBytes];
            return BlurTmp;
        }

        public float[] EnsureColInner(int w)
        {
            if (ColInner == null || ColInner.Length < w)
                ColInner = new float[w];
            return ColInner;
        }

        public float[] EnsureColOuter(int w)
        {
            if (ColOuter == null || ColOuter.Length < w)
                ColOuter = new float[w];
            return ColOuter;
        }

        public void Clear()
        {
            Scratch = null;
            BlurBuf = null;
            BlurTmp = null;
            ColInner = null;
            ColOuter = null;
        }
    }

    internal static class SimplePostFxProcessor
    {
        public static void ApplyInPlace(byte[] buf, int width, int height, int channels, PostFxParams p, float timeSec, bool allowAnim)
        {
            ApplyInPlace(buf, width, height, channels, p, timeSec, allowAnim, null);
        }

        public static void ApplyInPlace(byte[] buf, int width, int height, int channels, PostFxParams p, float timeSec, bool allowAnim, PostFxWorkspace ws)
        {
            if (buf == null || width < 4 || height < 4) return;
            if (channels != 3 && channels != 4) return;
            int needBytes = width * height * channels;
            if (buf.Length < needBytes) return;
            if (!p.HasAnyEffect()) return;

            byte[] scratch = null;

            if (p.GaussStrength > 0.001f)
            {
                scratch = ws != null ? ws.EnsureScratch(needBytes) : new byte[needBytes];
                ApplyGaussianBox3Pass(buf, scratch, width, height, channels, p.GaussStrength);
            }

            if (p.RadialStrength > 0.001f)
            {
                if (scratch == null) scratch = ws != null ? ws.EnsureScratch(needBytes) : new byte[needBytes];
                Buffer.BlockCopy(buf, 0, scratch, 0, needBytes);
                ApplyRadialBlur(scratch, buf, width, height, channels, p);
            }

            if (p.ChromaticStrength > 0.001f)
            {
                if (scratch == null) scratch = ws != null ? ws.EnsureScratch(needBytes) : new byte[needBytes];
                Buffer.BlockCopy(buf, 0, scratch, 0, needBytes);
                ApplyEdgeChromaticAberration(scratch, buf, width, height, channels, p.ChromaticStrength);
            }

            if (p.EyelidEnabled)
            {
                float open = p.EvaluateEyelidOpenForTime(timeSec, allowAnim);
                ApplyEyelidMask(buf, width, height, channels, open, p.EyelidSoftness, ws);
            }
        }

        private static void ApplyGaussianBox3Pass(byte[] buf, byte[] temp, int w, int h, int ch, float strength)
        {
            int minDim = Math.Min(w, h);
            int radius = (int)Math.Round(strength * minDim * 0.022f);
            if (radius < 1) radius = 1;
            if (radius > 42) radius = 42;

            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlurHorizontal(buf, temp, w, h, ch, radius);
                BoxBlurVertical(temp, buf, w, h, ch, radius);
            }
        }

        private static void BoxBlurHorizontal(byte[] src, byte[] dst, int w, int h, int ch, int r)
        {
            int win = r * 2 + 1;
            int halfWin = win >> 1;
            int stride = w * ch;
            int maxX = w - 1;

            for (int y = 0; y < h; y++)
            {
                int rowBase = y * stride;
                int sumR = src[rowBase] * (r + 1);
                int sumG = src[rowBase + 1] * (r + 1);
                int sumB = src[rowBase + 2] * (r + 1);

                for (int i = 1; i <= r; i++)
                {
                    int sx = i < w ? i : maxX;
                    int idx = rowBase + sx * ch;
                    sumR += src[idx];
                    sumG += src[idx + 1];
                    sumB += src[idx + 2];
                }

                for (int x = 0; x < w; x++)
                {
                    int outIdx = rowBase + x * ch;
                    dst[outIdx] = (byte)((sumR + halfWin) / win);
                    dst[outIdx + 1] = (byte)((sumG + halfWin) / win);
                    dst[outIdx + 2] = (byte)((sumB + halfWin) / win);
                    if (ch == 4) dst[outIdx + 3] = src[outIdx + 3];

                    int subX = x - r;
                    if (subX < 0) subX = 0;
                    int addX = x + r + 1;
                    if (addX > maxX) addX = maxX;

                    int subIdx = rowBase + subX * ch;
                    int addIdx = rowBase + addX * ch;
                    sumR += src[addIdx] - src[subIdx];
                    sumG += src[addIdx + 1] - src[subIdx + 1];
                    sumB += src[addIdx + 2] - src[subIdx + 2];
                }
            }
        }

        private static void BoxBlurVertical(byte[] src, byte[] dst, int w, int h, int ch, int r)
        {
            int win = r * 2 + 1;
            int halfWin = win >> 1;
            int stride = w * ch;
            int maxY = h - 1;

            for (int x = 0; x < w; x++)
            {
                int colBase = x * ch;
                int sumR = src[colBase] * (r + 1);
                int sumG = src[colBase + 1] * (r + 1);
                int sumB = src[colBase + 2] * (r + 1);

                for (int i = 1; i <= r; i++)
                {
                    int sy = i < h ? i : maxY;
                    int idx = sy * stride + colBase;
                    sumR += src[idx];
                    sumG += src[idx + 1];
                    sumB += src[idx + 2];
                }

                for (int y = 0; y < h; y++)
                {
                    int outIdx = y * stride + colBase;
                    dst[outIdx] = (byte)((sumR + halfWin) / win);
                    dst[outIdx + 1] = (byte)((sumG + halfWin) / win);
                    dst[outIdx + 2] = (byte)((sumB + halfWin) / win);
                    if (ch == 4) dst[outIdx + 3] = src[outIdx + 3];

                    int subY = y - r;
                    if (subY < 0) subY = 0;
                    int addY = y + r + 1;
                    if (addY > maxY) addY = maxY;

                    int subIdx = subY * stride + colBase;
                    int addIdx = addY * stride + colBase;
                    sumR += src[addIdx] - src[subIdx];
                    sumG += src[addIdx + 1] - src[subIdx + 1];
                    sumB += src[addIdx + 2] - src[subIdx + 2];
                }
            }
        }

        private static void ApplyRadialBlur(byte[] src, byte[] dst, int w, int h, int ch, PostFxParams p)
        {
            // Unity GetRawTextureData 行序为自底向上（y=0 在画面底部），UI 中心点 Y 为自顶向下（0=顶部, 1=底部）
            float cx = ClampRange(p.RadialCenterX, 0f, 1f) * (w - 1);
            float cy = (1f - ClampRange(p.RadialCenterY, 0f, 1f)) * (h - 1);

            float halfDiag = 0.5f * (float)Math.Sqrt((double)w * w + (double)h * h);
            if (halfDiag < 1f) halfDiag = 1f;
            float invHalfDiag = 1f / halfDiag;
            float clearR = ClampRange(p.RadialClearRadius, 0f, 0.75f);
            float clearRpx = clearR * halfDiag;
            float clearRpxSq = clearRpx * clearRpx;
            float invSpanRange = 1f / Math.Max(0.001f, 1f - clearR);
            float radialScale = ClampRange(p.RadialStrength, 0f, 1f) * 0.24f;

            int samples = (w >= 960 || h >= 960) ? 11 : 8;
            float invSamples = 1f / samples;
            float stepNorm = 1f / (samples - 1);
            int stride = w * ch;
            int maxX = w - 1;
            int maxY = h - 1;

            for (int y = 0; y < h; y++)
            {
                float dy = y - cy;
                float dySq = dy * dy;
                int rowBase = y * stride;

                for (int x = 0; x < w; x++)
                {
                    float dx = x - cx;
                    float dSq = dx * dx + dySq;
                    if (dSq <= clearRpxSq) continue;

                    float distNorm = (float)Math.Sqrt(dSq) * invHalfDiag;
                    float t = (distNorm - clearR) * invSpanRange;
                    if (t > 1f) t = 1f;
                    if (t <= 0f) continue;
                    t = t * t * (3f - 2f * t);

                    float span = t * radialScale;
                    float endDx = -dx * span;
                    float endDy = -dy * span;

                    int sumR = 0;
                    int sumG = 0;
                    int sumB = 0;
                    for (int s = 0; s < samples; s++)
                    {
                        float f = s * stepNorm;
                        int sx = (int)(x + endDx * f + 0.5f);
                        int sy = (int)(y + endDy * f + 0.5f);
                        if (sx < 0) sx = 0; else if (sx > maxX) sx = maxX;
                        if (sy < 0) sy = 0; else if (sy > maxY) sy = maxY;

                        int sIdx = sy * stride + sx * ch;
                        sumR += src[sIdx];
                        sumG += src[sIdx + 1];
                        sumB += src[sIdx + 2];
                    }

                    int outIdx = rowBase + x * ch;
                    dst[outIdx] = (byte)(sumR * invSamples + 0.5f);
                    dst[outIdx + 1] = (byte)(sumG * invSamples + 0.5f);
                    dst[outIdx + 2] = (byte)(sumB * invSamples + 0.5f);
                }
            }
        }

        private static void ApplyEdgeChromaticAberration(byte[] src, byte[] dst, int w, int h, int ch, float strength)
        {
            float hw = (w - 1) * 0.5f;
            float hh = (h - 1) * 0.5f;
            float invHw = 1f / Math.Max(1f, hw);
            float invHh = 1f / Math.Max(1f, hh);
            float maxShift = ClampRange(strength, 0f, 1f) * Math.Min(w, h) * 0.015f;
            int stride = w * ch;
            int maxX = w - 1;
            int maxY = h - 1;

            for (int y = 0; y < h; y++)
            {
                float ny = (y - hh) * invHh;
                float nySq = ny * ny;
                int rowBase = y * stride;

                for (int x = 0; x < w; x++)
                {
                    float nx = (x - hw) * invHw;
                    float weight = (nx * nx + nySq) * 0.5f;
                    float ox = nx * weight * maxShift;
                    float oy = ny * weight * maxShift;

                    if (ox > -0.05f && ox < 0.05f && oy > -0.05f && oy < 0.05f)
                        continue;

                    int outIdx = rowBase + x * ch;
                    dst[outIdx] = SampleChannelBilinear(src, stride, maxX, maxY, ch, x + ox, y + oy, 0);
                    dst[outIdx + 2] = SampleChannelBilinear(src, stride, maxX, maxY, ch, x - ox, y - oy, 2);
                }
            }
        }

        private static byte SampleChannelBilinear(byte[] src, int stride, int maxX, int maxY, int ch, float fx, float fy, int offset)
        {
            if (fx < 0f) fx = 0f; else if (fx > maxX) fx = maxX;
            if (fy < 0f) fy = 0f; else if (fy > maxY) fy = maxY;

            int x0 = (int)fx;
            int y0 = (int)fy;
            int x1 = x0 < maxX ? x0 + 1 : maxX;
            int y1 = y0 < maxY ? y0 + 1 : maxY;
            float tx = fx - x0;
            float ty = fy - y0;

            int row0 = y0 * stride;
            int row1 = y1 * stride;
            int c00 = src[row0 + x0 * ch + offset];
            int c10 = src[row0 + x1 * ch + offset];
            int c01 = src[row1 + x0 * ch + offset];
            int c11 = src[row1 + x1 * ch + offset];

            float top = c00 + (c10 - c00) * tx;
            float bot = c01 + (c11 - c01) * tx;
            float v = top + (bot - top) * ty;
            if (v < 0f) return 0;
            if (v > 255f) return 255;
            return (byte)(v + 0.5f);
        }

        private static void ApplyEyelidMask(byte[] buf, int w, int h, int ch, float open, float softness, PostFxWorkspace ws)
        {
            float soft = ClampRange(softness, 0.05f, 1f);
            float op = ClampRange(open, 0.02f, 1f);

            // 生成 1/2 降采样模糊参考图，确保眼睑边缘失焦柔美且对主帧耗时极低
            int bw = w >= 320 ? (w >> 1) : w;
            int bh = h >= 180 ? (h >> 1) : h;
            int needBlur = bw * bh * 3;
            byte[] blurBuf = ws != null ? ws.EnsureBlurBuf(needBlur) : new byte[needBlur];
            byte[] blurTmp = ws != null ? ws.EnsureBlurTmp(needBlur) : new byte[needBlur];

            int srcStride = w * ch;
            int blurStride = bw * 3;
            if (bw != w || bh != h)
            {
                for (int by = 0; by < bh; by++)
                {
                    int sy0 = Math.Min(h - 1, by * 2);
                    int sy1 = Math.Min(h - 1, sy0 + 1);
                    int r0 = sy0 * srcStride;
                    int r1 = sy1 * srcStride;
                    int bRow = by * blurStride;
                    for (int bx = 0; bx < bw; bx++)
                    {
                        int sx0 = Math.Min(w - 1, bx * 2);
                        int sx1 = Math.Min(w - 1, sx0 + 1);
                        int i00 = r0 + sx0 * ch;
                        int i10 = r0 + sx1 * ch;
                        int i01 = r1 + sx0 * ch;
                        int i11 = r1 + sx1 * ch;
                        int bi = bRow + bx * 3;
                        blurBuf[bi] = (byte)((buf[i00] + buf[i10] + buf[i01] + buf[i11] + 2) >> 2);
                        blurBuf[bi + 1] = (byte)((buf[i00 + 1] + buf[i10 + 1] + buf[i01 + 1] + buf[i11 + 1] + 2) >> 2);
                        blurBuf[bi + 2] = (byte)((buf[i00 + 2] + buf[i10 + 2] + buf[i01 + 2] + buf[i11 + 2] + 2) >> 2);
                    }
                }
            }
            else
            {
                for (int y = 0; y < bh; y++)
                {
                    int sRow = y * srcStride;
                    int bRow = y * blurStride;
                    for (int x = 0; x < bw; x++)
                    {
                        int si = sRow + x * ch;
                        int bi = bRow + x * 3;
                        blurBuf[bi] = buf[si];
                        blurBuf[bi + 1] = buf[si + 1];
                        blurBuf[bi + 2] = buf[si + 2];
                    }
                }
            }

            int blurRadius = (int)Math.Round(soft * Math.Min(bw, bh) * 0.032f);
            if (blurRadius < 2) blurRadius = 2;
            if (blurRadius > 24) blurRadius = 24;
            for (int pass = 0; pass < 2; pass++)
            {
                BoxBlurHorizontal(blurBuf, blurTmp, bw, bh, 3, blurRadius);
                BoxBlurVertical(blurTmp, blurBuf, bw, bh, 3, blurRadius);
            }

            // 预计算每一列上下眼睑开合半高，避免像素级 Pow 调用
            float feather = Math.Max(0.06f, soft * 0.56f);
            float innerOff = feather * 0.55f;
            float outerOff = feather * 0.65f;
            float invFeatherSpan = 1f / Math.Max(0.001f, innerOff + outerOff);

            float[] colInner = ws != null ? ws.EnsureColInner(w) : new float[w];
            float[] colOuter = ws != null ? ws.EnsureColOuter(w) : new float[w];
            float invW = 1f / Math.Max(1, w - 1);
            for (int x = 0; x < w; x++)
            {
                float nx = x * invW * 2f - 1f;
                double arch = Math.Max(0.0, 1.0 - (double)nx * nx * 0.86);
                float halfH = op * 0.96f * (float)Math.Pow(arch, 0.72);
                // 保持 colInner 未截断（可能为负），使微睁或眼角处 u 仍能平滑过渡至 1.0 而无黑边硬接缝
                colInner[x] = halfH - innerOff;
                colOuter[x] = halfH + outerOff;
            }

            float invH = 1f / Math.Max(1, h - 1);
            int maxBx = bw - 1;
            int maxBy = bh - 1;
            float scaleBx = bw > 1 && w > 1 ? (float)maxBx / (w - 1) : 1f;
            float scaleBy = bh > 1 && h > 1 ? (float)maxBy / (h - 1) : 1f;

            for (int y = 0; y < h; y++)
            {
                float ny = y * invH * 2f - 1f;
                float absNy = ny < 0f ? -ny : ny;
                int rowBase = y * srcStride;
                float fby = y * scaleBy;
                int by0 = (int)fby;
                if (by0 > maxBy) by0 = maxBy;
                int by1 = by0 < maxBy ? by0 + 1 : maxBy;
                float ty = fby - by0;
                int bRow0 = by0 * blurStride;
                int bRow1 = by1 * blurStride;

                for (int x = 0; x < w; x++)
                {
                    float inner = colInner[x];
                    if (absNy <= inner) continue;

                    int idx = rowBase + x * ch;
                    float outer = colOuter[x];
                    if (absNy >= outer)
                    {
                        buf[idx] = 4;
                        buf[idx + 1] = 3;
                        buf[idx + 2] = 5;
                        continue;
                    }

                    float u = (absNy - inner) * invFeatherSpan;
                    if (u < 0f) u = 0f;
                    else if (u > 1f) u = 1f;

                    float blurT = u / 0.65f;
                    if (blurT > 1f) blurT = 1f;
                    float blurMix = blurT * blurT * (3f - 2f * blurT);

                    float darkT = (u - 0.18f) / 0.82f;
                    if (darkT < 0f) darkT = 0f;
                    else if (darkT > 1f) darkT = 1f;
                    float darkMix = darkT * darkT * (3f - 2f * darkT) * 0.985f;

                    float fbx = x * scaleBx;
                    int bx0 = (int)fbx;
                    if (bx0 > maxBx) bx0 = maxBx;
                    int bx1 = bx0 < maxBx ? bx0 + 1 : maxBx;
                    float tx = fbx - bx0;
                    int bx0c = bx0 * 3;
                    int bx1c = bx1 * 3;

                    float br00 = blurBuf[bRow0 + bx0c];
                    float br10 = blurBuf[bRow0 + bx1c];
                    float br01 = blurBuf[bRow1 + bx0c];
                    float br11 = blurBuf[bRow1 + bx1c];
                    float br = (br00 + (br10 - br00) * tx) * (1f - ty) + (br01 + (br11 - br01) * tx) * ty;

                    float bg00 = blurBuf[bRow0 + bx0c + 1];
                    float bg10 = blurBuf[bRow0 + bx1c + 1];
                    float bg01 = blurBuf[bRow1 + bx0c + 1];
                    float bg11 = blurBuf[bRow1 + bx1c + 1];
                    float bg = (bg00 + (bg10 - bg00) * tx) * (1f - ty) + (bg01 + (bg11 - bg01) * tx) * ty;

                    float bb00 = blurBuf[bRow0 + bx0c + 2];
                    float bb10 = blurBuf[bRow0 + bx1c + 2];
                    float bb01 = blurBuf[bRow1 + bx0c + 2];
                    float bb11 = blurBuf[bRow1 + bx1c + 2];
                    float bb = (bb00 + (bb10 - bb00) * tx) * (1f - ty) + (bb01 + (bb11 - bb01) * tx) * ty;

                    float r = buf[idx] + (br - buf[idx]) * blurMix;
                    float g = buf[idx + 1] + (bg - buf[idx + 1]) * blurMix;
                    float b = buf[idx + 2] + (bb - buf[idx + 2]) * blurMix;

                    float keep = 1f - darkMix;
                    r = r * keep + 4f * darkMix;
                    g = g * keep + 3f * darkMix;
                    b = b * keep + 5f * darkMix;

                    buf[idx] = (byte)(r < 0f ? 0f : (r > 255f ? 255f : r + 0.5f));
                    buf[idx + 1] = (byte)(g < 0f ? 0f : (g > 255f ? 255f : g + 0.5f));
                    buf[idx + 2] = (byte)(b < 0f ? 0f : (b > 255f ? 255f : b + 0.5f));
                }
            }
        }

        private static float ClampRange(float v, float min, float max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }

    public partial class QuickScreencapPlugin
    {
        // ── 简易后期配置项 ──────────────────────────────────────
        private ConfigEntry<bool> _fxEnabled;
        private ConfigEntry<float> _fxGaussStrength;
        private ConfigEntry<float> _fxRadialStrength;
        private ConfigEntry<float> _fxRadialCenterX;
        private ConfigEntry<float> _fxRadialCenterY;
        private ConfigEntry<float> _fxRadialClearRadius;
        private ConfigEntry<float> _fxChromaticStrength;
        private ConfigEntry<bool> _fxEyelidEnabled;
        private ConfigEntry<float> _fxEyelidOpen;
        private ConfigEntry<float> _fxEyelidSoftness;
        private ConfigEntry<int> _fxEyelidAnimMode; // 0=静态, 1=缓慢睁眼, 2=周期眨眼

        // ── 后期运行时交互状态 ──────────────────────────────────
        private bool _fxCompareOriginal;
        private bool _fxPickCenterMode = true;
        private bool _fxDraggingCenter;
        private bool _fxPreviewAnimPlaying;
        private float _fxPreviewAnimStart;
        private PostFxWorkspace _previewFxWorkspace;

        private void InitPostFx()
        {
            _fxEnabled = Config.Bind<bool>("简易后期", "启用简易后期", false,
                "总开关：关闭时零计算开销；开启后同步生效于预览窗、拍照截图与视频/GIF 录制");
            _fxGaussStrength = Config.Bind<float>("简易后期", "全图高斯模糊强度", 0f,
                new ConfigDescription("0=关闭，1=最大柔和模糊", new AcceptableValueRange<float>(0f, 1f)));
            _fxRadialStrength = Config.Bind<float>("简易后期", "径向模糊强度", 0f,
                new ConfigDescription("从中心向四周发散的动感模糊强度", new AcceptableValueRange<float>(0f, 1f)));
            _fxRadialCenterX = Config.Bind<float>("简易后期", "径向焦点X", 0.5f,
                new ConfigDescription("径向模糊焦点水平归一化坐标（0=左, 1=右）", new AcceptableValueRange<float>(0f, 1f)));
            _fxRadialCenterY = Config.Bind<float>("简易后期", "径向焦点Y", 0.5f,
                new ConfigDescription("径向模糊焦点垂直归一化坐标（0=顶, 1=底）", new AcceptableValueRange<float>(0f, 1f)));
            _fxRadialClearRadius = Config.Bind<float>("简易后期", "径向中心清晰半径", 0.18f,
                new ConfigDescription("径向焦点周围保持清晰的保护半径", new AcceptableValueRange<float>(0f, 0.6f)));
            _fxChromaticStrength = Config.Bind<float>("简易后期", "边缘色散强度", 0f,
                new ConfigDescription("中心清晰、越靠边缘越明显的红蓝偏移色散效果", new AcceptableValueRange<float>(0f, 1f)));
            _fxEyelidEnabled = Config.Bind<bool>("简易后期", "第一人称睁眼开关", false,
                "模拟角色第一人称睁眼的椭圆形眼睑模糊暗角遮蔽");
            _fxEyelidOpen = Config.Bind<float>("简易后期", "第一人称睁眼幅度", 0.55f,
                new ConfigDescription("0.05=微眯缝隙，1.0=完全睁开", new AcceptableValueRange<float>(0.05f, 1f)));
            _fxEyelidSoftness = Config.Bind<float>("简易后期", "睁眼边缘模糊", 0.45f,
                new ConfigDescription("上下眼睑边缘失焦模糊与暗角过渡柔化程度", new AcceptableValueRange<float>(0.05f, 1f)));
            _fxEyelidAnimMode = Config.Bind<int>("简易后期", "睁眼录制动画模式", 0,
                new ConfigDescription("0=静态固定幅度, 1=录制时缓慢睁眼, 2=录制时周期眨眼", new AcceptableValueRange<int>(0, 2)));
        }

        private PostFxParams CapturePostFxParams()
        {
            PostFxParams p = new PostFxParams();
            if (_fxEnabled == null) return p;

            p.Enabled = _fxEnabled.Value;
            p.GaussStrength = _fxGaussStrength != null ? _fxGaussStrength.Value : 0f;
            p.RadialStrength = _fxRadialStrength != null ? _fxRadialStrength.Value : 0f;
            p.RadialCenterX = _fxRadialCenterX != null ? _fxRadialCenterX.Value : 0.5f;
            p.RadialCenterY = _fxRadialCenterY != null ? _fxRadialCenterY.Value : 0.5f;
            p.RadialClearRadius = _fxRadialClearRadius != null ? _fxRadialClearRadius.Value : 0.18f;
            p.ChromaticStrength = _fxChromaticStrength != null ? _fxChromaticStrength.Value : 0f;
            p.EyelidEnabled = _fxEyelidEnabled != null && _fxEyelidEnabled.Value;
            p.EyelidOpen = _fxEyelidOpen != null ? _fxEyelidOpen.Value : 0.55f;
            p.EyelidSoftness = _fxEyelidSoftness != null ? _fxEyelidSoftness.Value : 0.45f;
            p.EyelidAnimMode = _fxEyelidAnimMode != null ? Mathf.Clamp(_fxEyelidAnimMode.Value, 0, 2) : 0;
            return p;
        }

        private bool HasActivePostFx()
        {
            return CapturePostFxParams().HasAnyEffect();
        }

        private void ResetAllPostFx()
        {
            if (_fxEnabled != null) _fxEnabled.Value = false;
            if (_fxGaussStrength != null) _fxGaussStrength.Value = 0f;
            if (_fxRadialStrength != null) _fxRadialStrength.Value = 0f;
            if (_fxRadialCenterX != null) _fxRadialCenterX.Value = 0.5f;
            if (_fxRadialCenterY != null) _fxRadialCenterY.Value = 0.5f;
            if (_fxRadialClearRadius != null) _fxRadialClearRadius.Value = 0.18f;
            if (_fxChromaticStrength != null) _fxChromaticStrength.Value = 0f;
            if (_fxEyelidEnabled != null) _fxEyelidEnabled.Value = false;
            if (_fxEyelidOpen != null) _fxEyelidOpen.Value = 0.55f;
            if (_fxEyelidSoftness != null) _fxEyelidSoftness.Value = 0.45f;
            if (_fxEyelidAnimMode != null) _fxEyelidAnimMode.Value = 0;
            _fxCompareOriginal = false;
            _fxPreviewAnimPlaying = false;
            if (_previewFxWorkspace != null) _previewFxWorkspace.Clear();
            _previewDirty = true;
            _nextPreviewAt = 0f;
            _statusText = Tr("已将简易后期全部归零并关闭（0 性能开销）。",
                "Post-FX reset and disabled (zero overhead).",
                "簡易補正をすべてリセットし無効化しました（負荷ゼロ）。");
        }

        private void MarkPostFxPreviewDirty()
        {
            _previewDirty = true;
            _nextPreviewAt = 0f;
        }

        private void ApplyPostFxToTexture2D(Texture2D tex, int channels, PostFxParams p, float timeSec, bool allowAnim, PostFxWorkspace ws)
        {
            if (tex == null || !p.HasAnyEffect()) return;
            byte[] raw = tex.GetRawTextureData();
            int expected = tex.width * tex.height * channels;
            if (raw == null || raw.Length < expected) return;
            SimplePostFxProcessor.ApplyInPlace(raw, tex.width, tex.height, channels, p, timeSec, allowAnim, ws);
            tex.LoadRawTextureData(raw);
        }

        private void UpdatePostFxPreviewAnim()
        {
            if (!_fxPreviewAnimPlaying) return;
            bool valid = _visible
                && !IsCompact
                && _workMode != null && _workMode.Value == 2
                && _recStateInt == RecIdle
                && _fxEnabled != null && _fxEnabled.Value
                && _fxEyelidEnabled != null && _fxEyelidEnabled.Value
                && _fxEyelidAnimMode != null && _fxEyelidAnimMode.Value != 0;
            if (!valid)
            {
                _fxPreviewAnimPlaying = false;
                _previewDirty = true;
                return;
            }
            if (Time.realtimeSinceStartup >= _nextPreviewAt)
            {
                _previewDirty = true;
                _nextPreviewAt = Time.realtimeSinceStartup + 0.066f;
            }
        }

        private void DrawPostFxBody(float s, float bodyW)
        {
            // 第 1 行：总开关 + 对比原图 + 一键归零
            GUILayout.BeginHorizontal();
            bool newEn = GUILayout.Toggle(_fxEnabled.Value,
                Tr("启用简易后期（同步拍照 & 录屏，关闭时 0 性能开销）",
                   "Enable Post-FX (Photo & Rec, 0% load when OFF)",
                   "簡易補正を有効化（静止画＆録画共通・切時は負荷0）"),
                _toggleStyle, GUILayout.Height(28f * s));
            if (newEn != _fxEnabled.Value)
            {
                _fxEnabled.Value = newEn;
                if (!newEn)
                {
                    _fxPreviewAnimPlaying = false;
                    if (_previewFxWorkspace != null) _previewFxWorkspace.Clear();
                }
                MarkPostFxPreviewDirty();
            }

            GUILayout.FlexibleSpace();
            if (GUILayout.Button(_fxCompareOriginal
                ? Tr("原图对比:开", "Before:ON", "比較:入")
                : Tr("原图对比:关", "Before:OFF", "比較:切"),
                _fxCompareOriginal ? _activeBtnStyle : _buttonStyle, GUILayout.Width(96f * s), GUILayout.Height(28f * s)))
            {
                _fxCompareOriginal = !_fxCompareOriginal;
                MarkPostFxPreviewDirty();
            }

            if (GUILayout.Button(Tr("一键归零", "Reset All", "リセット"), _buttonStyle, GUILayout.Width(86f * s), GUILayout.Height(28f * s)))
                ResetAllPostFx();
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 第 2 行：全图高斯模糊
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("全图高斯模糊", "Gaussian Blur", "全体ぼかし"), _smallStyle, GUILayout.Width(104f * s), GUILayout.Height(26f * s));
            float curGauss = _fxGaussStrength.Value;
            float newGauss = GUILayout.HorizontalSlider(curGauss, 0f, 1f);
            if (Mathf.Abs(newGauss - curGauss) > 0.002f)
            {
                _fxGaussStrength.Value = Mathf.Round(newGauss * 100f) / 100f;
                if (_fxGaussStrength.Value > 0.001f) _fxEnabled.Value = true;
                MarkPostFxPreviewDirty();
            }
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture, "{0}%", Mathf.RoundToInt(_fxGaussStrength.Value * 100f)),
                _boldStyle, GUILayout.Width(48f * s), GUILayout.Height(26f * s));
            if (GUILayout.Button(Tr("归零", "0", "0"), _buttonStyle, GUILayout.Width(48f * s), GUILayout.Height(26f * s)))
            {
                _fxGaussStrength.Value = 0f;
                MarkPostFxPreviewDirty();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 第 3 行：径向模糊强度 + 中心清晰半径
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("径向动感模糊", "Radial Blur", "放射ぼかし"), _smallStyle, GUILayout.Width(104f * s), GUILayout.Height(26f * s));
            float curRad = _fxRadialStrength.Value;
            float newRad = GUILayout.HorizontalSlider(curRad, 0f, 1f);
            if (Mathf.Abs(newRad - curRad) > 0.002f)
            {
                _fxRadialStrength.Value = Mathf.Round(newRad * 100f) / 100f;
                if (_fxRadialStrength.Value > 0.001f) _fxEnabled.Value = true;
                MarkPostFxPreviewDirty();
            }
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture, "{0}%", Mathf.RoundToInt(_fxRadialStrength.Value * 100f)),
                _boldStyle, GUILayout.Width(46f * s), GUILayout.Height(26f * s));

            GUILayout.Space(8f * s);
            GUILayout.Label(Tr("中心清晰", "Clear R", "中心保護"), _smallStyle, GUILayout.Width(68f * s), GUILayout.Height(26f * s));
            float curClear = _fxRadialClearRadius.Value;
            float newClear = GUILayout.HorizontalSlider(curClear, 0f, 0.6f);
            if (Mathf.Abs(newClear - curClear) > 0.002f)
            {
                _fxRadialClearRadius.Value = Mathf.Round(newClear * 100f) / 100f;
                MarkPostFxPreviewDirty();
            }
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture, "{0}%", Mathf.RoundToInt(_fxRadialClearRadius.Value * 100f)),
                _smallStyle, GUILayout.Width(42f * s), GUILayout.Height(26f * s));
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 第 4 行：径向模糊中心点控制
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("径向焦点", "Radial Ctr", "放射中心"), _smallStyle, GUILayout.Width(104f * s), GUILayout.Height(24f * s));
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture,
                "X {0}% · Y {1}%",
                Mathf.RoundToInt(_fxRadialCenterX.Value * 100f),
                Mathf.RoundToInt(_fxRadialCenterY.Value * 100f)),
                _boldStyle, GUILayout.Width(120f * s), GUILayout.Height(24f * s));

            if (GUILayout.Button(_fxPickCenterMode
                ? Tr("画布点选:开", "Click Pick:ON", "画面指定:入")
                : Tr("画布点选:关", "Click Pick:OFF", "画面指定:切"),
                _fxPickCenterMode ? _activeBtnStyle : _buttonStyle, GUILayout.Width(104f * s), GUILayout.Height(24f * s)))
            {
                _fxPickCenterMode = !_fxPickCenterMode;
            }

            if (GUILayout.Button(Tr("重置居中", "Center", "中央に戻す"), _buttonStyle, GUILayout.Width(84f * s), GUILayout.Height(24f * s)))
            {
                _fxRadialCenterX.Value = 0.5f;
                _fxRadialCenterY.Value = 0.5f;
                MarkPostFxPreviewDirty();
            }

            GUILayout.Space(8f * s);
            GUILayout.Label(Tr("（可直接在上方预览图点击或拖动焦点）",
                "(Click/drag preview to move focus)",
                "（上プレビューをクリックして中心指定）"),
                _singleLineSmallStyle, GUILayout.Height(24f * s));
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 第 5 行：边缘色散
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("边缘色散", "Chromatic Edge", "周辺色収差"), _smallStyle, GUILayout.Width(104f * s), GUILayout.Height(26f * s));
            float curChr = _fxChromaticStrength.Value;
            float newChr = GUILayout.HorizontalSlider(curChr, 0f, 1f);
            if (Mathf.Abs(newChr - curChr) > 0.002f)
            {
                _fxChromaticStrength.Value = Mathf.Round(newChr * 100f) / 100f;
                if (_fxChromaticStrength.Value > 0.001f) _fxEnabled.Value = true;
                MarkPostFxPreviewDirty();
            }
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture, "{0}%", Mathf.RoundToInt(_fxChromaticStrength.Value * 100f)),
                _boldStyle, GUILayout.Width(48f * s), GUILayout.Height(26f * s));
            if (GUILayout.Button(Tr("归零", "0", "0"), _buttonStyle, GUILayout.Width(48f * s), GUILayout.Height(26f * s)))
            {
                _fxChromaticStrength.Value = 0f;
                MarkPostFxPreviewDirty();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 第 6 行：第一人称睁眼开关 + 睁眼度 + 边缘模糊度
            GUILayout.BeginHorizontal();
            bool newEye = GUILayout.Toggle(_fxEyelidEnabled.Value,
                Tr("第一人称睁眼", "POV Eyelid", "一人称開眼"),
                _toggleStyle, GUILayout.Width(118f * s), GUILayout.Height(26f * s));
            if (newEye != _fxEyelidEnabled.Value)
            {
                _fxEyelidEnabled.Value = newEye;
                if (newEye) _fxEnabled.Value = true;
                else _fxPreviewAnimPlaying = false;
                MarkPostFxPreviewDirty();
            }

            GUILayout.Label(Tr("睁眼度", "Open", "開眼"), _smallStyle, GUILayout.Width(52f * s), GUILayout.Height(26f * s));
            float curOpen = _fxEyelidOpen.Value;
            float newOpen = GUILayout.HorizontalSlider(curOpen, 0.05f, 1f);
            if (Mathf.Abs(newOpen - curOpen) > 0.002f)
            {
                _fxEyelidOpen.Value = Mathf.Round(newOpen * 100f) / 100f;
                _fxEyelidEnabled.Value = true;
                _fxEnabled.Value = true;
                MarkPostFxPreviewDirty();
            }
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture, "{0}%", Mathf.RoundToInt(_fxEyelidOpen.Value * 100f)),
                _boldStyle, GUILayout.Width(44f * s), GUILayout.Height(26f * s));

            GUILayout.Space(6f * s);
            GUILayout.Label(Tr("边缘模糊", "Soft", "境界"), _smallStyle, GUILayout.Width(64f * s), GUILayout.Height(26f * s));
            float curSoft = _fxEyelidSoftness.Value;
            float newSoft = GUILayout.HorizontalSlider(curSoft, 0.05f, 1f);
            if (Mathf.Abs(newSoft - curSoft) > 0.002f)
            {
                _fxEyelidSoftness.Value = Mathf.Round(newSoft * 100f) / 100f;
                _fxEyelidEnabled.Value = true;
                _fxEnabled.Value = true;
                MarkPostFxPreviewDirty();
            }
            GUILayout.Label(string.Format(CultureInfo.InvariantCulture, "{0}%", Mathf.RoundToInt(_fxEyelidSoftness.Value * 100f)),
                _smallStyle, GUILayout.Width(42f * s), GUILayout.Height(26f * s));
            GUILayout.EndHorizontal();

            GUILayout.Space(4f * s);

            // 第 7 行：第一人称睁眼录屏动态模式 + 预览试看
            GUILayout.BeginHorizontal();
            GUILayout.Label(Tr("睁眼录屏动态", "Eyelid Rec Anim", "録画時まばたき"), _smallStyle, GUILayout.Width(104f * s), GUILayout.Height(26f * s));
            string[] animNames = new string[]
            {
                Tr("静态固定", "Static", "固定"),
                Tr("缓慢睁眼", "Wake Open", "ゆっくり開眼"),
                Tr("周期眨眼", "Auto Blink", "周期まばたき")
            };
            int curAnim = Mathf.Clamp(_fxEyelidAnimMode.Value, 0, 2);
            for (int i = 0; i < 3; i++)
            {
                bool act = (curAnim == i);
                if (GUILayout.Button(animNames[i], act ? _activeBtnStyle : _buttonStyle, GUILayout.Height(26f * s)))
                {
                    _fxEyelidAnimMode.Value = i;
                    if (i == 0) _fxPreviewAnimPlaying = false;
                    MarkPostFxPreviewDirty();
                }
            }

            GUILayout.Space(6f * s);
            string testLabel = _fxPreviewAnimPlaying
                ? Tr("■ 停止试看", "■ Stop Test", "■ 試聴停止")
                : Tr("▶ 试看动画", "▶ Preview Anim", "▶ 動作試写");
            if (GUILayout.Button(testLabel, _fxPreviewAnimPlaying ? _activeBtnStyle : _buttonStyle, GUILayout.Width(104f * s), GUILayout.Height(26f * s)))
            {
                if (_fxPreviewAnimPlaying)
                {
                    _fxPreviewAnimPlaying = false;
                    MarkPostFxPreviewDirty();
                }
                else
                {
                    if (_fxEyelidAnimMode.Value == 0) _fxEyelidAnimMode.Value = 1;
                    _fxEyelidEnabled.Value = true;
                    _fxEnabled.Value = true;
                    _fxPreviewAnimStart = Time.realtimeSinceStartup;
                    _fxPreviewAnimPlaying = true;
                    MarkPostFxPreviewDirty();
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(5f * s);

            // 第 8 行：直接拍照截图或打开目录
            DrawCaptureActionRow(s, 42f * s, 122f * s, Tr("打开目录", "Open Folder", "保存先を開く"));
        }

        private void DrawPostFxPreviewOverlay(Rect imgRect, float s)
        {
            if (IsCompact || _recStateInt != RecIdle) return;

            bool onFxTab = (_workMode != null && _workMode.Value == 2);
            bool radialOn = (_fxEnabled != null && _fxEnabled.Value && _fxRadialStrength != null && _fxRadialStrength.Value > 0.001f);

            if ((onFxTab && _fxPickCenterMode) || radialOn)
            {
                float px = imgRect.x + Mathf.Clamp01(_fxRadialCenterX.Value) * imgRect.width;
                float py = imgRect.y + Mathf.Clamp01(_fxRadialCenterY.Value) * imgRect.height;

                GUI.color = onFxTab ? new Color(0.28f, 0.90f, 1.0f, 0.94f) : new Color(0.28f, 0.90f, 1.0f, 0.45f);
                GUI.DrawTexture(new Rect(px - 10f * s, py - 1f, 20f * s, 2f), _whiteTex);
                GUI.DrawTexture(new Rect(px - 1f, py - 10f * s, 2f, 20f * s), _whiteTex);
                DrawRectOutline(new Rect(px - 5f * s, py - 5f * s, 10f * s, 10f * s),
                    onFxTab ? new Color(0.28f, 0.90f, 1.0f, 0.92f) : new Color(0.28f, 0.90f, 1.0f, 0.42f), 1f);
            }

            if (onFxTab && _fxPickCenterMode)
            {
                Event ev = Event.current;
                if (ev != null && ev.button == 0)
                {
                    if (ev.type == EventType.MouseDown && imgRect.Contains(ev.mousePosition))
                    {
                        _fxDraggingCenter = true;
                        UpdateRadialCenterFromMouse(imgRect, ev.mousePosition);
                        ev.Use();
                    }
                    else if (ev.type == EventType.MouseDrag && _fxDraggingCenter)
                    {
                        UpdateRadialCenterFromMouse(imgRect, ev.mousePosition);
                        ev.Use();
                    }
                    else if (ev.type == EventType.MouseUp && _fxDraggingCenter)
                    {
                        _fxDraggingCenter = false;
                        UpdateRadialCenterFromMouse(imgRect, ev.mousePosition);
                        ev.Use();
                    }
                }
            }
            else if (_fxDraggingCenter)
            {
                _fxDraggingCenter = false;
            }

            if (_fxCompareOriginal && HasActivePostFx())
            {
                Rect cmpRect = new Rect(imgRect.x + imgRect.width - 84f * s, imgRect.y + 6f * s, 78f * s, 18f * s);
                GUI.color = new Color(0f, 0f, 0f, 0.72f);
                GUI.DrawTexture(cmpRect, _whiteTex);
                GUI.color = new Color(1f, 0.85f, 0.35f, 1f);
                GUI.Label(cmpRect, Tr(" 原图对比 ", " Original ", " 元画像 "), _smallStyle);
            }
        }

        private void UpdateRadialCenterFromMouse(Rect imgRect, Vector2 mousePos)
        {
            if (imgRect.width <= 1f || imgRect.height <= 1f) return;
            float nx = Mathf.Clamp01((mousePos.x - imgRect.x) / imgRect.width);
            float ny = Mathf.Clamp01((mousePos.y - imgRect.y) / imgRect.height);
            _fxRadialCenterX.Value = Mathf.Round(nx * 1000f) / 1000f;
            _fxRadialCenterY.Value = Mathf.Round(ny * 1000f) / 1000f;
            if (_fxRadialStrength.Value > 0.001f)
                _fxEnabled.Value = true;
            MarkPostFxPreviewDirty();
        }
    }
}
