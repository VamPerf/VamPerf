// VamPerf SkinShader v2: tessellation stages of the tessellated twin (VamPerfSkinTessComputeBuff.shader), the same as
// VaM's Custom/Subsurface/GlossNMTessMappedFixedComputeBuff does it (VaM's own shader, read from its property block:
// _Tess "Tessellation" (default 3.35), _TessTex "Tess Mask" (white), _TessPhong "Phong Strengh" (0.75); no displacement;
// a Unity surface shader with built-in tessellation: fractional_odd, triangle_cw, Phong tessellation, the shading normal
// is the interpolated vertex normal). Positions, normals and tangents come from VaM's skinning buffers per control point.
// The including pass declares the buffers verts/normals/tangents and, before including this file:
//   #define VAMTESS_OUT     <the domain stage's output struct>
//   #define VamTessOutput   <a function (float4 vertex, float3 normal, float4 tangent, float2 uv) -> VAMTESS_OUT>
#ifndef VAMPERF_SKIN_TESS_INCLUDED
#define VAMPERF_SKIN_TESS_INCLUDED

#include "Tessellation.cginc"

sampler2D _TessTex;
float _Tess, _TessPhong;

struct VamTessIn { float2 uv : TEXCOORD0; uint id : SV_VertexID; };
struct VamTessCP { float4 vertex : INTERNALTESSPOS; float3 normal : NORMAL; float4 tangent : TANGENT; float2 uv : TEXCOORD0; float thick : TEXCOORD1; float3 vlight : TEXCOORD2; };
// v0.3: the lit passes define VAMTESS_GETTHICK / VAMTESS_SETTHICK (thickness map for translucency, VamPerfSkin.cginc); the
// shadow caster does not (thickness -1, unused)
struct VamTessFactors { float edge[3] : SV_TessFactor; float inside : SV_InsideTessFactor; };

VamTessCP VamTessVert(VamTessIn IN)
{
    VamTessCP o;
    o.vertex = float4(verts[IN.id], 1);
    o.normal = normals[IN.id];
    o.tangent = tangents[IN.id];
    o.uv = IN.uv;
#ifdef VAMTESS_GETTHICK
    o.thick = VAMTESS_GETTHICK(IN.id);
#else
    o.thick = -1;
#endif
#ifdef VAMTESS_GETVLIGHT
    o.vlight = VAMTESS_GETVLIGHT(o.vertex, o.normal);
#else
    o.vlight = 0;
#endif
    return o;
}

// fixed factor x mask per vertex, edges from the two end vertices, inside from all three (Unity's helper)
VamTessFactors VamTessConst(InputPatch<VamTessCP, 3> v)
{
    float3 f = _Tess * float3(tex2Dlod(_TessTex, float4(v[0].uv, 0, 0)).r,
                              tex2Dlod(_TessTex, float4(v[1].uv, 0, 0)).r,
                              tex2Dlod(_TessTex, float4(v[2].uv, 0, 0)).r);
    float4 tf = UnityCalcTriEdgeTessFactors(max(f, 1));
    VamTessFactors o;
    o.edge[0] = tf.x; o.edge[1] = tf.y; o.edge[2] = tf.z; o.inside = tf.w;
    return o;
}

[UNITY_domain("tri")]
[UNITY_partitioning("fractional_odd")]
[UNITY_outputtopology("triangle_cw")]
[UNITY_patchconstantfunc("VamTessConst")]
[UNITY_outputcontrolpoints(3)]
VamTessCP VamTessHull(InputPatch<VamTessCP, 3> v, uint id : SV_OutputControlPointID) { return v[id]; }

[UNITY_domain("tri")]
VAMTESS_OUT VamTessDomain(VamTessFactors tf, const OutputPatch<VamTessCP, 3> vi, float3 bary : SV_DomainLocation)
{
    float4 pos = vi[0].vertex * bary.x + vi[1].vertex * bary.y + vi[2].vertex * bary.z;
    // Phong tessellation: project onto each corner's tangent plane, blend, mix by _TessPhong (Unity's tessphong form)
    float3 pp[3];
    [unroll] for (int i = 0; i < 3; ++i)
        pp[i] = pos.xyz - vi[i].normal * (dot(pos.xyz, vi[i].normal) - dot(vi[i].vertex.xyz, vi[i].normal));
    pos.xyz = _TessPhong * (pp[0] * bary.x + pp[1] * bary.y + pp[2] * bary.z) + (1.0f - _TessPhong) * pos.xyz;
    float3 n = vi[0].normal * bary.x + vi[1].normal * bary.y + vi[2].normal * bary.z;
    float4 t = vi[0].tangent * bary.x + vi[1].tangent * bary.y + vi[2].tangent * bary.z;
    float2 uv = vi[0].uv * bary.x + vi[1].uv * bary.y + vi[2].uv * bary.z;
    VAMTESS_OUT o = VamTessOutput(pos, n, t, uv);
#ifdef VAMTESS_SETTHICK
    VAMTESS_SETTHICK(o, vi[0].thick * bary.x + vi[1].thick * bary.y + vi[2].thick * bary.z)
#endif
#ifdef VAMTESS_SETVLIGHT
    VAMTESS_SETVLIGHT(o, vi[0].vlight * bary.x + vi[1].vlight * bary.y + vi[2].vlight * bary.z)
#endif
    return o;
}

#endif
