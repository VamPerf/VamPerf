using System;
using System.IO;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;

namespace VamPerf.RealismStack
{
    /// <summary>
    /// v0.6: an HDRI file (.hdr) as VaM's environment light. Built like one of VaM's own skies (Marmoset Skyshop, in VaM):
    /// a 256 cube with mips in Skyshop's own RGBM encoding and face layout (mset.RGB.toRGBM, mset.Util.invCubeLookup), and the
    /// diffuse light as Skyshop's SH (mset.SHUtil.projectCubeBuffer on full-range float data, so a sun is not clipped by RGBM's
    /// range). The heavy part (file, pyramid, cube, SH) runs on a worker thread; the cubemap and the mset.Sky are made on the
    /// main thread. The yaw is baked in (every shader sees the same orientation). Nothing is written anywhere.
    /// </summary>
    internal sealed class HdriSky : IDisposable
    {
        public const string OwnFolder = "Custom/Images/HDRI";
        private const int Size = 256, ShFace = 32;
        private sealed class Job
        {
            public string Path, Key; public float Yaw;
            public volatile bool Done; public string Error;
            public Color[][] Faces; public int Mips, Ms; public mset.SHEncoding SH;
        }
        private Job _job;                        // the one worker running (or done, waiting to be taken)
        private string _builtKey, _failedKey;
        private string _wantKey, _wantPath; private float _wantYaw, _wantSince; // the newest wish, built once stable for 0.3 s
        private Cubemap _cube;
        private GameObject _go;
        private mset.Sky _sky;
        private Cubemap _oldCube; private GameObject _oldGo; // the previous sky: destroyed only after the plugin switched to the new one
        // the decoded file + its pyramid, reused while only the rotation changes; only the one worker touches it
        private static string _cachePath; private static long _cacheStamp; private static System.Collections.Generic.List<HdrImage> _cachePyr;
        private readonly ManualLogSource _log;
        public const long MaxFileBytes = 64L << 20; // 64 MB; HdrImage also refuses more than 4096 x 2048 pixels

        public HdriSky(ManualLogSource log) { _log = log; }

        /// <summary>The sky for (file, yaw); null while it is being built or when the file cannot be used (logged once). now =
        /// Time.realtimeSinceStartup: a build starts once the wish has been the same for 0.3 s (a slider drag starts one, not a
        /// hundred), one worker at a time, a result for an older wish is dropped. After a non-null sky was
        /// returned and made the global sky, call ReleaseOld (the previous sky is still VaM's global sky until then).</summary>
        public mset.Sky Get(string path, float yaw, float now)
        {
            string key = path + "|" + yaw.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
            if (key == _builtKey && _sky != null) return _sky;
            if (key == _failedKey) return null;
            if (key != _wantKey) { _wantKey = key; _wantPath = path; _wantYaw = yaw; _wantSince = now; }
            if (_job != null && _job.Done)
            {
                var j = _job; _job = null;
                if (j.Key == key)
                {
                    if (j.Error != null) { _failedKey = key; _log.LogWarning("RealismStack HDRI: " + System.IO.Path.GetFileName(path) + " not used: " + j.Error); return null; }
                    try { Make(j); }
                    catch (Exception e) { _failedKey = key; _log.LogWarning("RealismStack HDRI: sky not made: " + e.Message); return null; }
                    _builtKey = key;
                    return _sky;
                }
                // an older wish: dropped, the newest is built next
            }
            if (_job == null && now - _wantSince >= 0.3f)
            {
                var job = new Job { Path = _wantPath, Key = _wantKey, Yaw = _wantYaw };
                _job = job;
                new Thread(() => Build(job)) { IsBackground = true, Name = "VamPerf HDRI" }.Start();
            }
            return null;
        }

        /// <summary>Something is wished for that is not built yet (keep calling Get).</summary>
        public bool Building { get { return _wantKey != null && _wantKey != _builtKey && _wantKey != _failedKey; } }

        /// <summary>Destroy the previous sky (call once the new one is VaM's global sky).</summary>
        public void ReleaseOld()
        {
            if (_oldGo != null) UnityEngine.Object.Destroy(_oldGo);
            if (_oldCube != null) UnityEngine.Object.Destroy(_oldCube);
            _oldGo = null; _oldCube = null;
        }

        // worker thread: no Unity object is touched (Color, Vector3 and Skyshop's static maths only)
        private static void Build(Job j)
        {
            var t0 = DateTime.Now;
            try
            {
                System.Collections.Generic.List<HdrImage> pyr;
                var fi = new FileInfo(j.Path);
                long stamp = fi.LastWriteTimeUtc.Ticks ^ fi.Length; // a file replaced under the same name is read again (re-look b)
                if (j.Path == _cachePath && stamp == _cacheStamp && _cachePyr != null) pyr = _cachePyr; // only the rotation changed
                else
                {
                    _cachePath = null; _cachePyr = null;
                    long len = fi.Length;
                    if (len > MaxFileBytes) throw new FormatException("file of " + (len >> 20) + " MB: at most " + (MaxFileBytes >> 20) + " MB (use a 4K or smaller HDRI)");
                    var img = HdrImage.Read(File.ReadAllBytes(j.Path));
                    pyr = new System.Collections.Generic.List<HdrImage> { img };
                    while (pyr[pyr.Count - 1].Width > 8) pyr.Add(pyr[pyr.Count - 1].Half());
                    _cachePath = j.Path; _cacheStamp = stamp; _cachePyr = pyr;
                }
                int mips = 0; for (int s = Size; s >= 1; s >>= 1) mips++;
                j.Faces = new Color[mips * 6][];
                float yawRad = j.Yaw * (float)Math.PI / 180f, cy = (float)Math.Cos(yawRad), sy = (float)Math.Sin(yawRad);
                for (int m = 0; m < mips; m++)
                {
                    int s = Size >> m;
                    // the pyramid level with about one panorama texel per cube texel (4 faces round the horizon), plus extra blur
                    // for the deeper mips (rough reflections read them)
                    int level = 0; while (level < pyr.Count - 1 && pyr[level].Width > 4 * s) level++;
                    var src = pyr[Math.Min(pyr.Count - 1, level + m / 2)];
                    for (int f = 0; f < 6; f++)
                    {
                        var px = new Color[s * s];
                        for (int row = 0; row < s; row++)
                            for (int col = 0; col < s; col++)
                            {
                                Color lin = Knee(SampleDir(src, f, col, row, s, cy, sy)), rgbm = Color.black;
                                mset.RGB.toRGBM(ref rgbm, lin, true); // Skyshop's own encoding (gamma, / 6), as VaM's skies
                                px[row * s + col] = rgbm;
                            }
                        j.Faces[m * 6 + f] = px;
                    }
                }
                j.Mips = mips;
                // diffuse: Skyshop's SH from a small float cube (full range: a sun keeps its strength)
                var cb = new mset.CubeBuffer();
                cb.faceSize = ShFace;
                cb.pixels = new Color[6 * ShFace * ShFace];
                int shLevel = 0; while (shLevel < pyr.Count - 1 && pyr[shLevel].Width > 4 * ShFace) shLevel++;
                for (int f = 0; f < 6; f++)
                    for (int row = 0; row < ShFace; row++)
                        for (int col = 0; col < ShFace; col++)
                            cb.pixels[f * ShFace * ShFace + row * ShFace + col] = SampleDir(pyr[shLevel], f, col, row, ShFace, cy, sy);
                var sh = new mset.SHEncoding();
                mset.SHUtil.projectCubeBuffer(ref sh, cb);
                mset.SHUtil.convolve(ref sh);
                sh.copyToBuffer();
                j.SH = sh;
                j.Ms = (int)(DateTime.Now - t0).TotalMilliseconds;
            }
            catch (Exception e) { j.Error = e.Message; }
            j.Done = true;
        }

        // reflections only (the SH fill keeps the full range): light sources in an HDRI (a softbox, a window, the sun) are tens to
        // thousands x white, and Skyshop's RGBM keeps up to ~51; on VaM's glossy skin they showed as sharp white "wet" spots (e.g.
        // Studio on the man's back, Indoor warm on his forehead). Values up to 1 stay as they are, brighter ones approach 3.
        private const float KneeStart = 1f, KneeMax = 3f;
        internal static Color Knee(Color c)
        {
            float m = Math.Max(c.r, Math.Max(c.g, c.b));
            if (m <= KneeStart) return c;
            float f = HdrImage.Knee(m, KneeStart, KneeMax) / m;
            return new Color(c.r * f, c.g * f, c.b * f, 1f);
        }

        private static Color SampleDir(HdrImage src, int face, int col, int row, int s, float cy, float sy)
        {
            Vector3 d = Vector3.zero; float w = 1f;
            mset.Util.invCubeLookup(ref d, ref w, (ulong)face, (ulong)col, (ulong)row, (ulong)s);
            float x = d.x * cy - d.z * sy, z = d.x * sy + d.z * cy; // the panorama turned by the yaw
            float u, v, r, g, b;
            HdrImage.DirToUv(x, d.y, z, out u, out v); // the same panorama convention as Skyshop (mset.Util.cubeToLatLongLookup)
            src.Sample(u, v, out r, out g, out b);
            return new Color(r, g, b, 1f);
        }

        // main thread
        private void Make(Job j)
        {
            ReleaseOld(); // (a sky kept from before an earlier switch that was never released)
            _oldGo = _go; _oldCube = _cube; // the current sky stays alive until the plugin has switched (ReleaseOld)
            _go = null; _cube = null; _sky = null; _builtKey = null;
            _cube = new Cubemap(Size, TextureFormat.RGBA32, true) { name = "VamPerf HDRI " + System.IO.Path.GetFileNameWithoutExtension(j.Path) };
            _cube.hideFlags = HideFlags.DontUnloadUnusedAsset | HideFlags.DontSave; // VaM unloads unused assets at every scene load
            int cubeMips = _cube.mipmapCount;
            for (int m = 0; m < Math.Min(j.Mips, cubeMips); m++)
                for (int f = 0; f < 6; f++) _cube.SetPixels(j.Faces[m * 6 + f], (CubemapFace)f, m);
            _cube.Apply(false, true);
            _go = new GameObject("VamPerf HDRI sky") { hideFlags = HideFlags.DontSave };
            UnityEngine.Object.DontDestroyOnLoad(_go);
            _sky = _go.AddComponent<mset.Sky>();
            _sky.HDRSpec = true; _sky.HDRSky = true;
            _sky.SpecularCube = _cube; _sky.SkyboxCube = _cube;
            _sky.SH = j.SH; _sky.SH.copyToBuffer();
            _log.LogInfo("RealismStack HDRI: " + System.IO.Path.GetFileName(j.Path) + " -> environment cube " + Size + " (" + cubeMips + " mips), rotated " + j.Yaw.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " deg, built in " + j.Ms + " ms on a worker");
        }

        private void DisposeSky()
        {
            if (_go != null) UnityEngine.Object.Destroy(_go);
            if (_cube != null) UnityEngine.Object.Destroy(_cube);
            _go = null; _cube = null; _sky = null; _builtKey = null;
        }

        // (a worker still running keeps its own job; the next worker starts with an empty cache: a running one may refill it once)
        public void Dispose() { _job = null; _wantKey = null; ReleaseOld(); DisposeSky(); _cachePath = null; _cachePyr = null; }
    }
}
