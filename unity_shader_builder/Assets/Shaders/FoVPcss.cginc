// Tent filters at three radii share the same contiguous cubemap samples. Integer
// radii have a constant 2D weight sum (radius^4), even between texel centers.
float4 PcssTent(float4 x, float4 y, float radius)
{
    return max(0.0, radius - abs(x)) * max(0.0, radius - abs(y));
}

// A tap across a face boundary must use the actual texel direction on the next face.
float3 PcssSeamTap(float3 ray, float slice, float3 planeNormal)
{
    float2 uv;
    float3 n, u, v;
    GetCubeFaceFrame(ray, uv, n, u, v);
    float2 cell = clamp(floor((uv * 0.5 + 0.5) * _FoVCubeSize), 0.0, _FoVCubeSize - 1.0);
    float2 snapped = (cell + 0.5) * (2.0 / _FoVCubeSize) - 1.0;
    ray = n + u * snapped.x + v * snapped.y;
    return float3(UNITY_SAMPLE_TEXCUBEARRAY_LOD(_FoVCubeArray, float4(ray, slice), 0).r,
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

    float wideRadius = ceil(lerp(3.0, 6.0, saturate((_FoVPcssSourceRadius - 0.10) / 0.40)));
    // Oblique rays can hit the receiving plane many tiles closer than the center
    // pixel. Confirm such a hit in plane-normal units before treating it as a blocker.
    float planeTolerance = min(0.04, 0.018 + _FoVDepthBias * 0.03);
    float grazing = 1.0 - smoothstep(pixelWidth * wideRadius, 2.0 * pixelWidth * wideRadius, planeHeight);
    // A plane through the eye cannot reliably distinguish itself from a foreground wall.
    float planeConfidence = grazing * smoothstep(0.035, 0.055, planeHeight);
    float2 first = floor(texel) - (wideRadius - 1.0);
    float3 coverage = 0.0;
    float3 rejectedCoverage = 0.0;
    float depthSum = 0.0;
    float radialLimit = max(0.0, distance - bias);
    float farSq = radialLimit * radialLimit;
    float solidDepth = max(0.0, radialLimit - correctionLimit - feather);
    float solidSq = solidDepth * solidDepth;
    [loop]
    for (int row = 0; row < (int)wideRadius; ++row)
    {
        [loop]
        for (int col = 0; col < (int)wideRadius; ++col)
        {
            float2 cell = first + 2.0 * float2(col, row);
            float4 x = cell.x + float4(0, 1, 0, 1);
            float4 y = cell.y + float4(0, 0, 1, 1);
            float4 sx = (x + 0.5) * stepSize - 1.0;
            float4 sy = (y + 0.5) * stepSize - 1.0;
            float4 raw, cosine, vertical;
            #if defined(SHADER_API_D3D11)
            if (all(cell >= 0.0) && all(cell + 1.0 < _FoVCubeSize))
            {
                float3 center = n + u * ((sx.x + sx.y) * 0.5) + v * ((sy.x + sy.z) * 0.5);
                raw = _FoVCubeArray.Gather(sampler_FoVCubeArray, float4(center, slice)).wzxy;
                if (all(raw >= farSq))
                    continue;
                float4 invLen = rsqrt(1.0 + sx * sx + sy * sy);
                cosine = (localNormal.z + localNormal.x * sx + localNormal.y * sy) * invLen;
                vertical = (n.y + u.y * sx + v.y * sy) * invLen;
            }
            else
            #endif
            {
                [unroll]
                for (int j = 0; j < 4; ++j)
                {
                    float3 tap = PcssSeamTap(n + u * sx[j] + v * sy[j], slice, receiverNormal);
                    raw[j] = tap.x;
                    cosine[j] = tap.y;
                    vertical[j] = tap.z;
                }
            }

            float4 depth = sqrt(max(0.0, raw));
            float4 gap = radialLimit - depth;
            float4 radialMask = smoothstep(0.0, feather, gap);
            float4 mask = 1.0;
            if (floorWeight < 1.0 && any(raw > solidSq))
            {
                float4 planeGap = planeHeight - (depth + bias) * cosine - relief;
                float4 onPlane = smoothstep(0.0, max(0.002, feather * abs(cosine)), planeGap);
                float4 distant = smoothstep(0.75 * correctionLimit, correctionLimit, gap);
                mask = radialMask * max(onPlane, distant);
            }
            x -= texel.x;
            y -= texel.y;
            float4 nearWeight = PcssTent(x, y, 1.0);
            float4 midWeight = PcssTent(x, y, 3.0);
            float4 wideWeight = PcssTent(x, y, wideRadius);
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
        return 1.0;

    float gapRatio = max(0.0, radialLimit * coverage.z / max(1e-6, depthSum) - 1.0);
    float radius = 1.0 + _FoVPcssSourceRadius * gapRatio / max(pixelWidth, 1e-5);
    float wideNorm = wideRadius * wideRadius;
    // When the central rays confirm a real blocker, rejected plane hits have
    // unknown visibility behind the surface. They must not dilute solid shadows.
    float centerEvidence = coverage.x / max(0.001, 1.0 - rejectedCoverage.x);
    float confidence = smoothstep(0.65, 0.98, centerEvidence) * smoothstep(0.015, 0.10, coverage.x);
    float3 weight = float3(1.0, 81.0, wideNorm * wideNorm);
    float3 occlusionAtRadius = saturate(coverage / max(0.001, weight - confidence * rejectedCoverage));
    float occlusion = lerp(occlusionAtRadius.x, occlusionAtRadius.y, saturate((radius - 1.0) * 0.5));
    occlusion = lerp(occlusion, occlusionAtRadius.z,
                     saturate((radius - 3.0) / max(1.0, wideRadius - 3.0)));
    return saturate(1.0 - occlusion);
}
