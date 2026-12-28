using System;
using System.Collections.Generic;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    public sealed record PlanetDecorationInfo(
        LbpResourceRef MeshRef,
        Matrix3D Offset,
        int ParentBone,
        int ParentTriVert,
        float BaryU,
        float BaryV,
        float DecorationAngle,
        int EarthDecoration,
        float DecorationScale,
        bool Reversed,
        uint PlanGuid,
        int EditorColor = -1,
        bool HasShadow = true,
        byte CastShadows = 0);

    /// <summary>
    /// Extracts 3D Decoration records from a decompressed LBP planet (.LVL) resource container.
    /// Anchors strictly to MESH descriptors declared in the resource's own dependency table
    /// and validates the exact PRenderMesh + Decoration binary sequence from cwlib.
    /// </summary>
    public static class PlanetDecorationParser
    {
        private const int MaxDecorations = 256;

        public static List<PlanetDecorationInfo> Parse(LbpResourceContainer container)
        {
            var meshGuids = new HashSet<uint>();
            var meshSha1s = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var dep in container.Dependencies)
            {
                if (dep.ResourceTypeId == LbpResourceContainer.ResTypeMesh)
                {
                    if (dep.Guid != 0) meshGuids.Add(dep.Guid);
                    if (!string.IsNullOrEmpty(dep.Sha1Hex)) meshSha1s.Add(dep.Sha1Hex);
                }
            }

            var results = new List<PlanetDecorationInfo>();
            if (meshGuids.Count == 0 && meshSha1s.Count == 0)
                return results;

            byte[] data = container.Data;
            int version = container.Version;
            int subVersion = container.RevisionHead >> 16;
            bool compressedInts = (container.CompressionFlags & LbpResourceContainer.CompressionIntegers) != 0;
            byte hashBit = version < 0x191 ? (byte)2 : (byte)1;
            byte guidBit = version < 0x191 ? (byte)1 : (byte)2;
            bool hasResFlags = version > 0x22e;

            var reader = new LbpBinaryReader(data, container.CompressionFlags);
            int len = data.Length;
            int pos = 0;

            while (pos < len - 32 && results.Count < MaxDecorations)
            {
                if (TryReadDecorationAt(reader, pos, version, subVersion, compressedInts, hasResFlags,
                        hashBit, guidBit, meshGuids, meshSha1s, out var decor, out int nextPos))
                {
                    results.Add(decor);
                    pos = Math.Max(pos + 1, nextPos);
                    continue;
                }
                pos++;
            }

            return results;
        }

        private static bool TryReadDecorationAt(
            LbpBinaryReader r,
            int start,
            int version,
            int subVersion,
            bool compressedInts,
            bool hasResFlags,
            byte hashBit,
            byte guidBit,
            HashSet<uint> meshGuids,
            HashSet<string> meshSha1s,
            out PlanetDecorationInfo decor,
            out int endOffset)
        {
            decor = null!;
            endOffset = start;

            try
            {
                r.Position = start;

                // Anchor on PRenderMesh.mesh ResourceDescriptor.
                if (hasResFlags)
                {
                    uint flags = r.ReadU32();
                    if (flags > 0xFFFF) return false;
                }

                byte ghFlag = r.ReadByte();
                if (ghFlag == 0 || (ghFlag & ~0x03) != 0) return false;

                uint guid = 0;
                string sha1 = string.Empty;

                if ((ghFlag & guidBit) != 0)
                {
                    guid = r.ReadU32();
                    if (guid == 0) return false;
                }
                if ((ghFlag & hashBit) != 0)
                {
                    if (!r.CanRead(20)) return false;
                    sha1 = Convert.ToHexStringLower(r.ReadBytes(20));
                }

                bool knownMesh = (guid != 0 && meshGuids.Contains(guid)) ||
                                 (!string.IsNullOrEmpty(sha1) && meshSha1s.Contains(sha1));
                if (!knownMesh) return false;

                // PRenderMesh.boneThings (expect small array of already-visited Thing refs).
                int boneCount = r.ReadI32();
                if (boneCount < 0 || boneCount > 64) return false;
                for (int i = 0; i < boneCount; i++)
                {
                    int boneRef = r.ReadI32();
                    if (boneRef < 0 || boneRef > 1_000_000) return false;
                }

                // PRenderMesh.anim (ANIMATION ResourceDescriptor)
                if (hasResFlags)
                {
                    uint animFlags = r.ReadU32();
                    if (animFlags > 0xFFFF) return false;
                }
                byte animGh = r.ReadByte();
                if ((animGh & ~0x03) != 0) return false;
                if ((animGh & guidBit) != 0) _ = r.ReadU32();
                if ((animGh & hashBit) != 0) r.Position += 20;
                if (r.Position > r.Length) return false;

                float animPos = r.ReadF32();
                float animSpeed = r.ReadF32();
                byte animLoop = r.ReadByte();
                float loopStart = r.ReadF32();
                float loopEnd = r.ReadF32();

                if (!IsSaneFloat(animPos, -10, 10) || !IsSaneFloat(animSpeed, -100, 100) ||
                    animLoop > 1 || !IsSaneFloat(loopStart, -10, 10) || !IsSaneFloat(loopEnd, -10, 10))
                    return false;

                if (version > 0x31a)
                    _ = r.ReadI32(); // editorColor
                else
                    _ = r.ReadV4();  // RGBA float4

                byte castShadows = r.ReadByte();
                byte rttEnable = r.ReadByte();
                _ = r.ReadByte(); // visibilityFlags
                float poppetScale = r.ReadF32();

                if (castShadows > 5 || rttEnable > 1 || !IsSaneFloat(poppetScale, 0.0f, 100.0f))
                    return false;

                if (version > 0x1f5 && version < 0x34d)
                {
                    float pdf = r.ReadF32();
                    float pds = r.ReadF32();
                    if (!IsSaneFloat(pdf, -10000, 10000) || !IsSaneFloat(pds, -10000, 10000))
                        return false;
                }

                // Decoration fields immediately follow PRenderMesh when serialized inline.
                var offset = r.ReadM44();
                if (!IsSaneMatrix(offset)) return false;

                int parentBone = r.ReadI32();
                int parentTriVert = r.ReadI32();
                float baryU = r.ReadF32();
                float baryV = r.ReadF32();
                float decorationAngle = r.ReadF32();
                _ = r.ReadS32(); // onCostumePiece
                int earthDecoration = r.ReadS32();
                float decorationScale = r.ReadF32();

                if (!IsSaneFloat(baryU, -1.0f, 2.0f) ||
                    !IsSaneFloat(baryV, -1.0f, 2.0f) ||
                    !IsSaneFloat(decorationAngle, -100.0f, 100.0f) ||
                    !IsSaneFloat(decorationScale, 0.01f, 50.0f))
                    return false;

                if (version >= 0x214) _ = r.ReadI16(); // placedBy
                byte reversed = r.ReadByte();
                if (reversed > 1) return false;

                bool hasShadow = true;
                if (subVersion >= 0xc4)
                {
                    byte hs = r.ReadByte();
                    if (hs > 1) return false;
                    hasShadow = hs != 0;
                }
                if (subVersion >= 0x16c)
                {
                    byte isQuest = r.ReadByte();
                    if (isQuest > 1) return false;
                }
                if (version >= 0x215) _ = r.ReadI32(); // playModeFrame

                uint planGuid = 0;
                if (version >= 0x25b)
                    planGuid = r.ReadU32();

                decor = new PlanetDecorationInfo(
                    new LbpResourceRef(guid, sha1, LbpResourceContainer.ResTypeMesh),
                    offset,
                    parentBone,
                    parentTriVert,
                    baryU,
                    baryV,
                    decorationAngle,
                    earthDecoration,
                    decorationScale,
                    reversed != 0,
                    planGuid,
                    EditorColor: -1,
                    HasShadow: hasShadow,
                    CastShadows: castShadows);
                endOffset = r.Position;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSaneFloat(float v, float min, float max) =>
            float.IsFinite(v) && v >= min && v <= max;

        private static bool IsSaneMatrix(Matrix3D m) =>
            double.IsFinite(m.M11) && double.IsFinite(m.M22) && double.IsFinite(m.M33) &&
            double.IsFinite(m.OffsetX) && double.IsFinite(m.OffsetY) && double.IsFinite(m.OffsetZ) &&
            Math.Abs(m.OffsetX) < 100_000 && Math.Abs(m.OffsetY) < 100_000 && Math.Abs(m.OffsetZ) < 100_000;
    }
}
