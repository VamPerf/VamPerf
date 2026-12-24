// VamPerf SkinShader: shared skin lighting (clean room: public research + Unity's built-in includes + VaM's own
// property names only). Used by the GPU-skinned (ComputeBuff) shader and its tessellated twin (TessComputeBuff).
//  - Diffuse and sheen MATCH VaM's own skin (fitted on stock with a test sphere): VaM's N.L curve with its
//    constant per-light term and _SubdermisColor tint, VaM's single sharp Blinn-Phong sheen (2^sharpness x gloss) and Fresnel;
//    shadows like VaM's skin (full strength, kernel x the light's shadow strength).
//  - Environment light: the Marmoset Skyshop globals VaM itself sets for its shaders (SH diffuse, specular cube).
//  - Upgrades (keyword blocks, off by default): pre-integrated skin shading (Penner, SIGGRAPH 2011 / GPU Pro 2) over the
//    six-Gaussian skin profile (d'Eon & Luebke, GPU Gems 3 ch. 14) with per-channel normals; translucency after
//    Barre-Brisebois & Bouchard (GDC 2011); two-lobe Beckmann / Kelemen-Szirmay-Kalos specular. Tables: SkinLut.cs.
// Our own settings are GLOBAL shader values set by the plugin, never properties on VaM's material; the one exception is
// _VamPerfLive (v0.3 sweat / flush, per Person and zone) on the Person's RUNTIME GPU copies (never saved; zeroed on restore).
// ONE path: the
// stock-matching result. Upgrades are separate keyword blocks (VAMPERF_SSS / _REDEDGE / _TRANS /
// _SPEC2), each compiled in only while its slider is > 0; calibration probes are behind VAMPERF_PROBE (test only).
#ifndef VAMPERF_SKIN_INCLUDED
#define VAMPERF_SKIN_INCLUDED

#include "UnityCG.cginc"
#include "AutoLight.cginc"
#include "Lighting.cginc"

// VaM's GPU skinning binds these on the material (float3 positions/normals, float4 tangents; index = mesh vertex)
StructuredBuffer<float3> verts;
StructuredBuffer<float3> normals;
StructuredBuffer<float4> tangents;

// VaM's skin material properties (same names, so VaM's texture loader and skin sliders keep working)
sampler2D _MainTex; float4 _MainTex_ST;
sampler2D _SpecTex; float4 _SpecTex_ST;
sampler2D _GlossTex; float4 _GlossTex_ST;
sampler2D _BumpMap; float4 _BumpMap_ST;
sampler2D _DetailMap; float4 _DetailMap_ST; float _DetailWeight; // VaM's GlossNMDetailCull only (0 elsewhere)
#if !defined(VAMPERF_CLOTH) // (clothing declares it: VaM's coverage)
// Embody (AcidBubbles, CC BY-SA) hides a possessed head by setting _AlphaAdjust = -1 around each eye / monitor camera render;
// with _VamPerfAlphaHide ([Skin] HonorAlphaAdjust) our skin honours that, its shadow pass does not (the face keeps its shadow)
float _AlphaAdjust, _VamPerfAlphaHide;
#define VAM_ALPHA_HIDE if (_VamPerfAlphaHide > 0.5 && _AlphaAdjust <= -0.99) discard;
#else
#define VAM_ALPHA_HIDE
#endif
sampler2D _DecalTex; float4 _DecalTex_ST;
// clothing: every map has its own tile / offset, as in VaM's compiled clothing shader; i.uv is the raw uv there. Skin: _MainTex's
#if defined(VAMPERF_CLOTH)
#define VAM_MAP(t) t, i.uv * t##_ST.xy + t##_ST.zw, dx * t##_ST.xy, dy * t##_ST.xy
#else
#define VAM_MAP(t) t, i.uv, dx, dy
#endif
fixed4 _Color;
fixed4 _SubdermisColor; // (_SpecColor comes from Lighting.cginc)
float _SpecOffset, _SpecInt, _Shininess, _Fresnel, _GlossOffset, _DiffuseBumpiness, _SpecularBumpiness, _DiffOffset;

// globals from the VamPerf SkinShader plugin
sampler2D _VamPerfSkinLUT;    // u = N.L * 0.5 + 0.5, v = curvature -> pre-integrated diffuse (rgb)
sampler2D _VamPerfSkinTrans;  // u = thickness 0..10 mm -> transmittance through skin (rgb)
float _VamPerfShadowUV;       // VaM-like kernel half-width as a fraction of the shadow map (sphere tests: 0.023)
// skin upgrades (SkinUpgrades.cs): 0..1 sliders; each block below is compiled only under its own keyword
#if defined(VAMPERF_SSS)
float _VamPerfSSS;            // subsurface softness: diffuse normal blur per channel + curvature wrap
#endif
#if defined(VAMPERF_REDEDGE)
float _VamPerfRedEdges;       // red light reaches further into shadow edges
#endif
#if defined(VAMPERF_TRANS)
float _VamPerfTrans;          // translucency strength
float _VamPerfTransThin;      // translucency's own curvature scale (how readily a part counts as thin)
float _VamPerfTransBlock;     // "Translucency blocked by walls": metres towards the light at which its shadow map is asked (past the thin part itself); 0 = off
// v0.3 thickness map (ThicknessMap.cs): skin thickness in metres per mesh vertex, baked once per skin mesh type by rays
// cast inwards; two slots, chosen by the vertex count of the bound skinning buffer; z = 1 while the map is switched on
StructuredBuffer<float> _VamPerfThick0;
StructuredBuffer<float> _VamPerfThick1;
float4 _VamPerfThickN;
float VamThickness(uint id) // metres; -1 = no map for this mesh (the curvature guess is used)
{
    if (_VamPerfThickN.z < 0.5) return -1;
    uint n, stride;
    verts.GetDimensions(n, stride);
    if (n == (uint)_VamPerfThickN.x) return _VamPerfThick0[id];
    if (n == (uint)_VamPerfThickN.y) return _VamPerfThick1[id];
    return -1;
}
#endif
#if defined(VAMPERF_SSS) || defined(VAMPERF_TRANS)
float _VamPerfCurvToV;        // curvature (1/m) -> diffuse table v (SkinLut: 0.001 / MaxInvRadiusPerMm)
#endif
#if defined(VAMPERF_SPEC2)
float _VamPerfSpec2;          // 0 = VaM's sheen, 1 = two-lobe skin specular
float _VamPerfSpec2M1, _VamPerfSpec2M2; // Beckmann roughness of the two lobes (plugin config)
float _VamPerfSpec2Gain;      // x VaM's spec map: same reflected energy as VaM's sheen on the test sphere at slider 1
float _VamPerfSpec2Cap;       // v0.8: most of VaM's spec probe the two lobes take (per channel max); 0 = no cap
#endif
#if defined(VAMPERF_PORES)
float _VamPerfPores;          // v0.3 pores slider: procedural pore normal on the sheen
#endif
// v0.3 sweat / flush (SkinLive.cs): per material = the Person's level x the zone's weight; x wetness 0..1, y flush 0..1.
// 0 = off; plain uniform branches (no keywords: each keyword doubles the bundle)
float4 _VamPerfLive;
// v0.6 eyes: per material on the runtime GPU copies of VaM's eye zones (never saved): 0 = skin, 1 = eye white, 2 = iris.
// The skin upgrades (SSS, red edges, translucency, two-lobe sheen, pores) are skin effects: none of them on the eyes.
float _VamPerfEye;
#if defined(VAMPERF_PROBE)
float _VamPerfSkinDebug;      // calibration probes (ForwardBase): 7 = uv, 8 = albedo, 9 = spec map x VaM's sliders, 10 = (gloss, m, curv)
float _VamPerfSpecScale;      // calibration: x the sheen (0 = diffuse-only renders for the sphere fits)
float _VamPerfEnvMipScale;    // calibration (B4 sweep): sky reflection mip = roughness x this (0 = the shipped 14)
#endif

// Marmoset Skyshop globals that VaM sets for its own shaders (read only; mset.Sky / mset.SHEncoding in VaM's code):
// SH coefficients already multiplied by the basis constants, exposure x = diffuse, y = specular.
samplerCUBE _SpecCubeIBL;
float4 _ExposureIBL;
// v0.7: VaM's skin multiplies its whole output by the scene's Camera Exposure
// (mset.Sky.ComputeExposureVector: .w = camExposure), direct lights too; unset (0, no Skyshop sky) counts as 1
float VamCamExposure() { return _ExposureIBL.w > 0 ? _ExposureIBL.w : 1; }
float4 _UniformOcclusion;
float _IBLFilter; // VaM's "Global Illumination Filter" slider: the environment light x (1 - it) (0.5 = half, 1 = none)
// Skyshop's specular cube is RGBM: gamma-encoded RGB / 6 / M with M in the alpha (mset.RGB.toRGBM in VaM's code). VaM renders in
// linear space with the cube sampled as sRGB, so RGB arrives linear and M still needs ^2.2: colour = rgb x a^2.2 x 6^2.2; VaM's Sky
// divides its specular exposure by 6^2.2 for LDR cubes, whose alpha is 1 (mset.Sky.ComputeExposureVector). (read without
// this decode, our sky reflection was flat in every direction while VaM's followed the sky.)
// v0.8: VaM's compiled skin shader decodes M with a cubic, rgb x (0.465 a + 25.01 a^2 + 49.17 a^3) = 74.65 at a = 1 against 51.5 for
// a^2.2 x 6^2.2 (equal near a = 0.25): taken as is. An LDR-sky reflection 0.71 x VaM's was this (alpha 1: 51.5 / 74.65 = 0.69).
float3 VamSkyCube(float3 dir, float mip)
{
    float4 c = texCUBElod(_SpecCubeIBL, float4(dir, mip));
    return c.rgb * dot(float3(0.465336, 25.012255, 49.174381), float3(c.a, c.a * c.a, c.a * c.a * c.a));
}
float4 _SH0, _SH1, _SH2, _SH3, _SH4, _SH5, _SH6, _SH7, _SH8;
// VaM's skin weights the bands 1 / 0.75 / 0.5 (fitted on the sphere's sky light alone, 0.752 / 0.488, R2 0.9986; ours
// evaluated them 1 / 1 / 1 and was 4-7 % brighter towards the horizon, darker straight up and down)
float3 VamSkySH(float3 n)
{
    return _SH0.rgb + 0.75 * (_SH1.rgb * n.y + _SH2.rgb * n.z + _SH3.rgb * n.x)
         + 0.5 * (_SH4.rgb * (n.y * n.x) + _SH5.rgb * (n.y * n.z) + _SH6.rgb * (3 * n.z * n.z - 1) + _SH7.rgb * (n.z * n.x) + _SH8.rgb * (n.x * n.x - n.y * n.y));
}      // 0 = normal; 1 = lights (red: falloff, green: with shadow); 2 = Lambert + full normal map; 3 = ambient only

struct VamVertex { float4 vertex; }; // the name "v.vertex" is what Unity's shadow macros read
struct VamSkinIn { float2 uv : TEXCOORD0; uint id : SV_VertexID; };
struct VamSkinV2F
{
    float4 pos : SV_POSITION;
    float2 uv : TEXCOORD0;
    float3 worldPos : TEXCOORD1;
    float3 n : TEXCOORD2;
    float4 t : TEXCOORD3;
    UNITY_SHADOW_COORDS(4)
#if defined(VAMPERF_BASE)
    float3 vlight : TEXCOORD5; // ambient (SH) + non-important vertex lights
#endif
#if defined(VAMPERF_TRANS)
    float thick : TEXCOORD6;   // thickness map (m), -1 = none
#endif
};

// the lights Unity gives per vertex only (beyond the Pixel Light Count, or "not important"). VERTEXLIGHT_ON exists in the VERTEX stage only: the
// tessellated twin builds its fragment inputs in the domain stage, so it must take these lights at its control points (VAMTESS_GETVLIGHT below)
#if defined(VAMPERF_BASE)
float3 VamVertexLights(float3 worldPos, float3 n)
{
#if defined(VERTEXLIGHT_ON)
    return Shade4PointLights(unity_4LightPosX0, unity_4LightPosY0, unity_4LightPosZ0,
        unity_LightColor[0].rgb, unity_LightColor[1].rgb, unity_LightColor[2].rgb, unity_LightColor[3].rgb, unity_4LightAtten0, worldPos, n);
#else
    return 0;
#endif
}
#endif

// one skinned vertex (object space = VaM's buffers) -> fragment inputs; shared by the plain vertex stage and the
// tessellated twin's domain stage (VamPerfSkinTess.cginc)
VamSkinV2F VamSkinVertFrom(float4 vertex, float3 normal, float4 tb, float2 uv)
{
    VamSkinV2F o;
    UNITY_INITIALIZE_OUTPUT(VamSkinV2F, o);
    VamVertex v;
    v.vertex = vertex;
    o.pos = UnityObjectToClipPos(v.vertex);
    o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
    o.n = UnityObjectToWorldNormal(normal);
    o.t = float4(mul((float3x3)unity_ObjectToWorld, tb.xyz), tb.w); // not normalized here: may be zero (no tangents)
#if defined(VAMPERF_CLOTH)
    o.uv = uv; // VAM_MAP
#else
    o.uv = TRANSFORM_TEX(uv, _MainTex);
#endif
    UNITY_TRANSFER_SHADOW(o, float2(0, 0));
#if defined(VAMPERF_BASE)
    o.vlight = max(0, ShadeSH9(float4(o.n, 1))) + VamVertexLights(o.worldPos, o.n);
#endif
    return o;
}

VamSkinV2F VamSkinVert(VamSkinIn IN)
{
    VamSkinV2F o = VamSkinVertFrom(float4(verts[IN.id], 1), normals[IN.id], tangents[IN.id], IN.uv);
#if defined(VAMPERF_TRANS)
    o.thick = VamThickness(IN.id);
#endif
    return o;
}
// the tessellated twin's control points carry the thickness too (VamPerfSkinTess.cginc)
#if defined(VAMPERF_TRANS)
#define VAMTESS_GETTHICK(id) VamThickness(id)
#define VAMTESS_SETTHICK(o, k) o.thick = k;
#endif
#if defined(VAMPERF_BASE)
#define VAMTESS_GETVLIGHT(vertex, normal) VamVertexLights(mul(unity_ObjectToWorld, vertex).xyz, UnityObjectToWorldNormal(normal))
#define VAMTESS_SETVLIGHT(o, k) o.vlight += k;
#endif

// light falloff WITHOUT the shadow (same uniforms as Unity's UNITY_LIGHT_ATTENUATION): the back light through a thin
// part must not be killed by that part's own shadow
float VamLightFalloff(float3 worldPos)
{
#if defined(POINT)
    float3 lc = mul(unity_WorldToLight, float4(worldPos, 1)).xyz;
    return tex2D(_LightTexture0, dot(lc, lc).rr).UNITY_ATTEN_CHANNEL;
#elif defined(SPOT)
    float4 lc = mul(unity_WorldToLight, float4(worldPos, 1));
    return (lc.z > 0) * UnitySpotCookie(lc) * UnitySpotAttenuate(lc.xyz);
#elif defined(POINT_COOKIE)
    float3 lc = mul(unity_WorldToLight, float4(worldPos, 1)).xyz;
    return tex2D(_LightTextureB0, dot(lc, lc).rr).UNITY_ATTEN_CHANNEL * texCUBE(_LightTexture0, lc).w;
#elif defined(DIRECTIONAL_COOKIE)
    float2 lc = mul(unity_WorldToLight, float4(worldPos, 1)).xy;
    return tex2D(_LightTexture0, lc).w;
#else
    return 1;
#endif
}

// VaM-like soft shadows (sphere tests, stock): penumbra a linear ramp; spot: a fixed fraction of the shadow map,
// point: a fixed world radius (see VamShadow), both x the light's shadow strength; independent of resolution (256-4096) and
// of blocker distance; grain static over time but neither screen- nor skin-fixed (re-rolled by any motion) -> a 4x4 grid
// rotated by a fine hash of the world position.
// (order: the 4 corners, the inner 4, the 8 on the edges. The probe-tap test takes them in this order)
static const float2 VamGrid[16] = {
    float2(-0.75, -0.75), float2(0.75, -0.75), float2(-0.75,  0.75), float2(0.75,  0.75),
    float2(-0.25, -0.25), float2(0.25, -0.25), float2(-0.25,  0.25), float2(0.25,  0.25),
    float2(-0.25, -0.75), float2(0.25, -0.75), float2(-0.75, -0.25), float2(0.75, -0.25),
    float2(-0.75,  0.25), float2(0.75,  0.25), float2(-0.25,  0.75), float2(0.25,  0.75) };
float VamHash(float3 p) { return frac(sin(dot(p, float3(127.1, 311.7, 74.7)) * 100.0) * 43758.5453); }
// sphere 13:36 (stock): the kernel scales with the light's SHADOW STRENGTH (1 / 0.5 / 0.1 -> 39 / 19 / 6 mm; range, intensity: no
// effect; clones of Scene A's spots matched) -> VaM uses strength as softness (darkness is always full). Unity: _LightShadowData.r
// = 1 - strength.
float VamKernelUV() { return _VamPerfShadowUV * saturate(1 - _LightShadowData.r); }
#if defined(SHADOWS_CUBE)
// Unity's UnitySampleShadowmap (D3D11 cube depth path) WITHOUT its relative receiver bias (_LightProjectionParams.w, "shadow
// scale bias", ~3% of the light distance): test sphere (blocker 3 cm from the skin, light 3 m) stock keeps the shadow, ours
// lost ~2 cm of it; Scene A: her hanging hair's shadow on her cheek from point #3 missing; light bias 0.014: stock self-shadows
// the sphere's far side, ours not (1.30x). The light's own bias (_LightProjectionParams.z) stays.
// With z alone ours self-shadowed the sphere's far side / terminator more than stock. Sweeps (extra
// multiples of z, fractions of Unity's relative part, fixed metres, metres x tan(light angle)): a fixed +1.2 cm fits best,
// ours/stock 0.95-1.06 from the mid far side to the lit side for clones of Scene A's #3 (3 m) and #4 (0.5 m) and for light
// bias 0.014 / 0.05; near-occluder penumbras unchanged (deepest far side +12%, few pixels).
// Fit (Scene B bias 0 + Scene A bias 0.014, face regions stock vs ours): stock's offset grows with the
// light's shadow bias: offset = 0.6 cm + 43 cm x bias (best at 0.6 cm in Scene B, 1.2 cm in Scene A = the earlier fixed value).
// _VamPerfPointBias = the constant (cm), _VamPerfPointBiasSlope = cm per unit of the light's bias as Unity passes it in
// _LightProjectionParams.z ("z = shadow bias", taken as metres = Light.shadowBias; Scene A confirms or refutes that).
// Unset slope = 0 -> the plain constant (the plugin sets both; Debug.Sweep PointBias / PointBiasSlope).
float _VamPerfPointBias, _VamPerfPointBiasSlope;
float VamCubeCompare(float3 vec)
{
#if defined(SHADOWS_CUBE_IN_DEPTH_TEX)
    float3 a = abs(vec);
    float dom = max(0.00001, max(max(a.x, a.y), a.z) - _LightProjectionParams.z - (_VamPerfPointBias + _VamPerfPointBiasSlope * _LightProjectionParams.z) * 0.01);
    float mydist = -_LightProjectionParams.x + _LightProjectionParams.y / dom;
    #if defined(UNITY_REVERSED_Z)
    mydist = 1.0 - mydist;
    #endif
    return UNITY_SAMPLE_TEXCUBE_SHADOW(_ShadowMapTexture, float4(vec, mydist));
#else
    float r = _LightShadowData.r; // no depth-format cube map (never on D3D11): Unity's sampling, its strength blend undone
    return r < 0.999 ? saturate((UnitySampleShadowmap(vec) - r) / (1 - r)) : 1; // (= VamFullStrength at full strength; shared with the lean path)
#endif
}
#endif

// VaM's "Specular Fresnel" as measured (slider sweep): sheen x F^_Fresnel, F = 0.12 + 0.88 (1 - V.H)^3
// (_Fresnel 1: x0.14 head-on, x0.55 at V.H 0.27; 0.5 ~ the square root; 0 = no effect)
float VamFresnel(float cosTheta) { float x = 1 - saturate(cosTheta); return pow(0.12 + 0.88 * x * x * x, max(_Fresnel, 0)); }
// (VamFresnel: clothing only since v0.8; the skin uses VaM's own terms below)
// v0.8: VaM's skin terms as its compiled skin shader computes them (GlossNMCull / GlossNMDetailCull pixel programs):
// they replace the sphere fits (Fresnel power, the Specular Intensity scale, a terminator bump), which approximated them.
//   diffuse D(x, s) = 2 ((x + 1) / 2)^2 (1 - s/2) saturate(x (1 - s/2) + s/2), x = saturate(N.L), s = _SubdermisColor (D(0, s) = the
//   floor 0.125 s (2 - s) found on the sphere); sheen strength = shaped(f x _SpecInt), shaped(v) = 0.922444 v + 0.077556 sqrt(v),
//   f = 0.05 + 0.95 ((1-F)^2 + 2F(1-F) x + F^2 x^3) with x = 1 - N.V (sheen normal), F = _Fresnel; direct sheen = spec map x that x
//   0.5 (n + 2) / 2pi x N.H^n x min(10 N.L, 1) (diffuse normal); sky reflection = spec map x that x the cube at mip 8 - log2 n;
//   n = 2^(_Shininess (1 - r^2) + r^2), r = 1 - saturate(gloss + _GlossOffset).
float3 VamDiffuseVaM(float3 x, float3 s) { float3 k = 1 - 0.5 * s; float3 h = (x + 1) * 0.5; return 2 * h * h * k * saturate(x * k + 0.5 * s); }
float VamSheenK(float nv)
{
    float x = 1 - saturate(nv), F = _Fresnel;
    float v = (0.05 + 0.95 * ((1 - F) * (1 - F) + 2 * F * (1 - F) * x + F * F * x * x * x)) * max(_SpecInt, 0);
    return 0.922444 * v + 0.077556 * sqrt(v);
}

struct VamSkinSurf { float3 albedo; float3 Ng; float3 NdR; float3 NdG; float3 NdB; float3 Ns; float3 spec; float3 specMap; float gloss; float n; float rough; float curvV; float thin; float thick; float wet; float fx; };

// ---- the skin lighting --------------------------------------------------------
// VaM's skin as measured on stock (sphere sweeps + Scene A), at the lowest cost found:
//  - one normal-map fetch and one tangent frame (the three diffuse normals are the same without the SSS upgrade);
//  - N.L from the formula of the lookup table's flat-skin row (VamTableRow0) instead of three table fetches;
//  - the VaM-like shadow filter (spot: shadow-map coordinates; point: VamCubeCompare with the world-space kernel);
//  - ForwardAdd leaves before any surface work where the light adds nothing: outside its range or cone (VaM gives the skin
//    mesh 10 km bounds, so Unity runs every pixel light's pass over every skin pixel) and where every shadow tap is dark
//    (the whole light term, VaM's constant term included, is x shadow). The texture gradients are taken before the
//    branches (tex2Dgrad), so mip selection is as before;
//  - ForwardBase skips the directional-light and environment blocks when the scene has none.

// Test switch (plugin config Skin.ShadowProbeTaps; 0 = off = all 16 taps always): 4 = take the grid's 4
// corners first, 8 = corners + inner 4 first, and the other taps only where those do not all agree. A straight shadow
// edge always splits the corners, so it is exact for occluders wider than the kernel; a thin occluder (hair strand)
// between the probe taps is missed. NOT yet verified against stock: keep only if the Scene A regions hold.
float _VamPerfShadowProbe;

// one tap of the rotated grid; p = shadow-map coordinate (spot) or the vector from the light to the skin (point)
struct VamTapCtx { float2 cs; float3 p; float3 t1; float3 t2; };
float VamTap(VamTapCtx c, int k)
{
    float2 o = float2(VamGrid[k].x * c.cs.x - VamGrid[k].y * c.cs.y, VamGrid[k].x * c.cs.y + VamGrid[k].y * c.cs.x);
#if defined(SHADOWS_DEPTH) && defined(SPOT)
    return UNITY_SAMPLE_SHADOW(_ShadowMapTexture, float3(c.p.xy + o, c.p.z));
#elif defined(SHADOWS_CUBE)
    return VamCubeCompare(c.p + c.t1 * o.x + c.t2 * o.y);
#else
    return 1;
#endif
}

// VaM-like soft shadow: the 4x4 grid rotated by the world-position hash, full strength. Spot: +-VamKernelUV() of the shadow
// map. Point: a fixed world radius x strength (VamKernelUV() x 4 m), offsets added to the lookup vector, compare by
// VamCubeCompare (v2).
float VamShadow(float3 worldPos)
{
#if defined(SHADOWS_CUBE) || (defined(SHADOWS_DEPTH) && defined(SPOT))
    float a = VamHash(worldPos) * 6.2832;
    VamTapCtx c;
  #if defined(SHADOWS_DEPTH) && defined(SPOT)
    c.cs = float2(cos(a), sin(a)) * VamKernelUV();
    float4 sc = mul(unity_WorldToShadow[0], float4(worldPos, 1));
    c.p = sc.xyz / sc.w; c.t1 = 0; c.t2 = 0;
  #else
    c.cs = float2(cos(a), sin(a)) * (VamKernelUV() * 4); // metres
    c.p = worldPos - _LightPositionRange.xyz;
    float3 dir = normalize(c.p);
    c.t1 = normalize(cross(dir, abs(dir.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0)));
    c.t2 = cross(dir, c.t1);
  #endif
    float s = VamTap(c, 0) + VamTap(c, 1) + VamTap(c, 2) + VamTap(c, 3); // corners
    float n = 4;
    UNITY_BRANCH if (!(_VamPerfShadowProbe > 3.5 && _VamPerfShadowProbe < 5 && (s <= 0 || s >= 3.999)))
    {
        s += VamTap(c, 4) + VamTap(c, 5) + VamTap(c, 6) + VamTap(c, 7); // inner four
        n = 8;
        UNITY_BRANCH if (!(_VamPerfShadowProbe > 7.5 && (s <= 0 || s >= 7.999)))
        {
            s += VamTap(c, 8) + VamTap(c, 9) + VamTap(c, 10) + VamTap(c, 11) + VamTap(c, 12) + VamTap(c, 13) + VamTap(c, 14) + VamTap(c, 15);
            n = 16;
        }
    }
    s /= n;
  #if defined(SHADOWS_CUBE)
    return _LightShadowData.r < 0.999 ? s : 1; // a point light with shadow strength ~0 casts none
  #else
    return s;
  #endif
#else
    return 1;
#endif
}

#if defined(VAMPERF_CONTACT)
#include "VamPerfContact.cginc" // declarations + VamContact (also used by unity/StereoTest)
#endif

#if defined(VAMPERF_PORES)
// pores in the sheen: one pit per cell of a 420-per-uv grid (~0.6-0.7 mm on VaM's 4096 maps), jittered centres, pit radius
// 0.35 cell. Mostly a cavity (less sheen inside the pit: small dark dots in highlights, as on real skin; a test showed that a
// normal tilt alone makes bright sandy sparkles), plus a slight tilt on the pit wall. Faded out where a cell is under ~2
// pixels (no shimmer at distance). Only the sheen gets it, not the diffuse. fade = VamPoresFade (the caller branches on it).
static const float VamPoreFreq = 420;
// pores are ~0.6 mm: full up to 1 m from the eye, faded out by 1.5 m and not computed at all beyond,
// and faded where a cell is under ~2 pixels (no shimmer)
float VamPoresFade(float3 worldPos, float2 dx, float2 dy)
{
    return saturate(3 - 2 * distance(worldPos, _WorldSpaceCameraPos)) * saturate(1.5 - max(length(dx), length(dy)) * VamPoreFreq * 2.5);
}
float3 VamPores(float3 Ns, float3 T, float3 B, bool hasTangents, float2 uv, float fade, out float cavity)
{
    cavity = 0;
    if (!hasTangents) return Ns;
    const float freq = VamPoreFreq;
    float2 p = uv * freq, cell = floor(p), f = p - cell, best = 0;
    float bd = 9;
    for (int y = -1; y <= 1; y++)
        for (int x = -1; x <= 1; x++)
        {
            float2 c = cell + float2(x, y);
            float2 h = frac(sin(float2(dot(c, float2(127.1, 311.7)), dot(c, float2(269.5, 183.3)))) * 43758.5453);
            float2 d = float2(x, y) + 0.1 + 0.8 * h - f;
            float dd = dot(d, d);
            if (dd < bd) { bd = dd; best = d; }
        }
    float dist = sqrt(bd), pit = saturate(1 - dist / 0.35);
    float2 slope = (dist > 1e-4 ? best / dist : float2(0, 0)) * (pit * (1 - pit) * 4);
    cavity = pit * pit * _VamPerfPores * fade * 0.85;
    float2 dn = slope * (_VamPerfPores * fade * 0.2);
    return normalize(Ns + T * dn.x + B * dn.y);
}
#endif

// surface curvature in 1/m from screen-space derivatives (taken before any branch); only the SSS and TRANS upgrades use it
float VamCurvature(VamSkinV2F i)
{
#if defined(VAMPERF_SSS) || defined(VAMPERF_TRANS)
    return length(fwidth(normalize(i.n))) / max(length(fwidth(i.worldPos)), 1e-6);
#else
    return 0;
#endif
}

// tangent-space slope d (normal map xy x bumpiness) -> world normal (a slope above 1 steepens; the normal stays normalized)
float3 VamMapNormal(float3 T, float3 B, float3 Ng, bool hasTangents, float2 d)
{
    return hasTangents ? normalize(T * d.x + B * d.y + Ng * sqrt(saturate(1 - dot(d, d)))) : Ng;
}

// maps fetched with explicit gradients (dx, dy = ddx / ddy of the uv), so this can sit inside a branch; curv = VamCurvature(i)
VamSkinSurf VamSkinSurface(VamSkinV2F i, float2 dx, float2 dy, float curv)
{
    VamSkinSurf s;
#if defined(VAMPERF_CLOTH)
    s.fx = 0; // clothing (VamPerfClothComputeBuff): no skin effect anywhere
#else
    s.fx = _VamPerfEye > 0.5 ? 0 : 1; // skin effects: 1 on skin, 0 on the eyes (VaM's look there)
#endif
    float4 decal = tex2Dgrad(VAM_MAP(_DecalTex));
    // VaM's Diffuse Offset adds to the texture before its colour (v0.8, read from VaM's skin shader; on a test sphere: -0.5 dark, +0.5 x2.45)
#if defined(VAMPERF_CLOTH)
    s.albedo = lerp(tex2Dgrad(VAM_MAP(_MainTex)).rgb * _Color.rgb, decal.rgb, decal.a); // clothing as measured; VaM's skin terms not checked on cloth
#else
    s.albedo = lerp(saturate(tex2Dgrad(VAM_MAP(_MainTex)).rgb + _DiffOffset) * _Color.rgb, decal.rgb, decal.a);
#endif
    s.Ng = normalize(i.n);
    // tangent frame built once: diffuse and sheen normal differ only in VaM's two bumpiness sliders
    float3 nm3 = UnpackNormal(tex2Dgrad(VAM_MAP(_BumpMap)));
#if !defined(VAMPERF_CLOTH) // (VaM's clothing shader we replace has no detail map)
    // VaM's GlossNMDetailCull: a second normal map on its own tiling, normalize(bump + weight x detail), before the bumpiness
    UNITY_BRANCH if (_DetailWeight != 0)
    {
        float2 k = _DetailMap_ST.xy / max(abs(_MainTex_ST.xy), 1e-4) * sign(_MainTex_ST.xy + 1e-9); // i.uv carries _MainTex_ST; VaM's detail uses the raw uv
        nm3 = normalize(nm3 + _DetailWeight * UnpackNormal(tex2Dgrad(_DetailMap, (i.uv - _MainTex_ST.zw) * k + _DetailMap_ST.zw, dx * k, dy * k)));
    }
#endif
    float2 nm = nm3.xy;
    bool hasTangents = dot(i.t.xyz, i.t.xyz) >= 1e-10;
    float3 T = normalize(i.t.xyz - s.Ng * dot(s.Ng, i.t.xyz));
    float3 B = cross(s.Ng, T) * (i.t.w < 0 ? -1 : 1);
    s.Ns = VamMapNormal(T, B, s.Ng, hasTangents, nm * _SpecularBumpiness);
#if defined(VAMPERF_PORES)
    float poreCavity = 0, poreFade = VamPoresFade(i.worldPos, dx, dy) * s.fx;
    UNITY_BRANCH if (poreFade > 0)
        s.Ns = VamPores(s.Ns, T, B, hasTangents, i.uv, poreFade, poreCavity);
#endif
#if defined(VAMPERF_SSS)
    // light scatters under the skin: diffuse normals from blurred normal-map mips per channel, red smoothest (mip bias
    // 4 / 2.5 / 1.5 at slider 1 = the earlier soft look; bias b = gradients x 2^b); the sheen keeps full detail
    float3 g = exp2(_VamPerfSSS * s.fx * float3(4, 2.5, 1.5));
    s.NdR = VamMapNormal(T, B, s.Ng, hasTangents, UnpackNormal(tex2Dgrad(_BumpMap, i.uv, dx * g.r, dy * g.r)).xy * _DiffuseBumpiness);
    s.NdG = VamMapNormal(T, B, s.Ng, hasTangents, UnpackNormal(tex2Dgrad(_BumpMap, i.uv, dx * g.g, dy * g.g)).xy * _DiffuseBumpiness);
    s.NdB = VamMapNormal(T, B, s.Ng, hasTangents, UnpackNormal(tex2Dgrad(_BumpMap, i.uv, dx * g.b, dy * g.b)).xy * _DiffuseBumpiness);
    s.curvV = saturate(curv * _VamPerfCurvToV * _VamPerfSSS) * s.fx;
#else
    s.NdG = VamMapNormal(T, B, s.Ng, hasTangents, nm * _DiffuseBumpiness);
    s.NdR = s.NdG; s.NdB = s.NdG;
    s.curvV = 0;
#endif
#if defined(VAMPERF_TRANS)
    s.thick = i.thick;
    if (i.thick >= 0) // thickness map: thin below ~4 mm, none above ~2 cm (at the tuned thinness 0.45; higher = more counts as thin)
        s.thin = 1 - smoothstep(0.004, 0.02, i.thick * 0.45 / max(_VamPerfTransThin, 0.1));
    else
        s.thin = smoothstep(0.08, 0.5, saturate(curv * _VamPerfCurvToV * _VamPerfTransThin));
    s.thin *= s.fx;
#else
    s.thin = 0;
    s.thick = -1;
#endif
    s.specMap = saturate(tex2Dgrad(VAM_MAP(_SpecTex)).rgb + _SpecOffset) * _SpecColor.rgb; // VaM's sheen: x VamSheenK
#if defined(VAMPERF_PORES)
    s.specMap *= 1 - poreCavity;
#endif
    s.spec = s.specMap * _SpecInt; // the two-lobe upgrade, clothing and the spec probe (as before v0.8)
    s.gloss = saturate(tex2Dgrad(VAM_MAP(_GlossTex)).r + _GlossOffset);
#if defined(VAMPERF_CLOTH)
    s.n = max(exp2(_Shininess) * s.gloss, 0.5); // clothing as measured (white gloss default, n = 2^Shininess)
#else
    float gr = 1 - s.gloss;
    s.n = max(exp2(_Shininess * (1 - gr * gr) + gr * gr), 0.5); // VaM's own (v0.8; was 2^_Shininess x gloss, equal at gloss 1)
#endif
    s.rough = clamp(sqrt(2 / (s.n + 2)), 0.02, 0.9);
    s.wet = 0;
#if !defined(VAMPERF_CLOTH) // sweat / flush are skin only
    UNITY_BRANCH if (_VamPerfLive.y > 0)
    {
        // flush: blood under the skin shows most where the skin is already reddest (cheeks, ears, lips): redder there
        float red = saturate(((s.albedo.r - s.albedo.g) / max(s.albedo.r, 1e-3) - 0.25) * 4);
        s.albedo *= 1 + _VamPerfLive.y * red * float3(0.10, -0.06, -0.07);
    }
    UNITY_BRANCH if (_VamPerfLive.x > 0)
    {
        // sweat: a water film: the skin a little darker, more sheen, plus the film's own sharp reflection (VamSkinLight, IBL)
        s.wet = _VamPerfLive.x;
        s.albedo *= 1 - 0.15 * s.wet;
        s.spec *= 1 + 1.5 * s.wet; s.specMap *= 1 + 1.5 * s.wet;
    }
#endif
    return s;
}

#if defined(VAMPERF_CLOTH)
float _VamPerfClothSheen; // [Cloth] Fabric sheen, 0..1 (our shader is on clothing only while it is above 0)
// fabric sheen: light caught by the fibres at grazing angles, tinted by the cloth. The "Charlie" sheen distribution
// (Estevez & Kulla, "Production Friendly Microfacet Sheen BRDF", SIGGRAPH 2017) with the Neubelt & Pettineo visibility
// (as in Google's Filament), sheen roughness 0.5; colour = sqrt(albedo) (lighter than the cloth, its hue)
float3 VamClothSheen(VamSkinSurf s, float3 L, float3 V)
{
    float3 h = normalize(L + V);
    // the side the viewer sees (VaM lights the inside of clothing with the outside's normal; the sheen is the fibres on the
    // visible side: from inside, a light on the outside gives no direct sheen)
    float3 N = dot(s.NdG, V) < 0 ? -s.NdG : s.NdG;
    float nl = saturate(dot(N, L)), nv = saturate(dot(N, V)), nh = saturate(dot(N, h));
    const float inv = 2; // 1 / roughness
    float D = (2 + inv) * pow(max(1 - nh * nh, 1e-4), 0.5 * inv) / (2 * UNITY_PI);
    float vis = 1 / max(4 * (nl + nv - nl * nv), 1e-3);
    return sqrt(s.albedo) * (2.5 * _VamPerfClothSheen * D * vis * nl); // x 2.5: slider 1 = strong (velvet), ~0.4 subtle (x 1 gave +5-10 levels at 1)
}
#endif

#if defined(VAMPERF_SPEC2)
// Beckmann distribution D(N.H, m) = exp(-tan^2(a) / m^2) / (pi m^2 cos^4(a))
float VamBeckmann(float nh, float m)
{
    float nh2 = max(nh * nh, 1e-4), m2 = m * m;
    return exp((nh2 - 1) / (m2 * nh2)) / (UNITY_PI * m2 * nh2 * nh2);
}
// Kelemen / Szirmay-Kalos specular (Kelemen & Szirmay-Kalos 2001; as used for skin by d'Eon & Luebke, GPU Gems 3 ch. 14):
// D x F / |L + V|^2 x N.L, Schlick Fresnel with skin's F0 = 0.028
float VamKSK(float3 N, float3 L, float3 V, float m)
{
    float3 h = L + V;
    float3 H = normalize(h);
    // |h| = 2 V.H. Fresnel and 1 / |h|^2 both shoot up once the light stands behind the person: with the gain above, a back light burned the rim
    // of the face and arms to pure white (VaM's own start scene). Held at its value for 120 degrees between light and viewer (|h| = 1).
    float hh = max(dot(h, h), 1);
    float F = 0.028 + 0.972 * pow(1 - 0.5 * sqrt(hh), 5);
    return VamBeckmann(saturate(dot(N, H)), m) * F / hh * saturate(dot(N, L));
}
#endif

// what the diffuse lookup table returns on flat skin (row v = 0, bilinear, u = N.L / 2 + 0.5, 128 texels, texel k
// holds max(0, 2k/127 - 1)): N.L x 128/127 with the half-texel toe around N.L = 0
float VamTableRow0(float nl) { return saturate(max(128 * nl, 64 * nl + 0.5) / 127); }

// one light, VaM's own skin response as measured on stock (sphere sweeps, R2 0.98-0.99):
//   since v0.8 VaM's own formulas (VamDiffuseVaM, VamSheenK above; the first sphere fits approximated them), x = N.L (table
//   row 0); everything x falloff x shadow (VaM's constant term is shadowed too). (_DiffOffset: in the albedo, VamSkinSurface.)
float3 VamSkinLight(VamSkinSurf s, float3 L, float3 V, float3 lightColor, float falloff, float shadow)
{
#if defined(VAMPERF_SSS)
    // pre-integrated skin diffuse per channel (lookup over N.L and curvature; row v = 0 is VamTableRow0)
    float3 u = saturate(float3(dot(s.NdR, L), dot(s.NdG, L), dot(s.NdB, L)) * 0.5 + 0.5);
    float3 x = float3(tex2Dlod(_VamPerfSkinLUT, float4(u.r, s.curvV, 0, 0)).r,
                      tex2Dlod(_VamPerfSkinLUT, float4(u.g, s.curvV, 0, 0)).g,
                      tex2Dlod(_VamPerfSkinLUT, float4(u.b, s.curvV, 0, 0)).b);
#else
    float x = VamTableRow0(dot(s.NdG, L));
#endif
    float3 sub = _SubdermisColor.rgb;
    float3 floorC = VamDiffuseVaM(0, sub);        // lights every direction, also the far side
    float3 lit = VamDiffuseVaM(x, sub) - floorC;  // (the red-edge upgrade shadows the two apart)
    float3 h = normalize(L + V);
#if defined(VAMPERF_CLOTH)
    // clothing: VaM's clothing shader as measured on the sphere; the exact terms are read from VaM's skin shader only
    float3 spec = s.spec * (0.089 * (s.n + 2) * pow(saturate(dot(s.Ns, h)), s.n) * VamFresnel(dot(h, V))) * (dot(s.Ng, L) > 0 ? 1 : 0);
#else
    float3 spec = s.specMap * (VamSheenK(dot(s.Ns, V)) * 0.0795775 * (s.n + 2) * pow(saturate(dot(s.Ns, h)), s.n) * min(10 * saturate(dot(s.NdG, L)), 1));
#endif
#if defined(VAMPERF_SPEC2)
    // two Beckmann lobes, equal weight, strength from VaM's spec map (VaM's sliders keep working)
    float3 sp2 = s.spec;
    float spMax = max(sp2.r, max(sp2.g, sp2.b));
    if (_VamPerfSpec2Cap > 0 && spMax > _VamPerfSpec2Cap) sp2 *= _VamPerfSpec2Cap / spMax;
    float3 spec2 = sp2 * (_VamPerfSpec2Gain * 0.5 * (VamKSK(s.Ns, L, V, _VamPerfSpec2M1) + VamKSK(s.Ns, L, V, _VamPerfSpec2M2)));
    spec = lerp(spec, spec2, _VamPerfSpec2 * s.fx);
#endif
    UNITY_BRANCH if (s.wet > 0)
    {
        // the sweat film: water (Schlick F0 0.02), very smooth (normalized Blinn-Phong n = 600) over the skin's own relief
        float fw = 0.02 + 0.98 * pow(1 - saturate(dot(h, V)), 5);
        spec += s.wet * fw * (608 / 25.13) * pow(saturate(dot(s.Ns, h)), 600) * saturate(dot(s.Ns, L));
    }
#if defined(VAMPERF_PROBE)
    spec *= _VamPerfSpecScale;
#endif
#if defined(VAMPERF_REDEDGE)
    // red reaches further into the penumbra (per-channel shadow curve on the lit term)
    float3 shadowRGB = pow(saturate(shadow), lerp(1, float3(0.55, 0.9, 1.0), _VamPerfRedEdges * s.fx));
    float3 col = (s.albedo * (floorC * shadow + lit * shadowRGB) + spec * shadow) * (lightColor * falloff);
#else
    float3 col = (s.albedo * (floorC + lit) + spec) * (lightColor * (falloff * shadow));
#endif
#if defined(VAMPERF_CLOTH)
    UNITY_BRANCH if (_VamPerfClothSheen > 0)
        col += VamClothSheen(s, L, V) * (lightColor * (falloff * shadow));
#endif
#if defined(VAMPERF_TRANS)
    // light through thin parts towards the viewer (Barre-Brisebois & Bouchard): only where the skin faces the viewer and
    // the light is behind it; unshadowed falloff (a thin part's own shadow must not kill its back light)
    float3 Ht = normalize(L + s.Ng * 0.3);
    float backLight = pow(saturate(dot(V, -Ht)), 4) * 2;
    // transmittance through the real thickness (table u = 0..10 mm) when the map is on, else the curvature guess
    float tu = s.thick >= 0 ? saturate(s.thick * 100) : lerp(0.8, 0.15, s.thin);
    float3 transmit = tex2Dlod(_VamPerfSkinTrans, float4(tu, 0.5, 0, 0)).rgb;
    float facing = saturate(dot(s.Ng, V)) * saturate(0.2 - dot(s.Ng, L)) / 1.2;
    col += s.albedo * (backLight * facing * s.thin * 2 * _VamPerfTrans) * transmit * _SubdermisColor.rgb * (lightColor * falloff);
#endif
    return col;
}

#if defined(VAMPERF_BASE)
fixed4 VamFragBase(VamSkinV2F i)
{
    VAM_ALPHA_HIDE // uniform per draw: the whole zone or nothing
    VamSkinSurf s = VamSkinSurface(i, ddx(i.uv), ddy(i.uv), VamCurvature(i));
#if defined(VAMPERF_PROBE)
    if (_VamPerfSkinDebug > 6.5) // calibration probes (float render target, SkinCalibrateAngle)
    {
        if (_VamPerfSkinDebug < 7.5) return float4(i.uv, -1, 1); // blue -1 marks our skin
        if (_VamPerfSkinDebug < 8.5) return float4(s.albedo, 1);
        if (_VamPerfSkinDebug < 9.5) return float4(s.spec, 1);
        if (_VamPerfSkinDebug < 10.5) return float4(s.gloss, s.rough, s.curvV, 1);
        return float4(saturate(s.thick * 50), s.thin, s.thick < 0 ? 1 : 0, 1); // 11: thickness map (r = 0..2 cm, g = counted as thin, b = no map)
    }
#endif
    float3 V = normalize(UnityWorldSpaceViewDir(i.worldPos));
    float3 ambient = i.vlight;
    UNITY_BRANCH if (_ExposureIBL.x != 0) // environment light like VaM's own skin: Skyshop SH (diffuse)
        ambient += max(0, VamSkySH(s.NdG)) * (_ExposureIBL.x * _UniformOcclusion.x * saturate(1 - _IBLFilter));
    float3 col = s.albedo * ambient;
#if defined(VAMPERF_CLOTH)
    // the fibres catch the surroundings too: a soft rim of the ambient light where the cloth turns away from the viewer
    UNITY_BRANCH if (_VamPerfClothSheen > 0)
        col += sqrt(s.albedo) * ambient * (_VamPerfClothSheen * 1.25 * pow(1 - abs(dot(s.NdG, V)), 3)); // |N.V|: a rim also seen from inside, not a full lift (A1)
#endif
    UNITY_LIGHT_ATTENUATION(atten, i, i.worldPos); // directional: Unity's shadow (its fetch stays outside the branch)
    UNITY_BRANCH if (any(_LightColor0.rgb != 0))
    {
        // atten passed as the SHADOW (falloff 1): identical without keywords; with them a directional light also gets red
        // shadow edges and an unshadowed back light through thin parts
        float3 Ld = normalize(_WorldSpaceLightPos0.xyz);
        float sh = atten;
    #if defined(VAMPERF_CONTACT)
        sh *= VamContact(i.worldPos, _WorldSpaceLightPos0, Ld, s.Ng);
    #endif
        col += VamSkinLight(s, Ld, V, _LightColor0.rgb, 1, sh);
    }
    UNITY_BRANCH if (_ExposureIBL.y != 0) // Skyshop specular cube
    {
    #if defined(VAMPERF_CLOTH)
        float envMip = s.rough * 14; // VaM's rough sheen matched at mip = roughness x 14 (x 7 gave VaM / ours 1.64 at sharpness 3)
    #else
        float envMip = 8 - log2(s.n); // VaM's skin shader (v0.8)
    #endif
    #if defined(VAMPERF_PROBE)
        if (_VamPerfEnvMipScale > 0) envMip = s.rough * _VamPerfEnvMipScale; // calibration sweeps only
    #endif
        // the measured gain x 1.13 at Fresnel 0 (VaM / ours with the a^2.2 decode) dropped with VaM's own cubic decode (v0.8)
        float3 env = VamSkyCube(reflect(-V, s.Ns), envMip) * (_ExposureIBL.y * _UniformOcclusion.y * saturate(1 - _IBLFilter));
    #if defined(VAMPERF_PROBE)
        env *= _VamPerfSpecScale;
    #endif
    #if defined(VAMPERF_CLOTH)
        col += s.spec * VamFresnel(dot(s.Ns, V)) * env;
    #else
        col += s.specMap * VamSheenK(dot(s.Ns, V)) * env;
    #endif
        if (s.wet > 0) // the sweat film reflects the sky sharply
            col += s.wet * (0.02 + 0.98 * pow(1 - saturate(dot(s.Ns, V)), 5)) * VamSkyCube(reflect(-V, s.Ns), 1)
                 * (_ExposureIBL.y * _UniformOcclusion.y * saturate(1 - _IBLFilter));
    }
    return fixed4(col * VamCamExposure(), 1);
}
#else
fixed4 VamFragAdd(VamSkinV2F i)
{
    VAM_ALPHA_HIDE // uniform per draw: the whole zone or nothing
#if defined(VAMPERF_PROBE)
    if (_VamPerfSkinDebug > 6.5) return 0; // probes are ForwardBase only
#endif
    float2 dx = ddx(i.uv), dy = ddy(i.uv); // before the branches
    float curv = VamCurvature(i);          // (derivatives too)
    float falloff = VamLightFalloff(i.worldPos);
#if defined(SHADOWS_SCREEN) // a second directional light: Unity's screen-space shadow with its fade, as in VaM's compiled skin and clothing add pass
    float screenShadow = UNITY_SHADOW_ATTENUATION(i, i.worldPos); // (its fetch stays outside the branch)
#endif
    float3 col = 0;
    UNITY_BRANCH if (falloff > 0) // else: outside the light's range or cone
    {
        float shadow = VamShadow(i.worldPos);
    #if defined(SHADOWS_SCREEN)
        shadow = screenShadow;
    #endif
        float3 L = normalize(UnityWorldSpaceLightDir(i.worldPos));
    #if defined(VAMPERF_TRANS)
        // translucency uses the unshadowed falloff, but its back light is 0 where the skin faces the light (dot(Ng, L) >= 0.2):
        // keep the "fully shadowed" exit there
        bool lit = shadow > 0 || dot(normalize(i.n), L) < 0.2;
    #else
        bool lit = shadow > 0;    // else: fully shadowed
    #endif
        UNITY_BRANCH if (lit)
        {
            VamSkinSurf s = VamSkinSurface(i, dx, dy, curv);
            float3 V = normalize(UnityWorldSpaceViewDir(i.worldPos));
        #if defined(VAMPERF_CONTACT)
            if (shadow > 0) shadow *= VamContact(i.worldPos, _WorldSpaceLightPos0, L, s.Ng);
        #endif
        #if defined(VAMPERF_TRANS) && (defined(SHADOWS_CUBE) || defined(SHADOWS_DEPTH)) // (a directional light's shadow exists per screen pixel only)
            UNITY_BRANCH if (_VamPerfTransBlock > 0 && s.thin > 0 && dot(s.Ng, L) < 0.2)
                s.thin *= VamShadow(i.worldPos + L * _VamPerfTransBlock);
        #endif
            col = VamSkinLight(s, L, V, _LightColor0.rgb, falloff, shadow);
        }
    }
    return fixed4(col * VamCamExposure(), 0);
}
#endif

#endif
