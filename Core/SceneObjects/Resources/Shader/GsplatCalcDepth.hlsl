#ifndef GSPLAT_CALC_DEPTH_INCLUDED
#define GSPLAT_CALC_DEPTH_INCLUDED

half3 EvalSH_Compute(uint labelIdx, half3 dir, int degree, uint shCentroidOffset)
{
    uint coeffsPerSplat = (degree == 1) ? 3u : ((degree == 2) ? 8u : 15u);
    uint baseOffset = shCentroidOffset + labelIdx * coeffsPerSplat;

    half x = dir.x;
    half y = dir.y;
    half z = dir.z;

    // Band 1
    half3 result = (half) 0.4886025119 * (
        -y * (half3) _SHCentroidsBuffer[baseOffset + 0].xyz +
         z * (half3) _SHCentroidsBuffer[baseOffset + 1].xyz -
         x * (half3) _SHCentroidsBuffer[baseOffset + 2].xyz
    );

    if (degree >= 2)
    {
        half xx = x * x, yy = y * y, zz = z * z;
        half xy = x * y, yz = y * z, xz = x * z;

        result +=
             (half) 1.09254843059 * xy * (half3) _SHCentroidsBuffer[baseOffset + 3].xyz -
             (half) 1.09254843059 * yz * (half3) _SHCentroidsBuffer[baseOffset + 4].xyz +
             (half) 0.31539156525 * ((half) 2.0 * zz - xx - yy) * (half3) _SHCentroidsBuffer[baseOffset + 5].xyz -
             (half) 1.09254843059 * xz * (half3) _SHCentroidsBuffer[baseOffset + 6].xyz +
             (half) 0.54627421530 * (xx - yy) * (half3) _SHCentroidsBuffer[baseOffset + 7].xyz;

        if (degree >= 3)
        {
            result +=
                -(half) 0.59004358993 * y * ((half) 3.0 * xx - yy) * (half3) _SHCentroidsBuffer[baseOffset + 8].xyz +
                 (half) 2.89061144264 * xy * z * (half3) _SHCentroidsBuffer[baseOffset + 9].xyz -
                 (half) 0.45704579946 * y * ((half) 4.0 * zz - xx - yy) * (half3) _SHCentroidsBuffer[baseOffset + 10].xyz +
                 (half) 0.37317633259 * z * ((half) 2.0 * zz - (half) 3.0 * xx - (half) 3.0 * yy) * (half3) _SHCentroidsBuffer[baseOffset + 11].xyz -
                 (half) 0.45704579946 * x * ((half) 4.0 * zz - xx - yy) * (half3) _SHCentroidsBuffer[baseOffset + 12].xyz +
                 (half) 1.44530572132 * z * (xx - yy) * (half3) _SHCentroidsBuffer[baseOffset + 13].xyz -
                 (half) 0.59004358993 * x * (xx - (half) 3.0 * yy) * (half3) _SHCentroidsBuffer[baseOffset + 14].xyz;
        }
    }
    return result;
}

[numthreads(GROUP_SIZE, 1, 1)]
void CalcDepth(uint3 id : SV_DispatchThreadID)
{
    uint idx = id.x;
    if (idx >= _SplatCount)
        return;

    b_sortPayload[idx] = idx;

    float4x4 activeMV = _MatrixMV;
    int activeSHDegree = _SHDegree;
    uint shCentroidOffset = 0u;
    bool isActive = true;

    if (_UseMultiObject != 0u)
    {
        uint objIdx = _SplatObjectIndexBuffer[idx];
        SplatObjectInstanceData obj = _SplatObjectsBuffer[objIdx];

        // Upper 31 bits of flagsVec.x store global active splat end index for importance-prefix LOD
        uint activeEndIdx = (asuint(obj.flagsVec.x) >> 1u);
        if (idx >= activeEndIdx)
            isActive = false;

        activeMV = obj.matrixMV;
        activeSHDegree = asint(obj.paramsVec.z);
        shCentroidOffset = asuint(obj.paramsVec.w);
    }
    else
    {
        if (idx >= _ActiveSplatCount)
            isActive = false;
    }

    if (!isActive)
    {
        // FLT_MAX sorts to the very beginning [0 .. inactiveCount-1] in descending radix sort
#if defined(KEY_FLOAT)
        b_sort[idx] = asfloat(0x7F7FFFFFu);
#else
        b_sort[idx] = 0x7F7FFFFFu;
#endif
        return;
    }

    InterlockedAdd(b_activeCounter[5], 1u);

    uint4 word = _PositionBuffer[idx];
    float3 pos = float3(
        f16tof32(word.y & 0xFFFFu),
        f16tof32((word.y >> 16u) & 0xFFFFu),
        f16tof32(word.z & 0xFFFFu)
    );

    float3 viewPos = mul(activeMV, float4(pos, 1.0)).xyz;
    float distSqr = max(0.0, dot(viewPos, viewPos));

#if defined(KEY_FLOAT)
    b_sort[idx] = distSqr;
#else
    b_sort[idx] = asuint(distSqr);
#endif

    // Pre-evaluate view-dependent SH color once per active splat (distance-scaled SH bands)
    if (activeSHDegree > 0)
    {
        half3 encBase = half3(
            (word.x & 0xFFu),
            ((word.x >> 8u) & 0xFFu),
            ((word.x >> 16u) & 0xFFu)
        ) * (half) (1.0 / 255.0);

        half3 baseRgb = encBase / max((half) 0.02, (half) 1.0 - encBase);
        half3 dir = (half3) normalize(mul(-viewPos, (float3x3) activeMV));
        dir = half3(-dir.x, -dir.y, -dir.z);

        uint labelIdx = _ScaleBuffer[idx];
        half3 finalRgb = max((half) 0.0, baseRgb + EvalSH_Compute(labelIdx, dir, activeSHDegree, shCentroidOffset));

        half3 encShRgb = finalRgb / ((half) 1.0 + finalRgb);
        uint3 qRgb = (uint3) round(saturate(encShRgb) * (half) 1023.0);
        _EvaluatedColorBuffer[idx] = qRgb.r | (qRgb.g << 10u) | (qRgb.b << 20u);
    }
}


[numthreads(1, 1, 1)]
void FinalizeLodArgs(uint3 id : SV_DispatchThreadID)
{
    uint activeCount = b_activeCounter[5];
    uint drawInstances = (activeCount + 127u) / 128u;

    // [0..4]: GraphicsBuffer.IndirectDrawIndexedArgs (768 indices per 128-splat batch)
    b_activeCounter[0] = 768u;
    b_activeCounter[1] = drawInstances;
    b_activeCounter[2] = 0u;
    b_activeCounter[3] = 0u;
    b_activeCounter[4] = 0u;
}

#endif