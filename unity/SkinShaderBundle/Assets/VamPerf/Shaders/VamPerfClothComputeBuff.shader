// cginc revision (Unity 2018.1 recompiles only when this file changes): per-vertex lights on the tessellated zones; second directional light shadowed, clothing maps with their own tiling, translucency block switch; v0.8: honour _AlphaAdjust -1 (Embody head hiding)
// VamPerf fabric shader for VaM's GPU-skinned clothing (replaces Custom/Subsurface/TransparentGlossNMNoCullSeparateAlphaComputeBuff
// on worn clothing while [Cloth] Fabric sheen > 0; SkinShader's ClothSwap.cs). Lighting = VaM's own clothing response, which the
// test sphere measured equal to its skin response (diffuse 1.00-1.02 at every angle, the same floor; sheen
// n = 2^_Shininess x gloss with a WHITE gloss default, the only difference to the skin twin), so it shares VamPerfSkin.cginc with
// VAMPERF_CLOTH defined: no skin effect, plus the fabric sheen (VamClothSheen). Both sides drawn with the SAME normal, as VaM does (measured:
// seen from behind with the light in front, VaM's clothing is lit almost as from the front: 0.95 vs 1.04; a flipped normal gave 0.43);
// VaM's renderQueue is kept on the material (layered clothing sorts as before).
Shader "VamPerf/ClothComputeBuff"
{
    Properties
    {
        _MainTex ("Diffuse (VaM)", 2D) = "white" {}
        _SpecTex ("Specular (VaM)", 2D) = "white" {}
        _GlossTex ("Gloss (VaM)", 2D) = "white" {}
        _BumpMap ("Normal (VaM)", 2D) = "bump" {}
        _DecalTex ("Decal (VaM)", 2D) = "black" {}
        _AlphaTex ("Alpha (VaM)", 2D) = "white" {}
        _Color ("Diffuse Color (VaM)", Color) = (1,1,1,1)
        _SpecColor ("Specular Color (VaM)", Color) = (1,1,1,1)
        _SubdermisColor ("Subdermis Color (VaM)", Color) = (1,1,1,1)
        _SpecOffset ("Specular Texture Offset (VaM)", Float) = 0
        _SpecInt ("Specular Intensity (VaM)", Float) = 1
        _Shininess ("Specular Sharpness (VaM)", Float) = 4
        _Fresnel ("Specular Fresnel (VaM)", Float) = 0
        _GlossOffset ("Gloss Texture Offset (VaM)", Float) = 0
        _DiffuseBumpiness ("Diffuse Bumpiness (VaM)", Float) = 1
        _SpecularBumpiness ("Specular Bumpiness (VaM)", Float) = 1
        _DiffOffset ("Diffuse Offset (VaM)", Float) = 0
        _AlphaAdjust ("Alpha Adjust (VaM)", Float) = 0
        _Cutoff ("Alpha Cutoff (VaM)", Float) = 0.001
        // not used by our lighting, declared so VaM's slider writes are kept while our shader is on
        _IBLFilter ("Global Illumination Filter (VaM)", Float) = 0
    }
    CGINCLUDE
    sampler2D _AlphaTex; float4 _AlphaTex_ST;
    float _AlphaAdjust, _Cutoff;
    // coverage = VaM's rule, measured (SkinShader [Test] ClothAlphaCheckAfterSeconds: an alpha ramp over black and white):
    // the ALPHA of the alpha map plus Alpha Adjust; the diffuse texture's alpha and the colour's alpha play no part (no alpha map =
    // white = opaque). Fully see-through parts are skipped (no depth, no shadow).
    float VamClothAlpha(float2 uv) // raw uv: the alpha map has its own tile / offset (VAM_MAP in VamPerfSkin.cginc)
    {
        return saturate(tex2D(_AlphaTex, uv * _AlphaTex_ST.xy + _AlphaTex_ST.zw).a + _AlphaAdjust);
    }
    ENDCG
    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Geometry+400" "IgnoreProjector"="True" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Off
            ZWrite On
            Blend SrcAlpha OneMinusSrcAlpha
            ColorMask RGB // VaM's clothing writes no alpha
            CGPROGRAM
            #pragma vertex VamSkinVert
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_fwdbase
            #pragma skip_variants LIGHTMAP_ON DYNAMICLIGHTMAP_ON DIRLIGHTMAP_COMBINED LIGHTMAP_SHADOW_MIXING SHADOWS_SHADOWMASK
            #pragma shader_feature VAMPERF_PROBE
            #define VAMPERF_BASE
            #define VAMPERF_CLOTH
            #include "VamPerfSkin.cginc"
            fixed4 frag(VamSkinV2F i) : SV_Target
            {
                float a = VamClothAlpha(i.uv);
                clip(a - _Cutoff);
                fixed4 c = VamFragBase(i);
                c.a = a;
                return c;
            }
            ENDCG
        }

        Pass
        {
            Tags { "LightMode"="ForwardAdd" }
            Blend SrcAlpha One
            ColorMask RGB
            ZWrite Off
            Cull Off
            CGPROGRAM
            #pragma vertex VamSkinVert
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_fwdadd_fullshadows
            #pragma shader_feature VAMPERF_PROBE
            #define VAMPERF_CLOTH
            #include "VamPerfSkin.cginc"
            fixed4 frag(VamSkinV2F i) : SV_Target
            {
                float a = VamClothAlpha(i.uv);
                clip(a - _Cutoff);
                fixed4 c = VamFragAdd(i);
                c.a = a;
                return c;
            }
            ENDCG
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"

            StructuredBuffer<float3> verts;
            StructuredBuffer<float3> normals;

            struct vin { float4 vertex; float3 normal; };
            struct v2f { V2F_SHADOW_CASTER; float2 uv : TEXCOORD1; };

            v2f vert(uint id : SV_VertexID, float2 uv : TEXCOORD0)
            {
                vin v;
                v.vertex = float4(verts[id], 1);
                v.normal = normals[id];
                v2f o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                o.uv = uv;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                clip(VamClothAlpha(i.uv) - _Cutoff); // see-through parts cast no shadow
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    FallBack Off
}
