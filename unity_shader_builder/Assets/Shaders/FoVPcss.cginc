// A tap across a face boundary must use the actual texel direction on the next face.
float3 PcssSeamTap(float3 ray, float slice, float3 planeNormal)
{
    float2 uv;
    float3 n, u, v;
    GetCubeFaceFrame(ray, uv, n, u, v);
    float2 cell = clamp(floor((uv * 0.5 + 0.5) * _FoVCubeSize), 0.0, _FoVCubeSize - 1.0);
    float2 snapped = (cell + 0.5) * (2.0 / _FoVCubeSize) - 1.0;
    ray = n + u * snapped.x + v * snapped.y;
    float3 unitRay = normalize(ray);
    return float3(SAMPLE_FOV_CUBE(ray, slice),
                  dot(planeNormal, unitRay), unitRay.y);
}

float3 PcssLowSeamTap(float3 ray, float slice, float3 planeNormal)
{
    float2 uv;
    float3 n, u, v;
    GetCubeFaceFrame(ray, uv, n, u, v);
    float2 cell = clamp(floor((uv * 0.5 + 0.5) * _FoVLowSize), 0.0, _FoVLowSize - 1.0);
    float2 snapped = (cell + 0.5) * (2.0 / _FoVLowSize) - 1.0;
    ray = n + u * snapped.x + v * snapped.y;
    float3 unitRay = normalize(ray);
    return float3(SAMPLE_FOV_LOW(ray, slice),
                  dot(planeNormal, unitRay), unitRay.y);
}

float PcssVisibility(float3 delta, float distance, float slice, float2 depthUv, float rawDepth,
                     inout bool hasNormal, inout float3 cachedNormal)
{
    float2 uv = 0.0;
    float3 n = 0.0, u = 0.0, v = 0.0;
    GetCubeFaceFrame(delta, uv, n, u, v);
    float2 texel = (uv * 0.5 + 0.5) * _FoVCubeSize - 0.5;
    float stepSize = 2.0 / _FoVCubeSize;
    float major = max(abs(delta.x), max(abs(delta.y), abs(delta.z)));
    float bias = _FoVDepthBias + min(distance * _FoVSlopeBias, distance / _FoVCubeSize);
    float pixelWidth = major * stepSize;
    float feather = clamp(pixelWidth * 0.5, 0.005, 0.05);
    float radialLimit = max(0.0, distance - bias);
    float farSq = radialLimit * radialLimit;

    bool dualScale = _FoVLowSize > 0.0 && _FoVCubeSize > _FoVLowSize + 0.5;
    float lowStep = dualScale ? (2.0 / _FoVLowSize) : stepSize;
    float lowBias = dualScale ? (_FoVDepthBias + min(distance * _FoVSlopeBias, distance / _FoVLowSize)) : bias;
    float lowRadialLimit = dualScale ? max(0.0, distance - lowBias) : radialLimit;
    float lowFeather = dualScale ? clamp(major * lowStep * 0.5, 0.005, 0.05) : feather;
    float conservativeSolidLimit = min(radialLimit - feather, lowRadialLimit - lowFeather);
    float conservativeMaxBias = max(bias, lowBias);
    float conservativeMaxFeather = max(feather, lowFeather);

    float sourceLerp = saturate((_FoVPcssSourceRadius - 0.10) / 0.40);
    float resScale = clamp(_FoVCubeSize / 512.0, 0.5, 2.0);
    float wideRadius = dualScale
        ? max(3.0, ceil(lerp(3.0, 6.0, sourceLerp) * resScale))
        : max(3.0, ceil(lerp(3.0, 6.0, sourceLerp) * clamp(_FoVCubeSize / 512.0, 0.5, 1.5)));
    float midRadius = dualScale ? 2.0 : clamp(ceil(wideRadius * 0.5), 2.0, wideRadius - 1.0);

    float lowWideRadius = max(3.0, ceil(lerp(3.0, 6.0, sourceLerp) * 0.5));
    float2 lowTexel = (uv * 0.5 + 0.5) * max(1.0, _FoVLowSize) - 0.5;
    float lowScale = dualScale ? (_FoVCubeSize / _FoVLowSize) : 1.0;

    float2 footprintMin = dualScale
        ? (floor(lowTexel) - (lowWideRadius - 1.0)) * lowScale
        : (floor(texel) - (wideRadius - 1.0));
    float2 footprintMax = dualScale
        ? (floor(lowTexel) + lowWideRadius + 1.0) * lowScale - 1.0
        : (footprintMin + 2.0 * wideRadius - 1.0);

    bool hasCoarse = _FoVCoarseSize > 0.0;
    bool crossesSeam = any(footprintMin < 0.0) || any(footprintMax >= _FoVCubeSize);
    float invBlockSpan = _FoVCoarseSize / _FoVCubeSize;
    int2 cMin = int2(0, 0);
    int2 cMax = int2(0, 0);
    float globalMinDepth = 0.0;
    float globalMaxDepth = 1e30;
    float maxActiveHitY = 1e30;
    float globalMinHitY = -1e30;
    bool anyActive = false;
    bool anyAboveFloor = false;

    bool earlyExit = false;
    float earlyExitValue = 1.0;

    // Stage 1: Normal-free L1-cached RGBAHalf coarse lookup BEFORE reconstructing ReceiverNormal!
    [branch]
    if (hasCoarse)
    {
        int coarseMax = max(0, (int)_FoVCoarseSize - 1);
        cMin = clamp(int2(floor(footprintMin * invBlockSpan)), int2(0, 0), int2(coarseMax, coarseMax));
        cMax = clamp(int2(floor(footprintMax * invBlockSpan)), int2(0, 0), int2(coarseMax, coarseMax));
        float coarseStep = 2.0 / _FoVCoarseSize;
        globalMinDepth = 1e30;
        globalMaxDepth = 0.0;
        maxActiveHitY = -1e30;
        globalMinHitY = 1e30;
        [loop]
        for (int cy = cMin.y; cy <= cMax.y; ++cy)
        {
            float csy = (cy + 0.5) * coarseStep - 1.0;
            [loop]
            for (int cx = cMin.x; cx <= cMax.x; ++cx)
            {
                float csx = (cx + 0.5) * coarseStep - 1.0;
                float4 mm = SAMPLE_FOV_COARSE(n + u * csx + v * csy, slice);
                globalMinDepth = min(globalMinDepth, mm.x);
                globalMaxDepth = max(globalMaxDepth, mm.y);
                globalMinHitY = min(globalMinHitY, mm.w);
                if (mm.x < radialLimit)
                {
                    maxActiveHitY = max(maxActiveHitY, mm.z);
                    anyActive = true;
                    if (mm.z - delta.y > 0.065)
                        anyAboveFloor = true;
                }
            }
        }

        if (globalMinDepth >= radialLimit)
        {
            earlyExit = true;
            earlyExitValue = 1.0;
        }
        else
        {
            float universalSolidLimit = max(0.0, conservativeSolidLimit - max(2.0 * pixelWidth, 0.55 * distance));
            if (delta.y < -0.15 && distance > 1.5 && globalMaxDepth <= universalSolidLimit &&
                globalMinHitY - delta.y >= 0.25 && abs(delta.y) > 2.0 * pixelWidth * wideRadius + 0.06)
            {
                earlyExit = true;
                earlyExitValue = 0.0;
            }
        }
    }

    float finalVisibility = earlyExitValue;
    [branch]
    if (!earlyExit)
    {
        if (!hasNormal)
        {
            cachedNormal = ReceiverNormal(depthUv, rawDepth);
            hasNormal = true;
        }
        float3 receiverNormal = cachedNormal;

        float planeHeight = dot(receiverNormal, delta);
        receiverNormal *= planeHeight < 0.0 ? -1.0 : 1.0;
        planeHeight = abs(planeHeight);
        float3 localNormal = float3(dot(receiverNormal, u), dot(receiverNormal, v), dot(receiverNormal, n));
        float ground = smoothstep(0.65, 0.92, abs(receiverNormal.y));
        float floorWeight = smoothstep(0.84, 0.91, abs(receiverNormal.y)) * smoothstep(0.0, 0.10, -delta.y);
        float relief = ground * min(0.045, 0.012 + 0.07 * _FoVDepthBias);
        float correctionLimit = max(2.0 * pixelWidth, distance *
            lerp(0.08, 0.55, ground * smoothstep(0.05, 0.35, planeHeight)));
        float planeTolerance = min(0.04, 0.018 + _FoVDepthBias * 0.03);
        float grazing = 1.0 - smoothstep(pixelWidth * wideRadius, 2.0 * pixelWidth * wideRadius, planeHeight);
        float planeConfidence = grazing * smoothstep(0.035, 0.055, planeHeight);
        float solidDepth = max(0.0, radialLimit - correctionLimit - feather);
        float solidSq = solidDepth * solidDepth;

        bool resolved = false;
        float earlyResult = 1.0;
        bool coarseHasActive = floorWeight >= 0.9999 ? anyAboveFloor : anyActive;

        // Stage 2: Exact normal-aware lit & solid-shadow early-outs
        [branch]
        if (hasCoarse)
        {
            float seamMargin = crossesSeam ? (dualScale ? lowStep : stepSize) : 0.0;
            float sxMin = (footprintMin.x + 0.5) * stepSize - 1.0 - seamMargin;
            float sxMax = (footprintMax.x + 0.5) * stepSize - 1.0 + seamMargin;
            float syMin = (footprintMin.y + 0.5) * stepSize - 1.0 - seamMargin;
            float syMax = (footprintMax.y + 0.5) * stepSize - 1.0 + seamMargin;
            float maxLenSq = 1.0 + max(sxMin * sxMin, sxMax * sxMax) + max(syMin * syMin, syMax * syMax);

            if (!coarseHasActive)
            {
                earlyResult = 1.0;
                resolved = true;
            }
            else if (floorWeight < 1.0 && (floorWeight <= 0.0 || maxActiveHitY - delta.y <= 0.065))
            {
                if (radialLimit - globalMinDepth <= 0.75 * correctionLimit)
                {
                    float minNum = localNormal.z
                        + min(localNormal.x * sxMin, localNormal.x * sxMax)
                        + min(localNormal.y * syMin, localNormal.y * syMax);
                    if (minNum > 0.0 && (globalMinDepth + bias) * (minNum * rsqrt(maxLenSq)) >= planeHeight - relief)
                    {
                        earlyResult = 1.0;
                        resolved = true;
                    }
                }
            }

            if (!resolved && conservativeSolidLimit > 0.0 && globalMaxDepth <= conservativeSolidLimit)
            {
                if (floorWeight >= 0.9999)
                {
                    if (globalMinHitY - delta.y >= 0.085)
                    {
                        earlyResult = 0.0;
                        resolved = true;
                    }
                }
                else if (planeConfidence <= 0.0 && (floorWeight <= 0.0 || globalMinHitY - delta.y >= 0.085))
                {
                    float conservativeSolidDepth = max(0.0, conservativeSolidLimit - correctionLimit);
                    if (globalMaxDepth <= conservativeSolidDepth)
                    {
                        earlyResult = 0.0;
                        resolved = true;
                    }
                    else
                    {
                        float maxNum = localNormal.z
                            + max(localNormal.x * sxMin, localNormal.x * sxMax)
                            + max(localNormal.y * syMin, localNormal.y * syMax);
                        float maxProd = 0.0;
                        if (maxNum > 0.0)
                        {
                            float minSx2 = (sxMin * sxMax > 0.0) ? min(sxMin * sxMin, sxMax * sxMax) : 0.0;
                            float minSy2 = (syMin * syMax > 0.0) ? min(syMin * syMin, syMax * syMax) : 0.0;
                            maxProd = (globalMaxDepth + conservativeMaxBias) * maxNum * rsqrt(1.0 + minSx2 + minSy2);
                        }
                        if (planeHeight - relief - maxProd >= max(0.002, conservativeMaxFeather))
                        {
                            earlyResult = 0.0;
                            resolved = true;
                        }
                    }
                }
            }
        }

        finalVisibility = earlyResult;
        [branch]
        if (!resolved)
        {
            [branch]
            if (dualScale)
            {
                // Stage 3A: O(1) Dual-Scale PCSS for 512 and 1024!
                // 2x2 = 4 Gathers on full-res _FoVCube (razor-sharp 1024 contact & near shadows) +
                // 3x3 = 9 Gathers on 256 _FoVLowCube (butter-smooth wide distant penumbra) = 13 Gathers MAX!
                float2 fineFirst = floor(texel) - 1.0;
                float2 fineOffset = fineFirst - texel;
                float3 coverage = 0.0;
                float3 rejectedCoverage = 0.0;
                float midDepthSum = 0.0;

                [unroll]
                for (int fRow = 0; fRow < 2; ++fRow)
                {
                    float2 fy = float2(0, 1) + fineOffset.y + 2.0 * fRow;
                    float2 wyNear = max(0.0, 1.0 - abs(fy));
                    float2 wyMid = max(0.0, 2.0 - abs(fy));
                    float2 sy = (fineFirst.y + 2.0 * fRow + float2(0.5, 1.5)) * stepSize - 1.0;
                    [unroll]
                    for (int fCol = 0; fCol < 2; ++fCol)
                    {
                        float2 cell = fineFirst + 2.0 * float2(fCol, fRow);
                        float2 sx = (cell.x + float2(0.5, 1.5)) * stepSize - 1.0;
                        float4 raw = 0.0, cosine = 0.0, vertical = 0.0;
                        #if defined(SHADER_API_D3D11)
                        if (all(cell >= 0.0) && all(cell + 1.0 < _FoVCubeSize))
                        {
                            float3 center = n + u * ((sx.x + sx.y) * 0.5) + v * ((sy.x + sy.y) * 0.5);
                            raw = GATHER_FOV_CUBE(center, slice).wzxy;
                            if (all(raw >= farSq))
                                continue;
                            float4 invLen = rsqrt(1.0 + (sx * sx).xyxy + (sy * sy).xxyy);
                            cosine = (localNormal.z + (localNormal.x * sx).xyxy + (localNormal.y * sy).xxyy) * invLen;
                            vertical = (n.y + (u.y * sx).xyxy + (v.y * sy).xxyy) * invLen;
                        }
                        else
                        #endif
                        {
                            [unroll]
                            for (int j = 0; j < 4; ++j)
                            {
                                float3 tap = PcssSeamTap(n + u * sx[j & 1] + v * sy[j >> 1], slice, receiverNormal);
                                raw[j] = tap.x;
                                cosine[j] = tap.y;
                                vertical[j] = tap.z;
                            }
                        }

                        if (any(raw < farSq))
                        {
                            float4 depth = sqrt(max(0.0, raw));
                            float4 gap = radialLimit - depth;
                            float4 radialMask = smoothstep(0.0, feather, gap);
                            float4 mask = radialMask;
                            if (floorWeight < 1.0 && any(raw > solidSq))
                            {
                                float4 planeGap = planeHeight - (depth + bias) * cosine - relief;
                                float4 onPlane = smoothstep(0.0, max(0.002, feather * abs(cosine)), planeGap);
                                float4 distant = smoothstep(0.75 * correctionLimit, correctionLimit, gap);
                                mask = radialMask * max(onPlane, distant);
                            }
                            float2 dx = abs(float2(0, 1) + fineOffset.x + 2.0 * fCol);
                            float2 wxNear = max(0.0, 1.0 - dx);
                            float2 wxMid = max(0.0, 2.0 - dx);
                            float4 nearWeight = wxNear.xyxy * wyNear.xxyy;
                            float4 midWeight = wxMid.xyxy * wyMid.xxyy;
                            float4 rejected = 0.0;
                            if (floorWeight < 1.0 && planeConfidence > 0.0)
                            {
                                float4 planeError = abs(planeHeight - depth * cosine);
                                float4 coplanar = 1.0 - smoothstep(0.5 * planeTolerance, planeTolerance, planeError);
                                rejected = mask * (planeConfidence * coplanar);
                                mask -= rejected;
                            }
                            if (floorWeight > 0.0)
                            {
                                float4 heightAboveFloor = depth * vertical - delta.y;
                                float4 aboveFloor = smoothstep(0.065, 0.085, heightAboveFloor);
                                mask = lerp(mask, radialMask * aboveFloor, floorWeight);
                                rejected = lerp(rejected, radialMask * (1.0 - aboveFloor), floorWeight);
                            }
                            rejectedCoverage.xy += float2(dot(nearWeight, rejected), dot(midWeight, rejected));
                            coverage.xy += float2(dot(nearWeight, mask), dot(midWeight, mask));
                            midDepthSum += dot(midWeight * mask, depth);
                        }
                    }
                }

                bool skipWide = hasCoarse && globalMinDepth > 1e-4 &&
                    (1.0 + _FoVPcssSourceRadius * max(0.0, radialLimit / globalMinDepth - 1.0) / max(pixelWidth, 1e-5)) <= 2.0;

                float wideDepthSum = 0.0;
                if (!skipWide)
                {
                    float lowFarSq = lowRadialLimit * lowRadialLimit;
                    float lowSolidDepth = max(0.0, lowRadialLimit - correctionLimit - lowFeather);
                    float lowSolidSq = lowSolidDepth * lowSolidDepth;
                    float2 lowFirst = floor(lowTexel) - (lowWideRadius - 1.0);
                    float2 lowOffset = lowFirst - lowTexel;

                    [loop]
                    for (int lRow = 0; lRow < (int)lowWideRadius; ++lRow)
                    {
                        float2 ly = float2(0, 1) + lowOffset.y + 2.0 * lRow;
                        float2 wyWide = max(0.0, lowWideRadius - abs(ly));
                        float2 lsy = (lowFirst.y + 2.0 * lRow + float2(0.5, 1.5)) * lowStep - 1.0;
                        [loop]
                        for (int lCol = 0; lCol < (int)lowWideRadius; ++lCol)
                        {
                            float2 lCell = lowFirst + 2.0 * float2(lCol, lRow);
                            float2 lsx = (lCell.x + float2(0.5, 1.5)) * lowStep - 1.0;
                            float4 raw = 0.0, cosine = 0.0, vertical = 0.0;
                            #if defined(SHADER_API_D3D11)
                            if (all(lCell >= 0.0) && all(lCell + 1.0 < _FoVLowSize))
                            {
                                float3 center = n + u * ((lsx.x + lsx.y) * 0.5) + v * ((lsy.x + lsy.y) * 0.5);
                                raw = GATHER_FOV_LOW(center, slice).wzxy;
                                if (all(raw >= lowFarSq))
                                    continue;
                                float4 invLen = rsqrt(1.0 + (lsx * lsx).xyxy + (lsy * lsy).xxyy);
                                cosine = (localNormal.z + (localNormal.x * lsx).xyxy + (localNormal.y * lsy).xxyy) * invLen;
                                vertical = (n.y + (u.y * lsx).xyxy + (v.y * lsy).xxyy) * invLen;
                            }
                            else
                            #endif
                            {
                                [unroll]
                                for (int j = 0; j < 4; ++j)
                                {
                                    float3 tap = PcssLowSeamTap(n + u * lsx[j & 1] + v * lsy[j >> 1], slice, receiverNormal);
                                    raw[j] = tap.x;
                                    cosine[j] = tap.y;
                                    vertical[j] = tap.z;
                                }
                            }

                            float4 depth = sqrt(max(0.0, raw));
                            float4 gap = lowRadialLimit - depth;
                            float4 radialMask = smoothstep(0.0, lowFeather, gap);
                            float4 mask = radialMask;
                            if (floorWeight < 1.0 && any(raw > lowSolidSq))
                            {
                                float4 planeGap = planeHeight - (depth + lowBias) * cosine - relief;
                                float4 onPlane = smoothstep(0.0, max(0.002, lowFeather * abs(cosine)), planeGap);
                                float4 distant = smoothstep(0.75 * correctionLimit, correctionLimit, gap);
                                mask = radialMask * max(onPlane, distant);
                            }
                            float2 ldx = abs(float2(0, 1) + lowOffset.x + 2.0 * lCol);
                            float2 wxWide = max(0.0, lowWideRadius - ldx);
                            float4 wideWeight = wxWide.xyxy * wyWide.xxyy;
                            float4 rejected = 0.0;
                            if (floorWeight < 1.0 && planeConfidence > 0.0)
                            {
                                float4 planeError = abs(planeHeight - depth * cosine);
                                float4 coplanar = 1.0 - smoothstep(0.5 * planeTolerance, planeTolerance, planeError);
                                rejected = mask * (planeConfidence * coplanar);
                                mask -= rejected;
                            }
                            if (floorWeight > 0.0)
                            {
                                float4 heightAboveFloor = depth * vertical - delta.y;
                                float4 aboveFloor = smoothstep(0.065, 0.085, heightAboveFloor);
                                mask = lerp(mask, radialMask * aboveFloor, floorWeight);
                                rejected = lerp(rejected, radialMask * (1.0 - aboveFloor), floorWeight);
                            }
                            rejectedCoverage.z += dot(wideWeight, rejected);
                            float4 wide = wideWeight * mask;
                            coverage.z += dot(wide, 1.0);
                            wideDepthSum += dot(wide, depth);
                        }
                    }
                }

                float activeSum = skipWide ? coverage.y : coverage.z;
                float activeDepthSum = skipWide ? midDepthSum : wideDepthSum;
                if (activeSum <= 0.0 && coverage.y <= 0.0)
                {
                    finalVisibility = 1.0;
                }
                else
                {
                    if (activeSum <= 0.0)
                    {
                        activeSum = coverage.y;
                        activeDepthSum = midDepthSum;
                    }
                    float gapRatio = max(0.0, radialLimit * activeSum / max(1e-6, activeDepthSum) - 1.0);
                    float radius = 1.0 + _FoVPcssSourceRadius * gapRatio / max(pixelWidth, 1e-5);
                    if (skipWide)
                        radius = min(radius, 2.0);
                    float midNorm = 4.0;
                    float lowWideNorm = lowWideRadius * lowWideRadius;
                    float centerEvidence = coverage.x / max(0.001, 1.0 - rejectedCoverage.x);
                    float confidence = smoothstep(0.65, 0.98, centerEvidence) * smoothstep(0.015, 0.10, coverage.x);
                    float3 weight = float3(1.0, midNorm * midNorm, lowWideNorm * lowWideNorm);
                    float3 occlusionAtRadius = saturate(coverage / max(0.001, weight - confidence * rejectedCoverage));
                    float occlusion = lerp(occlusionAtRadius.x, occlusionAtRadius.y, saturate(radius - 1.0));
                    occlusion = lerp(occlusion, occlusionAtRadius.z,
                                     saturate((radius - 2.0) / max(1.0, wideRadius - 2.0)));
                    finalVisibility = saturate(1.0 - occlusion);
                }
            }
            else
            {
                // Stage 3B: Single-scale path for 256 (already only 3x3 = 9 Gathers!)
                float2 first = footprintMin;
                float2 originOffset = first - texel;
                float3 coverage = 0.0;
                float3 rejectedCoverage = 0.0;
                float depthSum = 0.0;

                [loop]
                for (int row = 0; row < (int)wideRadius; ++row)
                {
                    float2 y = float2(0, 1) + originOffset.y + 2.0 * row;
                    float2 wyNear = max(0.0, 1.0 - abs(y));
                    float2 wyMid = max(0.0, midRadius - abs(y));
                    float2 wyWide = max(0.0, wideRadius - abs(y));
                    float2 sy = (first.y + 2.0 * row + float2(0.5, 1.5)) * stepSize - 1.0;
                    [loop]
                    for (int col = 0; col < (int)wideRadius; ++col)
                    {
                        float2 cell = first + 2.0 * float2(col, row);
                        float2 sx = (cell.x + float2(0.5, 1.5)) * stepSize - 1.0;
                        float4 raw = 0.0, cosine = 0.0, vertical = 0.0;
                        #if defined(SHADER_API_D3D11)
                        if (all(cell >= 0.0) && all(cell + 1.0 < _FoVCubeSize))
                        {
                            float3 center = n + u * ((sx.x + sx.y) * 0.5) + v * ((sy.x + sy.y) * 0.5);
                            raw = GATHER_FOV_CUBE(center, slice).wzxy;
                            if (all(raw >= farSq))
                                continue;
                            float4 invLen = rsqrt(1.0 + (sx * sx).xyxy + (sy * sy).xxyy);
                            cosine = (localNormal.z + (localNormal.x * sx).xyxy + (localNormal.y * sy).xxyy) * invLen;
                            vertical = (n.y + (u.y * sx).xyxy + (v.y * sy).xxyy) * invLen;
                        }
                        else
                        #endif
                        {
                            [unroll]
                            for (int j = 0; j < 4; ++j)
                            {
                                float3 tap = PcssSeamTap(n + u * sx[j & 1] + v * sy[j >> 1], slice, receiverNormal);
                                raw[j] = tap.x;
                                cosine[j] = tap.y;
                                vertical[j] = tap.z;
                            }
                        }

                        float4 depth = sqrt(max(0.0, raw));
                        float4 gap = radialLimit - depth;
                        float4 radialMask = smoothstep(0.0, feather, gap);
                        float4 mask = radialMask;
                        if (floorWeight < 1.0 && any(raw > solidSq))
                        {
                            float4 planeGap = planeHeight - (depth + bias) * cosine - relief;
                            float4 onPlane = smoothstep(0.0, max(0.002, feather * abs(cosine)), planeGap);
                            float4 distant = smoothstep(0.75 * correctionLimit, correctionLimit, gap);
                            mask = radialMask * max(onPlane, distant);
                        }
                        float2 dx = abs(float2(0, 1) + originOffset.x + 2.0 * col);
                        float2 wxNear = max(0.0, 1.0 - dx);
                        float2 wxMid = max(0.0, midRadius - dx);
                        float2 wxWide = max(0.0, wideRadius - dx);
                        float4 nearWeight = wxNear.xyxy * wyNear.xxyy;
                        float4 midWeight = wxMid.xyxy * wyMid.xxyy;
                        float4 wideWeight = wxWide.xyxy * wyWide.xxyy;
                        float4 rejected = 0.0;
                        if (floorWeight < 1.0 && planeConfidence > 0.0)
                        {
                            float4 planeError = abs(planeHeight - depth * cosine);
                            float4 coplanar = 1.0 - smoothstep(0.5 * planeTolerance, planeTolerance, planeError);
                            rejected = mask * (planeConfidence * coplanar);
                            mask -= rejected;
                        }
                        if (floorWeight > 0.0)
                        {
                            float4 heightAboveFloor = depth * vertical - delta.y;
                            float4 aboveFloor = smoothstep(0.065, 0.085, heightAboveFloor);
                            mask = lerp(mask, radialMask * aboveFloor, floorWeight);
                            rejected = lerp(rejected, radialMask * (1.0 - aboveFloor), floorWeight);
                        }
                        rejectedCoverage += float3(dot(nearWeight, rejected), dot(midWeight, rejected), dot(wideWeight, rejected));
                        float4 wide = wideWeight * mask;
                        coverage += float3(dot(nearWeight, mask), dot(midWeight, mask), dot(wide, 1.0));
                        depthSum += dot(wide, depth);
                    }
                }

                if (coverage.z <= 0.0)
                {
                    finalVisibility = 1.0;
                }
                else
                {
                    float gapRatio = max(0.0, radialLimit * coverage.z / max(1e-6, depthSum) - 1.0);
                    float radius = 1.0 + _FoVPcssSourceRadius * gapRatio / max(pixelWidth, 1e-5);
                    float midNorm = midRadius * midRadius;
                    float wideNorm = wideRadius * wideRadius;
                    float centerEvidence = coverage.x / max(0.001, 1.0 - rejectedCoverage.x);
                    float confidence = smoothstep(0.65, 0.98, centerEvidence) * smoothstep(0.015, 0.10, coverage.x);
                    float3 weight = float3(1.0, midNorm * midNorm, wideNorm * wideNorm);
                    float3 occlusionAtRadius = saturate(coverage / max(0.001, weight - confidence * rejectedCoverage));
                    float occlusion = lerp(occlusionAtRadius.x, occlusionAtRadius.y,
                                           saturate((radius - 1.0) / max(1.0, midRadius - 1.0)));
                    occlusion = lerp(occlusion, occlusionAtRadius.z,
                                     saturate((radius - midRadius) / max(1.0, wideRadius - midRadius)));
                    finalVisibility = saturate(1.0 - occlusion);
                }
            }
        }
    }
    return finalVisibility;
}
