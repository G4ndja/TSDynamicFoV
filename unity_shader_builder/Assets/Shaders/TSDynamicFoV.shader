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

        CGINCLUDE
            #include "UnityCG.cginc"

            #define MAX_FOV_SOURCES 12

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            #if defined(FOV_SINGLE_CUBE)
            UNITY_DECLARE_TEXCUBE(_FoVCube);
            UNITY_DECLARE_TEXCUBE(_FoVCoarseCube);
            #define SAMPLE_FOV_CUBE(dir, slice) UNITY_SAMPLE_TEXCUBE_LOD(_FoVCube, dir, 0).r
            #define GATHER_FOV_CUBE(dir, slice) _FoVCube.Gather(sampler_FoVCube, dir)
            #define SAMPLE_FOV_COARSE(dir, slice) UNITY_SAMPLE_TEXCUBE_LOD(_FoVCoarseCube, dir, 0).rgb
            #else
            UNITY_DECLARE_TEXCUBEARRAY(_FoVCubeArray);
            UNITY_DECLARE_TEXCUBEARRAY(_FoVCoarseCubeArray);
            #define SAMPLE_FOV_CUBE(dir, slice) UNITY_SAMPLE_TEXCUBEARRAY_LOD(_FoVCubeArray, float4(dir, slice), 0).r
            #define GATHER_FOV_CUBE(dir, slice) _FoVCubeArray.Gather(sampler_FoVCubeArray, float4(dir, slice))
            #define SAMPLE_FOV_COARSE(dir, slice) UNITY_SAMPLE_TEXCUBEARRAY_LOD(_FoVCoarseCubeArray, float4(dir, slice), 0).rgb
            #endif

            UNITY_DECLARE_TEXCUBE(_FoVScratchCube);
            UNITY_DECLARE_TEXCUBE_SHADOWMAP(_FoVNativeShadowCube);
            sampler2D _FoVNativeMask;
            float4 _FoVNativeSourcePosRange;
            float4 _FoVNativeSourceParams; // x=near, y=far, z=rangeFade, w=selfRevealRadius
            float4 _FoVNativeSourceLivePos; // xyz=liveEye, w=softShadows(1/0)
            float4 _FoVCoarseFaceNormal;
            float4 _FoVCoarseFaceU;
            float4 _FoVCoarseFaceV;
            float _FoVCoarseSize;

            float4x4 _FoVInvProj;
            float4x4 _FoVCamToWorld;
            float4x4 _FoVViewProj;

            int _FoVSourceCount;
            float4 _FoVSourcePosRange[MAX_FOV_SOURCES];
            float4 _FoVSourceParams[MAX_FOV_SOURCES];
            float4 _FoVSourceLivePos[MAX_FOV_SOURCES];

            float _FoVEnabledWeight;
            // Percentages from the active local or GM preset (darkness, saturation loss, cool tint).
            float4 _FoVShadowStyle;

            float _FoVDepthBias;
            float _FoVSlopeBias;
            float _FoVEdgeSoftness;
            float _FoVPcfRadius;
            float _FoVPcssSourceRadius;
            float _FoVCubeSize;
            int _FoVQuality;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 uvDepth : TEXCOORD1;
            };

            float2 CameraDepthUv(float2 uv)
            {
                #if UNITY_UV_STARTS_AT_TOP
                if (_MainTex_TexelSize.y < 0.0)
                    uv.y = 1.0 - uv.y;
                #endif
                return uv;
            }

            v2f vert(appdata_img v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.texcoord.xy;
                o.uvDepth = CameraDepthUv(o.uv);
                return o;
            }

            // Work in squared distance, matching the cubemap encoding. The near and far
            // endpoints of the depth transition stay at the configured world distances.
            float4 EvaluateVisibility(float4 depthSq, float2 comparison)
            {
                float4 t = saturate(1.0 + (depthSq - comparison.x) * comparison.y);
                return t * t * (3.0 - 2.0 * t);
            }

            float SampleVisibility(float3 dir, float slice, float2 comparison)
            {
                float depthSq = SAMPLE_FOV_CUBE(dir, slice);
                return EvaluateVisibility(depthSq.xxxx, comparison).x;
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

            #if defined(SHADER_API_D3D11)
            float4 GatherVisibility(float3 dir, float slice, float2 comparison)
            {
                return EvaluateVisibility(GATHER_FOV_CUBE(dir, slice), comparison);
            }
            #endif

            float FilterVisibility(float3 dir, float slice, float2 comparison)
            {
                float2 facePos;
                float3 normal, u, v;
                GetCubeFaceFrame(dir, facePos, normal, u, v);
                float2 texel = (facePos * 0.5 + 0.5) * _FoVCubeSize - 0.5;
                float stepSize = 2.0 / _FoVCubeSize;
                float3 right = u * stepSize;
                float3 down = v * stepSize;

                // The wider footprint uses consecutive texels from a single face.
                // Near an edge it narrows continuously to the seamless bilinear footprint.
                float2 edge = min(texel, _FoVCubeSize - 1.0 - texel);
                float spread = saturate(_FoVPcfRadius / 0.02) * saturate(min(edge.x, edge.y) - 1.0);
                float filtered;
                [branch]
                if (_FoVQuality < 2 || spread <= 0.0)
                {
                    float2 blend = frac(texel);
                    #if defined(SHADER_API_D3D11)
                        float4 values = GatherVisibility(dir, slice, comparison);
                        float top = lerp(values.w, values.z, blend.x);
                        float bottom = lerp(values.x, values.y, blend.x);
                    #else
                        float2 corner = (floor(texel) + 0.5) * stepSize - 1.0;
                        float3 topLeft = normal + corner.x * u + corner.y * v;
                        float top = lerp(SampleVisibility(topLeft, slice, comparison),
                                         SampleVisibility(topLeft + right, slice, comparison), blend.x);
                        float bottom = lerp(SampleVisibility(topLeft + down, slice, comparison),
                                            SampleVisibility(topLeft + right + down, slice, comparison), blend.x);
                    #endif
                    filtered = lerp(top, bottom, blend.y);
                }
                else
                {
                    float2 centerTexel = floor(texel + 0.5);
                    float2 centerPos = (centerTexel + 0.5) * stepSize - 1.0;
                    float3 center = normal + centerPos.x * u + centerPos.y * v;
                    float2 offset = texel - centerTexel;
                    const float3 neighbor = float3(-1.0, 0.0, 1.0);
                    float radius = 1.0 + 0.5 * spread;
                    float3 wx = max(0.0, radius - abs(neighbor - offset.x));
                    float3 wy = max(0.0, radius - abs(neighbor - offset.y));

                    // The support reaches zero as the nearest texel changes, so the
                    // filtered visibility remains continuous even at sub-texel offsets.
                    #if defined(SHADER_API_D3D11)
                        float3 diagonal = 0.5 * (right + down);
                        float4 upper = GatherVisibility(center - diagonal, slice, comparison);
                        float4 lower = GatherVisibility(center + diagonal, slice, comparison);
                        float3 topRow = float3(upper.w, upper.z, SampleVisibility(center + right - down, slice, comparison));
                        float3 midRow = float3(upper.x, upper.y, lower.z);
                        float3 bottomRow = float3(SampleVisibility(center - right + down, slice, comparison), lower.x, lower.y);
                    #else
                        float3 topRow = float3(SampleVisibility(center - right - down, slice, comparison),
                                               SampleVisibility(center - down, slice, comparison),
                                               SampleVisibility(center + right - down, slice, comparison));
                        float3 midRow = float3(SampleVisibility(center - right, slice, comparison),
                                               SampleVisibility(center, slice, comparison),
                                               SampleVisibility(center + right, slice, comparison));
                        float3 bottomRow = float3(SampleVisibility(center - right + down, slice, comparison),
                                                  SampleVisibility(center + down, slice, comparison),
                                                  SampleVisibility(center + right + down, slice, comparison));
                    #endif
                    float3 rows = float3(dot(topRow, wx), dot(midRow, wx), dot(bottomRow, wx));
                    float normalization = (wx.x + wx.y + wx.z) * (wy.x + wy.y + wy.z);
                    filtered = dot(rows, wy) / normalization;
                }
                return saturate(filtered);
            }

            #if defined(FOV_PCSS)
            #include "FoVPcss.cginc"
            #endif

            sampler2D _FoVMask;
            float4 _FoVMaskSize; // width, height, inverse width, inverse height
            float2 _FoVMaskPhase;
            sampler2D _FoVHistory;
            sampler2D _FoVHistoryOutput;
            float4x4 _FoVPrevViewProjection;
            float4 _FoVPrevViewDepth;
            float2 _FoVHistoryBlend; // frame weight, maximum visibility correction

            bool IsSky(float depth)
            {
                if (unity_OrthoParams.w < 0.5)
                    return Linear01Depth(depth) >= 0.999;
                #if defined(UNITY_REVERSED_Z)
                return depth <= 0.0001;
                #else
                return depth >= 0.9999;
                #endif
            }

            float EyeDepth(float rawDepth)
            {
                if (unity_OrthoParams.w < 0.5)
                    return LinearEyeDepth(rawDepth);
                #if defined(UNITY_REVERSED_Z)
                rawDepth = 1.0 - rawDepth;
                #endif
                return lerp(_ProjectionParams.y, _ProjectionParams.z, rawDepth);
            }

            float3 WorldPosition(float2 uv, float rawDepth)
            {
                float3 viewPos = 0.0;
                if (unity_OrthoParams.w > 0.5)
                {
                    #if defined(UNITY_REVERSED_Z)
                    float z01 = 1.0 - rawDepth;
                    #else
                    float z01 = rawDepth;
                    #endif

                    float4 clipPos = float4(uv * 2.0 - 1.0, z01 * 2.0 - 1.0, 1.0);
                    float4 viewH = mul(_FoVInvProj, clipPos);
                    viewPos = viewH.xyz / viewH.w;
                }
                else
                {
                    float4 clipPos = float4(uv * 2.0 - 1.0, 1.0, 1.0);
                    float4 viewRayH = mul(_FoVInvProj, clipPos);
                    float3 viewRayFar = viewRayH.xyz / viewRayH.w;
                    float eyeDepth = LinearEyeDepth(rawDepth);
                    viewPos = viewRayFar * (eyeDepth / max(1e-5, -viewRayFar.z));
                }

                return mul(_FoVCamToWorld, float4(viewPos, 1.0)).xyz;
            }

            #if defined(FOV_PCSS)
            float ReceiverDepthGradient(float2 uv, float rawDepth, float2 step)
            {
                // Device depth is linear across a triangle in screen space. Fit over
                // a wider span to avoid amplifying depth quantization at grazing angles.
                // The nearer taps reject spans that cross a silhouette or a crease.
                const float span = 8.0;
                float2 minus = uv - step * span;
                float2 plus = uv + step * span;
                float nearMinus = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv - step);
                float nearPlus = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv + step);
                float farMinus = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, minus);
                float farPlus = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, plus);
                float errorMinus = abs(nearMinus - lerp(rawDepth, farMinus, rcp(span)));
                float errorPlus = abs(nearPlus - lerp(rawDepth, farPlus, rcp(span)));
                bool fitMinus = all(minus >= 0.0) && errorMinus <= 1.2e-7 + 0.05 * abs(nearMinus - rawDepth);
                bool fitPlus = all(plus <= 1.0) && errorPlus <= 1.2e-7 + 0.05 * abs(nearPlus - rawDepth);
                float slopeMinus = farMinus - rawDepth;
                float slopePlus = farPlus - rawDepth;
                float slopeMismatch = abs(slopeMinus + slopePlus);
                float slopeTolerance = 2.4e-7 + 0.03 * max(abs(slopeMinus), abs(slopePlus));
                bool useCenteredSpan = fitMinus && fitPlus && slopeMismatch <= slopeTolerance;
                bool useWideSpan = fitMinus || fitPlus;
                bool chooseNearMinus = all(uv - step >= 0.0) &&
                    (any(uv + step > 1.0) || abs(nearMinus - rawDepth) < abs(nearPlus - rawDepth));
                bool useMinus = useWideSpan ? (fitMinus && (!fitPlus || errorMinus <= errorPlus)) : chooseNearMinus;
                float direction = useMinus ? -1.0 : 1.0;
                float offset = useWideSpan ? span : 1.0;
                float neighborDepth = useWideSpan ? (useMinus ? farMinus : farPlus) : (useMinus ? nearMinus : nearPlus);
                if (useCenteredSpan)
                    return (farPlus - farMinus) * (0.5 / span);
                return direction * (neighborDepth - rawDepth) / offset;
            }
            #endif

            float3 ReceiverNormal(float2 uv, float rawDepth)
            {
                #if defined(FOV_PCSS)
                float2 texel = rcp(_MainTex_TexelSize.zw);
                float2 gradient = float2(ReceiverDepthGradient(uv, rawDepth, float2(texel.x, 0.0)),
                                         ReceiverDepthGradient(uv, rawDepth, float2(0.0, texel.y))) / texel;
                #if defined(UNITY_REVERSED_Z)
                gradient = -gradient;
                rawDepth = 1.0 - rawDepth;
                #endif
                // Device depth is affine on a projected triangle. Transform
                // the clip-space plane instead of reconstructing its neighbors.
                float planeOffset = dot(gradient, uv * 2.0 - 1.0) - (rawDepth * 2.0 - 1.0);
                float3 surface = mul(float4(-gradient, 1.0, planeOffset), _FoVViewProj).xyz;
                return surface * rsqrt(max(dot(surface, surface), 1e-24));
                #else
                return 0.0;
                #endif
            }

            float Visibility(float3 worldPos, float2 depthUv, float rawDepth)
            {
                float combinedVis = 0.0;
                #if defined(FOV_PCSS)
                bool hasNormal = false;
                float3 receiverNormal = 0.0;
                #endif

                [loop]
                for (int idx = 0; idx < MAX_FOV_SOURCES; idx++)
                {
                    if (idx >= _FoVSourceCount)
                        break;

                    float4 posRange = _FoVSourcePosRange[idx];
                    float4 srcParams = _FoVSourceParams[idx];
                    float4 livePos = _FoVSourceLivePos[idx];

                    float3 eyePos = posRange.xyz;
                    float3 selfCenter = livePos.w > 0.5 ? livePos.xyz : eyePos;
                    float maxRange = max(0.5, posRange.w);
                    float slice = srcParams.x;
                    float rangeFade = max(0.05, srcParams.y);
                    float selfRadius = max(0.0, srcParams.z);
                    float weight = saturate(srcParams.w);

                    if (weight <= 0.001)
                        continue;

                    if (selfRadius > 0.0)
                    {
                        float liveDist = length(worldPos - selfCenter);
                        if (liveDist <= selfRadius)
                        {
                            float liveRangeVis = 1.0 - smoothstep(max(0.0, maxRange - rangeFade), maxRange, liveDist);
                            combinedVis = max(combinedVis, liveRangeVis * weight);
                            if (combinedVis >= 0.999)
                                break;
                            if (livePos.w <= 0.5)
                                continue;
                        }
                    }

                    float3 delta = worldPos - eyePos;
                    float dist = length(delta);

                    float rangeVis = 1.0 - smoothstep(max(0.0, maxRange - rangeFade), maxRange, dist);
                    if (rangeVis <= 0.001)
                        continue;

                    #if defined(FOV_PCSS)
                    if (!hasNormal)
                    {
                        receiverNormal = ReceiverNormal(depthUv, rawDepth);
                        hasNormal = true;
                    }
                    float losVis = PcssVisibility(delta, dist, slice, receiverNormal);
                    #else
                    float bias = _FoVDepthBias + dist * _FoVSlopeBias;
                    float farDepth = max(0.0, dist - bias);
                    float nearDepth = max(0.0, farDepth - max(0.01, _FoVEdgeSoftness));
                    float farSq = farDepth * farDepth;
                    float2 comparison = float2(farSq, rcp(max(1e-6, farSq - nearDepth * nearDepth)));
                    float losVis;
                    [branch]
                    if (_FoVQuality <= 0)
                        losVis = SampleVisibility(delta, slice, comparison);
                    else
                        losVis = FilterVisibility(delta, slice, comparison);
                    #endif

                    float vis = losVis * rangeVis * weight;
                    combinedVis = max(combinedVis, vis);
                    if (combinedVis >= 0.999)
                        break;
                }

                return saturate(combinedVis);
            }

            float4 Shade(float4 sceneColor, float combinedVis)
            {
                float shadowFactor = (1.0 - saturate(combinedVis)) * saturate(_FoVEnabledWeight);
                float brightness = 1.0 - _FoVShadowStyle.x;
                if (brightness <= 0.0)
                    return float4(sceneColor.rgb * (1.0 - shadowFactor), sceneColor.a);
                float luma = dot(sceneColor.rgb, float3(0.2126, 0.7152, 0.0722));
                float3 shade = lerp(sceneColor.rgb, luma.xxx, _FoVShadowStyle.y);
                shade *= lerp(float3(1, 1, 1), float3(0.70, 0.90, 1.12), _FoVShadowStyle.z);
                return float4(lerp(sceneColor.rgb, shade * brightness, shadowFactor), sceneColor.a);
            }

            float4 frag(v2f i) : SV_Target
            {
                float4 sceneColor = tex2D(_MainTex, i.uv);
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uvDepth);
                if (IsSky(depth) || _FoVEnabledWeight <= 0.0001 || _FoVSourceCount <= 0)
                    return sceneColor;
                float3 world = WorldPosition(i.uvDepth, depth);
                return Shade(sceneColor, Visibility(world, i.uvDepth, depth));
            }

            float2 fragMask(v2f i) : SV_Target
            {
                // Use the same full-resolution pixel for depth and for the camera ray.
                // A mask texel centered between two depth texels can otherwise sample
                // one triangle's depth and reconstruct a position on the other.
                float2 cell = floor(i.uv * _FoVMaskSize.xy);
                float2 pixel = min(2.0 * cell + _FoVMaskPhase, _MainTex_TexelSize.zw - 1.0);
                float2 uv = (pixel + 0.5) / _MainTex_TexelSize.zw;
                float2 depthUv = CameraDepthUv(uv);
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, depthUv);
                if (IsSky(depth))
                    return float2(1.0, 0.0);
                float3 world = WorldPosition(depthUv, depth);
                return float2(Visibility(world, depthUv, depth), EyeDepth(depth));
            }

            float ResolveHalf(v2f i, float rawDepth, float depth, float slope, float3 world)
            {
                float2 pos = (i.uv * _MainTex_TexelSize.zw - 0.5 - _FoVMaskPhase) * 0.5;
                float2 baseUv = (floor(pos) + 0.5) * _FoVMaskSize.zw;
                float2 step = _FoVMaskSize.zw;
                float2 a = tex2Dlod(_FoVMask, float4(baseUv, 0, 0)).rg;
                float2 b = tex2Dlod(_FoVMask, float4(baseUv + float2(step.x, 0), 0, 0)).rg;
                float2 c = tex2Dlod(_FoVMask, float4(baseUv + float2(0, step.y), 0, 0)).rg;
                float2 d = tex2Dlod(_FoVMask, float4(baseUv + step, 0, 0)).rg;
                float2 f = frac(pos);
                float4 weights = float4(1.0-f.x, f.x, 1.0-f.x, f.x) *
                                 float4(1.0-f.y, 1.0-f.y, f.y, f.y);
                float4 depths = float4(a.y, b.y, c.y, d.y);
                float tolerance = 0.012 + depth * 0.001 + min(0.10, 2.0 * slope);
                weights *= saturate(1.0 - abs(depths - depth) / tolerance) * float4(depths > 0.0);
                float total = dot(weights, 1.0);
                float lo = min(min(a.x, b.x), min(c.x, d.x));
                float hi = max(max(a.x, b.x), max(c.x, d.x));
                // Blend smoothly into full-resolution evaluation at depth breaks and
                // sharp contacts. A hard switch makes those pixels flicker in motion.
                float confidence = smoothstep(0.20, 0.50, total) * (1.0 - smoothstep(0.58, 0.76, hi - lo));
                float filtered = dot(weights, float4(a.x, b.x, c.x, d.x)) / max(total, 1e-5);
                [branch]
                if (confidence < 1.0)
                {
                    filtered = lerp(Visibility(world, i.uvDepth, rawDepth), filtered, confidence);
                }
                return filtered;
            }

            float4 fragResolve(v2f i) : SV_Target
            {
                float4 sceneColor = tex2D(_MainTex, i.uv);
                float raw = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uvDepth);
                float depth = EyeDepth(raw);
                float slope = abs(ddx(depth)) + abs(ddy(depth));
                if (IsSky(raw))
                    return sceneColor;
                float3 world = WorldPosition(i.uvDepth, raw);
                return Shade(sceneColor, ResolveHalf(i, raw, depth, slope, world));
            }

            float AccumulateHistory(float current, float3 world)
            {
                if (_FoVHistoryBlend.x <= 0.0)
                    return current;

                float4 previousClip = mul(_FoVPrevViewProjection, float4(world, 1.0));
                float previousDepth = dot(_FoVPrevViewDepth, float4(world, 1.0));
                if (previousClip.w <= 0.0 || previousDepth <= 0.0)
                    return current;

                float2 previousUv = CameraDepthUv(previousClip.xy / previousClip.w * 0.5 + 0.5);
                if (any(previousUv < 0.0) || any(previousUv >= 1.0))
                    return current;

                // Depth validation is per tap so foreground and background can never
                // mix merely because their bilinear interpolation matches the depth.
                float2 pos = previousUv * _MainTex_TexelSize.zw - 0.5;
                float2 texel = rcp(_MainTex_TexelSize.zw);
                float2 corner = (floor(pos) + 0.5) * texel;
                float2 a = tex2Dlod(_FoVHistory, float4(corner, 0, 0)).rg;
                float2 b = tex2Dlod(_FoVHistory, float4(corner + float2(texel.x, 0), 0, 0)).rg;
                float2 c = tex2Dlod(_FoVHistory, float4(corner + float2(0, texel.y), 0, 0)).rg;
                float2 d = tex2Dlod(_FoVHistory, float4(corner + texel, 0, 0)).rg;
                float2 f = frac(pos);
                float4 weights = float4(1.0-f.x, f.x, 1.0-f.x, f.x) *
                                 float4(1.0-f.y, 1.0-f.y, f.y, f.y);
                float4 depths = float4(a.y, b.y, c.y, d.y);
                float tolerance = 0.022 + previousDepth * 0.0015;
                weights *= saturate(1.0 - abs(depths - previousDepth) / tolerance) * float4(depths > 0.0);
                float total = dot(weights, 1.0);
                float history = dot(weights, float4(a.x, b.x, c.x, d.x)) / max(total, 1e-5);
                float correction = clamp(history - current, -_FoVHistoryBlend.y, _FoVHistoryBlend.y);
                return saturate(current + correction * _FoVHistoryBlend.x * smoothstep(0.1, 0.55, total));
            }

            float2 fragHistory(v2f i) : SV_Target
            {
                float raw = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uvDepth);
                float depth = EyeDepth(raw);
                float slope = abs(ddx(depth)) + abs(ddy(depth));
                if (IsSky(raw))
                    return float2(1.0, 0.0);

                float3 world = WorldPosition(i.uvDepth, raw);
                float visibility;
                [branch]
                if (_FoVMaskSize.x > 0.0)
                    visibility = ResolveHalf(i, raw, depth, slope, world);
                else
                    visibility = Visibility(world, i.uvDepth, raw);
                return float2(AccumulateHistory(visibility, world), depth);
            }

            float4 fragComposite(v2f i) : SV_Target
            {
                return Shade(tex2D(_MainTex, i.uv), tex2D(_FoVHistoryOutput, i.uv).r);
            }

            // Downsample an 8x8 block of fine cubemap texels into exact (minDepthSq, maxDepthSq, maxObstacleY, 0).
            float4 fragCoarseCube(v2f i) : SV_Target
            {
                float2 coarseCell = floor(i.pos.xy);
                #if !UNITY_UV_STARTS_AT_TOP
                coarseCell.y = _FoVCoarseSize - 1.0 - coarseCell.y;
                #endif
                coarseCell = clamp(coarseCell, 0.0, _FoVCoarseSize - 1.0);
                float2 fineBase = coarseCell * 8.0;
                float fineStep = 2.0 / _FoVCubeSize;
                float3 n = _FoVCoarseFaceNormal.xyz;
                float clearSq = _FoVCoarseFaceNormal.w;
                float3 u = _FoVCoarseFaceU.xyz;
                float3 v = _FoVCoarseFaceV.xyz;
                float minRaw = 1e30;
                float maxRaw = 0.0;
                float maxHitY = -1e30;
                [unroll]
                for (int gy = 0; gy < 4; ++gy)
                {
                    float2 sy = (fineBase.y + 2.0 * gy + float2(0.5, 1.5)) * fineStep - 1.0;
                    [unroll]
                    for (int gx = 0; gx < 4; ++gx)
                    {
                        float2 sx = (fineBase.x + 2.0 * gx + float2(0.5, 1.5)) * fineStep - 1.0;
                        #if defined(SHADER_API_D3D11)
                        float3 dir = n + u * ((sx.x + sx.y) * 0.5) + v * ((sy.x + sy.y) * 0.5);
                        float4 q = _FoVScratchCube.Gather(sampler_FoVScratchCube, dir).wzxy;
                        minRaw = min(minRaw, min(min(q.x, q.y), min(q.z, q.w)));
                        maxRaw = max(maxRaw, max(max(q.x, q.y), max(q.z, q.w)));
                        if (any(q < clearSq))
                        {
                            float4 invLen = rsqrt(1.0 + (sx * sx).xyxy + (sy * sy).xxyy);
                            float4 vertY = (n.y + (u.y * sx).xyxy + (v.y * sy).xxyy) * invLen;
                            float4 hitY = sqrt(max(0.0, q)) * vertY;
                            hitY = q < clearSq ? hitY : -1e30;
                            maxHitY = max(maxHitY, max(max(hitY.x, hitY.y), max(hitY.z, hitY.w)));
                        }
                        #else
                        [unroll]
                        for (int ty = 0; ty < 2; ++ty)
                        [unroll]
                        for (int tx = 0; tx < 2; ++tx)
                        {
                            float3 tapDir = n + u * sx[tx] + v * sy[ty];
                            float s = UNITY_SAMPLE_TEXCUBE_LOD(_FoVScratchCube, tapDir, 0).r;
                            minRaw = min(minRaw, s);
                            maxRaw = max(maxRaw, s);
                            if (s < clearSq)
                                maxHitY = max(maxHitY, sqrt(max(0.0, s)) * normalize(tapDir).y);
                        }
                        #endif
                    }
                }
                return float4(minRaw, maxRaw, maxHitY, 0.0);
            }

            // Accumulates visibility for one native Unity Point Light shadow cubemap at LightEvent.AfterShadowMap.
            float4 fragNativeAccumulate(v2f i) : SV_Target
            {
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uvDepth);
                if (IsSky(depth))
                    return 1.0;

                float3 worldPos = WorldPosition(i.uvDepth, depth);
                float3 eyePos = _FoVNativeSourcePosRange.xyz;
                float maxRange = max(0.5, _FoVNativeSourcePosRange.w);
                float nearPlane = max(0.01, _FoVNativeSourceParams.x);
                float farPlane = max(nearPlane + 0.1, _FoVNativeSourceParams.y);
                float rangeFade = max(0.05, _FoVNativeSourceParams.z);
                float selfRadius = max(0.0, _FoVNativeSourceParams.w);
                float3 liveEye = _FoVNativeSourceLivePos.xyz;
                bool softShadows = _FoVNativeSourceLivePos.w > 0.5;

                if (selfRadius > 0.0)
                {
                    float liveDist = length(worldPos - liveEye);
                    if (liveDist <= selfRadius)
                    {
                        float liveRangeVis = 1.0 - smoothstep(max(0.0, maxRange - rangeFade), maxRange, liveDist);
                        return saturate(liveRangeVis);
                    }
                }

                float3 vec = worldPos - eyePos;
                float dist = length(vec);
                float rangeVis = 1.0 - smoothstep(max(0.0, maxRange - rangeFade), maxRange, dist);
                if (rangeVis <= 0.001)
                    return 0.0;

                float3 absVec = abs(vec);
                float dominant = max(max(absVec.x, absVec.y), absVec.z);
                float bias = 0.03 + dist * 0.008;
                float biasedDominant = max(nearPlane + 0.0001, dominant - bias);
                float clipZ = farPlane * (biasedDominant - nearPlane) / (biasedDominant * (farPlane - nearPlane));
                #if defined(UNITY_REVERSED_Z)
                clipZ = 1.0 - clipZ;
                #endif
                clipZ = saturate(clipZ);

                float shadowVis;
                if (softShadows)
                {
                    // Tetrahedral + axial 8-tap hardware comparison PCF scaled to angular distance.
                    float spread = dominant * (1.35 / 512.0);
                    float4 s0, s1;
                    s0.x = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3( spread,  spread,  spread), clipZ));
                    s0.y = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3(-spread, -spread,  spread), clipZ));
                    s0.z = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3(-spread,  spread, -spread), clipZ));
                    s0.w = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3( spread, -spread, -spread), clipZ));
                    float inner = spread * 0.5;
                    s1.x = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3( inner, -inner,  inner), clipZ));
                    s1.y = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3(-inner,  inner,  inner), clipZ));
                    s1.z = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3( inner,  inner, -inner), clipZ));
                    s1.w = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec + float3(-inner, -inner, -inner), clipZ));
                    shadowVis = (dot(s0, 0.10) + dot(s1, 0.15));
                }
                else
                {
                    shadowVis = UNITY_SAMPLE_TEXCUBE_SHADOW(_FoVNativeShadowCube, float4(vec, clipZ));
                }

                return saturate(shadowVis * rangeVis);
            }

            float4 fragNativeComposite(v2f i) : SV_Target
            {
                float4 sceneColor = tex2D(_MainTex, i.uv);
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uvDepth);
                if (IsSky(depth) || _FoVEnabledWeight <= 0.0001)
                    return sceneColor;
                float vis = tex2D(_FoVNativeMask, i.uv).r;
                return Shade(sceneColor, vis);
            }
        ENDCG
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 4.5
            #pragma multi_compile_local __ FOV_PCSS
            #pragma multi_compile_local __ FOV_SINGLE_CUBE
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragMask
            #pragma target 4.5
            #pragma multi_compile_local __ FOV_PCSS
            #pragma multi_compile_local __ FOV_SINGLE_CUBE
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragResolve
            #pragma target 4.5
            #pragma multi_compile_local __ FOV_PCSS
            #pragma multi_compile_local __ FOV_SINGLE_CUBE
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragHistory
            #pragma target 4.5
            #pragma multi_compile_local __ FOV_PCSS
            #pragma multi_compile_local __ FOV_SINGLE_CUBE
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragComposite
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragCoarseCube
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            Blend One One
            BlendOp Max
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragNativeAccumulate
            #pragma target 4.5
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragNativeComposite
            #pragma target 4.5
            ENDCG
        }
    }
}
