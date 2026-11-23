// Bounded PCSS for a point of view with a finite source radius. All samples in the
// search window are reused for filtering. Each group covers two by two cube texels.
float4 ReceiverDepthAtTaps(float4 planeDotRay, float4 rayLength, float planeHeight, float distance)
{
    float4 hit = planeHeight * rayLength * sign(planeDotRay) / max(abs(planeDotRay), 1e-7);
    // A ray parallel to the receiver, or pointing away from it, uses the center depth.
    return lerp(distance.xxxx, min(distance, hit), float4(hit > 0.0));
}

float2 PcssPointTap(float3 ray, float slice, float3 receiverNormal, float planeHeight, float distance)
{
    // An off-face lookup lands on the neighboring face's grid. Use that texel's
    // actual center for the plane intersection, including at a cube corner.
    float2 uv;
    float3 n, u, v;
    GetCubeFaceFrame(ray, uv, n, u, v);
    float2 cell = clamp(floor((uv * 0.5 + 0.5) * _FoVCubeSize), 0.0, _FoVCubeSize - 1.0);
    float2 snapped = (cell + 0.5) * (2.0 / _FoVCubeSize) - 1.0;
    ray = n + u * snapped.x + v * snapped.y;
    float radialDepth = ReceiverDepthAtTaps(dot(receiverNormal, ray), length(ray), planeHeight, distance).x;
    float raw = UNITY_SAMPLE_TEXCUBEARRAY_LOD(_FoVCubeArray, float4(ray, slice), 0).r;
    return float2(raw, radialDepth);
}

float4 PcssWeights(float4 x, float4 y, float radius)
{
    return max(0.0, radius - abs(x)) * max(0.0, radius - abs(y));
}

float PcssVisibility(float3 delta, float distance, float slice, float3 receiverNormal)
{
    float2 facePos;
    float3 faceNormal, u, v;
    GetCubeFaceFrame(delta, facePos, faceNormal, u, v);
    float2 texel = (facePos * 0.5 + 0.5) * _FoVCubeSize - 0.5;
    float2 start = floor(texel) - 2.0;
    float stepSize = 2.0 / _FoVCubeSize;
    float planeHeight = dot(receiverNormal, delta);
    float3 localNormal = float3(dot(receiverNormal, u), dot(receiverNormal, v), dot(receiverNormal, faceNormal));
    float bias = _FoVDepthBias + min(distance * _FoVSlopeBias, distance / _FoVCubeSize);

    float4 masks[9];
    float blockerWeight = 0.0;
    float blockerDepth = 0.0;
    float receiverGap = 0.0;

    [unroll]
    for (int k = 0; k < 9; ++k)
    {
        // Row-major order within each quad: upper left, upper right, lower left, lower right.
        float2 cell = start + 2.0 * float2(k % 3, k / 3);
        float4 x = cell.x + float4(0, 1, 0, 1);
        float4 y = cell.y + float4(0, 0, 1, 1);
        float4 sx = (x + 0.5) * stepSize - 1.0;
        float4 sy = (y + 0.5) * stepSize - 1.0;
        float4 raw;
        float4 expected;
        #if defined(SHADER_API_D3D11)
        if (all(cell >= 0.0) && all(cell + 1.0 < _FoVCubeSize))
        {
            float3 center = faceNormal + u * ((sx.x + sx.y) * 0.5) + v * ((sy.x + sy.z) * 0.5);
            raw = _FoVCubeArray.Gather(sampler_FoVCubeArray, float4(center, slice)).wzxy;
            expected = ReceiverDepthAtTaps(localNormal.z + localNormal.x * sx + localNormal.y * sy,
                                           sqrt(1.0 + sx * sx + sy * sy), planeHeight, distance);
        }
        else
        #endif
        {
            [unroll]
            for (int j = 0; j < 4; ++j)
            {
                float2 tap = PcssPointTap(faceNormal + u * sx[j] + v * sy[j], slice, receiverNormal, planeHeight, distance);
                raw[j] = tap.x;
                expected[j] = tap.y;
            }
        }

        float4 depth = sqrt(max(0.0, raw));
        float4 blocked = float4(depth + bias < expected);
        masks[k] = blocked;
        float4 w = PcssWeights(x - texel.x, y - texel.y, 3.0) * blocked;
        blockerWeight += dot(w, 1.0);
        blockerDepth += dot(w, depth);
        receiverGap += dot(w, expected - depth);
    }

    if (blockerWeight <= 0.0)
        return 1.0;

    // The ratio of weighted sums equals the ratio of mean gap to mean blocker
    // distance. Project this world-space penumbra onto the selected cube face.
    float major = max(abs(delta.x), max(abs(delta.y), abs(delta.z)));
    float width = _FoVPcssSourceRadius * receiverGap / max(blockerDepth, 1e-5 * blockerWeight);
    float radius = min(3.0, 1.0 + width * (0.5 * _FoVCubeSize) / max(major, 1e-5));
    float sum = 0.0;
    float weight = 0.0;
    [unroll]
    for (int i = 0; i < 9; ++i)
    {
        float2 offset = start - texel + 2.0 * float2(i % 3, i / 3);
        float4 w = PcssWeights(offset.x + float4(0, 1, 0, 1), offset.y + float4(0, 0, 1, 1), radius);
        sum += dot(w, masks[i]);
        weight += dot(w, 1.0);
    }
    return saturate(1.0 - sum / weight);
}
