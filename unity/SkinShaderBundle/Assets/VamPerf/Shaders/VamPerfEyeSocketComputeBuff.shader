// cginc revision (Unity 2018.1 recompiles only when this file changes): v0.8: honour _AlphaAdjust -1 (Embody head hiding)
// VamPerf eyes (v0.6): the eye socket's shade on VaM's own eye white, MULTIPLIED onto VaM's eye (overlay copy of the Sclera zone,
// same skinned buffers): darker where the eyeball turns away from the gaze (corners, under the lids), x _VamPerfEyeSocket.
// Eye centres and gaze come from the Person's lEye / rEye bones (set per draw by the plugin).
Shader "VamPerf/EyeSocketComputeBuff"
{
    SubShader
    {
        // queue 2000: right after VaM's eye white (1999), before its cornea film (2001)
        Tags { "RenderType"="Transparent" "Queue"="Geometry" "IgnoreProjector"="True" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Blend DstColor Zero
            ZWrite Off
            Offset -1, -1
            Cull Back
            CGPROGRAM
            #pragma vertex VamEyeVert
            #pragma fragment Frag
            #pragma target 5.0
            #include "VamPerfEyes.cginc"
            fixed4 Frag(VamEyeV2F i) : SV_Target
            {
                // the nearer eye's centre and gaze
                bool left = distance(i.worldPos, _VamPerfEyeL.xyz) < distance(i.worldPos, _VamPerfEyeR.xyz);
                float3 c = left ? _VamPerfEyeL.xyz : _VamPerfEyeR.xyz, g = normalize(left ? _VamPerfEyeFwdL.xyz : _VamPerfEyeFwdR.xyz);
                float away = 1 - dot(normalize(i.worldPos - c), g); // 0 at the iris, ~0.5 at 60 deg from the gaze
                // visible white: ~25-50 deg from the gaze (away 0.1-0.36): the old curve (0.08..0.5) barely touched it
                float shade = 1 - 0.5 * _VamPerfEyeSocket * smoothstep(0.05, 0.35, away);
                if (_VamPerfEyeDebug > 1.5) shade = saturate(1 - away * 2); // check: bright at the iris, darker towards the corners
                else if (_VamPerfEyeDebug > 0.5) shade = 0.3;
                return fixed4(shade.xxx, 1);
            }
            ENDCG
        }
    }
}
