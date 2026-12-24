// Motion vectors for everything VaM draws (hair as ribbons). Output = Unity's convention
// (_CameraMotionVectorsTexture): uv delta now - before inside the eye, no jitter. RT0 = motion (RG16F), RT1 = raw device depth (R32F).
Shader "Hidden/VamPerf/Realism/Motion"
{
    Properties { _MainTex ("", 2D) = "white" {} } // Graphics.Blit hands its source over as the main texture (grey without it)
    SubShader
    {
        // 0: Unity's camera / object motion + the camera depth as the start (full screen, memory row to memory row)
        Pass
        {
            ZTest Always ZWrite On Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"
            sampler2D_float _CameraDepthTexture;
            sampler2D_half _CameraMotionVectorsTexture;
            float4 _VamPerfMotionSize; // x width, y height of the targets
            struct v2f { float4 pos : SV_POSITION; };
            v2f vert(uint id : SV_VertexID)
            {
                v2f o;
                float2 p = float2((id << 1) & 2, id & 2);
                o.pos = float4(p * 2 - 1, UNITY_NEAR_CLIP_VALUE, 1);
                return o;
            }
            struct fo { half2 mv : SV_Target0; float depth : SV_Target1; float z : SV_Depth; };
            fo frag(v2f i)
            {
                float2 uv = i.pos.xy / _VamPerfMotionSize.xy;
                fo o;
                float d = tex2Dlod(_CameraDepthTexture, float4(uv, 0, 0)).r;
                o.mv = tex2Dlod(_CameraMotionVectorsTexture, float4(uv, 0, 0)).rg;
                o.depth = d; o.z = d;
                return o;
            }
            ENDCG
        }

        // 1: a mesh VaM draws from a world-space position buffer (skin incl. soft body, wrapped clothing / hair items)
        Pass
        {
            ZTest LEqual ZWrite On Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile __ UNITY_SINGLE_PASS_STEREO
            #include "UnityCG.cginc"
            StructuredBuffer<float3> verts;
            StructuredBuffer<float3> _VamPerfPrevVerts;
            float _VamPerfHasPrev;
            float4x4 _VamPerfCurVP[2], _VamPerfPrevVP[2]; // per eye, NON-jittered, GL convention (C#)
            struct v2f { float4 pos : SV_POSITION; float4 now : TEXCOORD0; float4 before : TEXCOORD1; };
            v2f vert(uint id : SV_VertexID)
            {
                float3 p = verts[id];
                float3 q = _VamPerfHasPrev > 0.5 ? _VamPerfPrevVerts[id] : p;
                float4 wp = mul(unity_ObjectToWorld, float4(p, 1)), wq = mul(unity_ObjectToWorld, float4(q, 1));
            #if defined(UNITY_SINGLE_PASS_STEREO)
                int eye = unity_StereoEyeIndex;
            #else
                int eye = 0;
            #endif
                v2f o;
                // 5 mm towards the eye: the camera depth holds the tessellated (rounder) skin, the flat mesh behind it failed the depth test in patches
                o.pos = mul(UNITY_MATRIX_VP, float4(wp.xyz + normalize(_WorldSpaceCameraPos - wp.xyz) * 0.005, 1));
                o.now = mul(_VamPerfCurVP[eye], wp);
                o.before = mul(_VamPerfPrevVP[eye], wq);
                return o;
            }
            struct fo { half2 mv : SV_Target0; float depth : SV_Target1; };
            fo frag(v2f i)
            {
                fo o;
                o.mv = (i.now.xy / i.now.w - i.before.xy / i.before.w) * 0.5;
                o.depth = i.pos.z;
                return o;
            }
            ENDCG
        }

        // 2 (drawn after 1): simulated hair as ribbons along VaM's strands (was one 1.2 cm splat per point, which smeared strand
        // tips under DLSS): one camera-facing quad per pair of neighbouring points of a strand (GPUTools' render particles, world space,
        // same RootIndex), the motion interpolated per pixel between the two points, moved 1 cm towards the eye to pass the hair's depth
        Pass
        {
            ZTest LEqual ZWrite On Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma geometry geom
            #pragma fragment frag
            #pragma target 5.0
            #pragma multi_compile __ UNITY_SINGLE_PASS_STEREO
            #include "UnityCG.cginc"
            struct TessP { float3 pos; float3 vel; float3 lightCenter; float3 color; float interp; int root; };
            StructuredBuffer<TessP> _VamPerfHairNow;
            StructuredBuffer<float3> _VamPerfPrevVerts;
            float _VamPerfHasPrev, _VamPerfHairSize; // half width of a ribbon (m)
            uint _VamPerfHairCount;
            float _VamPerfHairMark; // test only: > 0 = the hair pass writes one flat vector (its pixels show as one colour in the debug view)
            float4x4 _VamPerfCurVP[2], _VamPerfPrevVP[2];
            struct v2g { uint id : TEXCOORD0; };
            struct g2f { float4 pos : SV_POSITION; float2 mv : TEXCOORD0; };
            v2g vert(uint id : SV_VertexID) { v2g o; o.id = id; return o; }
            float2 Motion(float3 p, float3 q, int eye)
            {
                float4 a = mul(_VamPerfCurVP[eye], float4(p, 1)), b = mul(_VamPerfPrevVP[eye], float4(q, 1));
                return (a.xy / a.w - b.xy / b.w) * 0.5;
            }
            [maxvertexcount(4)]
            void geom(point v2g v[1], inout TriangleStream<g2f> s)
            {
                uint i = v[0].id;
                if (i + 1 >= _VamPerfHairCount) return;
                TessP A = _VamPerfHairNow[i], B = _VamPerfHairNow[i + 1];
                if (A.root != B.root) return; // the last point of a strand: no ribbon to the next strand's root
                float3 d = B.pos - A.pos; float len = length(d);
                if (len < 1e-6 || len > 0.1) return; // guard: neighbours in the buffer that are not neighbours on a strand
            #if defined(UNITY_SINGLE_PASS_STEREO)
                int eye = unity_StereoEyeIndex;
            #else
                int eye = 0;
            #endif
                float3 qa = _VamPerfHasPrev > 0.5 ? _VamPerfPrevVerts[i] : A.pos, qb = _VamPerfHasPrev > 0.5 ? _VamPerfPrevVerts[i + 1] : B.pos;
                float2 ma = Motion(A.pos, qa, eye), mb = Motion(B.pos, qb, eye);
                float3 toEye = normalize(_WorldSpaceCameraPos - (A.pos + B.pos) * 0.5);
                float3 side = cross(d / len, toEye); float sl = length(side);
                side = (sl > 1e-3 ? side / sl : UNITY_MATRIX_V[0].xyz) * _VamPerfHairSize; // a strand pointing at the eye: the camera's right
                float3 lift = toEye * 0.01;
                g2f o;
                o.mv = ma; o.pos = mul(UNITY_MATRIX_VP, float4(A.pos - side + lift, 1)); s.Append(o);
                o.pos = mul(UNITY_MATRIX_VP, float4(A.pos + side + lift, 1)); s.Append(o);
                o.mv = mb; o.pos = mul(UNITY_MATRIX_VP, float4(B.pos - side + lift, 1)); s.Append(o);
                o.pos = mul(UNITY_MATRIX_VP, float4(B.pos + side + lift, 1)); s.Append(o);
            }
            struct fo { half2 mv : SV_Target0; float depth : SV_Target1; };
            fo frag(g2f i) { fo o; o.mv = _VamPerfHairMark > 0 ? half2(0.02, 0) : i.mv; o.depth = i.pos.z; return o; }
            ENDCG
        }

        // 3: debug view: direction as hue, length as brightness (full at 2 % of the eye per frame) over a dimmed picture
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            #include "VamPerfRealismStereo.cginc"
            sampler2D _MainTex;
            sampler2D_half _VamPerfMotionVectors;
            half3 Hue(float h) { return saturate(abs(frac(h + float3(0, 2.0 / 3, 1.0 / 3)) * 6 - 3) - 1); }
            fixed4 frag(v2f_img i) : SV_Target
            {
                float2 uv = VamFullUV(i.pos, i.uv); // VR: Unity draws the blit once per eye half with uv 0..1 (2 copies per eye)
                half2 mv = tex2D(_VamPerfMotionVectors, uv).rg;
                float len = saturate(length(mv) / 0.02);
                half3 c = Hue(atan2(mv.y, mv.x) / 6.2831853 + 0.5) * len;
                return fixed4(tex2D(_MainTex, uv).rgb * 0.25 + c, 1);
            }
            ENDCG
        }

        // 4: test: last frame's picture (_MainTex) moved by the vectors to where it is now (a right vector field = the current picture)
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            sampler2D_half _VamPerfMotionVectors;
            fixed4 frag(v2f_img i) : SV_Target { return tex2D(_MainTex, i.uv - tex2D(_VamPerfMotionVectors, i.uv).rg); }
            ENDCG
        }
    }
}
