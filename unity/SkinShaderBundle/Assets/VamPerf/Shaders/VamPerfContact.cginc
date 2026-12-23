// VamPerf contact shadows (v0.3; VR stereo), included by VamPerfSkin.cginc inside #if defined(VAMPERF_CONTACT),
// and by the stereo test (unity/StereoTest). Needs UnityCG.cginc and VamHash(float3) before it.
#ifndef VAMPERF_CONTACT_INCLUDED
#define VAMPERF_CONTACT_INCLUDED
// v0.3 contact shadows (RealismStack switches the keyword on, picks the lights and makes the camera render a depth texture)
UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
float4 _VamPerfContact;          // x ray length at full steps (m), y strength, z steps up to 1.5 m, w max distance (m)
float4 _VamPerfContactLights[4]; // the lights that get contact shadows (each Person's most important ones): xyz world position
                                 // (w 1) or direction to the light (w 0, directional); w -1 = unused
float4 _VamPerfContactMode;      // x 1 = every light (Lights = All); y 1 = read the half-resolution mask instead of marching
sampler2D _VamPerfContactMask;   // half resolution, one channel per entry of _VamPerfContactLights: occlusion 0..1 (faded)

// contact shadow: from the skin point towards the light through the camera depth texture; 1 - strength where a nearer
// surface covers the ray (the ray point lies 3 mm .. 3 cm behind it). Jittered start per world position (no banding).
// Cost limits: only the lights in _VamPerfContactLights (each Person's key light or two most important
// ones) unless Lights = All; beyond 1.5 m fewer steps at the same spacing (a shorter ray), faded out over the last 20 % of
// the max distance and skipped beyond it; with the half-resolution mask one fetch replaces the march.
// with a 4 cm ray and a 3 cm occluder window, rays passing BEHIND the nose / lips as seen from the camera
// darkened a whole cheek region (a flat patch that VaM's own shadow does not have), and a light in front of the man
// darkened his back (it faces away; VaM's constant per-light term still lights it). Now: only where the skin faces the
// light (fades in over N.L 0..0.15), a 2 cm occluder window, and the shadow fades with the hit's distance along the ray
// (a hit at the start = full strength, at the end of the ray = none), so contact stays a gradient at the contact point.
float VamContact(float3 worldPos, float4 lightPos, float3 L, float3 Ng)
{
    float dist = distance(worldPos, _WorldSpaceCameraPos), r = 1, facing = saturate(dot(Ng, L) * 6.67); // one exit (fxc X4000)
    UNITY_BRANCH if (dist < _VamPerfContact.w && facing > 0)
    {
        int slot = -1;
        for (int e = 0; e < 4; e++)
        {
            float3 dd = _VamPerfContactLights[e].xyz - lightPos.xyz; // positions within 1 cm, directions within ~0.6 deg
            if (_VamPerfContactLights[e].w == lightPos.w && dot(dd, dd) < 1e-4) slot = e;
        }
        UNITY_BRANCH if (_VamPerfContactMode.y > 0.5)
        {
            if (slot >= 0)
            {
                float4 sp = ComputeScreenPos(mul(UNITY_MATRIX_VP, float4(worldPos, 1)));
                float4 m = tex2Dlod(_VamPerfContactMask, float4(sp.xy / sp.w, 0, 0));
                r = 1 - _VamPerfContact.y * facing * dot(m, float4(slot == 0, slot == 1, slot == 2, slot == 3));
            }
        }
        else if (slot >= 0 || _VamPerfContactMode.x > 0.5)
        {
            float fade = saturate((_VamPerfContact.w - dist) * 5 / _VamPerfContact.w);
            float steps = min(_VamPerfContact.z, max(3, ceil(_VamPerfContact.z * 1.5 / dist)));
            float stepLen = _VamPerfContact.x / max(_VamPerfContact.z, 1), j = VamHash(floor(worldPos * 1000)); // 1 mm cells: the same jitter in both eyes (VR)
            for (int k = 0; k < 16; k++)
            {
                if (k >= steps) break;
                float3 p = worldPos + L * (stepLen * (k + 0.5 + 0.5 * j));
                float4 cp = mul(UNITY_MATRIX_VP, float4(p, 1));
                float4 sp = ComputeNonStereoScreenPos(cp); // VR (single-pass double-wide): test against THIS eye's view first,
                float2 suv = sp.xy / sp.w;                 // so a ray never reads the other eye's half of the depth texture
                if (suv.x < 0 || suv.x > 1 || suv.y < 0 || suv.y > 1) break;
                suv = TransformStereoScreenSpaceTex(suv, 1);
                float d = cp.w - LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(suv, 0, 0)));
                if (d > 0.003 && d < 0.02) { r = 1 - _VamPerfContact.y * fade * facing * (1 - k / steps); break; }
            }
        }
    }
    return r;
}
#endif
