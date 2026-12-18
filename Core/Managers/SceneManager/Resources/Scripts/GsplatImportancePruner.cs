using System;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace tracer
{
    //!
    //! Provides O(N) histogram-based importance pruning and descending importance sorting
    //! for Gaussian Splat datasets to reduce memory usage and enable uniform continuous prefix-LOD.
    //!
    public static class GsplatImportancePruner
    {
        //!
        //! Prunes low-importance splats and sorts remaining splats descending by importance (opacity * surface area)
        //! in O(N) time using a 2048-bin radix histogram so continuous prefix-LOD thins objects uniformly.
        //!
        //! @param packedSplats In-place native array of 16-byte packed uint4 splat structs.
        //! @param shLabels Optional native array of per-splat SH cluster indices.
        //! @param totalCount Number of valid input splats.
        //! @param keepRatio Fraction of splats to retain (1.0f keeps all splats while still sorting by importance).
        //! @param sortByImportance When true, sorts retained splats descending by importance score.
        //! @return Number of retained splats.
        //!
        public static int PruneInPlace(
            NativeArray<uint4> packedSplats,
            NativeArray<uint> shLabels,
            int totalCount,
            float keepRatio,
            bool sortByImportance = true)
        {
            if (!packedSplats.IsCreated || totalCount <= 0)
                return 0;

            keepRatio = Mathf.Clamp(keepRatio, 0.05f, 1.0f);
            bool doPrune = keepRatio < 0.999f;

            if (!doPrune && !sortByImportance)
                return totalCount;

            int targetCount = doPrune ? Mathf.Max(1, Mathf.RoundToInt(totalCount * keepRatio)) : totalCount;

            // Precompute 256 scale values once
            NativeArray<float> scaleLUT = new NativeArray<float>(256, Allocator.Temp);
            scaleLUT[0] = 0f;
            float lnScaleStep = (9.0f - (-12.0f)) / 254.0f;
            for (int i = 1; i < 256; i++)
                scaleLUT[i] = Mathf.Exp(-12.0f + (i - 1) * lnScaleStep);

            // Compute 2D surface-weighted opacity scores & 2048-bin histogram
            NativeArray<int> buckets = new NativeArray<int>(totalCount, Allocator.Temp);
            NativeArray<int> histogram = new NativeArray<int>(2048, Allocator.Temp);
            int nonZeroCount = 0;

            for (int i = 0; i < totalCount; i++)
            {
                uint4 p = packedSplats[i];
                float alpha = ((p.x >> 24) & 0xFFu) * (1f / 255f);
                if (alpha <= (1f / 255f))
                {
                    buckets[i] = -1;
                    continue;
                }

                float sx = scaleLUT[(int)(p.w & 0xFFu)];
                float sy = scaleLUT[(int)((p.w >> 8) & 0xFFu)];
                float sz = scaleLUT[(int)((p.w >> 16) & 0xFFu)];

                float area = (sx * sy) + (sy * sz) + (sx * sz);
                float score = alpha * area;

                if (score > 0f)
                {
                    int bucket = (BitConverter.SingleToInt32Bits(score) >> 20) & 0x7FF;
                    buckets[i] = bucket;
                    histogram[bucket]++;
                    nonZeroCount++;
                }
                else
                {
                    buckets[i] = -1;
                }
            }

            // Determine cutoff bucket when pruning is active
            int cutoffBucket = 0;
            if (doPrune && nonZeroCount > targetCount)
            {
                int accumulated = 0;
                for (int b = 2047; b >= 0; b--)
                {
                    accumulated += histogram[b];
                    if (accumulated >= targetCount)
                    {
                        cutoffBucket = b;
                        break;
                    }
                }
            }

            // Compute descending prefix offsets for O(N) counting sort (bucket 2047 down to cutoffBucket)
            NativeArray<int> bucketOffsets = new NativeArray<int>(2048, Allocator.Temp);
            int runningOffset = 0;
            for (int b = 2047; b >= cutoffBucket; b--)
            {
                bucketOffsets[b] = runningOffset;
                runningOffset += histogram[b];
            }

            int keptCount = runningOffset;
            if (keptCount <= 0)
            {
                scaleLUT.Dispose();
                buckets.Dispose();
                histogram.Dispose();
                bucketOffsets.Dispose();
                return 0;
            }

            bool hasSH = shLabels.IsCreated && shLabels.Length >= totalCount;

            if (sortByImportance)
            {
                NativeArray<uint4> sortedSplats = new NativeArray<uint4>(keptCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                NativeArray<uint> sortedLabels = hasSH
                    ? new NativeArray<uint>(keptCount, Allocator.Temp, NativeArrayOptions.UninitializedMemory)
                    : default;

                for (int i = 0; i < totalCount; i++)
                {
                    int b = buckets[i];
                    if (b >= cutoffBucket)
                    {
                        int dstIdx = bucketOffsets[b]++;
                        sortedSplats[dstIdx] = packedSplats[i];
                        if (hasSH)
                            sortedLabels[dstIdx] = shLabels[i];
                    }
                }

                NativeArray<uint4>.Copy(sortedSplats, 0, packedSplats, 0, keptCount);
                if (hasSH)
                    NativeArray<uint>.Copy(sortedLabels, 0, shLabels, 0, keptCount);

                sortedSplats.Dispose();
                if (sortedLabels.IsCreated)
                    sortedLabels.Dispose();
            }
            else
            {
                int writeIdx = 0;
                for (int readIdx = 0; readIdx < totalCount; readIdx++)
                {
                    if (buckets[readIdx] >= cutoffBucket)
                    {
                        if (writeIdx != readIdx)
                        {
                            packedSplats[writeIdx] = packedSplats[readIdx];
                            if (hasSH)
                                shLabels[writeIdx] = shLabels[readIdx];
                        }
                        writeIdx++;
                    }
                }
            }

            scaleLUT.Dispose();
            buckets.Dispose();
            histogram.Dispose();
            bucketOffsets.Dispose();

            if (doPrune)
                Debug.Log($"[GsplatPruner] Pruned & sorted {totalCount:N0} -> {keptCount:N0} splats ({(keptCount * 100f / totalCount):F1}% kept).");

            return keptCount;
        }
    }
}
