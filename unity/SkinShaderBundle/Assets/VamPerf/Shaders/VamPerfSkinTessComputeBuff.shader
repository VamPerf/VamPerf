// cginc revision (Unity 2018.1 recompiles only when this file changes): per-vertex lights on the tessellated zones; second directional light shadowed, clothing maps with their own tiling, translucency block switch; v0.8: honour _AlphaAdjust -1 (Embody head hiding)
// VamPerf skin shader v2: the tessellated twin of VamPerfSkinComputeBuff.shader, replaces VaM's
// Custom/Subsurface/GlossNMTessMappedFixedComputeBuff (female torso/shoulders/hips/legs/nipples in Scene A). Same matched
// lighting, shadow filter and fragment programs (VamPerfSkin.cginc); tessellation like VaM's (VamPerfSkinTess.cginc).
// (Edit this file too when only an include changed: Unity 2018.1 does not recompile on an include-only change.)
// v2 step 3: first version
Shader "VamPerf/SkinPreIntegratedTessComputeBuff"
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
        _Tess ("Tessellation (VaM)", Float) = 3.35
        _TessTex ("Tess Mask (VaM)", 2D) = "white" {}
        _TessPhong ("Phong Strength (VaM)", Float) = 0.75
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
            #pragma vertex VamTessVert
            #pragma hull VamTessHull
            #pragma domain VamTessDomain
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_fwdbase
            #pragma shader_feature VAMPERF_PROBE
            #pragma multi_compile __ VAMPERF_SSS
            #pragma multi_compile __ VAMPERF_REDEDGE
            #pragma multi_compile __ VAMPERF_TRANS
            #pragma multi_compile __ VAMPERF_SPEC2
            #pragma multi_compile __ VAMPERF_CONTACT
            #pragma multi_compile __ VAMPERF_PORES
            #pragma skip_variants LIGHTMAP_ON DYNAMICLIGHTMAP_ON DIRLIGHTMAP_COMBINED LIGHTMAP_SHADOW_MIXING SHADOWS_SHADOWMASK
            #define VAMPERF_BASE
            #include "VamPerfSkin.cginc"
            #define VAMTESS_OUT VamSkinV2F
            #define VamTessOutput VamSkinVertFrom
            #include "VamPerfSkinTess.cginc"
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
            #pragma vertex VamTessVert
            #pragma hull VamTessHull
            #pragma domain VamTessDomain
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
            #define VAMTESS_OUT VamSkinV2F
            #define VamTessOutput VamSkinVertFrom
            #include "VamPerfSkinTess.cginc"
            fixed4 frag(VamSkinV2F i) : SV_Target { return VamFragAdd(i); }
            ENDCG
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            CGPROGRAM
            #pragma vertex VamTessVert
            #pragma hull VamTessHull
            #pragma domain VamTessDomain
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"

            StructuredBuffer<float3> verts;
            StructuredBuffer<float3> normals;
            StructuredBuffer<float4> tangents;

            struct vin { float4 vertex; float3 normal; };
            struct v2f { V2F_SHADOW_CASTER; };
            v2f VamCasterOut(float4 vertex, float3 normal, float4 tangent, float2 uv)
            {
                vin v;
                v.vertex = vertex;
                v.normal = normal;
                v2f o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }
            #define VAMTESS_OUT v2f
            #define VamTessOutput VamCasterOut
            #include "VamPerfSkinTess.cginc"

            float4 frag(v2f i) : SV_Target { SHADOW_CASTER_FRAGMENT(i) }
            ENDCG
        }
    }
    FallBack Off
}
