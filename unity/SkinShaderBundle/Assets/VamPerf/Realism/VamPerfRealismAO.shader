// RealismStack: our own depth-only ambient occlusion (v0.3; VR stereo). Alchemy/SAO style: view-space positions
// from the camera depth texture (drawn with each shader's own shadow-caster pass, so GPU-skinned Persons with our SkinShader
// are in it), normals from the positions' screen derivatives, N samples on a spiral within RadiusMeters, depth-aware blur,
// multiplied into the opaque image. Passes: 0 compute (R = visibility, G = eye depth / 100), 1 bilateral blur, 2 composite,
// 3 debug view of the camera depth (Persons missing from it = they would get no AO and no contact shadows).
// VR (single-pass double-wide): every step works inside one eye's half with that eye's projection (VamPerfRealismStereo).
Shader "Hidden/VamPerf/Realism/AO"
{
    Properties { _MainTex ("", 2D) = "white" {} _VamPerfAOTex ("", 2D) = "white" {} }
    CGINCLUDE
    #include "UnityCG.cginc"
    #include "VamPerfRealismStereo.cginc"
    sampler2D _MainTex, _VamPerfAOTex;
    float4 _MainTex_ST, _MainTex_TexelSize, _VamPerfAOTex_TexelSize;
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
    float4 _VamPerfAO;     // x intensity, y radius (m), z sample count, w height in pixels of the AO target
    float4 _VamPerfAODir;  // xy blur direction in texels
    float4 _VamPerfAOSize; // xy = 1 / size of the AO target in pixels, zw = its size

    // depth texture uv of an image uv (the source can be stored flipped on D3D with MSAA; the depth texture is not)
    float2 DepthUV(float2 uv)
    {
        #if UNITY_UV_STARTS_AT_TOP
        if (_MainTex_TexelSize.y < 0) uv.y = 1 - uv.y;
        #endif
        return uv;
    }

    // view-space position at an eye uv (image space: y up)
    float3 ViewPosEye(float2 eu, int eye)
    {
        float z = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(VamFullFromEye(eu, eye), 0, 0)));
        return VamViewPos(eu, z, eye);
    }

    float4 FragAO(v2f_img i) : SV_Target
    {
        float2 full = DepthUV(VamFullUV(i.pos, i.uv));
        int eye = VamEye(full);
        float2 eu = VamEyeUV(full, eye);
        float raw = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(VamFullFromEye(eu, eye), 0, 0));
        float3 p = VamViewPos(eu, LinearEyeDepth(raw), eye);
        if (p.z > 60) return float4(1, 1, 0, 1);
        if (VamAtNearPlane(p.z)) return float4(1, 0, 0, 1); // the headset's hidden-area mesh
        float3 n = normalize(cross(ddy(p), ddx(p)));
        if (dot(n, p) > 0) n = -n;
        float r = _VamPerfAO.y, rr = r * r;
        float rPx = r * (_VamPerfAO.w * 0.5 / _VamPerfEyeProj[eye].y) / p.z; // radius in pixels: target height / (2 tan(fov y / 2)) per m at 1 m
        if (rPx < 1) return float4(1, p.z / 100, 0, 1);
        int count = (int)_VamPerfAO.z;
        // 4x4 interleaved rotation + radius jitter (per-pixel random rotation left noise the blur could not remove)
        float2 pix = floor(full * _VamPerfAOSize.zw);
        float cellIdx = fmod(pix.x, 4) * 4 + fmod(pix.y, 4);
        float turn = cellIdx / 16 * 6.2831853, jit = frac(cellIdx * 0.618034), sum = 0;
        float2 px = _VamPerfAOSize.xy * float2(VamStereo() ? 2 : 1, 1); // one pixel in eye uv
        for (int k = 0; k < 32; k++)
        {
            if (k >= count) break;
            float a = (k + jit) / count;
            float ang = a * 7 * 6.2831853 + turn;
            float2 off = float2(cos(ang), sin(ang)) * (a * rPx) * px;
            float2 su = eu + off;
            if (su.x < 0 || su.x > 1) continue; // outside this eye's view: no sample (never the other eye)
            float3 v = ViewPosEye(su, eye) - p;
            float vv = dot(v, v), vn = dot(v, n);
            float fall = saturate(1 - vv / rr);
            sum += fall * max(vn - 0.01 * p.z, 0) / (vv + 0.01 * rr); // eps ~ r^2: no spikes from very close samples
        }
        float vis = saturate(1 - _VamPerfAO.x * r * 2 * sum / count);
        return float4(vis, p.z / 100, 0, 1);
    }

    float4 FragBlur(v2f_img i) : SV_Target
    {
        float2 full = VamFullUV(i.pos, i.uv);
        int eye = VamEye(full);
        float4 c = tex2D(_MainTex, full);
        float sum = c.r, w = 1;
        static const float g[4] = { 0.85, 0.6, 0.35, 0.15 };
        for (int k = 1; k <= 4; k++)
        {
            float2 o = _VamPerfAODir.xy * _MainTex_TexelSize.xy * k;
            float4 a = tex2D(_MainTex, VamClampEye(full + o, eye, _MainTex_TexelSize.x)), b = tex2D(_MainTex, VamClampEye(full - o, eye, _MainTex_TexelSize.x));
            float wa = g[k - 1] * saturate(1 - abs(a.g - c.g) * 100 / max(c.g * 100 * 0.05, 0.02));
            float wb = g[k - 1] * saturate(1 - abs(b.g - c.g) * 100 / max(c.g * 100 * 0.05, 0.02));
            sum += a.r * wa + b.r * wb; w += wa + wb;
        }
        return float4(sum / w, c.g, 0, 1);
    }

    // AO stands for blocked AMBIENT light: a pixel lit brightly by a direct light keeps most of it (multiplying every
    // pixel greyed her whole lit face, -17 levels on 14 % of it, in a scene lit almost only by direct lights).
    // _VamPerfAOLight = how much AO still darkens bright pixels (0 = only dim areas, 1 = everywhere).
    float _VamPerfAOLight;
    float4 FragComposite(v2f_img i) : SV_Target
    {
        float2 full = VamFullUV(i.pos, i.uv);
        float4 c = tex2D(_MainTex, VamStereo() ? full : UnityStereoScreenSpaceUVAdjust(i.uv, _MainTex_ST));
        float vis = tex2D(_VamPerfAOTex, VamClampEye(full, VamEye(full), _VamPerfAOTex_TexelSize.x)).r; // no bilinear mix with the other eye
        float lum = dot(c.rgb, float3(0.2126, 0.7152, 0.0722));
        vis = lerp(vis, 1, saturate(lum * 2) * (1 - _VamPerfAOLight));
        return float4(c.rgb * vis, c.a);
    }

    float4 FragDepthView(v2f_img i) : SV_Target
    {
        float z = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, DepthUV(VamFullUV(i.pos, i.uv))));
        return float4((1 - saturate(z / 8)).xxx, 1);
    }
    ENDCG
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass { CGPROGRAM
               #pragma vertex vert_img
               #pragma fragment FragAO
               #pragma target 3.0
               ENDCG }
        Pass { CGPROGRAM
               #pragma vertex vert_img
               #pragma fragment FragBlur
               ENDCG }
        Pass { CGPROGRAM
               #pragma vertex vert_img
               #pragma fragment FragComposite
               ENDCG }
        Pass { CGPROGRAM
               #pragma vertex vert_img
               #pragma fragment FragDepthView
               ENDCG }
    }
}
