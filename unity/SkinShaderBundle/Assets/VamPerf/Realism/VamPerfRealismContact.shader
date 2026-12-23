// RealismStack: half-resolution contact-shadow mask (v0.3: a half-resolution option for contact shadows;
// VR stereo). Run once per frame right after the camera depth texture (CommandBuffer at AfterDepthTexture), before
// the opaque objects: for every pixel, a short ray towards each selected light (up to 4, one channel each) through the depth
// texture, the same test as the skin shader's VamContact. Our skin's light passes then read one texel instead of marching.
// View space as in the AO pass: x right, y up, z = eye depth; in VR each eye half marches in its own eye's view space.
// Pass 0 = the mask, pass 1 = debug view of the mask (r, g, b = lights 0..2).
Shader "Hidden/VamPerf/Realism/Contact"
{
    // _VamPerfContactMask is a GLOBAL (RealismContactPass): not in Properties, or the material's default would hide it
    Properties { _MainTex ("", 2D) = "black" {} }
    CGINCLUDE
    #include "UnityCG.cginc"
    #include "VamPerfRealismStereo.cginc"
    sampler2D _MainTex, _VamPerfContactMask;
    UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
    float4 _VamPerfContact;        // x ray length at full steps (m), y strength, z steps up to 1.5 m, w max distance (m)
    float4 _VamPerfContactView[8]; // the selected lights in each eye's view space ([n] left / mono, [4 + n] right): xyz position
                                   // (w = range) or direction to the light (w 0); w -1 = unused
    float4 _VamPerfContactSize;    // zw = mask size in pixels
    float4x4 _VamPerfContactToWorld0, _VamPerfContactToWorld1; // each eye's camera-to-world (Unity view space, -z forward)

    float EyeDepth(float2 eu, int eye) { return LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(VamFullFromEye(eu, eye), 0, 0))); }

    float4 FragMask(v2f_img i) : SV_Target
    {
        float2 full = VamFullUV(i.pos, i.uv);
        int eye = VamEye(full);
        float2 eu = VamEyeUV(full, eye);
        float raw = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(VamFullFromEye(eu, eye), 0, 0));
        float z = LinearEyeDepth(raw);
        if (z >= _VamPerfContact.w || VamAtNearPlane(z)) return 0; // too far, or the headset's hidden-area mesh
        float3 P = VamViewPos(eu, z, eye);
        float fade = saturate((_VamPerfContact.w - length(P)) * 5 / _VamPerfContact.w);
        float steps = min(_VamPerfContact.z, max(3, ceil(_VamPerfContact.z * 1.5 / length(P))));
        float stepLen = _VamPerfContact.x / max(_VamPerfContact.z, 1);
        // jitter from the WORLD position in 2 mm cells: the same surface spot gets the same ray
        // start in both eyes (no shimmer between them) and in a render of one eye alone; a hash of the exact position would
        // differ between them (the two eyes, or float rounding, give positions a few ulps apart: white noise again)
        float3 wp = mul(eye == 1 ? _VamPerfContactToWorld1 : _VamPerfContactToWorld0, float4(P.x, P.y, -P.z, 1)).xyz;
        float j = frac(sin(dot(floor(wp * 500), float3(127.1, 311.7, 74.7))) * 43758.5453);
        float4 occ = 0;
        for (int n = 0; n < 4; n++)
        {
            float4 c = _VamPerfContactView[n + 4 * eye];
            if (c.w < 0) continue;
            float3 L = c.w > 0 ? c.xyz - P : c.xyz;
            if (c.w > 0 && dot(L, L) > c.w * c.w) continue; // outside the light's range
            L = normalize(L);
            for (int k = 0; k < 16; k++)
            {
                if (k >= steps) break;
                float3 p = P + L * (stepLen * (k + 0.5 + 0.5 * j));
                if (p.z <= 0.01) break;
                float2 uv = VamEyeUVOf(p, eye);
                if (uv.x < 0 || uv.x > 1 || uv.y < 0 || uv.y > 1) break; // left this eye's view (never the other eye's half)
                float d = p.z - EyeDepth(uv, eye);
                if (d > 0.003 && d < 0.02) { occ += fade * (1 - k / steps) * float4(n == 0, n == 1, n == 2, n == 3); break; } // as the skin shader
            }
        }
        return occ;
    }

    float4 FragView(v2f_img i) : SV_Target
    {
        float4 m = tex2D(_VamPerfContactMask, VamFullUV(i.pos, i.uv));
        return float4(m.rgb + m.aaa * 0.5, 1);
    }
    ENDCG
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass { CGPROGRAM
               #pragma vertex vert_img
               #pragma fragment FragMask
               #pragma target 3.0
               ENDCG }
        Pass { CGPROGRAM
               #pragma vertex vert_img
               #pragma fragment FragView
               ENDCG }
    }
}
