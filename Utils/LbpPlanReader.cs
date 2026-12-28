using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    public sealed record LbpPlanMeshInstance(
        LbpResourceRef MeshRef,
        Matrix3D WorldTransform);

    public sealed record LbpPlanBackdropInfo(
        List<LbpResourceRef> StaticMeshRefs,
        List<LbpResourceRef> DynamicMeshRefs,
        List<LbpPlanMeshInstance>? DynamicMeshInstances = null)
    {
        public bool HasAnyMesh => StaticMeshRefs.Count > 0 || DynamicMeshRefs.Count > 0 || (DynamicMeshInstances?.Count ?? 0) > 0;
    }

    /// <summary>
    /// Parser for LittleBigPlanet RPlan (.plan / PLN) resources to extract backdrop
    /// static/dynamic mesh references and per-Thing <c>PPos.worldPosition</c> transforms
    /// from <c>thingData</c> (matching cwlib's RPlan.java / PPos.java / PRenderMesh.java).
    /// </summary>
    public static class LbpPlanReader
    {
        private const int PartRenderMeshBit = 3;
        private const int PartPosBit = 4;

        public static LbpPlanBackdropInfo? TryParseBackdrop(byte[]? rawBytes)
        {
            var container = LbpResourceContainer.TryParse(rawBytes);
            if (container == null) return null;
            return TryParseBackdrop(container);
        }

        public static LbpPlanBackdropInfo TryParseBackdrop(LbpResourceContainer container)
        {
            var staticMeshes = container.Dependencies
                .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypeStaticMesh)
                .DistinctBy(d => d.DisplayKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var dynamicMeshes = container.Dependencies
                .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypeMesh)
                .DistinctBy(d => d.DisplayKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var instances = TryExtractDynamicMeshInstances(container);

            return new LbpPlanBackdropInfo(staticMeshes, dynamicMeshes, instances.Count > 0 ? instances : null);
        }

        /// <summary>
        /// Best-effort scan of serialized <c>RPlan.thingData</c> for Things carrying both
        /// <c>Part.RENDER_MESH</c> (bit 3) and <c>Part.POS</c> (bit 4) so multi-mesh dynamic
        /// backdrops preserve their exact per-Thing world transforms.
        /// </summary>
        internal static List<LbpPlanMeshInstance> TryExtractDynamicMeshInstances(LbpResourceContainer container)
        {
            var results = new List<LbpPlanMeshInstance>();
            byte[] data = container.Data;
            int version = container.Version;
            int subVersion = container.RevisionHead >> 16;
            if (version < 0x2a1 || data.Length < 32)
                return results;

            try
            {
                var r = new LbpBinaryReader(data, container.CompressionFlags);
                if (subVersion >= 0x168) // STREAMING_PLAN
                    _ = r.ReadBool();
                _ = r.ReadI32(); // embedded revision head (ignored per RPlan.java)
                int thingDataLen = r.ReadI32();
                if (thingDataLen <= 0 || thingDataLen > data.Length - r.Position)
                    return results;

                int thingStart = r.Position;
                int thingEnd = thingStart + thingDataLen;
                byte[] thingBytes = new byte[thingDataLen];
                Buffer.BlockCopy(data, thingStart, thingBytes, 0, thingDataLen);

                const ulong renderAndPosMask = (1UL << PartRenderMeshBit) | (1UL << PartPosBit);
                const ulong prePosMask = (1UL << PartPosBit) - 1;
                const ulong allowedPrePosBits = (1UL << PartRenderMeshBit);

                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int pos = 0; pos < thingBytes.Length - 24; pos++)
                {
                    if (thingBytes[pos] != 0xAA) continue;

                    try
                    {
                        var tr = new LbpBinaryReader(thingBytes, container.CompressionFlags) { Position = pos };
                        if (tr.ReadByte() != 0xAA) continue;

                        int uid, parentRef;
                        if (version < 0x27f)
                        {
                            parentRef = tr.ReadI32();
                            uid = tr.ReadI32();
                        }
                        else
                        {
                            uid = tr.ReadI32();
                            parentRef = tr.ReadI32();
                        }
                        if (uid <= 0 || uid > 10_000_000) continue;
                        if (parentRef != 0) continue;
                        _ = tr.ReadI32(); // groupHead
                        _ = tr.ReadI32(); // oldEmitter
                        _ = tr.ReadI16(); // createdBy
                        _ = tr.ReadI16(); // changedBy
                        PlanetLevelParser.SkipThingTailFlags(tr, version, subVersion, container.BranchId, container.BranchRevision);

                        int partsRev = tr.ReadS32();
                        if (partsRev < 0 || partsRev > 0x100) continue;

                        ulong partFlags = PlanetLevelParser.ReadPartFlagsU64(tr, thingBytes);
                        if ((partFlags & renderAndPosMask) != renderAndPosMask) continue;
                        if ((partFlags & prePosMask & ~allowedPrePosBits) != 0) continue;

                        // Read PRenderMesh (bit 3)
                        int rmRef = tr.ReadI32();
                        if (rmRef <= 0 || rmRef > 1_000_000) continue;
                        var meshRef = tr.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeMesh);
                        if (!meshRef.HasValue) continue;

                        int boneCount = tr.ReadI32();
                        if (boneCount < 0 || boneCount > 256) continue;
                        for (int b = 0; b < boneCount; b++)
                            _ = tr.ReadI32();

                        _ = tr.ReadResourceDescriptor(version, 5 /* ANIMATION */);
                        _ = tr.ReadF32(); // animPos
                        _ = tr.ReadF32(); // animSpeed
                        _ = tr.ReadBool(); // animLoop
                        _ = tr.ReadF32(); // loopStart
                        _ = tr.ReadF32(); // loopEnd

                        if (version > 0x31a) _ = tr.ReadI32();
                        else _ = tr.ReadV4();

                        _ = tr.ReadByte(); // castShadows
                        _ = tr.ReadBool(); // RTTEnable
                        _ = tr.ReadByte(); // visibilityFlags
                        _ = tr.ReadF32();  // poppetRenderScale
                        if (version > 0x1f5 && version < 0x34d)
                        {
                            _ = tr.ReadF32();
                            _ = tr.ReadF32();
                        }

                        // Read PPos (bit 4)
                        int posRef = tr.ReadI32();
                        if (posRef <= 0 || posRef > 1_000_000) continue;
                        _ = tr.ReadI32(); // thingOfWhichIAmABone
                        _ = tr.ReadI32(); // animHash
                        if (version < 0x341)
                            _ = tr.ReadM44(); // localPosition
                        var worldPos = tr.ReadM44();

                        if (!IsSaneMatrix(worldPos)) continue;

                        string dedupKey = $"{meshRef.Value.DisplayKey}|{worldPos.OffsetX:F1},{worldPos.OffsetY:F1},{worldPos.OffsetZ:F1}";
                        if (seenKeys.Add(dedupKey))
                            results.Add(new LbpPlanMeshInstance(meshRef.Value, worldPos));

                        if (results.Count >= 64) break;
                    }
                    catch
                    {
                        // False 0xAA match inside arbitrary payload; keep scanning.
                    }
                }
            }
            catch
            {
                // Keep dependency-table fallback intact.
            }

            return results;
        }

        private static bool IsSaneMatrix(Matrix3D m) =>
            double.IsFinite(m.M11) && double.IsFinite(m.M22) && double.IsFinite(m.M33) &&
            double.IsFinite(m.OffsetX) && double.IsFinite(m.OffsetY) && double.IsFinite(m.OffsetZ) &&
            Math.Abs(m.OffsetX) < 1_000_000 && Math.Abs(m.OffsetY) < 1_000_000 && Math.Abs(m.OffsetZ) < 1_000_000;
    }
}
