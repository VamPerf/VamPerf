// cginc revision (Unity 2018.1 recompiles only when this file changes): v0.8: honour _AlphaAdjust -1 (Embody head hiding)
// VamPerf eyes (v0.6): the wet tear film over VaM's own cornea and eye white, drawn ADDED on top of VaM's eye (overlay copy of
// the zone, same skinned buffers). v0.7: ONE pass. Unity did not run the per-light passes of this overlay draw reliably,
// so the plugin hands the film the 4 strongest lights at the Person's eyes before every camera render (_VamPerfEyeLightPos /
// _VamPerfEyeLightCol, falloff and spot cone already in the colour) and this pass sums their catchlights + the sky; no shadow
// (a catchlight sits on the open eye). x _VamPerfEyeWet.
Shader "VamPerf/EyeWetComputeBuff"
{
    SubShader
    {
        // queue 2450: after VaM's cornea (2001) and eye reflection (2400)
        Tags { "RenderType"="Transparent" "Queue"="AlphaTest" "IgnoreProjector"="True" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Blend One One
            ZWrite Off
            Offset -1, -1
            Cull Back
            CGPROGRAM
            #pragma vertex VamEyeVert
            #pragma fragment Frag
            #pragma target 5.0
            #pragma multi_compile_fwdbase
            #include "VamPerfEyes.cginc"
            float4 _VamPerfEyeLightPos[4]; // xyz = position, w = range (0 = directional: xyz = direction to the light)
            float4 _VamPerfEyeLightCol[4]; // linear colour x intensity x falloff at the eyes
            fixed4 Frag(VamEyeV2F i) : SV_Target
            {
                float3 N = VamEyeFilmNormal(i.worldPos, i.n), V = normalize(UnityWorldSpaceViewDir(i.worldPos));
                float3 col = 0;
                [unroll] for (int k = 0; k < 4; k++)
                {
                    float4 p = _VamPerfEyeLightPos[k];
                    float3 c = _VamPerfEyeLightCol[k].rgb;
                    UNITY_BRANCH if (any(c > 0))
                    {
                        bool dirL = p.w <= 0;
                        col += VamEyeGlint(N, dirL ? p.xyz : p.xyz - i.worldPos, V, c, dirL);
                    }
                }
                UNITY_BRANCH if (_ExposureIBL.y != 0) // the sky in the film, as sharp as water
                {
                    float F = 0.02 + 0.98 * pow(1 - saturate(dot(N, V)), 5);
                    col += F * VamEyeSkyCube(reflect(-V, N), 0) * (_ExposureIBL.y * _UniformOcclusion.y);
                }
                if (_VamPerfEyeDebug > 0.5 && _VamPerfEyeDebug < 1.5) return fixed4(0, 0.5, 0, 0); // view 2 is the socket's
                return fixed4(col * (_VamPerfEyeWet * (_ExposureIBL.w > 0 ? _ExposureIBL.w : 1)), 0); // x the camera exposure, as VaM's own eye layers (v0.7)
            }
            ENDCG
        }
    }
}
