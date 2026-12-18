#if UNITY_EDITOR
using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace tracer
{
    //!
    //! Editor-only ScriptableObject holding LZ4-compressed splat payloads for scene authoring.
    //!
    public class GsplatEditorAsset : ScriptableObject
    {
        public int count;
        public int shBands;
        public int shCentroidCount;
        public Vector3 boundsCenter;
        public Vector3 boundsExtents;

        [HideInInspector] public byte[] compressedSplats;
        [HideInInspector] public byte[] compressedSHLabels;
        [HideInInspector] public byte[] compressedCentroids;

        private static readonly float[] ShUnitySigns = { -1f, -1f, -1f, 1f, 1f, 1f, 1f, 1f, -1f, -1f, -1f, -1f, -1f, -1f, -1f };
        private static readonly float[] ShOpenCvSigns = { -1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f, -1f };
        private static readonly float[] ShRubSigns = { 1f, -1f, 1f, 1f, -1f, 1f, -1f, 1f, 1f, -1f, 1f, -1f, 1f, -1f, 1f };

        //!
        //! Decompresses the stored splat payloads and allocates a GPU RenderResource for editor viewport rendering.
        //!
        //! @return Newly allocated RenderResource instance, or null if asset data is empty.
        //!
        public GsplatRenderer.RenderResource CreateRenderResource()
        {
            if (count <= 0 || compressedSplats == null || compressedSplats.Length == 0)
                return null;

            NativeArray<uint4> packedSplats = new NativeArray<uint4>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            GsplatCompression.DecompressSplatsToNative(compressedSplats, packedSplats, count);

            NativeArray<uint> packedSHLabels = default;
            NativeArray<float4> unpackedSHCentroids = default;

            if (shBands > 0 &&
                compressedSHLabels != null && compressedSHLabels.Length > 0 &&
                compressedCentroids != null && compressedCentroids.Length > 1025 &&
                shCentroidCount > 0)
            {
                byte[] rawLabelsBytes = new byte[count * sizeof(ushort)];
                GsplatCompression.DecompressBytes(compressedSHLabels, rawLabelsBytes);
                ReadOnlySpan<ushort> labels16 = MemoryMarshal.Cast<byte, ushort>(rawLabelsBytes);

                packedSHLabels = new NativeArray<uint>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                for (int i = 0; i < count; i++)
                    packedSHLabels[i] = labels16[i];

                unpackedSHCentroids = new NativeArray<float4>(shCentroidCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);

                byte centroidCoordMode = compressedCentroids[0];
                ReadOnlySpan<float> codebook = MemoryMarshal.Cast<byte, float>(compressedCentroids.AsSpan(1, 1024));

                byte[] rawRgb = new byte[shCentroidCount * 3];
                GsplatCompression.DecompressRGB(compressedCentroids.AsSpan(1025), rawRgb, shCentroidCount);

                int coeffsPerSplat = (shBands == 1) ? 3 : (shBands == 2) ? 8 : 15;
                float[] activeSigns = (centroidCoordMode == 1) ? ShOpenCvSigns
                                    : (centroidCoordMode == 2) ? ShRubSigns
                                    : ShUnitySigns;

                for (int c = 0; c < shCentroidCount; c++)
                {
                    float sign = activeSigns[c % coeffsPerSplat];
                    int b3 = c * 3;
                    unpackedSHCentroids[c] = new float4(
                        sign * codebook[rawRgb[b3]],
                        sign * codebook[rawRgb[b3 + 1]],
                        sign * codebook[rawRgb[b3 + 2]],
                        0f
                    );
                }
            }

            // Sort splats descending by importance so continuous prefix-LOD thins Editor previews uniformly
            int finalCount = GsplatImportancePruner.PruneInPlace(packedSplats, packedSHLabels, count, 1.0f, true);

            Bounds bounds = new Bounds(boundsCenter, boundsExtents * 2f);
            GsplatRenderer.RenderResource resource = new GsplatRenderer.RenderResource(packedSplats, packedSHLabels, unpackedSHCentroids, finalCount, bounds);

            packedSplats.Dispose();
            if (packedSHLabels.IsCreated) packedSHLabels.Dispose();
            if (unpackedSHCentroids.IsCreated) unpackedSHCentroids.Dispose();

            return resource;
        }

    }
}
#endif
