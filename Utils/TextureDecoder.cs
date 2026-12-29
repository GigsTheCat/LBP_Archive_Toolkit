using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace LbpArchiveToolkit.Utils
{
    public enum CompressedTextureFormat : byte
    {
        None = 0,
        Bc1 = 1, // DXT1
        Bc2 = 2, // DXT3
        Bc3 = 3  // DXT5
    }

    public sealed record CompressedTextureData(
        CompressedTextureFormat Format,
        int Width,
        int Height,
        int MipCount,
        byte[] Data,
        int[] MipOffsets,
        int[] MipRowPitches,
        int[] MipSizes,
        bool HasMeaningfulAlpha);

    public static class TextureDecoder
    {
        public static byte[] EncodeBgraToPng(byte[] bgraPixels, int width, int height)
        {
            if (bgraPixels == null || bgraPixels.Length < width * height * 4 || width <= 0 || height <= 0)
                return Array.Empty<byte>();

            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);

            // 1. PNG Header Signature
            w.Write((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

            // 2. IHDR Chunk (Image Header)
            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
            ihdr[8] = 8;  // 8 bits per channel
            ihdr[9] = 6;  // ColorType 6 = RGBA
            ihdr[10] = 0; // Compression Method (Deflate)
            ihdr[11] = 0; // Filter Method (Standard)
            ihdr[12] = 0; // Interlace (None)
            WritePngChunk(w, "IHDR"u8, ihdr);

            // 3. Convert BGRA to RGBA + Add Filter Byte 0x00 per scanline
            int rowStride = width * 4;
            byte[] rawScanlines = new byte[height * (rowStride + 1)];

            for (int y = 0; y < height; y++)
            {
                int srcOffset = y * rowStride;
                int dstOffset = y * (rowStride + 1);

                rawScanlines[dstOffset] = 0x00; // Filter Type 0 (None)

                for (int x = 0; x < width; x++)
                {
                    int srcPix = srcOffset + (x * 4);
                    int dstPix = dstOffset + 1 + (x * 4);

                    rawScanlines[dstPix + 0] = bgraPixels[srcPix + 2]; // R
                    rawScanlines[dstPix + 1] = bgraPixels[srcPix + 1]; // G
                    rawScanlines[dstPix + 2] = bgraPixels[srcPix + 0]; // B
                    rawScanlines[dstPix + 3] = bgraPixels[srcPix + 3]; // A
                }
            }

            // 4. IDAT Chunk (Compressed Pixel Data using BCL ZLibStream)
            using (var idatMs = new MemoryStream())
            {
                using (var zlib = new ZLibStream(idatMs, CompressionLevel.Optimal, leaveOpen: true))
                {
                    zlib.Write(rawScanlines, 0, rawScanlines.Length);
                }
                WritePngChunk(w, "IDAT"u8, idatMs.ToArray());
            }

            // 5. IEND Chunk (End of PNG)
            WritePngChunk(w, "IEND"u8, ReadOnlySpan<byte>.Empty);

            return ms.ToArray();
        }

        private static void WritePngChunk(BinaryWriter w, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> chunkData)
        {
            w.WriteUInt32BE((uint)chunkData.Length);
            w.Write(chunkType);
            if (chunkData.Length > 0) w.Write(chunkData);

            uint crc = CalculateCrc32(chunkType, chunkData);
            w.WriteUInt32BE(crc);
        }

        private static uint CalculateCrc32(ReadOnlySpan<byte> data1, ReadOnlySpan<byte> data2)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < data1.Length; i++)
            {
                crc ^= data1[i];
                for (int j = 0; j < 8; j++)
                    crc = (crc >> 1) ^ (0xEDB88320 * (crc & 1));
            }
            for (int i = 0; i < data2.Length; i++)
            {
                crc ^= data2[i];
                for (int j = 0; j < 8; j++)
                    crc = (crc >> 1) ^ (0xEDB88320 * (crc & 1));
            }
            return ~crc;
        }

        public static byte[] DecodeToPngCentered(byte[] resourceData)
        {
            var (pixels, w, h) = DecodeToBgraRaw(resourceData, -1, scaleAndCenter: true);
            if (pixels == null) return Array.Empty<byte>();

            try
            {
                return EncodeBgraToPng(pixels, w, h);
            }
            finally
            {
                if (w > 0 && h > 0) ArrayPool<byte>.Shared.Return(pixels);
            }
        }

        private const uint MAGIC_PNG = 0x89504E47;
        private const uint MAGIC_JPEG_MASK = 0xFFFF0000;
        private const uint MAGIC_JPEG = 0xFFD80000;
        private const uint MAGIC_DDS = 0x44445320; // 'DDS '
        
        private const uint FOURCC_DXT1 = 0x31545844; // 'DXT1'
        private const uint FOURCC_DXT3 = 0x33545844; // 'DXT3'
        private const uint FOURCC_DXT5 = 0x35545844; // 'DXT5'

        private const byte FMT_B8 = 0x81;
        private const byte FMT_A1R5G5B5 = 0x82;
        private const byte FMT_A4R4G4B4 = 0x83;
        private const byte FMT_R5G6B5 = 0x84;
        private const byte FMT_A8R8G8B8 = 0x85;
        private const byte FMT_DXT1 = 0x86;
        private const byte FMT_DXT3 = 0x87;
        private const byte FMT_DXT5 = 0x88;
        private const byte FMT_X8R8G8B8 = 0x89;

        public static (byte[]? pixels, int width, int height) DecodeToBgraRaw(byte[] resourceData, int dataLength = -1, bool scaleAndCenter = false)
        {
            return DecodeToBgraOrExternal(
                resourceData,
                dataLength,
                scaleAndCenter,
                static (bgra, w, h) => (bgra, w, h),
                static externalBytes => (externalBytes.ToArray(), 0, 0),
                (null, 0, 0));
        }

        /// <summary>
        /// Attempts to extract a GPU-ready BC1/BC2/BC3 (DXT1/DXT3/DXT5) texture payload with its
        /// authored mipmap chain directly from a DDS, TEX+DDS, or GTF resource without decoding
        /// blocks on the CPU. Returns false for non-BC formats, cubemaps/3D textures, dimensions
        /// not divisible by 4, or large single-mip textures that still need GPU mip generation.
        /// </summary>
        public static bool TryDecodeToCompressed(byte[]? resourceData, int dataLength, out CompressedTextureData? compressed)
        {
            compressed = null;
            if (resourceData == null) return false;
            if (dataLength == -1) dataLength = resourceData.Length;
            if (dataLength < 36 || dataLength > resourceData.Length) return false;

            uint magic = BinaryPrimitives.ReadUInt32BigEndian(resourceData.AsSpan(0, 4));
            if (magic == MAGIC_PNG || (magic & MAGIC_JPEG_MASK) == MAGIC_JPEG)
                return false;

            if (magic == MAGIC_DDS)
                return TryBuildCompressedFromDds(resourceData.AsSpan(0, dataLength), out compressed);

            byte res0 = resourceData[0], res1 = resourceData[1], res2 = resourceData[2], method = resourceData[3];
            bool isTex = res0 == (byte)'T' && res1 == (byte)'E' && res2 == (byte)'X';
            bool isGtf = res0 == (byte)'G' && res1 == (byte)'T' && res2 == (byte)'F';
            if (!isTex && !isGtf) return false;
            if (method != (byte)' ' && method != (byte)'b' && !(isGtf && method == (byte)'s')) return false;

            byte format = 0;
            bool isLinear = false;
            bool isStandardGtfHeader = false;
            int mipCount = 1, width = 0, height = 0;
            int chunkHeaderPos;

            if (isGtf)
            {
                if (TryReadGtfHeader(resourceData, dataLength, 0x04, out format, out isLinear, out mipCount, out width, out height, out int stdChunkPos))
                {
                    if (resourceData[0x04 + 2] != 2 || resourceData[0x04 + 3] != 0)
                        return false;
                    isStandardGtfHeader = true;
                    chunkHeaderPos = stdChunkPos;
                }
                else if (dataLength >= 48 && TryReadGtfHeader(resourceData, dataLength, 0x14, out format, out isLinear, out mipCount, out width, out height, out int legacyChunkPos))
                {
                    if (resourceData[0x14 + 2] != 2 || resourceData[0x14 + 3] != 0)
                        return false;
                    chunkHeaderPos = legacyChunkPos;
                }
                else
                {
                    return false;
                }

                if (format != FMT_DXT1 && format != FMT_DXT3 && format != FMT_DXT5)
                    return false;
                if (width < 4 || height < 4 || (width & 3) != 0 || (height & 3) != 0)
                    return false;
            }
            else
            {
                if (dataLength < 44) return false;
                chunkHeaderPos = 4;
            }

            if (chunkHeaderPos + 4 > dataLength) return false;
            ushort numChunks = BinaryPrimitives.ReadUInt16BigEndian(resourceData.AsSpan(chunkHeaderPos + 2, 2));
            int tablePos = chunkHeaderPos + 4;
            if ((long)numChunks * 4 > dataLength - tablePos) return false;

            long totalDecompSize = 0;
            for (int i = 0; i < numChunks; i++)
                totalDecompSize += BinaryPrimitives.ReadUInt16BigEndian(resourceData.AsSpan(tablePos + i * 4 + 2, 2));

            const long MaxAllowedTextureSize = 32 * 1024 * 1024;
            if (totalDecompSize <= 0 || totalDecompSize > MaxAllowedTextureSize)
                return false;

            byte[] finalData = ArrayPool<byte>.Shared.Rent((int)totalDecompSize);
            byte[]? unswizzled = null;
            ZLibDecoder? zlibDecoder = null;
            bool decoderUsed = false;

            try
            {
                int srcPos = tablePos + numChunks * 4;
                int dstPos = 0;
                for (int i = 0; i < numChunks; i++)
                {
                    ushort compSize = BinaryPrimitives.ReadUInt16BigEndian(resourceData.AsSpan(tablePos + i * 4, 2));
                    ushort decompSize = BinaryPrimitives.ReadUInt16BigEndian(resourceData.AsSpan(tablePos + i * 4 + 2, 2));
                    if (compSize > dataLength - srcPos) return false;

                    if (compSize == decompSize)
                    {
                        Buffer.BlockCopy(resourceData, srcPos, finalData, dstPos, compSize);
                    }
                    else
                    {
                        zlibDecoder ??= new ZLibDecoder();
                        if (decoderUsed) zlibDecoder.Reset();
                        decoderUsed = true;

                        var status = zlibDecoder.Decompress(
                            resourceData.AsSpan(srcPos, compSize),
                            finalData.AsSpan(dstPos, decompSize),
                            out _,
                            out int bytesWritten);
                        if (status != OperationStatus.Done || bytesWritten != decompSize)
                            return false;
                    }
                    srcPos += compSize;
                    dstPos += decompSize;
                }

                if (isTex)
                {
                    if (totalDecompSize < 128 || finalData[0] != 'D' || finalData[1] != 'D' || finalData[2] != 'S' || finalData[3] != ' ')
                        return false;
                    return TryBuildCompressedFromDds(finalData.AsSpan(0, (int)totalDecompSize), out compressed);
                }

                // GTF DXT1/3/5 path (matches DecodeToBgraOrExternal byte ordering & unswizzle rules).
                int validLen = (int)totalDecompSize;
                if (!isLinear && !isStandardGtfHeader)
                {
                    unswizzled = Unswizzle(finalData, format, width, height, mipCount);
                    var tmp = finalData;
                    finalData = unswizzled;
                    unswizzled = tmp;
                    validLen = Math.Min(validLen, finalData.Length);
                }

                if (!isStandardGtfHeader)
                {
                    var span16 = MemoryMarshal.Cast<byte, ushort>(finalData.AsSpan(0, validLen));
                    ref ushort spanRef = ref MemoryMarshal.GetReference(span16);
                    int i = 0;
                    if (Vector256.IsHardwareAccelerated && span16.Length >= 16)
                    {
                        for (; i <= span16.Length - 16; i += 16)
                        {
                            var v = Vector256.LoadUnsafe(ref spanRef, (nuint)i);
                            Vector256.BitwiseOr(Vector256.ShiftRightLogical(v, 8), Vector256.ShiftLeft(v, 8))
                                .StoreUnsafe(ref spanRef, (nuint)i);
                        }
                    }
                    for (; i < span16.Length; i++)
                        System.Runtime.CompilerServices.Unsafe.Add(ref spanRef, i) = BinaryPrimitives.ReverseEndianness(System.Runtime.CompilerServices.Unsafe.Add(ref spanRef, i));
                }

                var bcFmt = MapCompressedFormat(format);
                return TryBuildCompressedFromRawDxt(finalData.AsSpan(0, validLen), bcFmt, width, height, mipCount, out compressed);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(finalData);
                if (unswizzled != null && !ReferenceEquals(unswizzled, finalData))
                    ArrayPool<byte>.Shared.Return(unswizzled);
                zlibDecoder?.Dispose();
            }
        }

        /// <summary>
        /// Decodes mip 0 of a compressed BC1/BC2/BC3 texture to BGRA32 (used lazily only when a
        /// CPU consumer such as material baking or tile-seam inspection needs raw pixels).
        /// </summary>
        public static DecodedStickerImage? TryDecompressCompressedToBgra(CompressedTextureData? compressed)
        {
            if (compressed == null || compressed.Width <= 0 || compressed.Height <= 0 || compressed.MipOffsets.Length == 0)
                return null;

            byte fmt = compressed.Format switch
            {
                CompressedTextureFormat.Bc1 => FMT_DXT1,
                CompressedTextureFormat.Bc2 => FMT_DXT3,
                CompressedTextureFormat.Bc3 => FMT_DXT5,
                _ => (byte)0
            };
            if (fmt == 0) return null;

            int mip0Offset = compressed.MipOffsets[0];
            int mip0Size = compressed.MipSizes[0];
            if (mip0Offset < 0 || mip0Size <= 0 || mip0Offset + mip0Size > compressed.Data.Length)
                return null;

            byte[] rented = DecodeFormatToBgra32(compressed.Data, mip0Offset, mip0Size, fmt, compressed.Width, compressed.Height);
            int byteCount = compressed.Width * compressed.Height * 4;
            if (rented.Length < byteCount)
            {
                if (rented.Length > 0) ArrayPool<byte>.Shared.Return(rented);
                return null;
            }
            try
            {
                byte[] copy = new byte[byteCount];
                Buffer.BlockCopy(rented, 0, copy, 0, byteCount);
                return new DecodedStickerImage(copy, compressed.Width, compressed.Height)
                {
                    KnownHasMeaningfulAlpha = compressed.HasMeaningfulAlpha
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static CompressedTextureFormat MapCompressedFormat(byte fmt) => fmt switch
        {
            FMT_DXT1 => CompressedTextureFormat.Bc1,
            FMT_DXT3 => CompressedTextureFormat.Bc2,
            FMT_DXT5 => CompressedTextureFormat.Bc3,
            _ => CompressedTextureFormat.None
        };

        private static bool TryBuildCompressedFromDds(ReadOnlySpan<byte> dds, out CompressedTextureData? compressed)
        {
            compressed = null;
            if (dds.Length < 128) return false;

            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(4, 4));
            if (headerSize < 124 || headerSize > (uint)dds.Length - 4u) return false;
            int dataOffset = 4 + (int)headerSize;
            if (dataOffset >= dds.Length) return false;

            int height = BinaryPrimitives.ReadInt32LittleEndian(dds.Slice(12, 4));
            int width = BinaryPrimitives.ReadInt32LittleEndian(dds.Slice(16, 4));
            int mipCount = BinaryPrimitives.ReadInt32LittleEndian(dds.Slice(28, 4));
            if (mipCount <= 0) mipCount = 1;

            uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(80, 4));
            uint fourCC = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(84, 4));
            uint caps2 = BinaryPrimitives.ReadUInt32LittleEndian(dds.Slice(112, 4));

            // Only 2D textures (skip cubemaps and 3D volume textures).
            if ((caps2 & 0x0000FE00u) != 0 || (caps2 & 0x00200000u) != 0)
                return false;
            if ((pfFlags & 0x4u) == 0)
                return false;

            CompressedTextureFormat bcFmt = fourCC switch
            {
                FOURCC_DXT1 => CompressedTextureFormat.Bc1,
                FOURCC_DXT3 => CompressedTextureFormat.Bc2,
                FOURCC_DXT5 => CompressedTextureFormat.Bc3,
                _ => CompressedTextureFormat.None
            };
            if (bcFmt == CompressedTextureFormat.None)
                return false;

            return TryBuildCompressedFromRawDxt(dds.Slice(dataOffset), bcFmt, width, height, mipCount, out compressed);
        }

        private static bool TryBuildCompressedFromRawDxt(
            ReadOnlySpan<byte> payload,
            CompressedTextureFormat bcFmt,
            int width,
            int height,
            int requestedMips,
            out CompressedTextureData? compressed)
        {
            compressed = null;
            if (bcFmt == CompressedTextureFormat.None || width < 4 || height < 4 || (width & 3) != 0 || (height & 3) != 0)
                return false;
            if ((long)width * height > 4194304)
                return false;

            int blockBytes = bcFmt == CompressedTextureFormat.Bc1 ? 8 : 16;
            int maxMips = Math.Clamp(requestedMips, 1, 16);

            Span<int> tmpOffsets = stackalloc int[16];
            Span<int> tmpPitches = stackalloc int[16];
            Span<int> tmpSizes = stackalloc int[16];

            int offset = 0;
            int validMips = 0;
            for (int m = 0; m < maxMips; m++)
            {
                int mw = Math.Max(1, width >> m);
                int mh = Math.Max(1, height >> m);
                int bx = (mw + 3) / 4;
                int by = (mh + 3) / 4;
                int rowPitch = bx * blockBytes;
                long mipSizeLong = (long)rowPitch * by;
                if (mipSizeLong <= 0 || offset + mipSizeLong > payload.Length)
                    break;

                int mipSize = (int)mipSizeLong;
                tmpOffsets[validMips] = offset;
                tmpPitches[validMips] = rowPitch;
                tmpSizes[validMips] = mipSize;
                validMips++;
                offset += mipSize;

                if (mw == 1 && mh == 1)
                    break;
            }

            if (validMips == 0)
                return false;
            // Preserve identical angled-view filtering for large un-mipped textures by falling back
            // to BGRA + GPU GenerateMips.
            if (validMips == 1 && Math.Max(width, height) >= 64)
                return false;

            byte[] dataCopy = new byte[offset];
            payload.Slice(0, offset).CopyTo(dataCopy);

            bool hasAlpha = HasMeaningfulAlphaInCompressedMip0(bcFmt, dataCopy.AsSpan(0, tmpSizes[0]));
            compressed = new CompressedTextureData(
                bcFmt,
                width,
                height,
                validMips,
                dataCopy,
                tmpOffsets[..validMips].ToArray(),
                tmpPitches[..validMips].ToArray(),
                tmpSizes[..validMips].ToArray(),
                hasAlpha);
            return true;
        }

        internal static bool HasMeaningfulAlphaInCompressedMip0(CompressedTextureFormat format, ReadOnlySpan<byte> mip0)
        {
            if (format == CompressedTextureFormat.Bc1)
            {
                for (int off = 0; off + 8 <= mip0.Length; off += 8)
                {
                    ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(mip0.Slice(off, 2));
                    ushort c1 = BinaryPrimitives.ReadUInt16LittleEndian(mip0.Slice(off + 2, 2));
                    if (c0 <= c1)
                    {
                        uint idx = BinaryPrimitives.ReadUInt32LittleEndian(mip0.Slice(off + 4, 4));
                        if (((idx & (idx >> 1)) & 0x55555555u) != 0)
                            return true;
                    }
                }
                return false;
            }

            if (format == CompressedTextureFormat.Bc2)
            {
                for (int off = 0; off + 16 <= mip0.Length; off += 16)
                {
                    if (BinaryPrimitives.ReadUInt64LittleEndian(mip0.Slice(off, 8)) != ulong.MaxValue)
                        return true;
                }
                return false;
            }

            if (format == CompressedTextureFormat.Bc3)
            {
                Span<int> alphas = stackalloc int[8];
                for (int off = 0; off + 16 <= mip0.Length; off += 16)
                {
                    int a0 = mip0[off];
                    int a1 = mip0[off + 1];
                    if (a0 > a1 && a0 >= 250 && a1 >= 250)
                        continue;

                    alphas[0] = a0;
                    alphas[1] = a1;
                    if (a0 > a1)
                    {
                        for (int i = 2; i < 8; i++) alphas[i] = ((8 - i) * a0 + (i - 1) * a1) / 7;
                    }
                    else
                    {
                        for (int i = 2; i < 6; i++) alphas[i] = ((6 - i) * a0 + (i - 1) * a1) / 5;
                        alphas[6] = 0;
                        alphas[7] = 255;
                    }

                    ulong idx = BinaryPrimitives.ReadUInt32LittleEndian(mip0.Slice(off + 2, 4)) |
                                ((ulong)BinaryPrimitives.ReadUInt16LittleEndian(mip0.Slice(off + 6, 2)) << 32);
                    for (int p = 0; p < 16; p++)
                    {
                        if (alphas[(int)(idx & 7)] < 250)
                            return true;
                        idx >>= 3;
                    }
                }
                return false;
            }

            return false;
        }

        internal static TResult DecodeToBgraOrExternal<TResult>(
            byte[] resourceData,
            int dataLength,
            bool scaleAndCenter,
            Func<byte[], int, int, TResult> onBgraDecoded,
            Func<ReadOnlyMemory<byte>, TResult> onExternalImage,
            TResult failureResult)
        {
            if (resourceData == null) return failureResult;
            if (dataLength == -1) dataLength = resourceData.Length;
            if (dataLength < 4 || dataLength > resourceData.Length) return failureResult;

            uint magic = BinaryPrimitives.ReadUInt32BigEndian(resourceData.AsSpan(0, 4));

            if (magic == MAGIC_PNG || (magic & MAGIC_JPEG_MASK) == MAGIC_JPEG)
            {
                // External framework must decode these standard formats.
                return onExternalImage(resourceData.AsMemory(0, dataLength));
            }

            if (dataLength < 36) return failureResult;

            byte[]? bgraData = null;
            int width = 0, height = 0;

            if (magic == MAGIC_DDS)
            {
                var (ddsBgra, ddsWidth, ddsHeight) = DecodeDdsToBgra(resourceData, dataLength, scaleAndCenter);
                if (ddsBgra == null || ddsBgra.Length == 0 || ddsWidth <= 0 || ddsHeight <= 0)
                    return failureResult;
                return onBgraDecoded(ddsBgra, ddsWidth, ddsHeight);
            }
            else
            {
                byte format = 0;
                using var ms = new MemoryStream(resourceData, 0, dataLength);
                using var br = new BinaryReader(ms);

                byte[] resrcType = br.ReadBytes(3);
                byte method = br.ReadByte();

                string typeStr = System.Text.Encoding.ASCII.GetString(resrcType);
                if (typeStr != "TEX" && typeStr != "GTF") return failureResult;

                // Binary resources use 0x62 ('b'); LBP GTF/TEX textures use 0x20 (' ');
                // PS3 swizzled GTF resources use 0x73 ('s').
                // Encrypted/text variants ('e' / 't') are unsupported and must not be parsed.
                if (method != (byte)' ' && method != (byte)'b' && !(typeStr == "GTF" && method == (byte)'s')) return failureResult;

                int mipCount = 1;
                bool isLinear = false;
                bool isStandardGtfHeader = false;

            if (typeStr == "GTF")
            {
                // Standard cwlib/PS3 GTF resources place CellGcmTexture immediately at offset 0x04
                // (24 bytes, chunk table starts at 0x1C / 28). Legacy archive/synthetic GTF buffers
                // place CellGcmTexture at offset 0x14 (chunk table starts at 0x2C / 44).
                if (TryReadGtfHeader(resourceData, dataLength, 0x04, out format, out isLinear, out mipCount, out width, out height, out int stdChunkPos))
                {
                    isStandardGtfHeader = true;
                    br.BaseStream.Position = stdChunkPos;
                }
                else if (dataLength >= 48 && TryReadGtfHeader(resourceData, dataLength, 0x14, out format, out isLinear, out mipCount, out width, out height, out int legacyChunkPos))
                {
                    br.BaseStream.Position = legacyChunkPos;
                }
                else
                {
                    return failureResult;
                }
            }
            else
            {
                if (dataLength < 44) return failureResult;
                br.BaseStream.Position = 4; // Go to the chunk count in TEX
            }

            // Both the padding ushort and numChunks must fit before reading them.
            if (br.BaseStream.Position + 4 > dataLength) return failureResult;

            br.ReadUInt16();
            ushort numChunks = BigEndianUInt16(br);

            var chunkInfos = new System.Collections.Generic.List<(ushort comp, ushort decomp)>();
            long totalDecompSize = 0;

            // The full chunk table must fit in the remaining bytes before looping.
            if ((long)numChunks * 4 > dataLength - br.BaseStream.Position)
                return failureResult;

            for (int i = 0; i < numChunks; i++)
            {
                ushort compSize = BigEndianUInt16(br);
                ushort decompSize = BigEndianUInt16(br);
                chunkInfos.Add((compSize, decompSize));
                totalDecompSize += decompSize;
            }

            const long MaxAllowedTextureSize = 32 * 1024 * 1024; // 32 MB limit
            if (totalDecompSize > MaxAllowedTextureSize || totalDecompSize <= 0)
            {
                return failureResult;
            }

            // Rent from pool to completely bypass Large Object Heap fragmentation
            byte[] finalData = System.Buffers.ArrayPool<byte>.Shared.Rent((int)totalDecompSize);
            byte[]? unswizzled = null;
            ZLibDecoder? zlibDecoder = null;
            bool decoderUsed = false;

            try
            {
                int currentPos = 0;
                for (int i = 0; i < numChunks; i++)
                {
                    var info = chunkInfos[i];
                    if (info.comp > dataLength - br.BaseStream.Position) return failureResult;
                    if (info.comp == info.decomp)
                    {
                        int uncompBytesRead = br.Read(finalData, currentPos, info.comp);
                        if (uncompBytesRead != info.comp) return failureResult;
                    }
                    else
                    {
                        zlibDecoder ??= new ZLibDecoder();
                        if (decoderUsed) zlibDecoder.Reset();
                        decoderUsed = true;

                        ReadOnlySpan<byte> compressed = resourceData.AsSpan((int)br.BaseStream.Position, info.comp);
                        br.BaseStream.Position += info.comp;

                        // Corrupt or truncated zlib payloads must not surface as exceptions:
                        // any status other than Done with the exact decomp size is rejected.
                        var status = zlibDecoder.Decompress(compressed, finalData.AsSpan(currentPos, info.decomp), out _, out int bytesWritten);
                        if (status != OperationStatus.Done || bytesWritten != info.decomp) return failureResult;
                    }
                    currentPos += info.decomp;
                }

                if (typeStr == "TEX")
                {
                    if (totalDecompSize >= 128 && finalData[0] == 'D' && finalData[1] == 'D' && finalData[2] == 'S' && finalData[3] == ' ')
                    {
                        var (embeddedBgra, embeddedWidth, embeddedHeight) = DecodeDdsToBgra(finalData, (int)totalDecompSize, scaleAndCenter);
                        if (embeddedBgra == null || embeddedBgra.Length == 0 || embeddedWidth <= 0 || embeddedHeight <= 0)
                            return failureResult;
                        return onBgraDecoded(embeddedBgra, embeddedWidth, embeddedHeight);
                    }
                    else
                    {
                        // It's standard image data (PNG/JPG inside a TEX wrapper). The slice is
                        // valid only until this callback returns, while finalData is still rented.
                        return onExternalImage(finalData.AsMemory(0, (int)totalDecompSize));
                    }
                }
                else // GTF files are raw console textures that need unswizzling
                {
                    bool isDxt = format == FMT_DXT1 || format == FMT_DXT3 || format == FMT_DXT5;

                    // Standard cwlib/PS3 GTF textures (header at 0x04) store DXT1/3/5 blocks in
                    // linear little-endian DDS order; only non-DXT formats are Morton-swizzled and
                    // big-endian. Legacy 0x14-offset GTF buffers retain their existing unswizzle + swap path.
                    if (!isLinear && !(isStandardGtfHeader && isDxt))
                    {
                        // Unswizzle rents a new array for mapping, so swap their references so it's disposed
                        unswizzled = Unswizzle(finalData, format, width, height, mipCount);
                        var temp = finalData;
                        finalData = unswizzled;
                        unswizzled = temp;
                    }

                    // Restore 16-bit blocks back to Little-Endian for legacy 0x14-offset GTF buffers (using Vector512 / Vector256)
                    int validLength = Math.Min((int)totalDecompSize, finalData.Length);
                    if (!isStandardGtfHeader && isDxt)
                    {
                        var span16 = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(finalData.AsSpan(0, validLength));
                        ref ushort spanRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(span16);
                        int i = 0;

                        if (System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated && span16.Length >= 32)
                        {
                            for (; i <= span16.Length - 32; i += 32)
                            {
                                var v = System.Runtime.Intrinsics.Vector512.LoadUnsafe(ref spanRef, (nuint)i);
                                var swapped = System.Runtime.Intrinsics.Vector512.BitwiseOr(
                                    System.Runtime.Intrinsics.Vector512.ShiftRightLogical(v, 8),
                                    System.Runtime.Intrinsics.Vector512.ShiftLeft(v, 8));
                                swapped.StoreUnsafe(ref spanRef, (nuint)i);
                            }
                        }
                        else if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated && span16.Length >= 16)
                        {
                            for (; i <= span16.Length - 16; i += 16)
                            {
                                var v = System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref spanRef, (nuint)i);
                                var swapped = System.Runtime.Intrinsics.Vector256.BitwiseOr(
                                    System.Runtime.Intrinsics.Vector256.ShiftRightLogical(v, 8),
                                    System.Runtime.Intrinsics.Vector256.ShiftLeft(v, 8));
                                swapped.StoreUnsafe(ref spanRef, (nuint)i);
                            }
                        }

                        for (; i < span16.Length; i++)
                        {
                            System.Runtime.CompilerServices.Unsafe.Add(ref spanRef, i) = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(System.Runtime.CompilerServices.Unsafe.Add(ref spanRef, i));
                        }
                    }
                }

                if (width > 0 && height > 0)
                    {
                        bgraData = DecodeFormatToBgra32(finalData, 0, Math.Min((int)totalDecompSize, finalData.Length), format, width, height, swapEndianness: true);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(finalData);
                    if (unswizzled != null && !ReferenceEquals(unswizzled, finalData)) ArrayPool<byte>.Shared.Return(unswizzled);
                    zlibDecoder?.Dispose();
                }
            }

            if (bgraData == null || bgraData.Length == 0 || width == 0 || height == 0)
                return failureResult;

            if (scaleAndCenter)
            {
                byte[] scaledBgra = ScaleAndCenterBgraRaw(bgraData, width, height, out int outW, out int outH);
                if (bgraData != scaledBgra)
                    ArrayPool<byte>.Shared.Return(bgraData);

                return onBgraDecoded(scaledBgra, outW, outH);
            }

            return onBgraDecoded(bgraData, width, height);
        }

        private static (byte[]? pixels, int width, int height) DecodeDdsToBgra(byte[] data, int dataLength, bool scaleAndCenter)
        {
            if (data == null || dataLength < 44 || dataLength > data.Length)
                return (null, 0, 0);

            var span = data.AsSpan();
            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(4));
            // Guard against malformed DDS files where 4 + headerSize would overflow int/uint.
            // dataLength is >= 44 here, so (uint)dataLength - 4 cannot underflow.
            if (headerSize > (uint)dataLength - 4u) return (null, 0, 0);
            int dataOffset = 4 + (int)headerSize;
            if (dataLength < dataOffset || dataLength < 128)
                return (null, 0, 0);

            int width = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(16));
            int height = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(12));

            uint pfFlags = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(80));
            uint fourCC = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(84));
            uint bitCount = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(88));
            byte format;
            if ((pfFlags & 0x4) != 0)
            {
                if (fourCC == FOURCC_DXT1) format = FMT_DXT1;
                else if (fourCC == FOURCC_DXT3) format = FMT_DXT3;
                else if (fourCC == FOURCC_DXT5) format = FMT_DXT5;
                else format = FMT_DXT1;
            }
            else
            {
                // Uncompressed: DDPF_ALPHAPIXELS (0x1) distinguishes A8R8G8B8 (real alpha,
                // preserved) from X8R8G8B8 (padding byte forced opaque by the decoder).
                // bitCount must be checked explicitly: 16/24-bit headers cannot be read
                // as 32-bit pixels and must be rejected.
                if (bitCount == 8) format = FMT_B8;
                else if (bitCount == 16)
                {
                    uint rMask = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(92));
                    uint gMask = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(96));
                    uint bMask = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(100));
                    uint aMask = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(104));
                    bool hasAlpha = (pfFlags & 0x1) != 0;

                    if (hasAlpha && rMask == 0x7C00 && gMask == 0x03E0 && bMask == 0x001F && aMask == 0x8000) format = FMT_A1R5G5B5;
                    else if (hasAlpha && rMask == 0x0F00 && gMask == 0x00F0 && bMask == 0x000F && aMask == 0xF000) format = FMT_A4R4G4B4;
                    else if (!hasAlpha && rMask == 0xF800 && gMask == 0x07E0 && bMask == 0x001F) format = FMT_R5G6B5;
                    else return (null, 0, 0);
                }
                else if (bitCount == 32 && (pfFlags & 0x1) != 0) format = FMT_A8R8G8B8;
                else if (bitCount == 32) format = FMT_X8R8G8B8;
                else return (null, 0, 0);
            }

            if (width <= 0 || height <= 0)
                return (null, 0, 0);

            byte[]? bgraData = DecodeFormatToBgra32(data, dataOffset, dataLength - dataOffset, format, width, height);
            if (bgraData == null || bgraData.Length == 0)
                return (null, 0, 0);

            if (scaleAndCenter)
            {
                byte[] scaledBgra = ScaleAndCenterBgraRaw(bgraData, width, height, out int outW, out int outH);
                if (bgraData != scaledBgra)
                    ArrayPool<byte>.Shared.Return(bgraData);
                return (scaledBgra, outW, outH);
            }

            return (bgraData, width, height);
        }

        public static byte[] ScaleAndCenterBgraRaw(byte[] sourceBgra, int srcWidth, int srcHeight, out int targetWidth, out int targetHeight)
        {
            targetWidth = 320;
            targetHeight = 176;

            if (srcWidth == targetWidth && srcHeight == targetHeight)
            {
                return sourceBgra;
            }

            double scaleX = (double)targetWidth / srcWidth;
            double scaleY = (double)targetHeight / srcHeight;
            double scale = Math.Min(scaleX, scaleY);

            int scaledWidth = (int)(srcWidth * scale);
            int scaledHeight = (int)(srcHeight * scale);

            byte[] targetBgra = ArrayPool<byte>.Shared.Rent(targetWidth * targetHeight * 4);
            Array.Clear(targetBgra, 0, targetWidth * targetHeight * 4);

            int offsetX = (targetWidth - scaledWidth) / 2;
            int offsetY = (targetHeight - scaledHeight) / 2;

            double invScale = 1.0 / scale;
            int[] srcXMap = new int[scaledWidth];
            for (int x = 0; x < scaledWidth; x++)
            {
                int srcX = (int)(x * invScale);
                if (srcX >= srcWidth) srcX = srcWidth - 1;
                srcXMap[x] = srcX;
            }

            ReadOnlySpan<uint> sourcePixels = MemoryMarshal.Cast<byte, uint>(sourceBgra.AsSpan());
            Span<uint> targetPixels = MemoryMarshal.Cast<byte, uint>(targetBgra.AsSpan());

            for (int y = 0; y < scaledHeight; y++)
            {
                int srcY = (int)(y * invScale);
                if (srcY >= srcHeight) srcY = srcHeight - 1;

                int srcRowOffset = srcY * srcWidth;
                int destRowOffset = (y + offsetY) * targetWidth + offsetX;

                for (int x = 0; x < scaledWidth; x++)
                {
                    targetPixels[destRowOffset + x] = sourcePixels[srcRowOffset + srcXMap[x]];
                }
            }

            return targetBgra;
        }

        private static byte[] DecodeFormatToBgra32(byte[] data, int dataOffset, int dataLength, byte format, int width, int height, bool swapEndianness = false)
        {
            long totalPixels = (long)width * height;
            if (totalPixels <= 0 || totalPixels > 4194304) // Max 4M pixels (2048x2048) for standard PS3 textures
            {
                return Array.Empty<byte>();
            }

            byte[] bgra;
            try
            {
                bgra = System.Buffers.ArrayPool<byte>.Shared.Rent((int)totalPixels * 4);
                // Rented buffers may contain stale data; zero the pixel region so truncated
                // inputs never expose previous pooled bytes in unwritten trailing pixels.
                Array.Clear(bgra, 0, (int)(totalPixels * 4));
            }
            catch (Exception ex)
            {
                LogManager.Log("TextureDecoder.DecodeFormatToBgra32", ex);
                return Array.Empty<byte>();
            }

            if (format == FMT_A8R8G8B8)
            {
                int max = Math.Min(dataLength, (int)(totalPixels * 4));

                if (!swapEndianness)
                {
                    // Little-endian source (PC DDS A8R8G8B8) is already in Bgra32 byte order
                    // ([B, G, R, A]); copying verbatim preserves both channel order and alpha.
                    // Big-endian PS3 GTF A8R8G8B8 ([A, R, G, B]) takes the byte-swap path below.
                    data.AsSpan(dataOffset, max).CopyTo(bgra.AsSpan(0, max));
                    return bgra;
                }

                ref byte srcRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(data.AsSpan(dataOffset));
                ref byte dstRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(bgra.AsSpan());
                int i = 0;

                if (System.Runtime.Intrinsics.Vector512.IsHardwareAccelerated && max >= 64)
                {
                    var mask = System.Runtime.Intrinsics.Vector512.Create(
                        (byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12,
                        19, 18, 17, 16, 23, 22, 21, 20, 27, 26, 25, 24, 31, 30, 29, 28,
                        35, 34, 33, 32, 39, 38, 37, 36, 43, 42, 41, 40, 47, 46, 45, 44,
                        51, 50, 49, 48, 55, 54, 53, 52, 59, 58, 57, 56, 63, 62, 61, 60);

                    for (; i <= max - 64; i += 64)
                    {
                        var v = System.Runtime.Intrinsics.Vector512.LoadUnsafe(ref srcRef, (nuint)i);
                        System.Runtime.Intrinsics.Vector512.Shuffle(v, mask).StoreUnsafe(ref dstRef, (nuint)i);
                    }
                }
                else if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated && max >= 32)
                {
                    var mask = System.Runtime.Intrinsics.Vector256.Create(
                        (byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12,
                        19, 18, 17, 16, 23, 22, 21, 20, 27, 26, 25, 24, 31, 30, 29, 28);

                    for (; i <= max - 32; i += 32)
                    {
                        var v = System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                        System.Runtime.Intrinsics.Vector256.Shuffle(v, mask).StoreUnsafe(ref dstRef, (nuint)i);
                    }
                }

                var srcSpan = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(data.AsSpan(dataOffset + i, max - i));
                var dstSpan = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bgra.AsSpan(i, max - i));
                for (int j = 0; j < srcSpan.Length; j++)
                {
                    dstSpan[j] = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(srcSpan[j]);
                }
                
                return bgra;
            }
            else if (format == FMT_X8R8G8B8)
            {
                int max = Math.Min(dataLength, (int)(totalPixels * 4));
                System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(
                    ref System.Runtime.InteropServices.MemoryMarshal.GetReference(bgra.AsSpan()),
                    ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(data.AsSpan()), dataOffset),
                    (uint)max);

                var pxSpan = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bgra.AsSpan(0, max & ~3));
                for (int j = 0; j < pxSpan.Length; j++)
                {
                    uint px = pxSpan[j];
                    // GTF XRGB is big-endian; DDS BGRX is little-endian — the copy already
                    // yields correct channel order for DDS. Force alpha to fully opaque either way.
                    pxSpan[j] = (swapEndianness ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(px) : px) | 0xFF000000;
                }
                return bgra;
            }
            else if (format == FMT_B8)
            {
                int max = Math.Min(dataLength, (int)totalPixels);
                ref byte srcRef = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(data.AsSpan()), dataOffset);
                ref uint dstRef = ref System.Runtime.CompilerServices.Unsafe.As<byte, uint>(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(bgra.AsSpan()));
                int i = 0;

                if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated && max >= 32)
                {
                    var alphaMask = System.Runtime.Intrinsics.Vector256.Create(0xFF000000);
                    for (; i <= max - 32; i += 32)
                    {
                        var srcVec = System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                        
                        var (lower, upper) = System.Runtime.Intrinsics.Vector256.Widen(srcVec);
                        var (ll, lu) = System.Runtime.Intrinsics.Vector256.Widen(lower);
                        var (ul, uu) = System.Runtime.Intrinsics.Vector256.Widen(upper);
                        
                        var v0 = ll | (ll << 8) | (ll << 16) | alphaMask;
                        var v1 = lu | (lu << 8) | (lu << 16) | alphaMask;
                        var v2 = ul | (ul << 8) | (ul << 16) | alphaMask;
                        var v3 = uu | (uu << 8) | (uu << 16) | alphaMask;
                        
                        v0.StoreUnsafe(ref dstRef, (nuint)i);
                        v1.StoreUnsafe(ref dstRef, (nuint)(i + 8));
                        v2.StoreUnsafe(ref dstRef, (nuint)(i + 16));
                        v3.StoreUnsafe(ref dstRef, (nuint)(i + 24));
                    }
                }

                for (; i < max; i++)
                {
                    uint val = System.Runtime.CompilerServices.Unsafe.Add(ref srcRef, i);
                    System.Runtime.CompilerServices.Unsafe.Add(ref dstRef, i) = val | (val << 8) | (val << 16) | 0xFF000000;
                }
                return bgra;
            }
            else if (format == FMT_A1R5G5B5 || format == FMT_A4R4G4B4 || format == FMT_R5G6B5)
            {
                int pixelCount = Math.Min(dataLength / 2, (int)totalPixels);
                ReadOnlySpan<byte> src = data.AsSpan(dataOffset, pixelCount * 2);
                Span<uint> dst = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());

                for (int i = 0; i < pixelCount; i++)
                {
                    ushort px = swapEndianness
                        ? BinaryPrimitives.ReadUInt16BigEndian(src.Slice(i * 2, 2))
                        : BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i * 2, 2));

                    dst[i] = format switch
                    {
                        FMT_A1R5G5B5 => DecodeA1R5G5B5(px),
                        FMT_A4R4G4B4 => DecodeA4R4G4B4(px),
                        _ => RGB565toBGRA(px),
                    };
                }
                return bgra;
            }

            int blocksX = (width + 3) / 4;
            int blocksY = (height + 3) / 4;

            if (format == FMT_DXT1) // DXT1
            {
                for (int by = 0; by < blocksY; by++)
                {
                    int srcOffset = dataOffset + by * blocksX * 8;
                    Span<uint> dest = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
                    ReadOnlySpan<byte> dataSpan = data;

                    for (int bx = 0; bx < blocksX; bx++)
                    {
                        if (srcOffset + 8 > dataOffset + dataLength) break;
                        DecodeDXT1Block(dataSpan, srcOffset, dest, bx, by, width, height, true);
                        srcOffset += 8;
                    }
                }
            }
            else if (format == FMT_DXT3) // DXT3
            {
                for (int by = 0; by < blocksY; by++)
                {
                    int srcOffset = dataOffset + by * blocksX * 16;
                    Span<uint> dest = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
                    ReadOnlySpan<byte> dataSpan = data;

                    for (int bx = 0; bx < blocksX; bx++)
                    {
                        if (srcOffset + 16 > dataOffset + dataLength) break;
                        DecodeDXT3Block(dataSpan, srcOffset, dest, bx, by, width, height);
                        srcOffset += 16;
                    }
                }
            }
            else if (format == FMT_DXT5) // DXT5
            {
                for (int by = 0; by < blocksY; by++)
                {
                    int srcOffset = dataOffset + by * blocksX * 16;
                    Span<uint> dest = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
                    ReadOnlySpan<byte> dataSpan = data;

                    for (int bx = 0; bx < blocksX; bx++)
                    {
                        if (srcOffset + 16 > dataOffset + dataLength) break;
                        DecodeDXT5Block(dataSpan, srcOffset, dest, bx, by, width, height);
                        srcOffset += 16;
                    }
                }
            }
            else
            {
                for (int by = 0; by < blocksY; by++)
                {
                    Span<uint> dest = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
                    for (int bx = 0; bx < blocksX; bx++)
                    {
                        for (int y = 0; y < 4; y++)
                            for (int x = 0; x < 4; x++)
                            {
                                if (by * 4 + y < height && bx * 4 + x < width)
                                    dest[(by * 4 + y) * width + (bx * 4 + x)] = 0xFFFF00FF;
                            }
                    }
                }
            }

            return bgra;
        }

        private static void DecodeDXT1Block(ReadOnlySpan<byte> data, int srcOffset, Span<uint> dest, int bx, int by, int width, int height, bool isDxt1)
        {
            ref byte srcRef = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(data), srcOffset);
            ushort c0 = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref srcRef);
            ushort c1 = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref System.Runtime.CompilerServices.Unsafe.Add(ref srcRef, 2));

            Span<uint> colors = stackalloc uint[4];
            colors[0] = RGB565toBGRA(c0);
            colors[1] = RGB565toBGRA(c1);

            if (c0 > c1 || !isDxt1)
            {
                colors[2] = MixColors(colors[0], colors[1], 2, 1, 3);
                colors[3] = MixColors(colors[0], colors[1], 1, 2, 3);
            }
            else
            {
                colors[2] = MixColors(colors[0], colors[1], 1, 1, 2);
                colors[3] = 0; // Transparent Black
            }

            uint indices = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref System.Runtime.CompilerServices.Unsafe.Add(ref srcRef, 4));

            int startY = by * 4;
            int startX = bx * 4;
            for (int y = 0; y < 4; y++)
            {
                int py = startY + y;
                if (py >= height)
                {
                    indices >>= 8;
                    continue;
                }
                int rowOffset = py * width;
                for (int x = 0; x < 4; x++)
                {
                    uint idx = indices & 3;
                    indices >>= 2;
                    int px = startX + x;
                    if (px >= width) continue;
                    dest[rowOffset + px] = colors[(int)idx];
                }
            }
        }

        private static void DecodeDXT3Block(ReadOnlySpan<byte> data, int srcOffset, Span<uint> dest, int bx, int by, int width, int height)
        {
            DecodeDXT1Block(data, srcOffset + 8, dest, bx, by, width, height, false);

            int startY = by * 4;
            int startX = bx * 4;
            for (int y = 0; y < 4; y++)
            {
                int py = startY + y;
                if (py >= height) continue;
                int rowOffset = py * width;
                ref byte alphaRef = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(data), srcOffset + y * 2);
                uint rowAlpha = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref alphaRef);
                for (int x = 0; x < 4; x++)
                {
                    uint a = rowAlpha & 0xF;
                    rowAlpha >>= 4;
                    a = (a << 4) | a;

                    int px = startX + x;
                    if (px >= width) continue;
                    int destIdx = rowOffset + px;
                    uint c = dest[destIdx];
                    dest[destIdx] = (c & 0x00FFFFFF) | (a << 24);
                }
            }
        }

        private static void DecodeDXT5Block(ReadOnlySpan<byte> data, int srcOffset, Span<uint> dest, int bx, int by, int width, int height)
        {
            DecodeDXT1Block(data, srcOffset + 8, dest, bx, by, width, height, false);

            int a0 = data[srcOffset];
            int a1 = data[srcOffset + 1];

            Span<int> alphas = stackalloc int[8];
            alphas[0] = a0;
            alphas[1] = a1;
            if (a0 > a1)
            {
                for (int i = 2; i < 8; i++) alphas[i] = ((8 - i) * a0 + (i - 1) * a1) / 7;
            }
            else
            {
                for (int i = 2; i < 6; i++) alphas[i] = ((6 - i) * a0 + (i - 1) * a1) / 5;
                alphas[6] = 0;
                alphas[7] = 255;
            }

            ref byte alphaRef = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(data), srcOffset + 2);
            ulong alphaIndices = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref alphaRef) |
                                 ((ulong)System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref System.Runtime.CompilerServices.Unsafe.Add(ref alphaRef, 4)) << 32);

            int startY = by * 4;
            int startX = bx * 4;
            for (int y = 0; y < 4; y++)
            {
                int py = startY + y;
                if (py >= height)
                {
                    alphaIndices >>= 12;
                    continue;
                }
                int rowOffset = py * width;
                for (int x = 0; x < 4; x++)
                {
                    int idx = (int)(alphaIndices & 7);
                    alphaIndices >>= 3;

                    int px = startX + x;
                    if (px >= width) continue;

                    uint a = (uint)alphas[idx];
                    int destIdx = rowOffset + px;
                    uint c = dest[destIdx];
                    dest[destIdx] = (c & 0x00FFFFFF) | (a << 24);
                }
            }
        }

        private static uint MixColors(uint c0, uint c1, int w0, int w1, int div)
        {
            uint a0 = (c0 >> 24) & 0xFF, r0 = (c0 >> 16) & 0xFF, g0 = (c0 >> 8) & 0xFF, b0 = c0 & 0xFF;
            uint a1 = (c1 >> 24) & 0xFF, r1 = (c1 >> 16) & 0xFF, g1 = (c1 >> 8) & 0xFF, b1 = c1 & 0xFF;

            uint a = (a0 * (uint)w0 + a1 * (uint)w1) / (uint)div;
            uint r = (r0 * (uint)w0 + r1 * (uint)w1) / (uint)div;
            uint g = (g0 * (uint)w0 + g1 * (uint)w1) / (uint)div;
            uint b = (b0 * (uint)w0 + b1 * (uint)w1) / (uint)div;

            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        private static uint DecodeA1R5G5B5(ushort c)
        {
            uint a = (c & 0x8000) != 0 ? 255u : 0u;
            uint r = (uint)((c >> 10) & 0x1F);
            uint g = (uint)((c >> 5) & 0x1F);
            uint b = (uint)(c & 0x1F);
            r = (r << 3) | (r >> 2);
            g = (g << 3) | (g >> 2);
            b = (b << 3) | (b >> 2);
            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        private static uint DecodeA4R4G4B4(ushort c)
        {
            uint a = (uint)((c >> 12) & 0xF);
            uint r = (uint)((c >> 8) & 0xF);
            uint g = (uint)((c >> 4) & 0xF);
            uint b = (uint)(c & 0xF);
            a |= a << 4;
            r |= r << 4;
            g |= g << 4;
            b |= b << 4;
            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        private static uint RGB565toBGRA(ushort c)
        {
            int r = (c >> 11) & 0x1F;
            int g = (c >> 5) & 0x3F;
            int b = c & 0x1F;
            r = (r << 3) | (r >> 2);
            g = (g << 2) | (g >> 4);
            b = (b << 3) | (b >> 2);
            return (uint)((255 << 24) | (r << 16) | (g << 8) | b);
        }

        private static int NextPowerOfTwo(int value)
        {
            if (value < 1) return 1;
            int n = value - 1;
            n |= n >> 1;
            n |= n >> 2;
            n |= n >> 4;
            n |= n >> 8;
            n |= n >> 16;
            return n + 1;
        }

        internal static byte[] Unswizzle(byte[] data, byte format, int width, int height, int mipCount)
        {
            int bytesPerBlock = 16;
            int blockWidth = 4;
            int blockHeight = 4;

            if (format == FMT_B8) { bytesPerBlock = 1; blockWidth = 1; blockHeight = 1; }
            else if (format == FMT_A1R5G5B5 || format == FMT_A4R4G4B4 || format == FMT_R5G6B5) { bytesPerBlock = 2; blockWidth = 1; blockHeight = 1; }
            else if (format == FMT_A8R8G8B8 || format == FMT_X8R8G8B8) { bytesPerBlock = 4; blockWidth = 1; blockHeight = 1; }
            else if (format == FMT_DXT1) { bytesPerBlock = 8; blockWidth = 4; blockHeight = 4; }
            else if (format == FMT_DXT3 || format == FMT_DXT5) { bytesPerBlock = 16; blockWidth = 4; blockHeight = 4; }
            else return data;

            // A corrupt GTF can carry a huge mipCount; C# shifts >= 32 wrap (mip & 31), which made
            // the old loops balloon or overflow the allocation. Once a mip reaches 1x1 there is
            // nothing left to unswizzle, so cap the loop count identically in both passes and
            // break after the first 1x1 mip.
            int effectiveMipCount = Math.Min(mipCount, 31);
            long totalUnswizzledSizeLong = 0;
            for (int mip = 0; mip < effectiveMipCount; mip++)
            {
                int mipWidth = Math.Max(1, width >> mip);
                int mipHeight = Math.Max(1, height >> mip);
                int blocksX = (mipWidth + blockWidth - 1) / blockWidth;
                int blocksY = (mipHeight + blockHeight - 1) / blockHeight;
                totalUnswizzledSizeLong += (long)blocksX * blocksY * bytesPerBlock;
                if (mipWidth == 1 && mipHeight == 1)
                {
                    effectiveMipCount = mip + 1;
                    break;
                }
            }

            // Sanity bound: real texture payloads fit well under 32 MiB; anything larger is a
            // corrupt header, so hand back the original data instead of over-allocating.
            const long MaxUnswizzledSize = 32L * 1024 * 1024;
            if (totalUnswizzledSizeLong <= 0 || totalUnswizzledSizeLong > MaxUnswizzledSize) return data;
            int totalUnswizzledSize = (int)totalUnswizzledSizeLong;

            byte[] unswizzled = System.Buffers.ArrayPool<byte>.Shared.Rent(totalUnswizzledSize);
            try
            {
                int srcOffset = 0;
                int destOffset = 0;

                ReadOnlySpan<byte> srcSpan = data;
                Span<byte> destSpan = unswizzled;

                for (int mip = 0; mip < effectiveMipCount; mip++)
                {
                    int mipWidth = Math.Max(1, width >> mip);
                    int mipHeight = Math.Max(1, height >> mip);

                    int blocksX = (mipWidth + blockWidth - 1) / blockWidth;
                    int blocksY = (mipHeight + blockHeight - 1) / blockHeight;

                    int paddedWidth = NextPowerOfTwo(mipWidth);
                    int paddedHeight = NextPowerOfTwo(mipHeight);

                    int paddedBlocksX = Math.Max(1, paddedWidth / blockWidth);
                    int paddedBlocksY = Math.Max(1, paddedHeight / blockHeight);

                    int log2Width = System.Numerics.BitOperations.TrailingZeroCount((uint)paddedBlocksX);
                    int log2Height = System.Numerics.BitOperations.TrailingZeroCount((uint)paddedBlocksY);

                    int paddedMipDataSize = paddedBlocksX * paddedBlocksY * bytesPerBlock;
                    if (srcOffset >= data.Length) break;

                    int minLog = Math.Min(log2Width, log2Height);
                    int[] colOffsetMap = new int[blocksX];
                    for (int x = 0; x < blocksX; x++)
                    {
                        int ix = (x & ((1 << minLog) - 1));
                        ix = (ix | (ix << 8)) & 0x00FF00FF;
                        ix = (ix | (ix << 4)) & 0x0F0F0F0F;
                        ix = (ix | (ix << 2)) & 0x33333333;
                        ix = (ix | (ix << 1)) & 0x55555555;

                        int colOffset = ix;
                        if (log2Width > log2Height)
                        {
                            colOffset |= (x >> minLog) << (2 * minLog);
                        }
                        colOffsetMap[x] = colOffset;
                    }

                    for (int y = 0; y < blocksY; y++)
                    {
                        int iy = (y & ((1 << minLog) - 1));
                        iy = (iy | (iy << 8)) & 0x00FF00FF;
                        iy = (iy | (iy << 4)) & 0x0F0F0F0F;
                        iy = (iy | (iy << 2)) & 0x33333333;
                        iy = (iy | (iy << 1)) & 0x55555555;

                        int rowOffset = iy << 1;
                        if (log2Height > log2Width)
                        {
                            rowOffset |= (y >> minLog) << (2 * minLog);
                        }

                        int localDestOffset = destOffset + (y * blocksX) * bytesPerBlock;
                        ReadOnlySpan<byte> localSrcSpan = data;
                        Span<byte> localDestSpan = unswizzled;

                        for (int x = 0; x < blocksX; x++)
                        {
                            int mortonIndex = colOffsetMap[x] | rowOffset;
                            int srcIndex = srcOffset + mortonIndex * bytesPerBlock;

                            if (srcIndex + bytesPerBlock <= localSrcSpan.Length && localDestOffset + bytesPerBlock <= localDestSpan.Length)
                            {
                                System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(
                                    ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(localDestSpan), localDestOffset),
                                    ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(localSrcSpan), srcIndex),
                                    (uint)bytesPerBlock);
                            }
                            localDestOffset += bytesPerBlock;
                        }
                    }

                    destOffset += blocksX * blocksY * bytesPerBlock;
                    srcOffset += paddedMipDataSize;

                    if (mipWidth == 1 && mipHeight == 1) break;
                }

                return unswizzled;
            }
            catch
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(unswizzled);
                throw;
            }
        }

        private static bool TryReadGtfHeader(
            byte[] data,
            int dataLength,
            int baseOffset,
            out byte format,
            out bool isLinear,
            out int mipCount,
            out int width,
            out int height,
            out int chunkHeaderOffset)
        {
            format = 0;
            isLinear = false;
            mipCount = 0;
            width = 0;
            height = 0;
            chunkHeaderOffset = baseOffset + 24;

            if (chunkHeaderOffset + 4 > dataLength)
                return false;

            byte rawFormat = data[baseOffset];
            isLinear = (rawFormat & 0x20) != 0;
            byte baseFormat = (byte)(rawFormat & ~(0x20 | 0x40));

            if (baseFormat != FMT_B8 &&
                baseFormat != FMT_A1R5G5B5 && baseFormat != FMT_A4R4G4B4 && baseFormat != FMT_R5G6B5 &&
                baseFormat != FMT_A8R8G8B8 && baseFormat != FMT_X8R8G8B8 &&
                baseFormat != FMT_DXT1 && baseFormat != FMT_DXT3 && baseFormat != FMT_DXT5)
                return false;

            byte mips = data[baseOffset + 1];
            byte dimension = data[baseOffset + 2];
            ushort w = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(baseOffset + 8, 2));
            ushort h = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(baseOffset + 10, 2));

            if (w == 0 || h == 0 || mips == 0 || (long)w * h > 4194304)
                return false;

            if (baseOffset == 0x04)
            {
                if (dimension is < 1 or > 3)
                    return false;

                ushort zlibFlag = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(chunkHeaderOffset, 2));
                if (zlibFlag != 0x0001)
                    return false;
            }

            ushort numChunks = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(chunkHeaderOffset + 2, 2));
            if ((long)numChunks * 4 > dataLength - (chunkHeaderOffset + 4))
                return false;

            format = baseFormat;
            mipCount = mips;
            width = w;
            height = h;
            return true;
        }

        private static ushort BigEndianUInt16(BinaryReader br) => 
           System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(br.ReadUInt16());

        
    }
}