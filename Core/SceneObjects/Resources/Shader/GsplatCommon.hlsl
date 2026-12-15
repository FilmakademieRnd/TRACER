#ifndef GSPLAT_COMMON_INCLUDED
#define GSPLAT_COMMON_INCLUDED

struct SplatObjectInstanceData
{
    float4x4 matrixM;
    float4x4 matrixMV;
    float4 paramsVec; // x = scaleFactor, y = brightness, z = shDegree, w = shCentroidOffset
    float4 highlightColor; // rgb = color, a = strength
    uint4 flagsVec; // x = enableRelighting, y = receiveShadows, z = relightStrength, w = shadowStrength
    float4 selectableId; // rgba = packed object ID color
};

#endif
