using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace tracer
{
    //!
    //! Static helper class providing byte-transposed LZ4 compression and decompression for GPU-ready splat buffers.
    //!
    public static unsafe class GsplatCompression
    {
        //!
        //! Transposes 16-byte packed splat structs into SoA byte planes and compresses them using LZ4.
        //!
        //! @param rawSplatBytes Uncompressed interleaved uint4 splat byte span.
        //! @param splatCount Number of splats in the buffer.
        //! @return LZ4-compressed byte array.
        //!
        public static byte[] CompressSplats(ReadOnlySpan<byte> rawUInt4Bytes, int splatCount)
        {
            if (splatCount <= 0 || rawUInt4Bytes.Length < splatCount * 16)
                return Array.Empty<byte>();

            int byteLen = splatCount * 16;
            byte[] transposed = new byte[byteLen];

            // 1. Transpose 16-byte uint4 structs into 16 contiguous byte planes for high compression ratio
            fixed (byte* srcPtr = rawUInt4Bytes)
            fixed (byte* dstPtr = transposed)
            {
                for (int i = 0; i < splatCount; i++)
                {
                    byte* s = srcPtr + i * 16;
                    for (int lane = 0; lane < 16; lane++)
                        dstPtr[lane * splatCount + i] = s[lane];
                }
            }

            // 2. Compress transposed stream with pure-managed LZ4
            return CompressLZ4(transposed);
        }

        //!
        //! Decompresses LZ4 splat planes and re-interleaves them directly into a native uint4 array.
        //!
        //! @param compressedBytes LZ4-compressed splat byte stream.
        //! @param destinationSplats Target NativeArray receiving unpacked uint4 splats.
        //! @param splatCount Expected number of splats.
        //!
        public static void DecompressSplatsToNative(ReadOnlySpan<byte> compressedBytes, NativeArray<uint4> targetSplats, int splatCount)
        {
            if (splatCount <= 0 || !targetSplats.IsCreated)
                return;

            int byteLen = splatCount * 16;
            byte[] transposed = new byte[byteLen];
            DecompressLZ4(compressedBytes, transposed);

            // Re-interleave 16 byte planes directly into GPU-ready NativeArray<uint4>
            byte* dstPtr = (byte*)targetSplats.GetUnsafePtr();
            fixed (byte* srcPtr = transposed)
            {
                for (int i = 0; i < splatCount; i++)
                {
                    byte* d = dstPtr + i * 16;
                    for (int lane = 0; lane < 16; lane++)
                        d[lane] = srcPtr[lane * splatCount + i];
                }
            }
        }

        //!
        //! Transposes 3-byte RGB index tuples into separate R, G, and B planes and compresses them using LZ4.
        //!
        //! @param rgbBytes Uncompressed interleaved RGB byte span.
        //! @param pixelCount Number of RGB tuples.
        //! @return LZ4-compressed byte array.
        //!
        public static byte[] CompressBytes(ReadOnlySpan<byte> rawBytes)
        {
            if (rawBytes.Length == 0) return Array.Empty<byte>();
            return CompressLZ4(rawBytes);
        }

        //!
        //! Decompresses LZ4 RGB planes and re-interleaves them into a destination RGB byte span.
        //!
        //! @param compressedBytes LZ4-compressed RGB byte stream.
        //! @param destinationRgb Target span receiving interleaved RGB bytes.
        //! @param pixelCount Expected number of RGB tuples.
        //!
        public static void DecompressBytes(ReadOnlySpan<byte> compressedBytes, Span<byte> destination)
        {
            if (destination.Length == 0) return;
            DecompressLZ4(compressedBytes, destination);
        }


        //!
        //! Encodes an uncompressed byte span into a self-contained LZ4 block stream with a 4-byte length header.
        //!
        //! @param src Uncompressed input byte span.
        //! @return LZ4-compressed byte array prefixed with the original uncompressed length.
        //!
        private static byte[] CompressLZ4(ReadOnlySpan<byte> src)
        {
            int srcLen = src.Length;
            int maxDstLen = srcLen + (srcLen / 255) + 16;
            byte[] dst = new byte[maxDstLen];

            const int hashLog = 16;
            const int hashSize = 1 << hashLog;
            int* hashTable = stackalloc int[hashSize];
            for (int i = 0; i < hashSize; i++) hashTable[i] = -1;

            fixed (byte* srcBase = src)
            fixed (byte* dstBase = dst)
            {
                byte* ip = srcBase;
                byte* anchor = srcBase;
                byte* iEnd = srcBase + srcLen;
                byte* mflimit = iEnd - 12;
                byte* matchLimit = iEnd - 5;
                byte* op = dstBase;

                if (srcLen >= 13)
                {
                    ip++;
                    while (ip <= mflimit)
                    {
                        uint seq = *(uint*)ip;
                        uint h = (seq * 2654435761u) >> (32 - hashLog);
                        int refIdx = hashTable[h];
                        hashTable[h] = (int)(ip - srcBase);

                        byte* refPtr = srcBase + refIdx;
                        if (refIdx < 0 || (ip - refPtr) > 65535 || *(uint*)refPtr != seq)
                        {
                            ip++;
                            continue;
                        }

                        // Emit literal run
                        int litLen = (int)(ip - anchor);
                        byte* token = op++;
                        if (litLen >= 15)
                        {
                            *token = 0xF0;
                            int rem = litLen - 15;
                            while (rem >= 255) { *op++ = 255; rem -= 255; }
                            *op++ = (byte)rem;
                        }
                        else
                        {
                            *token = (byte)(litLen << 4);
                        }

                        Buffer.MemoryCopy(anchor, op, maxDstLen - (op - dstBase), litLen);
                        op += litLen;

                        // Emit match offset (little-endian uint16)
                        ushort offset = (ushort)(ip - refPtr);
                        *(ushort*)op = offset;
                        op += 2;

                        // Count match length
                        ip += 4;
                        refPtr += 4;
                        byte* matchStart = ip;
                        while (ip < matchLimit && *ip == *refPtr) { ip++; refPtr++; }

                        int matchLen = (int)(ip - matchStart);
                        if (matchLen >= 15)
                        {
                            *token |= 0x0F;
                            int rem = matchLen - 15;
                            while (rem >= 255) { *op++ = 255; rem -= 255; }
                            *op++ = (byte)rem;
                        }
                        else
                        {
                            *token |= (byte)matchLen;
                        }

                        anchor = ip;
                    }
                }

                // Emit last literals
                int lastLit = (int)(iEnd - anchor);
                byte* lastToken = op++;
                if (lastLit >= 15)
                {
                    *lastToken = 0xF0;
                    int rem = lastLit - 15;
                    while (rem >= 255) { *op++ = 255; rem -= 255; }
                    *op++ = (byte)rem;
                }
                else
                {
                    *lastToken = (byte)(lastLit << 4);
                }
                Buffer.MemoryCopy(anchor, op, maxDstLen - (op - dstBase), lastLit);
                op += lastLit;

                int finalLen = (int)(op - dstBase);
                byte[] trimmed = new byte[finalLen];
                Buffer.BlockCopy(dst, 0, trimmed, 0, finalLen);
                return trimmed;
            }
        }

        //!
        //! Decodes a length-prefixed LZ4 block stream into a pre-allocated destination byte span.
        //!
        //! @param src LZ4-compressed input byte span prefixed with the 4-byte uncompressed length.
        //! @param dst Pre-allocated destination span receiving the decompressed bytes.
        //!
        private static void DecompressLZ4(ReadOnlySpan<byte> src, Span<byte> dst)
        {
            fixed (byte* srcBase = src)
            fixed (byte* dstBase = dst)
            {
                byte* ip = srcBase;
                byte* iEnd = srcBase + src.Length;
                byte* op = dstBase;
                byte* oEnd = dstBase + dst.Length;

                while (ip < iEnd)
                {
                    byte token = *ip++;
                    int litLen = token >> 4;
                    if (litLen == 15)
                    {
                        byte s;
                        do { s = *ip++; litLen += s; } while (s == 255);
                    }

                    if (litLen > 0)
                    {
                        Buffer.MemoryCopy(ip, op, oEnd - op, litLen);
                        ip += litLen;
                        op += litLen;
                    }

                    if (ip >= iEnd) break;

                    ushort offset = *(ushort*)ip;
                    ip += 2;
                    byte* match = op - offset;

                    int matchLen = (token & 0x0F) + 4;
                    if ((token & 0x0F) == 15)
                    {
                        byte s;
                        do { s = *ip++; matchLen += s; } while (s == 255);
                    }

                    for (int m = 0; m < matchLen; m++)
                        *op++ = *match++;
                }
            }
        }

        //!
        //! Transposes 3-byte RGB index tuples into separate R, G, and B planes and compresses them using LZ4.
        //!
        //! @param rgbBytes Uncompressed interleaved RGB byte span.
        //! @param pixelCount Number of RGB tuples.
        //! @return LZ4-compressed byte array.
        //!
        public static byte[] CompressRGB(ReadOnlySpan<byte> rgbBytes, int pixelCount)
        {
            if (pixelCount <= 0 || rgbBytes.Length < pixelCount * 3)
                return Array.Empty<byte>();

            byte[] transposed = new byte[pixelCount * 3];
            fixed (byte* srcPtr = rgbBytes)
            fixed (byte* dstPtr = transposed)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    byte* s = srcPtr + i * 3;
                    dstPtr[i] = s[0];
                    dstPtr[pixelCount + i] = s[1];
                    dstPtr[pixelCount * 2 + i] = s[2];
                }
            }
            return CompressLZ4(transposed);
        }

        //!
        //! Decompresses LZ4 RGB planes and re-interleaves them into a destination RGB byte span.
        //!
        //! @param compressedBytes LZ4-compressed RGB byte stream.
        //! @param destinationRgb Target span receiving interleaved RGB bytes.
        //! @param pixelCount Expected number of RGB tuples.
        //!
        public static void DecompressRGB(ReadOnlySpan<byte> compressedBytes, Span<byte> destinationRgb, int pixelCount)
        {
            if (pixelCount <= 0 || destinationRgb.Length < pixelCount * 3)
                return;

            byte[] transposed = new byte[pixelCount * 3];
            DecompressLZ4(compressedBytes, transposed);

            fixed (byte* srcPtr = transposed)
            fixed (byte* dstPtr = destinationRgb)
            {
                for (int i = 0; i < pixelCount; i++)
                {
                    byte* d = dstPtr + i * 3;
                    d[0] = srcPtr[i];
                    d[1] = srcPtr[pixelCount + i];
                    d[2] = srcPtr[pixelCount * 2 + i];
                }
            }
        }

    }
}
