Shader "UnityAgent/TestAvatarMonitor" {
    Properties {
        _Remote ("Remote", Float) = 0
        _Body ("Full body", 2D) = "black" {}
        _Face ("Portrait", 2D) = "black" {}
    }
    SubShader {
        Tags { "Queue"="Overlay" "DisableBatching"="True" "RenderType"="Transparent" }
        Pass {
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float _Remote;
            sampler2D _Body, _Face;
            struct Output { float4 pos:SV_POSITION; float2 uv:TEXCOORD0; };
            Output vert(appdata_base v) {
                Output o;
                o.uv = v.texcoord.xy;
                o.pos = float4(o.uv * 2 - 1, 0.5, 1);
                o.pos.y *= _ProjectionParams.x;
                return o;
            }
            fixed4 frag(Output i):SV_Target {
                // Registration marks outside the saved frame distinguish this rig from a normal client view.
                if (i.uv.y < .0125 && i.uv.x < .02)
                    return i.uv.x < .01 ? fixed4(0,1,1,1) :
                        (_Remote > .5 ? fixed4(1,1,0,1) : fixed4(1,0,1,1));
                float2 uv = float2(frac(i.uv.x * 2), i.uv.y);
                return i.uv.x < 0.5 ? tex2D(_Body, uv) : tex2D(_Face, uv);
            }
            ENDCG
        }
    }
}
