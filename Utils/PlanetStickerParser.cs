using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace LbpArchiveToolkit.Utils
{
    public sealed record PlanetDecalInfo(
        LbpResourceRef TextureRef,
        float U,
        float V,
        float XVecU,
        float XVecV,
        float YVecU,
        float YVecV,
        ushort ColorRgb565,
        byte DecalType,
        bool ScorchMark);

    public sealed record PlanetParseResult(
        int RevisionHead,
        byte CompressionFlags,
        List<PlanetDecalInfo> Decals,
        int TextureDependencyCount,
        int MeshDependencyCount,
        int PlanDependencyCount,
        int TotalDependencyCount);

    /// <summary>
    /// Extracts sticker Decal records from a decompressed LBP planet (.LVL) resource container.
    /// Anchors strictly to TEXTURE descriptors declared in the resource's own dependency table
    /// and reads consecutive Decal records using the exact binary layout documented in cwlib's Decal.java.
    /// </summary>
    public static class PlanetStickerParser
    {
        private const int MaxDecals = 2048;

        public static PlanetParseResult? Parse(byte[]? rawLevelBytes)
        {
            var container = LbpResourceContainer.TryParse(rawLevelBytes);
            if (container == null) return null;
            return Parse(container);
        }

        public static PlanetParseResult Parse(LbpResourceContainer container)
        {
            var texGuids = new HashSet<uint>();
            var texSha1s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int meshCount = 0;
            int planCount = 0;

            foreach (var dep in container.Dependencies)
            {
                if (dep.ResourceTypeId == LbpResourceContainer.ResTypeTexture)
                {
                    if (dep.Guid != 0) texGuids.Add(dep.Guid);
                    if (!string.IsNullOrEmpty(dep.Sha1Hex)) texSha1s.Add(dep.Sha1Hex);
                }
                else if (dep.ResourceTypeId == LbpResourceContainer.ResTypeMesh)
                {
                    meshCount++;
                }
                else if (dep.ResourceTypeId == LbpResourceContainer.ResTypePlan)
                {
                    planCount++;
                }
            }

            var decals = new List<PlanetDecalInfo>();
            if (texGuids.Count > 0 || texSha1s.Count > 0)
            {
                ScanDecalRuns(container, texGuids, texSha1s, decals);
            }

            return new PlanetParseResult(
                container.RevisionHead,
                container.CompressionFlags,
                decals,
                texGuids.Count + texSha1s.Count,
                meshCount,
                planCount,
                container.Dependencies.Count);
        }

        private static void ScanDecalRuns(
            LbpResourceContainer container,
            HashSet<uint> texGuids,
            HashSet<string> texSha1s,
            List<PlanetDecalInfo> results)
        {
            byte[] data = container.Data;
            int len = data.Length;
            int version = container.Version;
            bool compressedInts = (container.CompressionFlags & LbpResourceContainer.CompressionIntegers) != 0;

            // Decal.texture uses flags + guidHashFlag (before v0x22f: just guidHashFlag).
            byte hashBit = version < 0x191 ? (byte)2 : (byte)1;
            byte guidBit = version < 0x191 ? (byte)1 : (byte)2;
            bool hasResFlags = version > 0x22e;

            int pos = 0;
            while (pos < len - 26 && results.Count < MaxDecals)
            {
                if (TryReadDecal(data, len, pos, version, compressedInts, hasResFlags, hashBit, guidBit,
                        texGuids, texSha1s, out var firstDecal, out int afterFirst))
                {
                    results.Add(firstDecal);
                    int nextPos = afterFirst;

                    // Once anchored on a valid Decal, continue reading back-to-back Decal entries.
                    while (results.Count < MaxDecals &&
                           TryReadDecal(data, len, nextPos, version, compressedInts, hasResFlags, hashBit, guidBit,
                               texGuids, texSha1s, out var nextDecal, out int afterNext))
                    {
                        results.Add(nextDecal);
                        nextPos = afterNext;
                    }

                    pos = nextPos;
                    continue;
                }

                pos++;
            }
        }

        private static bool TryReadDecal(
            byte[] data,
            int len,
            int start,
            int version,
            bool compressedInts,
            bool hasResFlags,
            byte hashBit,
            byte guidBit,
            HashSet<uint> texGuids,
            HashSet<string> texSha1s,
            out PlanetDecalInfo decal,
            out int endOffset)
        {
            decal = null!;
            endOffset = start;
            int p = start;

            // 1. Optional resource flags (u32) when version > 0x22e. In practice flags are small (typically 0).
            if (hasResFlags)
            {
                if (!TryReadU32(data, len, ref p, compressedInts, out ulong flags) || flags > 0xFFFF)
                    return false;
            }

            // 2. guidHashFlag byte: must have at least HASH or GUID set (never unknown bits).
            if (p >= len) return false;
            byte ghFlag = data[p++];
            if (ghFlag == 0 || (ghFlag & ~0x03) != 0)
                return false;

            uint guid = 0;
            string sha1 = string.Empty;

            if ((ghFlag & guidBit) != 0)
            {
                if (!TryReadU32(data, len, ref p, compressedInts, out ulong g) || g == 0 || g > uint.MaxValue)
                    return false;
                guid = (uint)g;
            }

            if ((ghFlag & hashBit) != 0)
            {
                if (p + 20 > len) return false;
                sha1 = Convert.ToHexStringLower(data.AsSpan(p, 20));
                p += 20;
            }

            // Anchor check: MUST match a declared TEXTURE dependency in this resource container.
            bool knownDep = (guid != 0 && texGuids.Contains(guid)) ||
                            (!string.IsNullOrEmpty(sha1) && texSha1s.Contains(sha1));
            if (!knownDep) return false;

            // 3. Read 6 raw big-endian IEEE-754 floats: u, v, xvecu, xvecv, yvecu, yvecv.
            if (p + 24 > len) return false;
            float u = ReadFloatBE(data, p);
            float v = ReadFloatBE(data, p + 4);
            float xvecu = ReadFloatBE(data, p + 8);
            float xvecv = ReadFloatBE(data, p + 12);
            float yvecu = ReadFloatBE(data, p + 16);
            float yvecv = ReadFloatBE(data, p + 20);
            p += 24;

            if (!AreValidDecalTransform(u, v, xvecu, xvecv, yvecu, yvecv))
                return false;

            // 4. Color tint.
            ushort colorRgb565 = 0xAD55;
            if (version >= 0x14e && version < 0x25c)
            {
                if (!TryReadU32(data, len, ref p, compressedInts, out ulong argb)) return false;
                uint c = (uint)argb;
                colorRgb565 = (ushort)(
                    (((c >> 10) & 0x3Fu) << 5) |
                    (((c >> 19) & 0x1Fu) << 11) |
                    ((c >> 3) & 0x1Fu));
            }
            if (version >= 0x260)
            {
                if (p + 2 > len) return false;
                colorRgb565 = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                p += 2;
            }

            // 5. DecalType, metadataIndex, numMetadata.
            byte decalType = 0;
            if (version >= 0x158)
            {
                if (p + 3 > len) return false;
                decalType = data[p++];
                if (decalType > 2) return false; // 0=STICKER, 1=PAINT, 2=EYETOY
                p += 2; // metadataIndex (i16)
                if (version <= 0x3ba)
                {
                    if (p + 2 > len) return false;
                    p += 2; // numMetadata (i16)
                }
            }

            // 6. placedBy (i16).
            if (version >= 0x214)
            {
                if (p + 2 > len) return false;
                p += 2;
            }

            // 7. playModeFrame (i32 / uleb128).
            if (version >= 0x215)
            {
                if (!TryReadU32(data, len, ref p, compressedInts, out _)) return false;
            }

            // 8. scorchMark (bool).
            bool scorchMark = false;
            if (version >= 0x219)
            {
                if (p >= len) return false;
                byte b = data[p++];
                if (b > 1) return false;
                scorchMark = b != 0;
            }

            // 9. plan descriptor (isDescriptor=true: no 4-byte flags).
            if (version >= 0x34c)
            {
                if (p >= len) return false;
                byte planFlag = data[p++];
                if ((planFlag & ~0x03) != 0) return false;
                if ((planFlag & guidBit) != 0)
                {
                    if (!TryReadU32(data, len, ref p, compressedInts, out _)) return false;
                }
                if ((planFlag & hashBit) != 0)
                {
                    if (p + 20 > len) return false;
                    p += 20;
                }
            }
            else if (version >= 0x25b)
            {
                if (!TryReadU32(data, len, ref p, compressedInts, out _)) return false;
            }

            var texRef = new LbpResourceRef(guid, sha1, LbpResourceContainer.ResTypeTexture);
            decal = new PlanetDecalInfo(texRef, u, v, xvecu, xvecv, yvecu, yvecv, colorRgb565, decalType, scorchMark);
            endOffset = p;
            return true;
        }

        private static bool AreValidDecalTransform(float u, float v, float xvecu, float xvecv, float yvecu, float yvecv)
        {
            if (!float.IsFinite(u) || !float.IsFinite(v) ||
                !float.IsFinite(xvecu) || !float.IsFinite(xvecv) ||
                !float.IsFinite(yvecu) || !float.IsFinite(yvecv))
                return false;

            if (u < -4.0f || u > 5.0f || v < -4.0f || v > 5.0f)
                return false;

            double lenX = Math.Sqrt(xvecu * (double)xvecu + xvecv * (double)xvecv);
            double lenY = Math.Sqrt(yvecu * (double)yvecu + yvecv * (double)yvecv);
            if (lenX < 0.002 || lenX > 80.0 || lenY < 0.002 || lenY > 80.0)
                return false;

            double aspect = Math.Max(lenX / lenY, lenY / lenX);
            if (aspect > 25.0)
                return false;

            double det = Math.Abs(xvecu * (double)yvecv - yvecu * (double)xvecv);
            return det > 1e-6;
        }

        private static float ReadFloatBE(byte[] data, int offset) =>
            BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset, 4)));

        private static bool TryReadU32(byte[] data, int len, ref int pos, bool compressed, out ulong value)
        {
            value = 0;
            if (!compressed)
            {
                if (pos + 4 > len) return false;
                value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                pos += 4;
                return true;
            }

            int shift = 0;
            while (pos < len)
            {
                byte b = data[pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    return true;
                shift += 7;
                if (shift > 63) return false;
            }
            return false;
        }
    }
}
