using System;
using UnityEngine;

namespace VamPerf.SkinShader
{
    /// <summary>
    /// Lookup textures for the skin shader, computed at startup from public research only:
    /// skin diffusion profile = sum of six Gaussians (variances in mm^2 and RGB weights published by d'Eon &amp; Luebke,
    /// "Advanced Techniques for Realistic Real-Time Skin Rendering", GPU Gems 3 ch. 14);
    /// pre-integration over a ring of radius r (Penner, "Pre-Integrated Skin Shading", SIGGRAPH 2011 / GPU Pro 2):
    ///   D(theta, r) = Int saturate(cos(theta + x)) R(2 r sin(x/2)) dx / Int R(2 r sin(x/2)) dx.
    /// </summary>
    internal static class SkinLut
    {
        private static readonly float[] Variance = { 0.0064f, 0.0484f, 0.187f, 0.567f, 1.99f, 7.41f };
        private static readonly Vector3[] Weight =
        {
            new Vector3(0.233f, 0.455f, 0.649f), new Vector3(0.100f, 0.336f, 0.344f), new Vector3(0.118f, 0.198f, 0.000f),
            new Vector3(0.113f, 0.007f, 0.007f), new Vector3(0.358f, 0.004f, 0.000f), new Vector3(0.078f, 0.000f, 0.000f),
        };

        /// <summary>LUT v axis: v = (1/r in 1/mm) / MaxInvRadius, i.e. v = 1 is a 2 mm radius; v = 0 is flat (Lambert).</summary>
        public const float MaxInvRadiusPerMm = 0.5f;

        /// <summary>Value of the last built diffuse table (the texture itself is not readable from scripts).</summary>
        public static Color DiffuseAt(float u, float v) => _px == null ? Color.black : _px[Mathf.RoundToInt(v * (_h - 1)) * _w + Mathf.RoundToInt(u * (_w - 1))];
        private static Color[] _px;
        private static int _w, _h;

        // profile R(d) per channel, d in mm
        private static Vector3 Profile(float d)
        {
            var r = Vector3.zero;
            for (int i = 0; i < Variance.Length; i++)
                r += Weight[i] * (float)(Math.Exp(-d * d / (2.0 * Variance[i])) / (2.0 * Math.PI * Variance[i]));
            return r;
        }

        /// <summary>width = N.L (-1..1), height = curvature (0..1); RGBA half, clamp, bilinear, no mips.</summary>
        public static Texture2D BuildDiffuse(int width = 128, int height = 64)
        {
            var tex = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true)
                { name = "VamPerfSkinLUT", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontUnloadUnusedAsset }; // only referenced as a global shader value: VaM's UnloadUnusedAssets would destroy it
            var px = new Color[width * height];
            const int steps = 200;
            // per ring step: profile weight and the step angle's cosine / sine. They depend on the row only, not on the light
            // angle, so they are computed once per row (per pixel this took 493 ms at every VaM start);
            // cos(theta + a) = cos(theta) cos(a) - sin(theta) sin(a)
            var prof = new Vector3[steps + 1]; var cosA = new float[steps + 1]; var sinA = new float[steps + 1];
            for (int y = 0; y < height; y++)
            {
                float v = y / (float)(height - 1);
                float r = v > 0f ? 1f / (v * MaxInvRadiusPerMm) : float.PositiveInfinity; // ring radius in mm
                // the profile is negligible beyond ~12 mm: integrate only that part of the ring (enough samples on large rings)
                float xMax = float.IsInfinity(r) ? 0f : Mathf.Min(Mathf.PI, 12f / r);
                Vector3 den = Vector3.zero;
                if (xMax > 0f)
                    for (int k = 0; k <= steps; k++)
                    {
                        float a = -xMax + 2f * xMax * k / steps;
                        prof[k] = Profile(2f * r * Mathf.Sin(Mathf.Abs(a) * 0.5f));
                        cosA[k] = Mathf.Cos(a); sinA[k] = Mathf.Sin(a);
                        den += prof[k];
                    }
                for (int x = 0; x < width; x++)
                {
                    float cosTheta = x / (float)(width - 1) * 2f - 1f;
                    if (xMax <= 0f) { float l = Mathf.Max(0f, cosTheta); px[y * width + x] = new Color(l, l, l, 1f); continue; }
                    float sinTheta = Mathf.Sqrt(Mathf.Max(0f, 1f - cosTheta * cosTheta)); // theta in 0..pi
                    float nx = 0f, ny = 0f, nz = 0f;
                    for (int k = 0; k <= steps; k++)
                    {
                        float c = cosTheta * cosA[k] - sinTheta * sinA[k];
                        if (c <= 0f) continue;
                        nx += c * prof[k].x; ny += c * prof[k].y; nz += c * prof[k].z;
                    }
                    px[y * width + x] = new Color(nx / den.x, ny / den.y, nz / den.z, 1f);
                }
            }
            tex.SetPixels(px);
            tex.Apply(false, true);
            _px = px; _w = width; _h = height;
            return tex;
        }

        /// <summary>Transmittance through a thickness of 0..10 mm: T(s) = sum w_i exp(-s^2 / v_i) (d'Eon &amp; Luebke).</summary>
        public static Texture2D BuildTransmittance(int width = 64)
        {
            var tex = new Texture2D(width, 1, TextureFormat.RGBAHalf, false, true)
                { name = "VamPerfSkinTrans", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontUnloadUnusedAsset };
            var px = new Color[width];
            for (int x = 0; x < width; x++)
            {
                float s = x / (float)(width - 1) * 10f;
                var t = Vector3.zero;
                for (int i = 0; i < Variance.Length; i++) t += Weight[i] * (float)Math.Exp(-s * s / Variance[i]);
                px[x] = new Color(t.x, t.y, t.z, 1f);
            }
            tex.SetPixels(px);
            tex.Apply(false, true);
            return tex;
        }
    }
}
