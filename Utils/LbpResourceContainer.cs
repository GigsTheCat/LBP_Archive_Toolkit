using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace LbpArchiveToolkit.Utils
{
    public readonly record struct LbpResourceRef(uint Guid, string Sha1Hex, int ResourceTypeId)
    {
        public bool IsGuid => Guid != 0 && string.IsNullOrEmpty(Sha1Hex);
        public bool IsSha1 => !string.IsNullOrEmpty(Sha1Hex);
        public string DisplayKey => IsSha1 ? Sha1Hex : $"{Guid:x8}";
    }

    public sealed record StaticMeshPrimitiveInfo(
        LbpResourceRef? MaterialRef,
        int VertexStart,
        int IndexStart,
        int NumIndices,
        byte PrimitiveType);

    public sealed record StaticMeshHeaderInfo(
        LbpResourceRef? LightmapRef,
        LbpResourceRef? RisemapRef,
        LbpResourceRef? FallmapRef,
        int IndexBufferSize,
        int VertexStreamSize,
        List<StaticMeshPrimitiveInfo> Primitives);

    /// <summary>
    /// Minimal read-only parser for LittleBigPlanet binary resource containers (e.g. LVLb / LVLe / SMHb),
    /// ported directly from cwlib's SerializedResource and Compressor classes.
    /// </summary>
    public sealed class LbpResourceContainer
    {
        public const int ResTypeTexture = 1;
        public const int ResTypeMesh = 2;
        public const int ResTypeLevel = 9;
        public const int ResTypePlan = 38;
        public const int ResTypeStaticMesh = 44;

        public const byte CompressionIntegers = 1;
        public const byte CompressionVectors = 2;
        public const byte CompressionMatrices = 4;

        private const int MaxDecompressedBytes = 64 * 1024 * 1024; // 64 MB safety cap
        private const int MaxDependencies = 500_000;

        public string ResourceMagic { get; init; } = string.Empty;
        public byte Method { get; init; }
        public int RevisionHead { get; init; }
        public int Version => RevisionHead & 0xFFFF;
        public short BranchId { get; init; }
        public short BranchRevision { get; init; }
        public byte CompressionFlags { get; init; }
        public bool IsCompressed { get; init; }
        public List<LbpResourceRef> Dependencies { get; init; } = [];
        public StaticMeshHeaderInfo? MeshInfo { get; init; }
        public byte[] Data { get; init; } = [];

        public static LbpResourceContainer? TryParse(byte[]? raw)
        {
            if (raw == null || raw.Length < 12) return null;

            string magic = Encoding.ASCII.GetString(raw, 0, 3);
            byte method = raw[3];
            if (method != (byte)'b' && method != (byte)'e')
                return null;

            byte[] work = raw;
            int workLen = raw.Length;
            int pos = 4;
            byte[]? decryptedRental = null;

            try
            {
                if (method == (byte)'b')
                {
                    if (!TryReadHeader(magic, work, workLen, ref pos, out int head, out int depTableOffset,
                            out short branchId, out short branchRev, out byte compFlags, out bool isComp, out var deps, out var meshInfo))
                        return null;

                    byte[]? payload = ExtractPayload(work, workLen, pos, depTableOffset, isComp);
                    if (payload == null) return null;

                    return new LbpResourceContainer
                    {
                        ResourceMagic = magic,
                        Method = method,
                        RevisionHead = head,
                        BranchId = branchId,
                        BranchRevision = branchRev,
                        CompressionFlags = compFlags,
                        IsCompressed = isComp,
                        Dependencies = deps,
                        MeshInfo = meshInfo,
                        Data = payload
                    };
                }
                else
                {
                    // 'e' = XXTEA-encrypted binary resource: read header up to encrypted block, decrypt, then parse payload.
                    if (!TryReadHeader(magic, raw, raw.Length, ref pos, out int head, out int depTableOffset,
                            out short branchId, out short branchRev, out byte compFlags, out bool isComp, out var deps, out var meshInfo))
                        return null;

                    if (pos + 4 > raw.Length) return null;
                    int encSize = BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(pos, 4));
                    pos += 4;
                    int padding = (encSize % 4 != 0) ? (4 - (encSize % 4)) : 0;
                    long totalEnc = (long)encSize + padding;
                    if (encSize < 0 || pos + totalEnc > raw.Length) return null;

                    decryptedRental = ArrayPool<byte>.Shared.Rent((int)totalEnc);
                    Buffer.BlockCopy(raw, pos, decryptedRental, 0, (int)totalEnc);
                    Far4Crypto.XxteaDecrypt(decryptedRental, (int)totalEnc);

                    int decOffset = padding;
                    int decEnd = (int)totalEnc;
                    byte[]? payload = ExtractPayload(decryptedRental, decEnd, decOffset, -1, isComp);
                    if (payload == null) return null;

                    return new LbpResourceContainer
                    {
                        ResourceMagic = magic,
                        Method = method,
                        RevisionHead = head,
                        BranchId = branchId,
                        BranchRevision = branchRev,
                        CompressionFlags = compFlags,
                        IsCompressed = isComp,
                        Dependencies = deps,
                        MeshInfo = meshInfo,
                        Data = payload
                    };
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("LbpResourceContainer.TryParse", ex);
                return null;
            }
            finally
            {
                if (decryptedRental != null)
                    ArrayPool<byte>.Shared.Return(decryptedRental);
            }
        }

        private static bool TryReadHeader(
            string magic,
            byte[] buf,
            int len,
            ref int pos,
            out int head,
            out int depTableOffset,
            out short branchId,
            out short branchRev,
            out byte compFlags,
            out bool isComp,
            out List<LbpResourceRef> deps,
            out StaticMeshHeaderInfo? meshInfo)
        {
            head = 0;
            depTableOffset = -1;
            branchId = 0;
            branchRev = 0;
            compFlags = 0;
            isComp = true;
            deps = [];
            meshInfo = null;

            if (pos + 4 > len) return false;
            head = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(pos, 4));
            pos += 4;

            if (head < 0x132)
                isComp = false;

            if (head >= 0x109)
            {
                if (pos + 4 > len) return false;
                depTableOffset = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(pos, 4));
                pos += 4;

                if (depTableOffset < 0 || depTableOffset > len) return false;
                if (!TryReadDependencies(buf, len, depTableOffset, out deps))
                    return false;

                if (head >= 0x189)
                {
                    if (string.Equals(magic, "SMH", StringComparison.Ordinal))
                    {
                        meshInfo = TryReadStaticMeshInfo(buf, depTableOffset, ref pos, head & 0xFFFF);
                        if (meshInfo == null) return false;
                    }
                    else
                    {
                        if (head >= 0x271)
                        {
                            if (pos + 4 > len) return false;
                            branchId = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(pos, 2));
                            branchRev = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(pos + 2, 2));
                            pos += 4;
                        }

                        bool isLeerdammerComp = head == 0x4C440272 && branchId == 0x4C44 && branchRev >= 2;
                        if (head >= 0x297 || isLeerdammerComp)
                        {
                            if (pos + 1 > len) return false;
                            compFlags = buf[pos++];
                        }

                        if (pos + 1 > len) return false;
                        isComp = buf[pos++] != 0;
                    }
                }
            }

            return true;
        }

        private static StaticMeshHeaderInfo? TryReadStaticMeshInfo(byte[] buf, int limit, ref int pos, int version)
        {
            try
            {
                var r = new LbpBinaryReader(buf, 0) { Position = pos };

                var lightmap = r.ReadResourceDescriptor(version, ResTypeTexture);
                var risemap = r.ReadResourceDescriptor(version, ResTypeTexture);
                var fallmap = r.ReadResourceDescriptor(version, ResTypeTexture);

                int primCount = r.ReadI32();
                int nodeCount = r.ReadI32();
                int indexBufferSize = r.ReadI32();
                int vertexStreamSize = r.ReadI32();

                if (primCount < 0 || primCount > 4096 || nodeCount < 0 || nodeCount > 16384 ||
                    indexBufferSize < 0 || vertexStreamSize < 0)
                    return null;

                var primitives = new List<StaticMeshPrimitiveInfo>(primCount);
                for (int i = 0; i < primCount; i++)
                {
                    _ = r.ReadV4(); // min
                    _ = r.ReadV4(); // max
                    var gmat = r.ReadResourceDescriptor(version, 7 /* GFX_MATERIAL */);
                    int vertexStart = r.ReadI32();
                    int indexStart = r.ReadI32();
                    int numIndices = r.ReadI32();
                    byte primType = r.ReadByte();
                    primitives.Add(new StaticMeshPrimitiveInfo(gmat, vertexStart, indexStart, numIndices, primType));
                }

                // Skip StaticMeshTreeNode entries: min(v3=12) + firstChild(2) + nextSibling(2) + max(v3=12) + firstPrim(2) + numPrims(2) = 32 bytes each
                long skipNodes = (long)nodeCount * 32;
                if (r.Position + skipNodes + 4 > limit)
                    return null;
                r.Position += (int)skipNodes;

                int marker = r.ReadI32();
                if (marker != 0x48454C50) // "HELP"
                    return null;

                pos = r.Position;
                return new StaticMeshHeaderInfo(lightmap, risemap, fallmap, indexBufferSize, vertexStreamSize, primitives);
            }
            catch
            {
                return null;
            }
        }

        private static bool TryReadDependencies(byte[] buf, int len, int tableOffset, out List<LbpResourceRef> deps)
        {
            deps = [];
            int p = tableOffset;
            if (p + 4 > len) return false;

            int count = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(p, 4));
            p += 4;
            if (count < 0 || count > MaxDependencies) return false;

            deps = new List<LbpResourceRef>(Math.Min(count, 4096));
            for (int i = 0; i < count; i++)
            {
                if (p + 1 > len) return false;
                byte flags = buf[p++];

                uint guid = 0;
                string sha1 = string.Empty;

                if ((flags & 2) != 0)
                {
                    if (p + 4 > len) return false;
                    guid = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(p, 4));
                    p += 4;
                }

                if ((flags & 1) != 0)
                {
                    if (p + 20 > len) return false;
                    sha1 = Convert.ToHexStringLower(buf.AsSpan(p, 20));
                    p += 20;
                }

                if (p + 4 > len) return false;
                int resType = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(p, 4));
                p += 4;

                if (guid != 0 || !string.IsNullOrEmpty(sha1))
                {
                    deps.Add(new LbpResourceRef(guid, sha1, resType));
                }
            }

            return true;
        }

        private static byte[]? ExtractPayload(byte[] buf, int len, int startOffset, int depTableOffset, bool isCompressed)
        {
            int endOffset = (depTableOffset >= startOffset && depTableOffset <= len) ? depTableOffset : len;
            if (endOffset < startOffset) return null;

            if (!isCompressed)
            {
                int size = endOffset - startOffset;
                if (size > MaxDecompressedBytes) return null;
                byte[] copy = new byte[size];
                Buffer.BlockCopy(buf, startOffset, copy, 0, size);
                return copy;
            }

            int p = startOffset;
            if (p + 4 > endOffset) return null;
            p += 2; // Unknown flag (typically 0x0001)
            ushort chunkCount = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p, 2));
            p += 2;

            if (chunkCount == 0)
            {
                int size = endOffset - p;
                if (size < 0 || size > MaxDecompressedBytes) return null;
                byte[] copy = new byte[size];
                Buffer.BlockCopy(buf, p, copy, 0, size);
                return copy;
            }

            if ((long)chunkCount * 4 > endOffset - p) return null;

            var compSizes = new ushort[chunkCount];
            var decompSizes = new ushort[chunkCount];
            long totalDecomp = 0;

            for (int i = 0; i < chunkCount; i++)
            {
                compSizes[i] = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p, 2));
                decompSizes[i] = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(p + 2, 2));
                p += 4;
                totalDecomp += decompSizes[i];
            }

            if (totalDecomp <= 0 || totalDecomp > MaxDecompressedBytes) return null;

            byte[] output = new byte[totalDecomp];
            int outPos = 0;
            using var decoder = new ZLibDecoder();
            bool decoderUsed = false;

            for (int i = 0; i < chunkCount; i++)
            {
                int cSize = compSizes[i];
                int dSize = decompSizes[i];
                if (cSize > endOffset - p) return null;

                if (cSize == dSize)
                {
                    Buffer.BlockCopy(buf, p, output, outPos, cSize);
                }
                else
                {
                    if (decoderUsed) decoder.Reset();
                    decoderUsed = true;
                    var status = decoder.Decompress(
                        buf.AsSpan(p, cSize),
                        output.AsSpan(outPos, dSize),
                        out _,
                        out int written);
                    if (status != OperationStatus.Done || written != dSize)
                        return null;
                }

                p += cSize;
                outPos += dSize;
            }

            return output;
        }
    }
}
