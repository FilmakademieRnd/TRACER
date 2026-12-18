#if UNITY_EDITOR
using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using tracer;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

public enum SogCoordinateMode
{
    AutoDetect = 0,
    PlayCanvasUnity = 1,
    OpenCVPostshot = 2,
    LegacyRUB = 3
}

public struct SogConvertedData
{
    public int count;
    public int shBands;
    public int shCentroidCount;
    public Vector3 boundsCenter;
    public Vector3 boundsExtents;
    public byte[] compressedSplats;
    public byte[] compressedSHLabels;
    public byte[] compressedCentroids;
}

//!
//! Static editor utility for decoding SOG v2/v3 archives and packing them into LZ4-compressed GPU payloads.
//!
public static unsafe class SogConverterCore
{
    private const string WEBP_DLL = "webp";

    [DllImport(WEBP_DLL, CallingConvention = CallingConvention.Cdecl)]
    private static extern int WebPGetInfo(IntPtr data, UIntPtr dataSize, out int width, out int height);

    [DllImport(WEBP_DLL, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr WebPDecodeRGBAInto(IntPtr data, UIntPtr dataSize, IntPtr outputBuffer, UIntPtr outputBufferSize, int outputStride);

    private readonly struct Rgba32
    {
        public readonly byte R, G, B, A;
        public Rgba32(byte r, byte g, byte b, byte a) { R = r; G = g; B = b; A = a; }
    }

    [Serializable] private class SogMeansInfo { public float[] mins; public float[] maxs; }
    [Serializable] private class SogCodebookInfo { public float[] codebook; }
    [Serializable] private class SogShNInfo { public int count; public int bands; public float[] codebook; }
    [Serializable]
    private class SogJsonMetadata
    {
        public int version;
        public int count;
        public SogMeansInfo means;
        public SogCodebookInfo scales;
        public SogCodebookInfo sh0;
        public SogShNInfo shN;
        public string[] comments;
    }

    //!
    //! Unpacks a .sog archive, converts coordinates and HDR colors, and returns compressed GPU-ready buffers.
    //!
    //! @param sogPath File system path to the source .sog archive.
    //! @param maxShDegree Maximum Spherical Harmonics degree to extract (0 to 3).
    //! @param coordMode Source coordinate system convention used for axis alignment.
    //! @return Struct containing compressed splat buffers and bounding box metadata.
    //!
    public static SogConvertedData ConvertSogFile(string sogPath, int maxShDegree, SogCoordinateMode coordMode)
    {
        SogJsonMetadata meta = null;
        byte[] c_meansL = Array.Empty<byte>();
        byte[] c_meansU = Array.Empty<byte>();
        byte[] c_scales = Array.Empty<byte>();
        byte[] c_quats = Array.Empty<byte>();
        byte[] c_sh0 = Array.Empty<byte>();
        byte[] c_centroids = Array.Empty<byte>();
        byte[] c_labels = Array.Empty<byte>();

        using (ZipArchive archive = ZipFile.OpenRead(sogPath))
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    using (StreamReader reader = new StreamReader(entry.Open()))
                        meta = JsonUtility.FromJson<SogJsonMetadata>(reader.ReadToEnd());
                }
                else if (entry.Name.Equals("means_l.webp", StringComparison.OrdinalIgnoreCase)) c_meansL = ReadEntryBytes(entry);
                else if (entry.Name.Equals("means_u.webp", StringComparison.OrdinalIgnoreCase)) c_meansU = ReadEntryBytes(entry);
                else if (entry.Name.Equals("scales.webp", StringComparison.OrdinalIgnoreCase)) c_scales = ReadEntryBytes(entry);
                else if (entry.Name.Equals("quats.webp", StringComparison.OrdinalIgnoreCase)) c_quats = ReadEntryBytes(entry);
                else if (entry.Name.Equals("sh0.webp", StringComparison.OrdinalIgnoreCase)) c_sh0 = ReadEntryBytes(entry);
                else if (entry.Name.Equals("shN_centroids.webp", StringComparison.OrdinalIgnoreCase)) c_centroids = ReadEntryBytes(entry);
                else if (entry.Name.Equals("shN_labels.webp", StringComparison.OrdinalIgnoreCase)) c_labels = ReadEntryBytes(entry);
            }
        }

        if (meta == null || meta.count <= 0)
            throw new InvalidDataException($"SOG archive error: Missing or invalid meta.json in '{sogPath}'.");

        int resolvedCoordMode = 0; // 0 = PlayCanvas/Unity, 1 = OpenCV/Postshot, 2 = Legacy RUB
        if (coordMode == SogCoordinateMode.PlayCanvasUnity) resolvedCoordMode = 0;
        else if (coordMode == SogCoordinateMode.OpenCVPostshot) resolvedCoordMode = 1;
        else if (coordMode == SogCoordinateMode.LegacyRUB) resolvedCoordMode = 2;

        int count = meta.count;
        int version = meta.version > 0 ? (meta.version & 0x7F) : 2;

        const float lnScaleMin = -12.0f;
        const float lnScaleMax = 9.0f;
        const float invLnScaleStep = 254.0f / (lnScaleMax - lnScaleMin);
        const float SH_C0 = 0.28209479177387814f;

        NativeArray<byte> scaleRemapLUT = new NativeArray<byte>(256, Allocator.TempJob);
        NativeArray<byte> colorRemapLUT = new NativeArray<byte>(256, Allocator.TempJob);

        float[] scCB = meta.scales?.codebook;
        float[] sh0CB = meta.sh0?.codebook;
        bool hasScaleCB = scCB != null && scCB.Length >= 256;
        bool hasColorCB = sh0CB != null && sh0CB.Length >= 256;

        for (int k = 0; k < 256; k++)
        {
            if (hasScaleCB)
            {
                int mappedIdx = Mathf.RoundToInt((scCB[k] - lnScaleMin) * invLnScaleStep) + 1;
                scaleRemapLUT[k] = (byte)Mathf.Clamp(mappedIdx, 1, 255);
            }
            else scaleRemapLUT[k] = (byte)k;

            if (hasColorCB)
            {
                float cVal = Mathf.Max(0f, 0.5f + SH_C0 * sh0CB[k]);
                float enc = cVal / (1f + cVal);
                colorRemapLUT[k] = (byte)Mathf.Clamp(Mathf.RoundToInt(enc * 255f), 0, 255);
            }
            else colorRemapLUT[k] = (byte)k;
        }

        int width = 0, height = 0;
        NativeArray<Rgba32> meansLow = DecompressWebPToNativeArray(c_meansL, ref width, ref height);
        NativeArray<Rgba32> meansHigh = DecompressWebPToNativeArray(c_meansU, ref width, ref height);
        NativeArray<Rgba32> scales = DecompressWebPToNativeArray(c_scales, ref width, ref height);
        NativeArray<Rgba32> quats = DecompressWebPToNativeArray(c_quats, ref width, ref height);
        NativeArray<Rgba32> sh0 = DecompressWebPToNativeArray(c_sh0, ref width, ref height);

        NativeArray<uint4> packedSplats = new NativeArray<uint4>(count, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);

        float[] minArr = (meta.means?.mins != null && meta.means.mins.Length >= 3) ? meta.means.mins : new float[] { -1f, -1f, -1f };
        float[] maxArr = (meta.means?.maxs != null && meta.means.maxs.Length >= 3) ? meta.means.maxs : new float[] { 1f, 1f, 1f };
        float3 boundsMinVec = new float3(minArr[0], minArr[1], minArr[2]);
        float3 boundsMaxVec = new float3(maxArr[0], maxArr[1], maxArr[2]);

        var packJob = new PackSplatsJob
        {
            MeansLow = meansLow,
            MeansHigh = meansHigh,
            Scales = scales,
            Quats = quats,
            Sh0 = sh0,
            ScaleRemapLUT = scaleRemapLUT,
            ColorRemapLUT = colorRemapLUT,
            MeansMin = boundsMinVec,
            MeansMax = boundsMaxVec,
            IsVersion2 = (version >= 2),
            IsVersion3 = (version >= 3),
            CoordMode = resolvedCoordMode,
            PackedSplats = packedSplats,
        };
        JobHandle packHandle = packJob.Schedule(count, 4096);

        int finalShBands = 0;
        int shCentroidCount = 0;
        byte[] compressedSHLabels = Array.Empty<byte>();
        byte[] compressedCentroids = Array.Empty<byte>();

        if (maxShDegree > 0 && c_centroids.Length > 0 && c_labels.Length > 0)
        {
            int centW = 0, centH = 0, lblW = 0, lblH = 0;
            NativeArray<Rgba32> shCentroidsImg = DecompressWebPToNativeArray(c_centroids, ref centW, ref centH);
            NativeArray<Rgba32> shLabelsImg = DecompressWebPToNativeArray(c_labels, ref lblW, ref lblH);

            int detectedShBands = centW switch { 192 => 1, 512 => 2, 960 => 3, _ => 0 };
            int coeffsPerSplat = (detectedShBands == 1) ? 3 : (detectedShBands == 2) ? 8 : (detectedShBands == 3) ? 15 : 0;

            if (detectedShBands > 0 && coeffsPerSplat > 0)
            {
                finalShBands = Mathf.Min(detectedShBands, maxShDegree);
                int totalPaletteEntries = 64 * centH;
                shCentroidCount = totalPaletteEntries * coeffsPerSplat;

                float[] shNCB = meta.shN?.codebook;
                bool hasShNCB = shNCB != null && shNCB.Length >= 256;
                float[] codebook256 = new float[256];
                if (hasShNCB) Array.Copy(shNCB, codebook256, 256);
                else for (int c = 0; c < 256; c++) codebook256[c] = c / 255f * 2f - 1f;

                byte[] rawCentroidIndices = new byte[shCentroidCount * 3];
                int outIdx = 0;
                for (int paletteY = 0; paletteY < centH; paletteY++)
                {
                    for (int paletteX = 0; paletteX < 64; paletteX++)
                    {
                        for (int k = 0; k < coeffsPerSplat; k++)
                        {
                            int srcPixelIdx = paletteY * centW + (paletteX * coeffsPerSplat + k);
                            Rgba32 cp = (srcPixelIdx < shCentroidsImg.Length) ? shCentroidsImg[srcPixelIdx] : default;
                            rawCentroidIndices[outIdx++] = cp.R;
                            rawCentroidIndices[outIdx++] = cp.G;
                            rawCentroidIndices[outIdx++] = cp.B;
                        }
                    }
                }

                byte[] compIndices = GsplatCompression.CompressRGB(rawCentroidIndices, shCentroidCount);
                byte[] packedCentroidPayload = new byte[1025 + compIndices.Length];
                packedCentroidPayload[0] = (byte)resolvedCoordMode;
                MemoryMarshal.AsBytes((ReadOnlySpan<float>)codebook256).CopyTo(packedCentroidPayload.AsSpan(1, 1024));
                Buffer.BlockCopy(compIndices, 0, packedCentroidPayload, 1025, compIndices.Length);
                compressedCentroids = packedCentroidPayload;

                byte[] rawLabels16 = new byte[count * sizeof(ushort)];
                Span<ushort> labelsSpan = MemoryMarshal.Cast<byte, ushort>(rawLabels16);
                for (int i = 0; i < count; i++)
                {
                    Rgba32 lp = shLabelsImg[i];
                    labelsSpan[i] = (ushort)(lp.R | (lp.G << 8));
                }
                compressedSHLabels = GsplatCompression.CompressBytes(rawLabels16);
            }

            shCentroidsImg.Dispose();
            shLabelsImg.Dispose();
        }

        packHandle.Complete();

        ReadOnlySpan<byte> rawSplatBytes = MemoryMarshal.AsBytes(packedSplats.AsSpan());
        byte[] compressedSplats = GsplatCompression.CompressSplats(rawSplatBytes, count);

        float3 bMin = boundsMinVec;
        float3 bMax = boundsMaxVec;
        if (version >= 2)
        {
            bMin = math.sign(bMin) * (math.exp(math.abs(bMin)) - 1.0f);
            bMax = math.sign(bMax) * (math.exp(math.abs(bMax)) - 1.0f);
        }

        Vector3 finalMin, finalMax;
        if (resolvedCoordMode == 1)
        {
            finalMin = new Vector3(-bMax.x, -bMax.y, bMin.z);
            finalMax = new Vector3(-bMin.x, -bMin.y, bMax.z);
        }
        else if (resolvedCoordMode == 2)
        {
            finalMin = new Vector3(bMin.x, bMin.y, -bMax.z);
            finalMax = new Vector3(bMax.x, bMax.y, -bMin.z);
        }
        else
        {
            finalMin = new Vector3(-bMax.x, -bMax.y, -bMax.z);
            finalMax = new Vector3(-bMin.x, -bMin.y, -bMin.z);
        }

        scaleRemapLUT.Dispose();
        colorRemapLUT.Dispose();
        meansLow.Dispose();
        meansHigh.Dispose();
        scales.Dispose();
        quats.Dispose();
        sh0.Dispose();
        packedSplats.Dispose();

        return new SogConvertedData
        {
            count = count,
            shBands = finalShBands,
            shCentroidCount = shCentroidCount,
            boundsCenter = (finalMin + finalMax) * 0.5f,
            boundsExtents = (finalMax - finalMin) * 0.5f,
            compressedSplats = compressedSplats,
            compressedSHLabels = compressedSHLabels,
            compressedCentroids = compressedCentroids
        };
    }

    //!
    //! Decodes a compressed WebP byte buffer directly into an unmanaged NativeArray of RGBA32 pixels.
    //!
    //! @param packedBytes Raw compressed WebP image bytes.
    //! @param width Reference receiving the decoded image width in pixels.
    //! @param height Reference receiving the decoded image height in pixels.
    //! @return Unmanaged NativeArray containing decoded RGBA32 pixel data.
    //!
    private static NativeArray<Rgba32> DecompressWebPToNativeArray(byte[] packedBytes, ref int width, ref int height)
    {
        if (packedBytes == null || packedBytes.Length == 0)
            return default;

        fixed (byte* srcPtr = packedBytes)
        {
            UIntPtr srcSize = (UIntPtr)packedBytes.Length;
            if (WebPGetInfo((IntPtr)srcPtr, srcSize, out width, out height) == 0)
                throw new InvalidDataException("[SogConverterCore] Invalid WebP header.");

            int pixelCount = width * height;
            int stride = width * 4;
            int totalBytes = pixelCount * 4;

            NativeArray<Rgba32> nativePixels = new NativeArray<Rgba32>(pixelCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            void* dstPtr = nativePixels.GetUnsafePtr();

            IntPtr result = WebPDecodeRGBAInto((IntPtr)srcPtr, srcSize, (IntPtr)dstPtr, (UIntPtr)totalBytes, stride);
            if (result == IntPtr.Zero)
            {
                nativePixels.Dispose();
                throw new InvalidDataException("[SogConverterCore] Failed to decode WebP stream.");
            }
            return nativePixels;
        }
    }

    //!
    //! Burst-compiled parallel job that reconstructs splat positions, scales, rotations, and base colors into 16-byte uint4 GPU structs.
    //!
    [BurstCompile(FloatPrecision.Standard, FloatMode.Fast)]
    private struct PackSplatsJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Rgba32> MeansLow;
        [ReadOnly] public NativeArray<Rgba32> MeansHigh;
        [ReadOnly] public NativeArray<Rgba32> Scales;
        [ReadOnly] public NativeArray<Rgba32> Quats;
        [ReadOnly] public NativeArray<Rgba32> Sh0;

        [ReadOnly] public NativeArray<byte> ScaleRemapLUT;
        [ReadOnly] public NativeArray<byte> ColorRemapLUT;

        public float3 MeansMin;
        public float3 MeansMax;
        public bool IsVersion2;
        public bool IsVersion3;
        public int CoordMode;

        [WriteOnly] public NativeArray<uint4> PackedSplats;

        public void Execute(int i)
        {
            Rgba32 low = MeansLow[i];
            Rgba32 high = MeansHigh[i];
            Rgba32 scalePixel = Scales[i];
            Rgba32 quatPixel = Quats[i];
            Rgba32 colorPixel = Sh0[i];

            float3 t = new float3(
                ((high.R << 8) | low.R) / 65535f,
                ((high.G << 8) | low.G) / 65535f,
                ((high.B << 8) | low.B) / 65535f
            );

            float3 n = math.lerp(MeansMin, MeansMax, t);
            if (IsVersion2)
                n = math.sign(n) * (math.exp(math.abs(n)) - 1.0f);

            float3 position = (CoordMode == 1)
                ? new float3(-n.x, -n.y, n.z)
                : (CoordMode == 2)
                    ? new float3(n.x, n.y, -n.z)
                    : new float3(-n.x, -n.y, -n.z);

            uint3 halfPos = math.f32tof16(position);

            byte r = ColorRemapLUT[colorPixel.R];
            byte g = ColorRemapLUT[colorPixel.G];
            byte b = ColorRemapLUT[colorPixel.B];
            uint word0 = (uint)r | ((uint)g << 8) | ((uint)b << 16) | ((uint)colorPixel.A << 24);

            float qw = 1f, qx = 0f, qy = 0f, qz = 0f;
            if (IsVersion3)
            {
                float3 v = new float3(
                    (quatPixel.R / 255f * 2f - 1f) * math.PI,
                    (quatPixel.G / 255f * 2f - 1f) * math.PI,
                    (quatPixel.B / 255f * 2f - 1f) * math.PI
                );

                float theta = math.length(v);
                if (theta > 1e-6f)
                {
                    float halfTheta = theta * 0.5f;
                    float sinOverTheta = math.sin(halfTheta) / theta;
                    qw = math.cos(halfTheta);
                    qx = v.x * sinOverTheta;
                    qy = v.y * sinOverTheta;
                    qz = v.z * sinOverTheta;
                }
            }
            else
            {
                const float invSqrt2 = 0.70710678118f;
                float da = (quatPixel.R / 255f * 2f - 1f) * invSqrt2;
                float db = (quatPixel.G / 255f * 2f - 1f) * invSqrt2;
                float dc = (quatPixel.B / 255f * 2f - 1f) * invSqrt2;
                float dd = math.sqrt(math.max(0f, 1f - (da * da + db * db + dc * dc)));

                uint srcMode = (uint)quatPixel.A & 0x03u;
                if (srcMode == 0u) { qw = dd; qx = da; qy = db; qz = dc; }
                else if (srcMode == 1u) { qw = da; qx = dd; qy = db; qz = dc; }
                else if (srcMode == 2u) { qw = da; qx = db; qy = dd; qz = dc; }
                else { qw = da; qx = db; qy = dc; qz = dd; }
            }

            if (CoordMode == 1)
            {
                qz = -qz;
            }
            else if (CoordMode == 2)
            {
                qx = -qx;
                qy = -qy;
            }

            float ax = math.abs(qx);
            float ay = math.abs(qy);
            float az = math.abs(qz);
            float aw = math.abs(qw);

            float qa, qb, qc;
            uint quatMode2;

            if (aw >= ax && aw >= ay && aw >= az)
            {
                quatMode2 = 0u;
                float s = (qw < 0f) ? -1f : 1f;
                qa = qx * s; qb = qy * s; qc = qz * s;
            }
            else if (ax >= ay && ax >= az)
            {
                quatMode2 = 1u;
                float s = (qx < 0f) ? -1f : 1f;
                qa = qw * s; qb = qy * s; qc = qz * s;
            }
            else if (ay >= az)
            {
                quatMode2 = 2u;
                float s = (qy < 0f) ? -1f : 1f;
                qa = qw * s; qb = qx * s; qc = qz * s;
            }
            else
            {
                quatMode2 = 3u;
                float s = (qz < 0f) ? -1f : 1f;
                qa = qw * s; qb = qx * s; qc = qy * s;
            }

            const float sqrt2 = 1.41421356237f;
            uint qRByte = (uint)math.clamp(math.round((qa * sqrt2 * 0.5f + 0.5f) * 255f), 0f, 255f);
            uint qGByte = (uint)math.clamp(math.round((qb * sqrt2 * 0.5f + 0.5f) * 255f), 0f, 255f);
            uint qB6 = (uint)math.clamp(math.round((qc * sqrt2 * 0.5f + 0.5f) * 63f), 0f, 63f);

            uint word1 = halfPos.x | (halfPos.y << 16);
            uint word2 = halfPos.z | (qRByte << 16) | (qGByte << 24);

            byte sx = ScaleRemapLUT[scalePixel.R];
            byte sy = ScaleRemapLUT[scalePixel.G];
            byte sz = ScaleRemapLUT[scalePixel.B];

            uint word3 = (uint)sx |
                         ((uint)sy << 8) |
                         ((uint)sz << 16) |
                         (qB6 << 24) |
                         (quatMode2 << 30);

            PackedSplats[i] = new uint4(word0, word1, word2, word3);
        }
    }

    //!
    //! Reads all uncompressed bytes from a ZipArchiveEntry into a managed byte array.
    //!
    //! @param entry The ZIP archive entry to extract.
    //! @return Byte array containing the entry's raw contents.
    //!
    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using (MemoryStream ms = new MemoryStream())
        {
            using (Stream s = entry.Open())
                s.CopyTo(ms);
            return ms.ToArray();
        }
    }
}
#endif
