// RealismStack: filmic tone mapping + colour grading (pass 0), a light sharpen (pass 1), CAS sweet-spot sharpen + dither (pass 2). Our own passes (v0.3; VR stereo
// : the sharpen's neighbours stay inside their eye's half).
// Linear HDR in (VaM's desktop camera renders HDR): exposure -> white balance -> contrast around mid grey (log2) ->
// saturation -> ACES (Stephen Hill's RRT+ODT fit, BakingLab, MIT) when VAMPERF_TONEMAP_ACES, else clipped like VaM.
// _VamPerfGrade.x carries the exposure scale incl. 1.46, which keeps mid grey (0.18) at 0.18 through the ACES fit.
// v0.5: VAMPERF_LUT = a colour look-up table (2D strip, e.g. 1024x32, the community packs' format) after the tone mapping.
Shader "Hidden/VamPerf/Realism/Grade"
{
    Properties { _MainTex ("", 2D) = "white" {} }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma multi_compile __ VAMPERF_TONEMAP_ACES
            #pragma multi_compile __ VAMPERF_LUT
            #include "UnityCG.cginc"
            #include "VamPerfRealismStereo.cginc"
            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _VamPerfGrade;  // x exposure scale, y contrast, z saturation
            float4 _VamPerfWhite;  // rgb white balance multipliers
            sampler2D _VamPerfLut;     // v0.5: LUT strip (size*size x size, Unity's layout: red along x in a slice, blue = slice, green up)
            float4 _VamPerfLutParams;  // x 1/width, y 1/height (= one slice's width in u), z size - 1, w contribution

            // a gamma-encoded colour through the strip: two slices (blue) blended, bilinear inside each (red, green)
            float3 VamLut(float3 c)
            {
                float n = _VamPerfLutParams.z, b = c.b * n, s = floor(b);
                float2 uv = float2((c.r * n + 0.5) * _VamPerfLutParams.x + s * _VamPerfLutParams.y, (c.g * n + 0.5) * _VamPerfLutParams.y);
                float3 lo = tex2Dlod(_VamPerfLut, float4(uv, 0, 0)).rgb;
                float3 hi = tex2Dlod(_VamPerfLut, float4(uv + float2(_VamPerfLutParams.y, 0), 0, 0)).rgb;
                return lerp(lo, hi, b - s);
            }
            static const float3x3 AcesIn = { 0.59719, 0.35458, 0.04823, 0.07600, 0.90834, 0.01566, 0.02840, 0.13383, 0.83777 };
            static const float3x3 AcesOut = { 1.60475, -0.53108, -0.07367, -0.10208, 1.10813, -0.00605, -0.00327, -0.07276, 1.07602 };
            float3 RrtOdt(float3 v) { float3 a = v * (v + 0.0245786) - 0.000090537; float3 b = v * (0.983729 * v + 0.4329510) + 0.238081; return a / b; }

            float4 frag(v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, VamStereo() ? VamFullUV(i.pos, i.uv) : UnityStereoScreenSpaceUVAdjust(i.uv, _MainTex_ST));
                float3 x = max(c.rgb, 0) * _VamPerfGrade.x * _VamPerfWhite.rgb;
                x = exp2((log2(max(x, 1e-6)) - log2(0.18)) * _VamPerfGrade.y + log2(0.18));
                float l = dot(x, float3(0.2126, 0.7152, 0.0722));
                x = max(lerp(l.xxx, x, _VamPerfGrade.z), 0);
                #if VAMPERF_TONEMAP_ACES
                x = saturate(mul(AcesOut, RrtOdt(mul(AcesIn, x))));
                #endif
                #if VAMPERF_LUT
                // community LUTs are made for the displayed (sRGB) picture: encode, look up, decode; above white stays as is
                float3 lut = GammaToLinearSpace(VamLut(LinearToGammaSpace(saturate(x))));
                x = lerp(x, lut + max(x - 1, 0), _VamPerfLutParams.w);
                #endif
                return float4(x, c.a);
            }
            ENDCG
        }
        Pass // sharpen: 5-tap cross on luma, to win back what FXAA softens
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            #include "VamPerfRealismStereo.cginc"
            sampler2D _MainTex;
            float4 _MainTex_ST, _MainTex_TexelSize;
            float _VamPerfSharpen;

            float4 frag(v2f_img i) : SV_Target
            {
                float2 uv = VamStereo() ? VamFullUV(i.pos, i.uv) : UnityStereoScreenSpaceUVAdjust(i.uv, _MainTex_ST), t = _MainTex_TexelSize.xy;
                int eye = VamEye(uv);
                float4 c = tex2D(_MainTex, uv);
                float3 n = tex2D(_MainTex, uv + float2(0, t.y)).rgb + tex2D(_MainTex, uv - float2(0, t.y)).rgb
                         + tex2D(_MainTex, VamClampEye(uv + float2(t.x, 0), eye, t.x)).rgb + tex2D(_MainTex, VamClampEye(uv - float2(t.x, 0), eye, t.x)).rgb;
                float3 s = c.rgb + _VamPerfSharpen * (c.rgb - 0.25 * n);
                return float4(max(s, 0), c.a);
            }
            ENDCG
        }
        Pass // finish (VRToolkit-style): CAS sharpening fading out from each eye's lens centre, then dithering
        {
            // Our own code after published sources: AMD FidelityFX CAS (MIT; the 5-tap "circle" variant, soft min / max, peak
            // from the contrast adaptation), the radial sweet-spot mask idea of Holger Frydrych's VR_CAS as used in retroluxfilm's
            // ReShade VRToolkit (BSD-3), and Valve's screen-space RGB dither (Alex Vlachos, "Advanced VR Rendering", GDC 2015).
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            #include "VamPerfRealismStereo.cginc"
            sampler2D _MainTex;
            float4 _MainTex_ST, _MainTex_TexelSize;
            float4 _VamPerfCas;    // x strength (0 = off), y contrast adaptation 0..1, z sweet-spot radius (eye uv, aspect-corrected; >= 1 = everywhere), w edge power
            float4 _VamPerfDither; // x strength (0 = off; 1 = +-0.5 of one 8-bit step), y frame number

            float4 frag(v2f_img i) : SV_Target
            {
                float2 uv = VamStereo() ? VamFullUV(i.pos, i.uv) : UnityStereoScreenSpaceUVAdjust(i.uv, _MainTex_ST), t = _MainTex_TexelSize.xy;
                int eye = VamEye(uv);
                float4 c = tex2D(_MainTex, uv);
                float3 x = c.rgb;
                if (_VamPerfCas.x > 0)
                {
                    // sweet spot: 1 at the lens centre (where the eye's view axis meets the image: ndc = -(p02, p12)), fading out at the radius
                    float2 eu = VamEyeUV(uv, eye);
                    float2 centre = 0.5 - 0.5 * _VamPerfEyeProj[eye].zw; // mono: the camera's own projection (desktop: the screen centre)
                    float aspect = (VamStereo() ? 0.5 : 1.0) * t.y / t.x;   // eye width / height in pixels
                    float2 d = (eu - centre) * float2(aspect, 1);
                    float r2 = dot(d, d) / max(_VamPerfCas.z * _VamPerfCas.z, 1e-6);
                    float mask = _VamPerfCas.z >= 1 ? 1 : saturate(1 - pow(saturate(r2), _VamPerfCas.w));
                    if (mask > 0)
                    {
                        // CAS on the [0, 1] part (what the display shows); light above white is carried over unchanged
                        float3 e = saturate(x);
                        float3 b = saturate(tex2D(_MainTex, uv - float2(0, t.y)).rgb), h = saturate(tex2D(_MainTex, uv + float2(0, t.y)).rgb);
                        float3 dd = saturate(tex2D(_MainTex, VamClampEye(uv - float2(t.x, 0), eye, t.x)).rgb), f = saturate(tex2D(_MainTex, VamClampEye(uv + float2(t.x, 0), eye, t.x)).rgb);
                        float3 mn = min(min(min(dd, e), min(f, b)), h), mx = max(max(max(dd, e), max(f, b)), h);
                        float3 amp = rsqrt(saturate(min(mn, 1 - mx) / max(mx, 1e-5)) + 1e-5);
                        float3 w = -1 / (amp * (8 - 3 * _VamPerfCas.y));
                        float3 sharp = saturate(((b + dd + f + h) * w + e) / (4 * w + 1));
                        x = max(lerp(x, sharp + max(x - 1, 0), _VamPerfCas.x * mask), 0); // strength above 1 goes past full CAS, as VRToolkit allows
                    }
                }
                if (_VamPerfDither.x > 0)
                {
                    // dither in the displayed (sRGB) steps: +-0.5 step at strength 1, a different pattern per colour channel and frame
                    float3 n = frac(dot(float2(171.0, 231.0), i.pos.xy + _VamPerfDither.y * 0.618).xxx / float3(103.0, 71.0, 97.0)) - 0.5;
                    // exact sRGB both ways: UnityCG's Linear/GammaSpace approximations do not round-trip (a 0.8-1.3 level shift, not noise)
                    float3 s = max(x, 0);
                    s = s <= 0.0031308 ? 12.92 * s : 1.055 * pow(s, 1.0 / 2.4) - 0.055;
                    s = max(s + n * (_VamPerfDither.x / 255.0), 0);
                    x = s <= 0.04045 ? s / 12.92 : pow((s + 0.055) / 1.055, 2.4);
                }
                return float4(x, c.a);
            }
            ENDCG
        }
    }
}
