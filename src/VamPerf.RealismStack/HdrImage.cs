using System;
using System.Text;

namespace VamPerf.RealismStack
{
    /// <summary>
    /// A Radiance .hdr (RGBE) image read without Unity (v0.6: HDRI files as environment light). The format is the public
    /// one of Greg Ward's Radiance (header lines, "-Y H +X W", scanlines either new run-length encoded or flat RGBE); decoding
    /// follows his reference rgbe.c (value = byte x 2^(exponent - 136), exponent 0 = black). Pixels: row-major, top row first,
    /// 3 floats each (linear light).
    /// </summary>
    public sealed class HdrImage
    {
        public readonly int Width, Height;
        public readonly float[] Rgb;

        public HdrImage(int width, int height, float[] rgb) { Width = width; Height = height; Rgb = rgb; }

        public static HdrImage Read(byte[] data)
        {
            if (data == null || data.Length < 16) throw new FormatException("not an .hdr file (too short)");
            int pos = 0;
            string first = Line(data, ref pos);
            if (first != "#?RADIANCE" && first != "#?RGBE") throw new FormatException("not an .hdr file (no #?RADIANCE / #?RGBE line)");
            bool rgbe = false;
            for (string l = Line(data, ref pos); l.Length > 0; l = Line(data, ref pos))
            {
                if (l.StartsWith("FORMAT=", StringComparison.Ordinal))
                {
                    if (l != "FORMAT=32-bit_rle_rgbe") throw new FormatException("unsupported pixel format (" + l + ")");
                    rgbe = true;
                }
                if (pos >= data.Length) throw new FormatException("header without an end");
            }
            if (!rgbe) throw new FormatException("no FORMAT=32-bit_rle_rgbe line");
            string[] size = Line(data, ref pos).Split(' ');
            int h, w;
            if (size.Length != 4 || size[0] != "-Y" || size[2] != "+X" || !int.TryParse(size[1], out h) || !int.TryParse(size[3], out w) || w <= 0 || h <= 0)
                throw new FormatException("unsupported image orientation (only the standard \"-Y H +X W\")");
            if ((long)w * h > MaxPixels) // 4096 x 2048 = 100 MB of floats; an 8K panorama is far more than a 256 cube needs
                throw new FormatException("image size " + w + " x " + h + " above 4096 x 2048 (use a 4K or smaller HDRI)");
            var rgb = new float[w * h * 3];
            var scan = new byte[w * 4];
            for (int y = 0; y < h; y++)
            {
                ReadScanline(data, ref pos, scan, w);
                for (int x = 0; x < w; x++)
                {
                    int e = scan[x * 4 + 3], o = (y * w + x) * 3;
                    if (e == 0) continue;
                    float f = (float)Math.Pow(2, e - 136);
                    rgb[o] = scan[x * 4] * f; rgb[o + 1] = scan[x * 4 + 1] * f; rgb[o + 2] = scan[x * 4 + 2] * f;
                }
            }
            return new HdrImage(w, h, rgb);
        }

        private static string Line(byte[] d, ref int pos)
        {
            int start = pos;
            while (pos < d.Length && d[pos] != (byte)'\n') pos++;
            string s = Encoding.ASCII.GetString(d, start, pos - start).TrimEnd('\r');
            if (pos < d.Length) pos++;
            return s;
        }

        // one scanline into RGBE bytes (x * 4 + channel): new run-length scanlines (2, 2, width) or flat RGBE pixels
        private static void ReadScanline(byte[] d, ref int pos, byte[] scan, int w)
        {
            if (pos + 4 > d.Length) throw new FormatException("image data cut short");
            bool rle = w >= 8 && w < 32768 && d[pos] == 2 && d[pos + 1] == 2 && (d[pos + 2] & 0x80) == 0;
            if (!rle)
            {
                if (pos + w * 4 > d.Length) throw new FormatException("image data cut short");
                Buffer.BlockCopy(d, pos, scan, 0, w * 4);
                pos += w * 4;
                return;
            }
            if (((d[pos + 2] << 8) | d[pos + 3]) != w) throw new FormatException("scanline width does not match the image");
            pos += 4;
            for (int c = 0; c < 4; c++)
                for (int x = 0; x < w;)
                {
                    if (pos >= d.Length) throw new FormatException("image data cut short");
                    int n = d[pos++];
                    if (n > 128)
                    {
                        n -= 128;
                        if (x + n > w || pos >= d.Length) throw new FormatException("bad run in the image data");
                        byte v = d[pos++];
                        for (int k = 0; k < n; k++) scan[(x++) * 4 + c] = v;
                    }
                    else
                    {
                        if (n == 0 || x + n > w || pos + n > d.Length) throw new FormatException("bad run in the image data");
                        for (int k = 0; k < n; k++) scan[(x++) * 4 + c] = d[pos++];
                    }
                }
        }

        /// <summary>Direction -> equirect u (0..1, +z in the middle, +x a quarter to the right) and v (0 = straight up).</summary>
        /// <summary>Soft knee: values up to start unchanged, brighter ones approach max (continuous, monotonic).</summary>
        public static float Knee(float m, float start, float max)
        {
            if (m <= start) return m;
            float e = m - start;
            return start + e / (1f + e / (max - start));
        }

        public const long MaxPixels = 4096L * 2048;

        public static void DirToUv(float x, float y, float z, out float u, out float v)
        {
            float len = (float)Math.Sqrt(x * x + y * y + z * z);
            if (len < 1e-9f) { u = 0.5f; v = 0.5f; return; }
            u = 0.5f + (float)(Math.Atan2(x, z) / (2 * Math.PI));
            v = 0.5f - (float)(Math.Asin(Math.Max(-1.0, Math.Min(1.0, y / len))) / Math.PI);
        }

        /// <summary>Half size, 2 x 2 box average (the blurrier versions for rough reflections).</summary>
        public HdrImage Half()
        {
            int w = Math.Max(1, Width / 2), h = Math.Max(1, Height / 2);
            var o = new float[w * h * 3];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    for (int c = 0; c < 3; c++)
                    {
                        int x0 = Math.Min(Width - 1, x * 2), x1 = Math.Min(Width - 1, x * 2 + 1), y0 = Math.Min(Height - 1, y * 2), y1 = Math.Min(Height - 1, y * 2 + 1);
                        o[(y * w + x) * 3 + c] = 0.25f * (Rgb[(y0 * Width + x0) * 3 + c] + Rgb[(y0 * Width + x1) * 3 + c] + Rgb[(y1 * Width + x0) * 3 + c] + Rgb[(y1 * Width + x1) * 3 + c]);
                    }
            return new HdrImage(w, h, o);
        }

        /// <summary>Bilinear sample at (u, v): u wraps around (the panorama's seam), v is clamped.</summary>
        public void Sample(float u, float v, out float r, out float g, out float b)
        {
            float fx = u * Width - 0.5f, fy = Math.Max(0f, Math.Min(Height - 1, v * Height - 0.5f));
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            int x1 = x0 + 1, y1 = Math.Min(Height - 1, y0 + 1);
            x0 = ((x0 % Width) + Width) % Width; x1 = ((x1 % Width) + Width) % Width;
            int a = (y0 * Width + x0) * 3, bb = (y0 * Width + x1) * 3, c = (y1 * Width + x0) * 3, d = (y1 * Width + x1) * 3;
            float w00 = (1 - tx) * (1 - ty), w10 = tx * (1 - ty), w01 = (1 - tx) * ty, w11 = tx * ty;
            r = Rgb[a] * w00 + Rgb[bb] * w10 + Rgb[c] * w01 + Rgb[d] * w11;
            g = Rgb[a + 1] * w00 + Rgb[bb + 1] * w10 + Rgb[c + 1] * w01 + Rgb[d + 1] * w11;
            b = Rgb[a + 2] * w00 + Rgb[bb + 2] * w10 + Rgb[c + 2] * w01 + Rgb[d + 2] * w11;
        }
    }
}
