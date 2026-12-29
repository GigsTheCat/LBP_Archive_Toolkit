using System;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Generates a seamless procedural LBP-inspired Earth equirectangular texture in pure C#
    /// using 3D sphere-sampled value noise (no longitude seam and no polar pinching).
    /// </summary>
    public static class EarthTextureGenerator
    {
        public static BitmapSource GeneratePlanetTexture(string seedKey, int width = 512, int height = 256)
        {
            byte[] pixels = GeneratePlanetBgra(seedKey, width, height);
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        public static byte[] GeneratePlanetBgra(
            string seedKey,
            int width = 512,
            int height = 256,
            System.Collections.Generic.IReadOnlyDictionary<int, DecodedStickerImage>? layerTextures = null)
        {
            int seed = ComputeStableHash(seedKey);
            byte[] pixels = new byte[width * height * 4];
            bool hasLayers = layerTextures != null && layerTextures.Count > 0;

            // Precompute longitude trig & meridian grid mask once instead of per-pixel.
            double[] uArr = new double[width];
            double[] sinLon = new double[width];
            double[] cosLon = new double[width];
            bool[] isMeridian = new bool[width];
            for (int x = 0; x < width; x++)
            {
                double u = (x + 0.5) / width;
                double lon = u * Math.PI * 2.0;
                uArr[x] = u;
                sinLon[x] = Math.Sin(lon);
                cosLon[x] = Math.Cos(lon);
                isMeridian[x] = Math.Abs((u * 24.0) - Math.Round(u * 24.0)) < 0.022;
            }

            void RenderRow(int y)
            {
                double v = (y + 0.5) / height;
                double lat = (0.5 - v) * Math.PI;
                double cosLat = Math.Cos(lat);
                double sinLat = Math.Sin(lat);
                double absLat = Math.Abs(sinLat);
                bool isParallelLine = Math.Abs((v * 12.0) - Math.Round(v * 12.0)) < 0.025;
                bool meridianBand = absLat < 0.92;
                int rowOffset = y * width * 4;

                for (int x = 0; x < width; x++)
                {
                    double u = uArr[x];
                    double nx = cosLat * sinLon[x];
                    double ny = sinLat;
                    double nz = cosLat * cosLon[x];

                    double elev = SampleFbm3D(nx * 2.2, ny * 2.2, nz * 2.2, seed);
                    double detail = SampleFbm3D(nx * 6.5 + 11.3, ny * 6.5 - 4.7, nz * 6.5 + 2.1, seed ^ 0x5A3C);
                    double cloud = SampleFbm3D(nx * 3.1 - 7.4, ny * 3.1 + 5.2, nz * 3.1 - 3.9, seed ^ 0x1F9B);

                    double heightVal = elev * 0.78 + detail * 0.22;

                    byte r, g, b;
                    if (hasLayers)
                    {
                        // Map LBP's 5 Planet Material layers (0=ocean, 1..3=land tiers, 4=mountaintops)
                        // onto the procedural globe when the real earth2 RMesh isn't available locally.
                        int layer = heightVal < 0.49 ? 0
                            : (heightVal < 0.57 ? 1
                            : (heightVal < 0.66 ? 2
                            : (heightVal < 0.75 ? 3 : 4)));

                        if (layerTextures!.TryGetValue(layer, out var tex) && tex.Width > 0 && tex.Height > 0)
                        {
                            int tx = ((int)(u * tex.Width * 6) % tex.Width + tex.Width) % tex.Width;
                            int ty = ((int)(v * tex.Height * 3) % tex.Height + tex.Height) % tex.Height;
                            int tidx = (ty * tex.Width + tx) * 4;
                            b = tex.BgraPixels[tidx + 0];
                            g = tex.BgraPixels[tidx + 1];
                            r = tex.BgraPixels[tidx + 2];
                        }
                        else
                        {
                            GetDefaultLayerColor(heightVal, out r, out g, out b);
                        }
                    }
                    else
                    {
                        GetDefaultLayerColor(heightVal, out r, out g, out b);
                    }

                    // Smooth polar ice cap blend (only when no custom layer texture overrides mountaintops)
                    if (!hasLayers)
                    {
                        double snowLine = 0.86 - detail * 0.08;
                        if (absLat > snowLine)
                        {
                            double st = SmoothStep(Math.Clamp((absLat - snowLine) / 0.07, 0.0, 1.0));
                            r = LerpByte(r, 228, st);
                            g = LerpByte(g, 236, st);
                            b = LerpByte(b, 244, st);
                        }
                    }

                    // Subtle stitched fabric/grid feel for LBP aesthetic
                    if (isParallelLine || (meridianBand && isMeridian[x]))
                    {
                        r = LerpByte(r, 255, 0.08);
                        g = LerpByte(g, 255, 0.08);
                        b = LerpByte(b, 255, 0.10);
                    }

                    // Gentle drifting cloud wisps
                    if (cloud > 0.62)
                    {
                        double ct = Math.Clamp((cloud - 0.62) / 0.26, 0.0, 1.0) * 0.52;
                        r = LerpByte(r, 246, ct);
                        g = LerpByte(g, 249, ct);
                        b = LerpByte(b, 255, ct);
                    }

                    int offset = rowOffset + x * 4;
                    pixels[offset + 0] = b;
                    pixels[offset + 1] = g;
                    pixels[offset + 2] = r;
                    pixels[offset + 3] = 255;
                }
            }

            if (width * height >= 16384)
                Parallel.For(0, height, RenderRow);
            else
                for (int y = 0; y < height; y++) RenderRow(y);

            return pixels;
        }

        private static void GetDefaultLayerColor(double heightVal, out byte r, out byte g, out byte b)
        {
            if (heightVal < 0.49)
            {
                double t = Math.Clamp(heightVal / 0.49, 0.0, 1.0);
                t = t * t;
                r = LerpByte(18, 42, t);
                g = LerpByte(58, 134, t);
                b = LerpByte(120, 186, t);
            }
            else if (heightVal < 0.51)
            {
                double t = SmoothStep((heightVal - 0.49) / 0.02);
                r = LerpByte(42, 196, t);
                g = LerpByte(134, 184, t);
                b = LerpByte(186, 132, t);
            }
            else if (heightVal < 0.535)
            {
                double t = SmoothStep((heightVal - 0.51) / 0.025);
                r = LerpByte(196, 86, t);
                g = LerpByte(184, 162, t);
                b = LerpByte(132, 78, t);
            }
            else if (heightVal < 0.68)
            {
                double t = (heightVal - 0.535) / 0.145;
                r = LerpByte(86, 128, t);
                g = LerpByte(162, 152, t);
                b = LerpByte(78, 72, t);
            }
            else
            {
                double t = Math.Clamp((heightVal - 0.68) / 0.22, 0.0, 1.0);
                r = LerpByte(138, 186, t);
                g = LerpByte(128, 168, t);
                b = LerpByte(96, 144, t);
            }
        }

        private static double SampleFbm3D(double x, double y, double z, int seed)
        {
            double value = 0.0;
            double amplitude = 0.5;
            double frequency = 1.0;
            double norm = 0.0;

            for (int octave = 0; octave < 4; octave++)
            {
                value += amplitude * ValueNoise3D(x * frequency, y * frequency, z * frequency, seed + octave * 977);
                norm += amplitude;
                amplitude *= 0.5;
                frequency *= 2.02;
            }

            return value / norm;
        }

        private static double ValueNoise3D(double x, double y, double z, int seed)
        {
            int ix = (int)Math.Floor(x);
            int iy = (int)Math.Floor(y);
            int iz = (int)Math.Floor(z);

            double fx = SmoothStep(x - ix);
            double fy = SmoothStep(y - iy);
            double fz = SmoothStep(z - iz);

            double c000 = Hash01(ix, iy, iz, seed);
            double c100 = Hash01(ix + 1, iy, iz, seed);
            double c010 = Hash01(ix, iy + 1, iz, seed);
            double c110 = Hash01(ix + 1, iy + 1, iz, seed);
            double c001 = Hash01(ix, iy, iz + 1, seed);
            double c101 = Hash01(ix + 1, iy, iz + 1, seed);
            double c011 = Hash01(ix, iy + 1, iz + 1, seed);
            double c111 = Hash01(ix + 1, iy + 1, iz + 1, seed);

            double x00 = Lerp(c000, c100, fx);
            double x10 = Lerp(c010, c110, fx);
            double x01 = Lerp(c001, c101, fx);
            double x11 = Lerp(c011, c111, fx);

            double y0 = Lerp(x00, x10, fy);
            double y1 = Lerp(x01, x11, fy);

            return Lerp(y0, y1, fz);
        }

        private static double Hash01(int x, int y, int z, int seed)
        {
            unchecked
            {
                uint h = (uint)seed;
                h ^= (uint)x * 374761393u;
                h ^= (uint)y * 668265263u;
                h ^= (uint)z * 2147483647u;
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0x00FFFFFFu) / (double)0x01000000u;
            }
        }

        private static int ComputeStableHash(string input)
        {
            unchecked
            {
                uint h = 2166136261u;
                if (string.IsNullOrEmpty(input)) return (int)h;
                foreach (char c in input.ToLowerInvariant())
                {
                    h ^= c;
                    h *= 16777619u;
                }
                return (int)h;
            }
        }

        private static double SmoothStep(double t) => t * t * (3.0 - 2.0 * t);
        private static double Lerp(double a, double b, double t) => a + (b - a) * t;
        private static byte LerpByte(double a, double b, double t) => (byte)Math.Clamp(Math.Round(Lerp(a, b, t)), 0, 255);
    }
}
