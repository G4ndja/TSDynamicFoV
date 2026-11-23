Shader "Hidden/TSDynamicFoV/ScreenSpaceFoV"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
    }

    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #include "UnityCG.cginc"

            #define MAX_FOV_SOURCES 12

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            UNITY_DECLARE_TEXCUBEARRAY(_FoVCubeArray);

            float4x4 _FoVInvProj;
            float4x4 _FoVCamToWorld;

            int _FoVSourceCount;
            float4 _FoVSourcePosRange[MAX_FOV_SOURCES];
            float4 _FoVSourceParams[MAX_FOV_SOURCES];

            float _FoVEnabledWeight;
            float _FoVShadowDarkness;
            float _FoVDesaturation;
            float4 _FoVShadowTint;

            float _FoVDepthBias;
            float _FoVSlopeBias;
            float _FoVEdgeSoftness;
            float _FoVPcfRadius;
            float _FoVCubeSize;
            int _FoVQuality;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 uvDepth : TEXCOORD1;
            };

            v2f vert(appdata_img v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.texcoord.xy;
                o.uvDepth = v.texcoord.xy;
                #if UNITY_UV_STARTS_AT_TOP
                if (_MainTex_TexelSize.y < 0.0)
                    o.uvDepth.y = 1.0 - o.uvDepth.y;
                #endif
                return o;
            }


            float SampleTapVisibility(float3 sampleDir, float slice, float dist, float bias, float soft)
            {
                float rawSq = UNITY_SAMPLE_TEXCUBEARRAY_LOD(_FoVCubeArray, float4(sampleDir, slice), 0).r;
                float occDist = sqrt(max(0.0, rawSq));
                float diff = dist - (occDist + bias);
                return 1.0 - smoothstep(0.0, soft, diff);
            }

            // Match the cubemap sampler's face axes and top-left UV origin.
            void GetCubeFaceFrame(float3 dir, out float2 facePos, out float3 normal, out float3 u, out float3 v)
            {
                float3 magnitude = abs(dir);
                if (magnitude.z >= max(magnitude.x, magnitude.y))
                {
                    float side = dir.z >= 0.0 ? 1.0 : -1.0;
                    facePos = float2(side * dir.x, -dir.y) / magnitude.z;
                    normal = float3(0.0, 0.0, side);
                    u = float3(side, 0.0, 0.0);
                    v = float3(0.0, -1.0, 0.0);
                }
                else if (magnitude.y >= magnitude.x)
                {
                    float side = dir.y >= 0.0 ? 1.0 : -1.0;
                    facePos = float2(dir.x, side * dir.z) / magnitude.y;
                    normal = float3(0.0, side, 0.0);
                    u = float3(1.0, 0.0, 0.0);
                    v = float3(0.0, 0.0, side);
                }
                else
                {
                    float side = dir.x >= 0.0 ? 1.0 : -1.0;
                    facePos = float2(-side * dir.z, -dir.y) / magnitude.x;
                    normal = float3(side, 0.0, 0.0);
                    u = float3(0.0, 0.0, -side);
                    v = float3(0.0, -1.0, 0.0);
                }
            }

            float SampleFilteredTap(float3 dir, float slice, float dist, float bias, float soft)
            {
                float2 facePos;
                float3 normal, u, v;
                GetCubeFaceFrame(dir, facePos, normal, u, v);
                float2 texel = (facePos * 0.5 + 0.5) * _FoVCubeSize - 0.5;
                float2 blend = frac(texel);

                // Compare each depth first. Interpolating raw depths across a wall edge leaks light.
                #if defined(SHADER_API_D3D11)
                    float4 depthsSq = _FoVCubeArray.Gather(sampler_FoVCubeArray, float4(dir, slice));
                    // Gather order is lower left, lower right, upper right, upper left.
                    float4 visibility = 1.0 - smoothstep(0.0, soft, (dist - bias) - sqrt(max(0.0, depthsSq)));
                    float top = lerp(visibility.w, visibility.z, blend.x);
                    float bottom = lerp(visibility.x, visibility.y, blend.x);
                #else
                    float stepSize = 2.0 / _FoVCubeSize;
                    float2 corner = (floor(texel) + 0.5) * stepSize - 1.0;
                    float3 topLeft = normal + corner.x * u + corner.y * v;
                    float3 right = stepSize * u;
                    float3 down = stepSize * v;
                    float top = lerp(SampleTapVisibility(topLeft, slice, dist, bias, soft),
                                     SampleTapVisibility(topLeft + right, slice, dist, bias, soft), blend.x);
                    float bottom = lerp(SampleTapVisibility(topLeft + down, slice, dist, bias, soft),
                                        SampleTapVisibility(topLeft + right + down, slice, dist, bias, soft), blend.x);
                #endif
                return lerp(top, bottom, blend.y);
            }

            fixed4 frag(v2f i) : SV_Target
            {
                fixed4 sceneColor = tex2D(_MainTex, i.uv);

                if (_FoVEnabledWeight <= 0.0001 || _FoVSourceCount <= 0)
                    return sceneColor;

                float rawDepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uvDepth);

                float3 viewPos;
                if (unity_OrthoParams.w > 0.5)
                {
                    #if defined(UNITY_REVERSED_Z)
                    if (rawDepth <= 0.0001)
                        return sceneColor;
                    float z01 = 1.0 - rawDepth;
                    #else
                    if (rawDepth >= 0.9999)
                        return sceneColor;
                    float z01 = rawDepth;
                    #endif

                    float4 clipPos = float4(i.uvDepth * 2.0 - 1.0, z01 * 2.0 - 1.0, 1.0);
                    float4 viewH = mul(_FoVInvProj, clipPos);
                    viewPos = viewH.xyz / viewH.w;
                }
                else
                {
                    if (Linear01Depth(rawDepth) >= 0.999)
                        return sceneColor;

                    float4 clipPos = float4(i.uvDepth * 2.0 - 1.0, 1.0, 1.0);
                    float4 viewRayH = mul(_FoVInvProj, clipPos);
                    float3 viewRayFar = viewRayH.xyz / viewRayH.w;
                    float eyeDepth = LinearEyeDepth(rawDepth);
                    viewPos = viewRayFar * (eyeDepth / max(1e-5, -viewRayFar.z));
                }

                float3 worldPos = mul(_FoVCamToWorld, float4(viewPos, 1.0)).xyz;

                float combinedVis = 0.0;

                [loop]
                for (int idx = 0; idx < MAX_FOV_SOURCES; idx++)
                {
                    if (idx >= _FoVSourceCount)
                        break;

                    float4 posRange = _FoVSourcePosRange[idx];
                    float4 srcParams = _FoVSourceParams[idx];

                    float3 eyePos = posRange.xyz;
                    float maxRange = max(0.5, posRange.w);
                    float slice = srcParams.x;
                    float rangeFade = max(0.05, srcParams.y);
                    float selfRadius = max(0.0, srcParams.z);
                    float weight = saturate(srcParams.w);

                    if (weight <= 0.001)
                        continue;

                    float3 delta = worldPos - eyePos;
                    float dist = length(delta);

                    float rangeVis = 1.0 - smoothstep(max(0.0, maxRange - rangeFade), maxRange, dist);
                    if (rangeVis <= 0.001)
                        continue;

                    if (dist <= selfRadius)
                    {
                        combinedVis = max(combinedVis, rangeVis * weight);
                        if (combinedVis >= 0.999)
                            break;
                        continue;
                    }

                    float3 dir = delta / max(dist, 1e-5);
                    float bias = _FoVDepthBias + dist * _FoVSlopeBias;
                    float soft = max(0.01, _FoVEdgeSoftness);

                    float losVis = 0.0;
                    if (_FoVQuality <= 0)
                    {
                        losVis = SampleTapVisibility(dir, slice, dist, bias, soft);
                    }
                    else
                    {
                        float3 upRef = abs(dir.y) < 0.9999 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
                        float3 tangent = normalize(cross(upRef, dir)) * _FoVPcfRadius;
                        float3 bitangent = cross(dir, tangent);

                        if (_FoVQuality == 1)
                        {
                            losVis = SampleTapVisibility(dir, slice, dist, bias, soft)
                                   + SampleTapVisibility(dir + tangent, slice, dist, bias, soft)
                                   + SampleTapVisibility(dir - tangent, slice, dist, bias, soft)
                                   + SampleTapVisibility(dir + bitangent, slice, dist, bias, soft)
                                   + SampleTapVisibility(dir - bitangent, slice, dist, bias, soft);
                            losVis *= 0.2;
                        }
                        else
                        {
                            tangent *= 0.70710678;
                            bitangent *= 0.70710678;

                            // Separable [1 2 1] tent. Directions depend only on the viewing ray.
                            float center = SampleFilteredTap(dir, slice, dist, bias, soft);
                            float crossVis = SampleFilteredTap(dir + tangent, slice, dist, bias, soft)
                                           + SampleFilteredTap(dir - tangent, slice, dist, bias, soft)
                                           + SampleFilteredTap(dir + bitangent, slice, dist, bias, soft)
                                           + SampleFilteredTap(dir - bitangent, slice, dist, bias, soft);
                            float corners = SampleFilteredTap(dir + tangent + bitangent, slice, dist, bias, soft)
                                          + SampleFilteredTap(dir + tangent - bitangent, slice, dist, bias, soft)
                                          + SampleFilteredTap(dir - tangent + bitangent, slice, dist, bias, soft)
                                          + SampleFilteredTap(dir - tangent - bitangent, slice, dist, bias, soft);
                            losVis = (4.0 * center + 2.0 * crossVis + corners) * (1.0 / 16.0);
                        }
                    }

                    float vis = losVis * rangeVis * weight;
                    combinedVis = max(combinedVis, vis);
                    if (combinedVis >= 0.999)
                        break;
                }

                float shadowFactor = (1.0 - saturate(combinedVis)) * saturate(_FoVEnabledWeight);
                float3 compressed = sceneColor.rgb / (1.0 + max(sceneColor.rgb, 0.0) * 0.5);
                float luma = dot(compressed, float3(0.2126, 0.7152, 0.0722));
                float3 desat = lerp(compressed, luma.xxx, saturate(_FoVDesaturation));
                float3 tinted = lerp(desat, desat * _FoVShadowTint.rgb * 2.0, saturate(_FoVShadowTint.a));
                float brightness = saturate(1.0 - _FoVShadowDarkness);
                float3 shadowed = tinted * brightness;

                return float4(lerp(sceneColor.rgb, shadowed, shadowFactor), sceneColor.a);
            }
            ENDCG
        }
    }
}
