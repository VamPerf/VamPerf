using System;
using System.IO;
using System.IO.Compression;

namespace VamPerf.SmartLoading
{
    /// <summary>
    /// Writes an 8-bit RGB PNG from raw pixels, with nothing but System.IO.Compression: SmartLoading's scene shots are
    /// encoded on a worker thread (Unity's EncodeToPNG / EncodeToJPG run on the main thread and would hitch the game).
    /// Unity-free (unit test reads it back).
    /// </summary>
    public static class PngWriter
    {
        private static uint[] _crc;

        /// <param name="rgb">w x h x 3 bytes, rows bottom-up when bottomUp (what a GPU readback of a render texture gives)</param>
        public static void Write(string path, int w, int h, byte[] rgb, bool bottomUp)
        {
            var raw = new byte[h * (w * 3 + 1)];
            for (int y = 0; y < h; y++)
            {
                int src = (bottomUp ? h - 1 - y : y) * w * 3, dst = y * (w * 3 + 1);
                raw[dst] = 0; // filter: none
                Buffer.BlockCopy(rgb, src, raw, dst + 1, w * 3);
            }
            byte[] z;
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x78); ms.WriteByte(0x01); // zlib header
                using (var ds = new DeflateStream(ms, CompressionMode.Compress, true)) ds.Write(raw, 0, raw.Length);
                uint a = Adler32(raw); ms.WriteByte((byte)(a >> 24)); ms.WriteByte((byte)(a >> 16)); ms.WriteByte((byte)(a >> 8)); ms.WriteByte((byte)a);
                z = ms.ToArray();
            }
            string tmp = path + ".tmp";
            using (var fs = File.Create(tmp))
            {
                fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
                var ihdr = new byte[13];
                Be(ihdr, 0, (uint)w); Be(ihdr, 4, (uint)h); ihdr[8] = 8; ihdr[9] = 2; // 8 bit, RGB
                Chunk(fs, "IHDR", ihdr); Chunk(fs, "IDAT", z); Chunk(fs, "IEND", new byte[0]);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        private static void Chunk(Stream s, string type, byte[] data)
        {
            var len = new byte[4]; Be(len, 0, (uint)data.Length); s.Write(len, 0, 4);
            var t = new byte[] { (byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3] };
            s.Write(t, 0, 4); s.Write(data, 0, data.Length);
            uint c = Crc(Crc(0xFFFFFFFFu, t), data) ^ 0xFFFFFFFFu;
            var cb = new byte[4]; Be(cb, 0, c); s.Write(cb, 0, 4);
        }

        private static void Be(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

        private static uint Crc(uint c, byte[] data)
        {
            if (_crc == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++) { uint k = n; for (int i = 0; i < 8; i++) k = (k & 1) != 0 ? 0xEDB88320u ^ (k >> 1) : k >> 1; t[n] = k; }
                _crc = t;
            }
            foreach (var b in data) c = _crc[(c ^ b) & 0xFF] ^ (c >> 8);
            return c;
        }

        private static uint Adler32(byte[] data)
        {
            uint a = 1, b = 0;
            foreach (var x in data) { a = (a + x) % 65521; b = (b + a) % 65521; }
            return (b << 16) | a;
        }
    }
}
