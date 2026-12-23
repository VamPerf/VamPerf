// VamPerf SkinShader chain test (NOT a skin shader): proves bundle build -> plugin load -> swap -> restore.
// Draw path = VaM's GPU skinning: VaM binds StructuredBuffers "verts" (float3) and "normals" (float3) on the
// material every frame and draws the skin mesh; the vertex index is the mesh's own vertex index (SV_VertexID).
// Look: the zone's diffuse texture, a fixed fake light and a green tint, so the swap is obvious.
Shader "VamPerf/TestSkinComputeBuff"
{
    Properties
    {
        _MainTex ("Diffuse (VaM)", 2D) = "white" {}
        _Color ("Color (VaM)", Color) = (1,1,1,1)
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Off // chain tests 1-4: the face was a HOLE with Cull Back (eyeballs, mouth and nostril insides visible)
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"

            StructuredBuffer<float3> verts;
            StructuredBuffer<float3> normals;
            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            // no extra material properties: a property we add to VaM's material stays on it after the restore, so our
            // own settings go in global shader values. (Chain tests 1-5 drew nothing because the material's skinning
            // buffer bindings are lost on a shader swap; the plugin makes VaM bind them again. Not a property issue.)
            static const fixed3 kTint = fixed3(0.55, 1, 0.55);

            struct appdata { float2 uv : TEXCOORD0; float3 normal : NORMAL; uint id : SV_VertexID; };
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float3 n : TEXCOORD1; float src : TEXCOORD2; };

            // Diagnostics (chain test 2 was black): normals from VaM's buffer -> green tint; buffer empty, mesh normals
            // used -> blue tint; no valid normal at all -> magenta. Still black -> texture/uv problem.
            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(float4(verts[v.id], 1));
                float3 nb = normals[v.id];
                bool fromBuffer = dot(nb, nb) > 1e-6;
                o.n = UnityObjectToWorldNormal(fromBuffer ? nb : v.normal);
                o.src = fromBuffer ? 1 : 0;
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                return o;
            }

            // winding probe: front-facing triangles green, back-facing red (stripes keep the UV probe as a cross-check)
            fixed4 frag(v2f i, bool front : SV_IsFrontFace) : SV_Target
            {
                if (!(dot(i.n, i.n) > 1e-6)) return fixed4(1, 0, 1, 1);
                float band = floor(fmod(i.pos.y / 40.0, 4.0));
                if (band < 0.5) return fixed4(frac(i.uv), 0, 1);                        // UVs as red/green
                fixed3 albedo = tex2D(_MainTex, i.uv).rgb * _Color.rgb;
                float ndl = saturate(abs(dot(normalize(i.n), normalize(float3(0.3, 0.8, 0.5))))) * 0.6 + 0.4;
                fixed3 tint = front ? fixed3(0.5, 1, 0.5) : fixed3(1, 0.35, 0.35);
                return fixed4(albedo * ndl * tint, 1);
            }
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
