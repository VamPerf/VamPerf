// cginc revision (Unity 2018.1 recompiles only when this file changes): per-vertex lights on the tessellated zones; second directional light shadowed, clothing maps with their own tiling, translucency block switch; v0.8: honour _AlphaAdjust -1 (Embody head hiding)
// VamPerf skin shader v1 for VaM's GPU-skinned skin (replaces Custom/Subsurface/GlossNMCullComputeBuff). Lighting and
// the fragment programs: VamPerfSkin.cginc (shared with the tessellated twin VamPerfSkinTessComputeBuff.shader).
// Forward rendering like VaM: ForwardBase (ambient, vertex lights, main directional light) + ForwardAdd per pixel light.
// (Edit this file too when only VamPerfSkin.cginc changed: Unity 2018.1 did not recompile on an include-only change.)
// one path (C1 a): the lean code is the only lighting, VAMPERF_PROBE = calibration probes (test only); v1 perf 2: probe-tap switch in the lean shadow filter (off by default); v1 perf 1: lean variant (keyword VAMPERF_LEAN: stock-match alone, early exits in ForwardAdd), _IBLFilter declared; v2 step 2: vertex body in VamSkinVertFrom (shared with the tess domain stage); v2 step 1: fragment programs moved into VamPerfSkin.cginc (VamFragBase / VamFragAdd), output unchanged; calibration round 21: VaM-like kernel x shadow strength; round 20: VaM-like path without own receiver offset; round 19: receiver-plane strength global; round 18: VaM-like shadow filter (shadow-map UV radius); round 17: shadow filter mode + red penumbra as globals; round 16: lift cap + diffuse blur as globals; round 15: light-view taps, lift only below-skin taps; round 14: trims, 2.7 cm shadows, finer rotation; round 13: stock-matching response (VaM sheen rule, VaM diffuse curve + floor + subdermis), 16-tap tangent-plane shadows
Shader "VamPerf/SkinPreIntegratedComputeBuff"
{
    Properties
    {
        _MainTex ("Diffuse (VaM)", 2D) = "white" {}
        _SpecTex ("Specular (VaM)", 2D) = "white" {}
        _GlossTex ("Gloss (VaM)", 2D) = "gray" {}
        _BumpMap ("Normal (VaM)", 2D) = "bump" {}
        _DecalTex ("Decal (VaM)", 2D) = "black" {}
        _DetailMap ("Detail (VaM, GlossNMDetailCull)", 2D) = "bump" {}
        _DetailWeight ("Detail Weight (VaM)", Float) = 0
        _AlphaAdjust ("Alpha Adjust (VaM)", Float) = 0
        _Color ("Diffuse Color (VaM)", Color) = (1,1,1,1)
        _SpecColor ("Specular Color (VaM)", Color) = (1,1,1,1)
        _SubdermisColor ("Subdermis Color (VaM)", Color) = (0.9,0.8,0.73,1)
        _SpecOffset ("Specular Texture Offset (VaM)", Float) = 0
        _SpecInt ("Specular Intensity (VaM)", Float) = 1
        _Shininess ("Specular Sharpness (VaM)", Float) = 6
        _Fresnel ("Specular Fresnel (VaM)", Float) = 0.8
        _GlossOffset ("Gloss Texture Offset (VaM)", Float) = 0.5
        _DiffuseBumpiness ("Diffuse Bumpiness (VaM)", Float) = 0.5
        _SpecularBumpiness ("Specular Bumpiness (VaM)", Float) = 0.5
        _DiffOffset ("Diffuse Offset (VaM)", Float) = 0
        // not used by our lighting, declared so VaM's slider writes are kept while our shader is on: VaM sets a value only
        // if material.HasProperty(name), so a change made meanwhile would be missing after the restore
        _IBLFilter ("Global Illumination Filter (VaM)", Float) = 0
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Back
            CGPROGRAM
            #pragma vertex VamSkinVert
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_fwdbase
            #pragma skip_variants LIGHTMAP_ON DYNAMICLIGHTMAP_ON DIRLIGHTMAP_COMBINED LIGHTMAP_SHADOW_MIXING SHADOWS_SHADOWMASK
            #pragma shader_feature VAMPERF_PROBE
            #pragma multi_compile __ VAMPERF_SSS
            #pragma multi_compile __ VAMPERF_REDEDGE
            #pragma multi_compile __ VAMPERF_TRANS
            #pragma multi_compile __ VAMPERF_SPEC2
            #pragma multi_compile __ VAMPERF_CONTACT
            #pragma multi_compile __ VAMPERF_PORES
            #define VAMPERF_BASE
            #include "VamPerfSkin.cginc"
            fixed4 frag(VamSkinV2F i) : SV_Target { return VamFragBase(i); }
            ENDCG
        }

        Pass
        {
            Tags { "LightMode"="ForwardAdd" }
            Blend One One
            ZWrite Off
            Cull Back
            CGPROGRAM
            #pragma vertex VamSkinVert
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_fwdadd_fullshadows
            #pragma shader_feature VAMPERF_PROBE
            #pragma multi_compile __ VAMPERF_SSS
            #pragma multi_compile __ VAMPERF_REDEDGE
            #pragma multi_compile __ VAMPERF_TRANS
            #pragma multi_compile __ VAMPERF_SPEC2
            #pragma multi_compile __ VAMPERF_CONTACT
            #pragma multi_compile __ VAMPERF_PORES
            #include "VamPerfSkin.cginc"
            fixed4 frag(VamSkinV2F i) : SV_Target { return VamFragAdd(i); }
            ENDCG
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"

            StructuredBuffer<float3> verts;
            StructuredBuffer<float3> normals;

            struct vin { float4 vertex; float3 normal; };
            struct v2f { V2F_SHADOW_CASTER; };

            v2f vert(uint id : SV_VertexID)
            {
                vin v;
                v.vertex = float4(verts[id], 1);
                v.normal = normals[id];
                v2f o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }

            float4 frag(v2f i) : SV_Target { SHADOW_CASTER_FRAGMENT(i) }
            ENDCG
        }
    }
    FallBack Off
}
