// A tap across a face boundary must use the actual texel direction on the next face.
float3 PcssSeamTap(float3 ray, float slice, float3 planeNormal)
{
    float2 uv;
    float3 n, u, v;
    GetCubeFaceFrame(ray, uv, n, u, v);
    float2 cell = clamp(floor((uv * 0.5 + 0.5) * _FoVCubeSize), 0.0, _FoVCubeSize - 1.0);
    float2 snapped = (cell + 0.5) * (2.0 / _FoVCubeSize) - 1.0;
    ray = n + u * snapped.x + v * snapped.y;
    return float3(SAMPLE_FOV_CUBE(ray, slice),
                  dot(planeNormal, normalize(ray)), normalize(ray).y);
}

float PcssVisibility(float3 delta, float distance, float slice, float3 receiverNormal)
{
    float2 uv;
    float3 n, u, v;
    GetCubeFaceFrame(delta, uv, n, u, v);
    float2 texel = (uv * 0.5 + 0.5) * _FoVCubeSize - 0.5;
    float stepSize = 2.0 / _FoVCubeSize;
    float major = max(abs(delta.x), max(abs(delta.y), abs(delta.z)));
    float bias = _FoVDepthBias + min(distance * _FoVSlopeBias, distance / _FoVCubeSize);
    float pixelWidth = major * stepSize;
    float feather = clamp(pixelWidth * 0.5, 0.005, 0.05);

    float planeHeight = dot(receiverNormal, delta);
    receiverNormal *= planeHeight < 0.0 ? -1.0 : 1.0;
    planeHeight = abs(planeHeight);
    float3 localNormal = float3(dot(receiverNormal, u), dot(receiverNormal, v), dot(receiverNormal, n));
    float ground = smoothstep(0.65, 0.92, abs(receiverNormal.y));
    // For a receiver on a floor, use board height instead of extrapolating
    // each triangle's normal. Test distant taps too: a grazing ray can reach
    // the floor many tiles before the receiving pixel.
    float floorWeight = smoothstep(0.84, 0.91, abs(receiverNormal.y)) * smoothstep(0.0, 0.10, -delta.y);
    float relief = ground * min(0.045, 0.012 + 0.07 * _FoVDepthBias);
    // Extrapolation across a nearly edge-on triangle must not expose a real
    // foreground wall. A well-defined floor plane can use a larger correction.
    float correctionLimit = max(2.0 * pixelWidth, distance *
        lerp(0.08, 0.55, ground * smoothstep(0.05, 0.35, planeHeight)));

    float resScale = clamp(_FoVCubeSize / 512.0, 0.5, 1.5);
    float wideRadius = max(3.0, ceil(lerp(3.0, 6.0, saturate((_FoVPcssSourceRadius - 0.10) / 0.40)) * resScale));
    float midRadius = clamp(ceil(wideRadius * 0.5), 2.0, wideRadius - 1.0);
    // Oblique rays can hit the receiving plane many tiles closer than the center
    // pixel. Confirm such a hit in plane-normal units before treating it as a blocker.
    float planeTolerance = min(0.04, 0.018 + _FoVDepthBias * 0.03);
    float grazing = 1.0 - smoothstep(pixelWidth * wideRadius, 2.0 * pixelWidth * wideRadius, planeHeight);
    // A plane through the eye cannot reliably distinguish itself from a foreground wall.
    float planeConfidence = grazing * smoothstep(0.035, 0.055, planeHeight);
    float2 first = floor(texel) - (wideRadius - 1.0);
    float2 originOffset = first - texel;
    float radialLimit = max(0.0, distance - bias);
    float farSq = radialLimit * radialLimit;
    float solidDepth = max(0.0, radialLimit - correctionLimit - feather);
    float solidSq = solidDepth * solidDepth;

    bool resolved = false;
    float earlyResult = 1.0;
    bool useCoarseMask = false;
    int2 cMin = int2(0, 0);
    uint coarseActiveMask = 0u;

    // Lossless 8x8 coarse min-max-height cubemap early-out across flat/sculpted floors, walls,
    // tilted roofs, and solid shadows, plus per-cell active mask for penumbra Gather skipping.
    if (_FoVCoarseSize > 0.0 && all(first >= 0.0) && all(first + 2.0 * wideRadius - 1.0 < _FoVCubeSize))
    {
        cMin = int2(floor(first * 0.125));
        int2 cMax = int2(floor((first + 2.0 * wideRadius - 1.0) * 0.125));
        float coarseStep = 2.0 / _FoVCoarseSize;
        float globalMin = 1e30;
        float globalMax = 0.0;
        float maxActiveHitY = -1e30;
        [loop]
        for (int cy = cMin.y; cy <= cMax.y; ++cy)
        {
            float csy = (cy + 0.5) * coarseStep - 1.0;
            int dy = cy - cMin.y;
            [loop]
            for (int cx = cMin.x; cx <= cMax.x; ++cx)
            {
                float csx = (cx + 0.5) * coarseStep - 1.0;
                float3 mm = SAMPLE_FOV_COARSE(n + u * csx + v * csy, slice);
                globalMin = min(globalMin, mm.x);
                globalMax = max(globalMax, mm.y);
                if (mm.x < farSq)
                {
                    maxActiveHitY = max(maxActiveHitY, mm.z);
                    if (!(floorWeight >= 0.9999 && mm.z - delta.y <= 0.065))
                        coarseActiveMask |= 1u << (dy * 4 + (cx - cMin.x));
                }
            }
        }

        float sxMin = (first.x + 0.5) * stepSize - 1.0;
        float sxMax = (first.x + 2.0 * wideRadius - 0.5) * stepSize - 1.0;
        float syMin = (first.y + 0.5) * stepSize - 1.0;
        float syMax = (first.y + 2.0 * wideRadius - 0.5) * stepSize - 1.0;
        float maxLenSq = 1.0 + max(sxMin * sxMin, sxMax * sxMax) + max(syMin * syMin, syMax * syMax);

        if (globalMin >= farSq || coarseActiveMask == 0u)
        {
            earlyResult = 1.0;
            resolved = true;
        }
        else if (floorWeight < 1.0 && (floorWeight <= 0.0 || maxActiveHitY - delta.y <= 0.065))
        {
            // Exact bound for sculpted floor bevels (0 < floorWeight < 1), roofs, and lit walls:
            // when neither distant nor onPlane nor aboveFloor can turn positive, mask is identically 0.
            float minDepth = sqrt(max(0.0, globalMin));
            if (radialLimit - minDepth <= 0.75 * correctionLimit)
            {
                float minNum = localNormal.z
                    + min(localNormal.x * sxMin, localNormal.x * sxMax)
                    + min(localNormal.y * syMin, localNormal.y * syMax);
                if (minNum > 0.0 && (minDepth + bias) * (minNum * rsqrt(maxLenSq)) >= planeHeight - relief)
                {
                    earlyResult = 1.0;
                    resolved = true;
                }
            }
        }

        if (!resolved && solidDepth > 0.0 && globalMax <= solidSq && planeConfidence <= 0.0)
        {
            if (floorWeight <= 0.0)
            {
                earlyResult = 0.0;
                resolved = true;
            }
            else
            {
                float minRayY = n.y + min(u.y * sxMin, u.y * sxMax) + min(v.y * syMin, v.y * syMax);
                float minVert = minRayY < 0.0 ? minRayY : minRayY * rsqrt(maxLenSq);
                float minHitY = minVert < 0.0
                    ? sqrt(max(0.0, globalMax)) * minVert
                    : sqrt(max(0.0, globalMin)) * minVert;
                if (minHitY - delta.y >= 0.085)
                {
                    earlyResult = 0.0;
                    resolved = true;
                }
            }
        }

        useCoarseMask = !resolved && (cMax.x - cMin.x < 4) && (cMax.y - cMin.y < 4);
    }

    float finalVisibility = earlyResult;
    [branch]
    if (!resolved)
    {
        float3 coverage = 0.0;
        float3 rejectedCoverage = 0.0;
        float depthSum = 0.0;

        [loop]
        for (int row = 0; row < (int)wideRadius; ++row)
        {
            // The tent weights are separable. Reuse the vertical weights
            // across the row and keep the original contiguous sample support.
            float2 y = float2(0, 1) + originOffset.y + 2.0 * row;
            float2 wyNear = max(0.0, 1.0 - abs(y));
            float2 wyMid = max(0.0, midRadius - abs(y));
            float2 wyWide = max(0.0, wideRadius - abs(y));
            float2 sy = (first.y + 2.0 * row + float2(0.5, 1.5)) * stepSize - 1.0;
            int iy0 = (int)(first.y) + 2 * row;
            int by0 = (iy0 >> 3) - cMin.y;
            int by1 = ((iy0 + 1) >> 3) - cMin.y;

            [loop]
            for (int col = 0; col < (int)wideRadius; ++col)
            {
                if (useCoarseMask)
                {
                    int ix0 = (int)(first.x) + 2 * col;
                    int bx0 = (ix0 >> 3) - cMin.x;
                    int bx1 = ((ix0 + 1) >> 3) - cMin.x;
                    uint quadBits = (1u << (by0 * 4 + bx0)) | (1u << (by0 * 4 + bx1)) |
                                    (1u << (by1 * 4 + bx0)) | (1u << (by1 * 4 + bx1));
                    if ((coarseActiveMask & quadBits) == 0u)
                        continue;
                }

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
                    // Ground tiles can have a shallow relief or a slightly raised
                    // occluder mesh. Keep this allowance independent of the PCSS bias.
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
            // When the central rays confirm a real blocker, rejected plane hits have
            // unknown visibility behind the surface. They must not dilute solid shadows.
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
    return finalVisibility;
}
