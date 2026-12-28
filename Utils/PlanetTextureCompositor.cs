using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LbpArchiveToolkit.Utils
{
    public readonly record struct DecodedStickerImage(byte[] BgraPixels, int Width, int Height);

    /// <summary>
    /// Composites decoded LBP stickers onto a BGRA32 equirectangular planet texture on the CPU.
    /// Uses the half-extent affine UV mapping verified from cwlib-gl's DecalBaker.java:
    /// corners at (u +/- xvec +/- yvec), with seamless horizontal longitude wrap-around.
    /// </summary>
    public static class PlanetTextureCompositor
    {
        private static readonly double[] SrgbToLinearLut = BuildSrgbToLinearLut();
        private static readonly byte[] LinearToSrgbLut = BuildLinearToSrgbLut();
        private const int LinearLutSize = 4096;

        private static double[] BuildSrgbToLinearLut()
        {
            var lut = new double[256];
            for (int i = 0; i < 256; i++)
            {
                double s = i / 255.0;
                lut[i] = s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return lut;
        }

        private static byte[] BuildLinearToSrgbLut()
        {
            var lut = new byte[LinearLutSize + 1];
            for (int i = 0; i <= LinearLutSize; i++)
            {
                double linear = (double)i / LinearLutSize;
                double s = linear <= 0.0031308
                    ? linear * 12.92
                    : 1.055 * Math.Pow(linear, 1.0 / 2.4) - 0.055;
                lut[i] = (byte)Math.Clamp(Math.Round(s * 255.0), 0, 255);
            }
            return lut;
        }

        private static byte LinearToSrgbByte(double linear)
        {
            double clamped = Math.Clamp(linear, 0.0, 1.0);
            int idx = (int)(clamped * LinearLutSize + 0.5);
            return LinearToSrgbLut[idx];
        }

        public static BitmapSource CompositeToBitmap(
            byte[] baseBgra,
            int width,
            int height,
            IReadOnlyList<PlanetDecalInfo> decals,
            IReadOnlyDictionary<string, DecodedStickerImage> stickerCache,
            out int appliedCount)
        {
            byte[] composited = CompositeBgra(baseBgra, width, height, decals, stickerCache, out appliedCount);
            var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, composited, width * 4);
            bmp.Freeze();
            return bmp;
        }

        /// <summary>
        /// Composites decals onto a fully transparent premultiplied PBGRA32 atlas so stickers can be rendered
        /// directly over the real multi-region earth2 mesh without replacing its layer materials or dark-fringing edges.
        /// </summary>
        public static BitmapSource CompositeStickersTransparentToBitmap(
            int width,
            int height,
            IReadOnlyList<PlanetDecalInfo> decals,
            IReadOnlyDictionary<string, DecodedStickerImage> stickerCache,
            out int appliedCount,
            System.Windows.Rect? uvBounds = null)
        {
            byte[] transparent = new byte[width * height * 4];
            byte[] composited = CompositeBgra(transparent, width, height, decals, stickerCache, out appliedCount, preserveAlpha: true, premultiplyOutput: true, uvBounds: uvBounds);
            var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, composited, width * 4);
            bmp.Freeze();
            return bmp;
        }

        /// <summary>
        /// Decodes raw LBP texture bytes (GTF, DDS, TEX+DDS, PNG, JPEG, or TEX+PNG/JPG) into
        /// a standalone tightly-packed BGRA32 byte array suitable for CPU sticker compositing.
        /// </summary>
        public static DecodedStickerImage? DecodeStickerToBgra(byte[]? rawTextureBytes)
        {
            if (rawTextureBytes == null || rawTextureBytes.Length < 4)
                return null;

            try
            {
                var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(rawTextureBytes, rawTextureBytes.Length, scaleAndCenter: false);
                if (pixels != null && w > 0 && h > 0)
                {
                    try
                    {
                        int byteCount = w * h * 4;
                        if (pixels.Length < byteCount) return null;
                        byte[] copy = new byte[byteCount];
                        Buffer.BlockCopy(pixels, 0, copy, 0, byteCount);
                        return new DecodedStickerImage(copy, w, h);
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(pixels);
                    }
                }

                // Fallback for PNG/JPEG (raw or wrapped in TEX).
                var (bmp, bw, bh) = WpfImageHelper.DecodeToBitmapSourceCentered(rawTextureBytes, rawTextureBytes.Length, scaleAndCenter: false);
                if (bmp == null || bw <= 0 || bh <= 0) return null;

                BitmapSource converted = bmp.Format == PixelFormats.Bgra32
                    ? bmp
                    : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
                int stride = bw * 4;
                byte[] outBytes = new byte[bh * stride];
                converted.CopyPixels(outBytes, stride, 0);
                return new DecodedStickerImage(outBytes, bw, bh);
            }
            catch (Exception ex)
            {
                LogManager.Log("PlanetTextureCompositor.DecodeStickerToBgra", ex);
                return null;
            }
        }

        public static byte[] CompositeBgra(
            byte[] baseBgra,
            int width,
            int height,
            IReadOnlyList<PlanetDecalInfo> decals,
            IReadOnlyDictionary<string, DecodedStickerImage> stickerCache,
            out int appliedCount,
            bool preserveAlpha = false,
            bool premultiplyOutput = false,
            System.Windows.Rect? uvBounds = null)
        {
            byte[] canvas = new byte[width * height * 4];
            Buffer.BlockCopy(baseBgra, 0, canvas, 0, Math.Min(baseBgra.Length, canvas.Length));
            appliedCount = 0;

            foreach (var decal in decals)
            {
                if (!stickerCache.TryGetValue(decal.TextureRef.DisplayKey, out var sticker))
                    continue;
                if (sticker.Width <= 0 || sticker.Height <= 0 || sticker.BgraPixels.Length < sticker.Width * sticker.Height * 4)
                    continue;

                if (BlitDecal(canvas, width, height, decal, sticker, preserveAlpha, uvBounds))
                    appliedCount++;
            }

            if (premultiplyOutput && preserveAlpha)
            {
                for (int i = 0; i < canvas.Length; i += 4)
                {
                    int a = canvas[i + 3];
                    if (a == 255) continue;
                    if (a == 0)
                    {
                        canvas[i + 0] = 0;
                        canvas[i + 1] = 0;
                        canvas[i + 2] = 0;
                        continue;
                    }
                    canvas[i + 0] = (byte)((canvas[i + 0] * a + 127) / 255);
                    canvas[i + 1] = (byte)((canvas[i + 1] * a + 127) / 255);
                    canvas[i + 2] = (byte)((canvas[i + 2] * a + 127) / 255);
                }
            }

            return canvas;
        }

        private static bool BlitDecal(byte[] dst, int dstW, int dstH, PlanetDecalInfo d, DecodedStickerImage src, bool preserveAlpha, System.Windows.Rect? uvBounds)
        {
            bool isMultiTileBounds = uvBounds is { IsEmpty: false } b &&
                                     b.Width > 1e-4 && b.Height > 1e-4 &&
                                     (b.Left < -0.01 || b.Top < -0.01 || b.Right > 1.01 || b.Bottom > 1.01);
            bool clampV = isMultiTileBounds || uvBounds.HasValue;
            double xVecU = d.XVecU;
            double xVecV = d.XVecV;
            double yVecU = d.YVecU;
            double yVecV = d.YVecV;
            double centerU;
            double centerV;

            if (isMultiTileBounds)
            {
                var bounds = uvBounds!.Value;
                double invW = 1.0 / bounds.Width;
                double invH = 1.0 / bounds.Height;
                centerU = (d.U - bounds.Left) * invW;
                centerV = (d.V - bounds.Top) * invH;
                xVecU *= invW;
                xVecV *= invH;
                yVecU *= invW;
                yVecV *= invH;
            }
            else
            {
                // Standard [0..1] equirectangular/sphere UV charts wrap horizontally across the u=0/1 seam.
                centerU = ((d.U % 1.0) + 1.0) % 1.0;
                centerV = clampV ? d.V : (((d.V % 1.0) + 1.0) % 1.0);
            }

            double det = xVecU * yVecV - yVecU * xVecV;
            if (Math.Abs(det) < 1e-10) return false;
            double invDet = 1.0 / det;

            double halfSpanU = Math.Abs(xVecU) + Math.Abs(yVecU);
            double halfSpanV = Math.Abs(xVecV) + Math.Abs(yVecV);

            int rawMinX = (int)Math.Floor((centerU - halfSpanU) * dstW) - 1;
            int rawMaxX = (int)Math.Ceiling((centerU + halfSpanU) * dstW) + 1;
            int rawMinY = (int)Math.Floor((centerV - halfSpanV) * dstH) - 1;
            int rawMaxY = (int)Math.Ceiling((centerV + halfSpanV) * dstH) + 1;

            if (isMultiTileBounds)
            {
                if (rawMaxX < 0 || rawMinX >= dstW || rawMaxY < 0 || rawMinY >= dstH)
                    return false;
                rawMinX = Math.Max(0, rawMinX);
                rawMaxX = Math.Min(dstW - 1, rawMaxX);
                rawMinY = Math.Max(0, rawMinY);
                rawMaxY = Math.Min(dstH - 1, rawMaxY);
            }
            else
            {
                // Avoid iterating more than one full tile wrap; center the window around centerU/V for giant flood-fill decals.
                if (rawMaxX - rawMinX >= dstW)
                {
                    rawMinX = (int)Math.Floor((centerU - 0.5) * dstW);
                    rawMaxX = rawMinX + dstW - 1;
                }
                if (clampV)
                {
                    if (rawMaxY < 0 || rawMinY >= dstH)
                        return false;
                    rawMinY = Math.Max(0, rawMinY);
                    rawMaxY = Math.Min(dstH - 1, rawMaxY);
                }
                else if (rawMaxY - rawMinY >= dstH)
                {
                    rawMinY = (int)Math.Floor((centerV - 0.5) * dstH);
                    rawMaxY = rawMinY + dstH - 1;
                }
            }

            // Default LBP Decal RGB565 tint is 0xAD55 (neutral); treat it / white / zero as untinted.
            ComputeTintMultipliers(d.ColorRgb565, out double tr, out double tg, out double tb);

            int srcW = src.Width;
            int srcH = src.Height;
            byte[] srcPx = src.BgraPixels;
            double srcMaxX = srcW - 1;
            double srcMaxY = srcH - 1;
            double scorch = d.ScorchMark ? 0.58 : 1.0;

            for (int rawY = rawMinY; rawY <= rawMaxY; rawY++)
            {
                int py = clampV ? rawY : (((rawY % dstH) + dstH) % dstH);
                double v = (rawY + 0.5) / dstH;
                double dv = v - centerV;
                int rowOffset = py * dstW;

                for (int rawX = rawMinX; rawX <= rawMaxX; rawX++)
                {
                    int px = isMultiTileBounds ? rawX : (((rawX % dstW) + dstW) % dstW);
                    double u = (rawX + 0.5) / dstW;
                    double du = u - centerU;

                    // Inverse half-extent mapping from DecalBaker.java: sx, sy in [-1, 1].
                    double sx = (yVecV * du - yVecU * dv) * invDet;
                    double sy = (-xVecV * du + xVecU * dv) * invDet;

                    if (sx < -1.0 || sx > 1.0 || sy < -1.0 || sy > 1.0)
                        continue;

                    double tu = 0.5 * (sx + 1.0) * srcMaxX;
                    double tv = 0.5 * (sy + 1.0) * srcMaxY;

                    // Sample and blend in linear light space to match cwlib-gl's GL_FRAMEBUFFER_SRGB DecalBaker.
                    SampleBilinearLinear(srcPx, srcW, srcH, tu, tv, out double srLin, out double sgLin, out double sbLin, out double sa);
                    if (sa <= 0.004) continue;

                    srLin = Math.Clamp(srLin * tr * scorch, 0.0, 1.0);
                    sgLin = Math.Clamp(sgLin * tg * scorch, 0.0, 1.0);
                    sbLin = Math.Clamp(sbLin * tb * scorch, 0.0, 1.0);

                    int dstIdx = (rowOffset + px) * 4;
                    double dbLin = SrgbToLinearLut[dst[dstIdx + 0]];
                    double dgLin = SrgbToLinearLut[dst[dstIdx + 1]];
                    double drLin = SrgbToLinearLut[dst[dstIdx + 2]];

                    if (preserveAlpha)
                    {
                        double da = dst[dstIdx + 3] / 255.0;
                        double outA = sa + da * (1.0 - sa);
                        if (outA <= 0.004) continue;
                        double invOutA = 1.0 / outA;
                        double wDst = da * (1.0 - sa);
                        dst[dstIdx + 0] = LinearToSrgbByte((sbLin * sa + dbLin * wDst) * invOutA);
                        dst[dstIdx + 1] = LinearToSrgbByte((sgLin * sa + dgLin * wDst) * invOutA);
                        dst[dstIdx + 2] = LinearToSrgbByte((srLin * sa + drLin * wDst) * invOutA);
                        dst[dstIdx + 3] = (byte)Math.Clamp(Math.Round(outA * 255.0), 0, 255);
                    }
                    else
                    {
                        double invA = 1.0 - sa;
                        dst[dstIdx + 0] = LinearToSrgbByte(sbLin * sa + dbLin * invA);
                        dst[dstIdx + 1] = LinearToSrgbByte(sgLin * sa + dgLin * invA);
                        dst[dstIdx + 2] = LinearToSrgbByte(srLin * sa + drLin * invA);
                        dst[dstIdx + 3] = 255;
                    }
                }
            }

            return true;
        }

        private static void ComputeTintMultipliers(ushort rgb565, out double r, out double g, out double b)
        {
            if (rgb565 == 0 || rgb565 == 0xAD55 || rgb565 == 0xFFFF)
            {
                r = g = b = 1.0;
                return;
            }

            double cr = ((rgb565 >> 11) & 0x1F) / 31.0;
            double cg = ((rgb565 >> 5) & 0x3F) / 63.0;
            double cb = (rgb565 & 0x1F) / 31.0;

            // Normalize around LBP's neutral gray (0xAD55 ≈ 0.677) and convert from sRGB to linear
            // because BlitDecal multiplies in linear light space.
            const double invNeutral = 1.0 / 0.6774;
            double sr = Math.Clamp(cr * invNeutral, 0.0, 1.35);
            double sg = Math.Clamp(cg * invNeutral, 0.0, 1.35);
            double sb = Math.Clamp(cb * invNeutral, 0.0, 1.35);
            r = Math.Pow(sr, 2.2);
            g = Math.Pow(sg, 2.2);
            b = Math.Pow(sb, 2.2);
        }

        private static void SampleBilinearLinear(
            byte[] src,
            int w,
            int h,
            double x,
            double y,
            out double rLin,
            out double gLin,
            out double bLin,
            out double a)
        {
            int x0 = Math.Clamp((int)Math.Floor(x), 0, w - 1);
            int y0 = Math.Clamp((int)Math.Floor(y), 0, h - 1);
            int x1 = Math.Min(x0 + 1, w - 1);
            int y1 = Math.Min(y0 + 1, h - 1);

            double fx = x - x0;
            double fy = y - y0;
            double fx1 = 1.0 - fx;
            double fy1 = 1.0 - fy;

            double w00 = fx1 * fy1;
            double w10 = fx * fy1;
            double w01 = fx1 * fy;
            double w11 = fx * fy;

            int i00 = (y0 * w + x0) * 4;
            int i10 = (y0 * w + x1) * 4;
            int i01 = (y1 * w + x0) * 4;
            int i11 = (y1 * w + x1) * 4;

            double a00 = src[i00 + 3] / 255.0;
            double a10 = src[i10 + 3] / 255.0;
            double a01 = src[i01 + 3] / 255.0;
            double a11 = src[i11 + 3] / 255.0;

            a = a00 * w00 + a10 * w10 + a01 * w01 + a11 * w11;
            if (a <= 0.004)
            {
                rLin = gLin = bLin = 0;
                return;
            }

            // Premultiplied linear-space interpolation avoids dark fringes along transparent sticker edges.
            double invA = 1.0 / a;
            bLin = (SrgbToLinearLut[src[i00 + 0]] * a00 * w00 + SrgbToLinearLut[src[i10 + 0]] * a10 * w10 + SrgbToLinearLut[src[i01 + 0]] * a01 * w01 + SrgbToLinearLut[src[i11 + 0]] * a11 * w11) * invA;
            gLin = (SrgbToLinearLut[src[i00 + 1]] * a00 * w00 + SrgbToLinearLut[src[i10 + 1]] * a10 * w10 + SrgbToLinearLut[src[i01 + 1]] * a01 * w01 + SrgbToLinearLut[src[i11 + 1]] * a11 * w11) * invA;
            rLin = (SrgbToLinearLut[src[i00 + 2]] * a00 * w00 + SrgbToLinearLut[src[i10 + 2]] * a10 * w10 + SrgbToLinearLut[src[i01 + 2]] * a01 * w01 + SrgbToLinearLut[src[i11 + 2]] * a11 * w11) * invA;
        }
    }
}
