// RealismStack in VaM's VR: single-pass double-wide stereo = both eyes side by side in one texture; Unity draws
// every blit of a post effect once per eye half. Our passes do not rely on how Unity draws them: the pixel's x in the whole
// target comes from SV_Position (x is never flipped) and the eye from which half it is in; each eye has its own projection
// (VR eyes are off-centre) and its own depth half. Mono (desktop, shot cameras): the blit's uv as before.
#ifndef VAMPERF_REALISM_STEREO
#define VAMPERF_REALISM_STEREO

float4 _VamPerfStereo;     // x 1 = double-wide stereo, y = 1 / width in pixels of the current blit's target, z = the camera's near plane (m)
float4 _VamPerfEyeProj[2]; // per eye: x 1/p00, y 1/p11, z p02, w p12 of the eye's projection (Unity C#, GL convention)

bool VamStereo() { return _VamPerfStereo.x > 0.5; }

// The headset's hidden-area mesh (outside the lens view) is drawn into the depth at the near plane (stereo test;
// not at exactly raw 1.0): no visible surface sits there, so such pixels get no AO / contact. linearZ = eye depth in m.
bool VamAtNearPlane(float linearZ) { return linearZ <= _VamPerfStereo.z * 1.02; }

// position of this pixel in the whole target (both eyes); mono: the uv Unity gives the blit
float2 VamFullUV(float4 pos, float2 uv) { return VamStereo() ? float2(pos.x * _VamPerfStereo.y, uv.y) : uv; }
int VamEye(float2 full) { return VamStereo() && full.x >= 0.5 ? 1 : 0; }
// whole target <-> one eye (0..1 across that eye)
float2 VamEyeUV(float2 full, int eye) { return VamStereo() ? float2(full.x * 2 - eye, full.y) : full; }
float2 VamFullFromEye(float2 eu, int eye) { return VamStereo() ? float2((saturate(eu.x) + eye) * 0.5, eu.y) : eu; }
// keep a sample inside its eye's half (no bleeding across the seam); texel = one texel of the sampled texture in full uv
float2 VamClampEye(float2 full, int eye, float texel)
{
    if (VamStereo()) full.x = clamp(full.x, eye * 0.5 + 0.5 * texel, eye * 0.5 + 0.5 - 0.5 * texel);
    return full;
}
// view-space position (x right, y up, z = eye depth in m) of an eye uv (0..1, GL convention) at eye depth z, and back
float3 VamViewPos(float2 eu, float z, int eye)
{
    float4 P = _VamPerfEyeProj[eye];
    float2 ndc = eu * 2 - 1;
    return float3((ndc.x + P.z) * P.x * z, (ndc.y + P.w) * P.y * z, z);
}
float2 VamEyeUVOf(float3 v, int eye)
{
    float4 P = _VamPerfEyeProj[eye];
    float2 ndc = float2(v.x / (P.x * v.z) - P.z, v.y / (P.y * v.z) - P.w);
    return ndc * 0.5 + 0.5;
}
#endif
