// VamPerf eyes (v0.6): overlay draws of VaM's OWN eye meshes (Cornea, Sclera), drawn once more after VaM's draw with the same
// skinned buffers (VaM's DAZSkinV2.DrawMeshGPU binds them per material; the plugin binds the same ones on our overlay copy).
// VaM's eye drawing is untouched; nothing is drawn while the sliders are 0. Clean room: public research (Fresnel / GGX,
// Walter et al. 2007), Unity's built-in includes, VaM's own globals.
#ifndef VAMPERF_EYES_INCLUDED
#define VAMPERF_EYES_INCLUDED

#include "UnityCG.cginc"
#include "AutoLight.cginc"
#include "Lighting.cginc"

StructuredBuffer<float3> verts;
StructuredBuffer<float3> normals;

float _VamPerfEyeWet;      // global, 0..1: tear film glints + sky reflection
float _VamPerfEyeSocket;   // global, 0..1: darker eye white towards the corners / lids
float _VamPerfEyeDebug;    // test only: 1 = wet layer green, socket shade 0.3 everywhere (proves the overlays are drawn); 2 = socket shows the angle from the gaze
float4 _VamPerfEyeL, _VamPerfEyeR;       // per overlay copy (this Person): eyeball centres (lEye / rEye bones), world
float4 _VamPerfEyeFwdL, _VamPerfEyeFwdR; // their gaze (bone forward), world
// v0.7 wet film: per overlay copy, sphere centres the film's normal comes from (cornea domes on the cornea copy, eyeball centres
// on the eye-white copy; VaM's smoothed eye normals are too flat to focus a catchlight); _VamPerfDomeOn 0 = the mesh normal
float4 _VamPerfDomeL, _VamPerfDomeR;
float _VamPerfDomeOn;
float3 VamEyeFilmNormal(float3 worldPos, float3 meshN)
{
    if (_VamPerfDomeOn < 0.5) return normalize(meshN);
    float3 c = distance(worldPos, _VamPerfDomeL.xyz) < distance(worldPos, _VamPerfDomeR.xyz) ? _VamPerfDomeL.xyz : _VamPerfDomeR.xyz;
    float3 n = worldPos - c;
    return dot(n, n) > 1e-12 ? normalize(n) : normalize(meshN);
}

// Marmoset Skyshop globals VaM sets for its own shaders (read only)
samplerCUBE _SpecCubeIBL;
float4 _ExposureIBL;
float4 _UniformOcclusion;
float3 VamEyeSkyCube(float3 dir, float mip) { float4 c = texCUBElod(_SpecCubeIBL, float4(dir, mip)); return c.rgb * dot(float3(0.465336, 25.012255, 49.174381), float3(c.a, c.a * c.a, c.a * c.a * c.a)); } // VaM's own decode (VamPerfSkin.cginc VamSkyCube)

struct VamEyeIn { uint id : SV_VertexID; };
struct VamEyeVertex { float4 vertex; };
struct VamEyeV2F
{
    float4 pos : SV_POSITION;
    float3 worldPos : TEXCOORD0;
    float3 n : TEXCOORD1;
    UNITY_SHADOW_COORDS(2)
};

VamEyeV2F VamEyeVert(VamEyeIn IN)
{
    VamEyeV2F o;
    UNITY_INITIALIZE_OUTPUT(VamEyeV2F, o);
    VamEyeVertex v; // Unity's UNITY_TRANSFER_SHADOW reads v.vertex (spot / point shadow variants)
    v.vertex = float4(verts[IN.id], 1);
    o.pos = UnityObjectToClipPos(v.vertex);
    o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
    o.n = UnityObjectToWorldNormal(normals[IN.id]);
    UNITY_TRANSFER_SHADOW(o, float2(0, 0));
    return o;
}

// the tear film: water on the eye (Schlick F0 0.02), GGX D x F / (4 N.V) x N.L (Walter et al. 2007).
// v0.7: real catchlights have the lamp's shape and size; so each light is a SPHERE of radius _VamPerfEyeLightRadius (m)
// (Karis 2013, "representative point": the point of the sphere nearest the reflected ray, energy normalised by
// (alpha / alpha')^2, alpha' = alpha + radius / (2 distance)); a directional light counts as such a sphere at 10 m.
// toLight = surface -> light centre (directional: its unit direction). Slider 1 = this physical film (no gain factor).
float _VamPerfEyeLightRadius;
float3 VamEyeGlint(float3 N, float3 toLight, float3 V, float3 lightColor, bool directional)
{
    const float alpha = 0.02;                                      // a smooth water film (roughness ~0.14)
    float3 Lc = directional ? toLight * 10 : toLight;
    float dist = max(length(Lc), 1e-3);
    float radius = max(_VamPerfEyeLightRadius, 0);
    float3 R = reflect(-V, N);
    float3 toRay = dot(Lc, R) * R - Lc;
    float3 L = normalize(Lc + toRay * saturate(radius / max(length(toRay), 1e-5)));
    float k = alpha / saturate(alpha + radius / (2 * dist));
    float3 H = normalize(L + V);
    float nl = saturate(dot(N, Lc / dist)), nv = max(dot(N, V), 1e-3), nh = saturate(dot(N, H));
    float a2 = alpha * alpha;
    float d = nh * nh * (a2 - 1) + 1;
    float D = a2 / (UNITY_PI * d * d) * (k * k);
    float F = 0.02 + 0.98 * pow(1 - saturate(dot(V, H)), 5);
    return lightColor * (D * F * nl / (4 * nv));
}

// VaM draws point / spot shadows at full strength whatever the light's shadow strength (calibration)
float VamEyeFullShadow(float s)
{
    float r = _LightShadowData.r;
    return r < 0.999 ? saturate((s - r) / (1 - r)) : 1;
}

#endif
