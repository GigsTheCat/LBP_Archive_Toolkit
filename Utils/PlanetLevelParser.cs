using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    public sealed record PlanetRegionOverride(
        uint RegionId,
        LbpResourceRef? MaterialPlanRef,
        LbpResourceRef? MaterialRef,
        float UvScaleX,
        float UvScaleY,
        float UvScaleZ,
        int Color,
        sbyte Brightness,
        int LayerIndex);

    public sealed record PlanetEyetoyData(
        LbpResourceRef? FrameRef,
        LbpResourceRef? MaskRef,
        Matrix3D Matrix,
        float[] ColorCorrection,
        LbpResourceRef? BackgroundRef);

    public sealed record PlanetBodyData(
        string ScriptName,
        LbpResourceRef? MeshRef,
        List<PlanetDecalInfo> Stickers,
        List<PlanetDecorationInfo> Decorations,
        List<PlanetRegionOverride> MaterialOverrides,
        IReadOnlyList<Matrix3D>? BoneLocalPoses = null,
        int EditorColor = -1,
        IReadOnlyList<PlanetEyetoyData>? EyetoyData = null)
    {
        public Dictionary<uint, PlanetRegionOverride> OverridesByRegion { get; } =
            BuildRegionMap(MaterialOverrides);

        private static Dictionary<uint, PlanetRegionOverride> BuildRegionMap(List<PlanetRegionOverride> list)
        {
            var map = new Dictionary<uint, PlanetRegionOverride>();
            foreach (var ov in list)
            {
                // Preserve explicit null material/plan overrides (e.g. hidden continent stitching)
                // without letting a null entry clobber an earlier real override for the same region.
                if (ov.MaterialRef.HasValue || !map.ContainsKey(ov.RegionId))
                    map[ov.RegionId] = ov;
            }
            return map;
        }
    }

    public readonly record struct PlanetColorRgba(float R, float G, float B, float A);

    public sealed record PlanetLevelSettingsData(
        Vector3D SunPosition,
        float SunPositionScale,
        PlanetColorRgba SunColor,
        PlanetColorRgba AmbientColor,
        float SunMultiplier,
        float Exposure,
        PlanetColorRgba FogColor,
        float FogNear,
        float FogFar,
        PlanetColorRgba RimColor,
        PlanetColorRgba RimColor2,
        float BakedShadowAmount,
        float BakedShadowBlur,
        float BakedAOBias,
        float BakedAOScale,
        float DynamicAOAmount,
        float DofNear,
        float DofFar,
        float ZEffectAmount,
        float ZEffectBright,
        float ZEffectContrast);

    public sealed record PlanetBackdropData(
        LbpResourceRef? BackdropPlanRef,
        PlanetLevelSettingsData? MainSettings,
        IReadOnlyList<PlanetLevelSettingsData> Presets,
        string BackdropAmbience,
        LbpResourceRef? BackdropMeshRef,
        int BackgroundRepeatFlags = 0,
        float BackgroundSkyHeight = 0f,
        float BackdropOffsetX = 0f,
        float BackdropOffsetY = 0f,
        float BackdropOffsetZ = 0f,
        string? DiagnosticInfo = null)
    {
        /// <summary>
        /// Returns the active planet lighting settings. Many real LBP2/LBP3 planet archives leave
        /// <see cref="MainSettings"/> at the unedited <c>LevelSettings</c> C++ default
        /// (ambient=(0.20,0.30,0.40), sun=(1.00,0.90,0.80), fog=1000..4000) while storing the real
        /// Pod/planet lighting inside <see cref="Presets"/>[0].
        /// </summary>
        public PlanetLevelSettingsData? GetEffectiveSettings()
        {
            if (MainSettings == null)
                return Presets.Count > 0 ? Presets[0] : null;
            if (Presets.Count > 0 && IsDefaultLevelSettings(MainSettings))
                return Presets[0];
            return MainSettings;
        }

        public static bool IsDefaultLevelSettings(PlanetLevelSettingsData s)
        {
            static bool Near(float a, float b, float eps = 0.03f) => Math.Abs(a - b) <= eps;

            return Near((float)s.SunPosition.X, 0.87f, 0.05f) &&
                   Near((float)s.SunPosition.Y, 0.99f, 0.05f) &&
                   Near((float)s.SunPosition.Z, 0.59f, 0.05f) &&
                   Near(s.SunColor.R, 1.00f) && Near(s.SunColor.G, 0.90f) && Near(s.SunColor.B, 0.80f) &&
                   Near(s.AmbientColor.R, 0.20f) && Near(s.AmbientColor.G, 0.30f) && Near(s.AmbientColor.B, 0.40f) &&
                   Near(s.RimColor.R, 0.30f) && Near(s.RimColor.G, 0.20f) && Near(s.RimColor.B, 0.10f) &&
                   Near(s.RimColor2.R, 0.30f) && Near(s.RimColor2.G, 0.40f) && Near(s.RimColor2.B, 0.50f) &&
                   Near(s.FogNear, 1000f, 10f) && Near(s.FogFar, 4000f, 10f);
        }
    }

    public sealed record PlanetGlobalSettingsData(
        float LightingFactor,
        float ColorCorrectionFactor,
        float FogFactor,
        float FogTintFactor,
        float DarknessFactor);

    public sealed record PlanetLevelData(
        int RevisionHead,
        byte CompressionFlags,
        PlanetBodyData? Earth,
        PlanetBodyData? Moon,
        bool UsedExactParse,
        int TotalMeshDependencies,
        int TotalTextureDependencies,
        int TotalMaterialDependencies,
        PlanetBackdropData? Backdrop = null,
        PlanetGlobalSettingsData? GlobalSettings = null);

    /// <summary>
    /// Exact structured parser for LittleBigPlanet user.planets (.LVL) resources, verified
    /// against real LBP2 archive files. Extracts both the Earth (earth2, GUID 10173) and Moon
    /// (moon2, GUID 15982) Things along with their PStickers, PDecorations, and PMaterialOverride
    /// elevation layers (0..4 for Earth, -1..-2 for Moon).
    /// </summary>
    public static class PlanetLevelParser
    {
        // Verified region IDs from real earth2 (GUID 10173) PMaterialOverride parts.
        public const uint EarthLayer0OceanRegion = 0xE41840BCu;
        public const uint EarthLayer1Region = 0x1B4F77F4u;
        public const uint EarthLayer2Region = 0x1B4F77F8u;
        public const uint EarthLayer3Region = 0x1B4F77FCu;
        public const uint EarthLayer4Region = 0x1B4F7800u;

        // Verified region IDs from real moon2 (GUID 15982) PMaterialOverride parts.
        public const uint MoonLayerMinus1Region = 0xF505E7FCu;
        public const uint MoonLayerMinus2Region = 0xF505E800u;

        private const int PartBodyBit = 0;
        private const int PartRenderMeshBit = 3;
        private const int PartPosBit = 4;
        private const int PartLevelSettingsBit = 10;
        private const int PartScriptNameBit = 12;
        private const int PartStickersBit = 15;
        private const int PartDecorationsBit = 16;
        private const int PartGroupBit = 29;
        private const int PartMaterialOverrideBit = 35;

        private const ulong PlanetBodyMask =
            (1UL << PartRenderMeshBit) | (1UL << PartScriptNameBit) | (1UL << PartMaterialOverrideBit);

        private const ulong AllowedChildThingPartsMask =
            (1UL << PartBodyBit) | (1UL << PartRenderMeshBit) | (1UL << PartPosBit) | (1UL << PartScriptNameBit) | (1UL << PartStickersBit) | (1UL << PartGroupBit);

        private sealed class MiniThing
        {
            public Matrix3D? WorldPos;
            public MiniThing?[]? BoneThings;
            public string? ScriptName;
            public int EditorColor = -1;
        }

        private static readonly byte[] Earth2Marker = Encoding.ASCII.GetBytes("earth2");
        private static readonly byte[] Moon2Marker = Encoding.ASCII.GetBytes("moon2");
        private static readonly byte[] ThingHeaderAnchor = [0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x7E];

        public static int MapRegionToLayerIndex(uint regionId) => regionId switch
        {
            EarthLayer0OceanRegion => 0,
            EarthLayer1Region => 1,
            EarthLayer2Region => 2,
            EarthLayer3Region => 3,
            EarthLayer4Region => 4,
            MoonLayerMinus1Region => -1,
            MoonLayerMinus2Region => -2,
            _ => int.MinValue
        };

        public static PlanetLevelData? Parse(byte[]? rawBytes)
        {
            var container = LbpResourceContainer.TryParse(rawBytes);
            if (container == null) return null;
            return Parse(container);
        }

        public static PlanetLevelData Parse(LbpResourceContainer container)
        {
            int meshDeps = 0, texDeps = 0, gmatDeps = 0;
            foreach (var dep in container.Dependencies)
            {
                switch (dep.ResourceTypeId)
                {
                    case LbpResourceContainer.ResTypeMesh: meshDeps++; break;
                    case LbpResourceContainer.ResTypeTexture: texDeps++; break;
                    case 7: gmatDeps++; break;
                }
            }

            PlanetBodyData? earth = null;
            PlanetBodyData? moon = null;
            bool exactSuccess = false;

            try
            {
                var visitedRenderMeshes = new Dictionary<int, (LbpResourceRef? MeshRef, int EditorColor, byte CastShadows)>();
                earth = TryParseNamedPlanetBody(container, Earth2Marker, "earth2", LbpCommonMeshes.EarthMeshGuid, visitedRenderMeshes, searchStart: 0);
                moon = TryParseNamedPlanetBody(container, Moon2Marker, "moon2", LbpCommonMeshes.MoonMeshGuid, visitedRenderMeshes, searchStart: 0);
                exactSuccess = earth != null || moon != null;
            }
            catch (Exception ex)
            {
                LogManager.Log("PlanetLevelParser.ExactParse", ex);
            }

            if (earth == null)
            {
                // Fallback to dependency-anchored scanners for unusual LBP1/LBP3/Vita revisions.
                var fallbackStickers = PlanetStickerParser.Parse(container);
                var fallbackDecors = PlanetDecorationParser.Parse(container);
                earth = new PlanetBodyData(
                    "earth",
                    new LbpResourceRef(LbpCommonMeshes.EarthMeshGuid, string.Empty, LbpResourceContainer.ResTypeMesh),
                    fallbackStickers.Decals,
                    fallbackDecors,
                    []);
            }

            PlanetBackdropData? backdrop = null;
            try
            {
                backdrop = TryParseBackdrop(container);
                if (backdrop != null && !backdrop.BackdropPlanRef.HasValue && !backdrop.BackdropMeshRef.HasValue)
                {
                    var worldPlan = TryParseWorldBackdropPlan(container);
                    if (worldPlan.HasValue)
                        backdrop = backdrop with { BackdropPlanRef = worldPlan, DiagnosticInfo = null };
                }
                if (backdrop != null && (container.RevisionHead >> 16) >= 0x6d)
                {
                    var offset = TryParseWorldBackdropOffset(container);
                    if (offset.HasValue)
                    {
                        backdrop = backdrop with
                        {
                            BackdropOffsetX = offset.Value.X,
                            BackdropOffsetY = offset.Value.Y,
                            BackdropOffsetZ = offset.Value.Z
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("PlanetLevelParser.BackdropParse", ex);
            }

            PlanetGlobalSettingsData? globalSettings = null;
            try
            {
                globalSettings = TryParseWorldGlobalSettings(container);
            }
            catch (Exception ex)
            {
                LogManager.Log("PlanetLevelParser.GlobalSettingsParse", ex);
            }

            return new PlanetLevelData(
                container.RevisionHead,
                container.CompressionFlags,
                earth,
                moon,
                exactSuccess,
                meshDeps,
                texDeps,
                gmatDeps,
                backdrop,
                globalSettings);
        }

        private static PlanetBodyData? TryParseNamedPlanetBody(
            LbpResourceContainer container,
            byte[] marker,
            string bodyName,
            uint defaultMeshGuid,
            Dictionary<int, (LbpResourceRef? MeshRef, int EditorColor, byte CastShadows)> visitedRenderMeshes,
            int searchStart)
        {
            byte[] data = container.Data;
            int version = container.Version;
            int subVersion = container.RevisionHead >> 16;

            int namePos = IndexOf(data, marker, searchStart);
            if (namePos < 0) return null;

            // Parse preceding Thing header to read exact part flags (no hardcoded createdBy/planGUID/flags assumptions).
            ulong partFlags = FindPrecedingPartFlags(container, namePos);
            bool hasStickers = partFlags == 0 || (partFlags & (1UL << PartStickersBit)) != 0;
            bool hasDecorations = partFlags == 0 || (partFlags & (1UL << PartDecorationsBit)) != 0;
            bool hasGroup = partFlags != 0 && (partFlags & (1UL << PartGroupBit)) != 0;
            bool hasMaterialOverride = partFlags == 0 || (partFlags & (1UL << PartMaterialOverrideBit)) != 0;
            // Detect unknown intervening parts between PDecorations (16) and PMaterialOverride (35)
            // so we don't misinterpret another part's bytes as PMaterialOverride.
            const ulong knownInterveningMask = 1UL << PartGroupBit;
            const ulong interveningRangeMask = ((1UL << PartMaterialOverrideBit) - 1UL) & ~((1UL << (PartDecorationsBit + 1)) - 1UL);
            bool hasUnknownIntervening = partFlags != 0 && (partFlags & interveningRangeMask & ~knownInterveningMask) != 0;

            var r = new LbpBinaryReader(data, container.CompressionFlags)
            {
                Position = namePos + marker.Length
            };

            var stickers = new List<PlanetDecalInfo>();
            List<PlanetEyetoyData>? eyetoyData = null;
            var decorations = new List<PlanetDecorationInfo>();
            var overrides = new List<PlanetRegionOverride>();
            LbpResourceRef? meshRef = new(defaultMeshGuid, string.Empty, LbpResourceContainer.ResTypeMesh);

            if (hasStickers)
            {
                (stickers, eyetoyData) = ReadPStickersWithEyetoy(r, version, subVersion, container.BranchId, container.BranchRevision);
            }

            if (hasDecorations)
            {
                decorations = ReadPDecorations(r, version, subVersion, container.BranchId, container.BranchRevision, visitedRenderMeshes);
            }

            if (hasGroup && !hasUnknownIntervening)
            {
                SkipPGroupRef(r, version);
            }

            if (hasMaterialOverride && !hasUnknownIntervening && r.CanRead(1))
            {
                var (parsedOverrides, parsedMesh) = ReadPMaterialOverride(r, version, subVersion);
                overrides = parsedOverrides;
                if (parsedMesh.HasValue)
                    meshRef = parsedMesh;
            }

            var boneLocalPoses = TryExtractBoneLocalPoses(container, namePos, bodyName, out int editorColor);

            return new PlanetBodyData(bodyName, meshRef, stickers, decorations, overrides, boneLocalPoses, editorColor, eyetoyData);
        }

        private static Matrix3D[]? TryExtractBoneLocalPoses(
            LbpResourceContainer container,
            int namePos,
            string expectedBodyName,
            out int editorColor)
        {
            editorColor = -1;
            try
            {
                int version = container.Version;
                if (version < 0x2a1) return null; // 0xAA Thing test marker added in v0x2a1

                int subVersion = container.RevisionHead >> 16;
                short branchId = container.BranchId;
                short branchRev = container.BranchRevision;
                byte[] data = container.Data;
                int expectedEndPos = namePos + Encoding.ASCII.GetByteCount(expectedBodyName);
                int searchFrom = Math.Max(0, namePos - 1024);

                const ulong preScriptAllowed =
                    (1UL << PartBodyBit) | (1UL << PartRenderMeshBit) | (1UL << PartPosBit) | (1UL << PartScriptNameBit);
                const ulong preScriptMask = (1UL << (PartScriptNameBit + 1)) - 1;

                for (int candidatePos = searchFrom; candidatePos < namePos; candidatePos++)
                {
                    if (data[candidatePos] != 0xAA) continue;

                    try
                    {
                        var r = new LbpBinaryReader(data, container.CompressionFlags)
                        {
                            Position = candidatePos
                        };

                        if (r.ReadByte() != 0xAA) continue;
                        int uid, parentRef;
                        if (version < 0x27f)
                        {
                            parentRef = r.ReadI32();
                            uid = r.ReadI32();
                        }
                        else
                        {
                            uid = r.ReadI32();
                            parentRef = r.ReadI32();
                        }
                        if (uid <= 0 || uid > 10_000_000) continue;
                        if (parentRef != 0) continue; // parent == null
                        if (r.ReadI32() != 0) continue; // groupHead == null
                        if (r.ReadI32() != 0) continue; // oldEmitter == null

                        _ = r.ReadI16(); // createdBy
                        _ = r.ReadI16(); // changedBy
                        SkipThingTailFlags(r, version, subVersion, branchId, branchRev);

                        int partsRev = r.ReadS32();
                        if (partsRev < 0 || partsRev > 0x100) continue;

                        ulong rootFlags = ReadPartFlagsU64(r, data);
                        if ((rootFlags & PlanetBodyMask) != PlanetBodyMask) continue;
                        if ((rootFlags & (1UL << PartPosBit)) == 0) continue;
                        if ((rootFlags & preScriptMask & ~preScriptAllowed) != 0) continue;

                        int posBeforeFirstPart = r.Position;
                        int firstPartRef = r.ReadI32();
                        r.Position = posBeforeFirstPart;
                        if (firstPartRef <= 1 || firstPartRef > 1_000_000) continue;

                        int selfThingRef = firstPartRef - 1;
                        var rootThing = new MiniThing();
                        var visitedThings = new Dictionary<int, MiniThing> { [selfThingRef] = rootThing };
                        var visitedThingRefSet = new HashSet<int> { selfThingRef };
                        var visitedBodyPartRefs = new HashSet<int>();
                        var visitedGroupPartRefs = new HashSet<int>();
                        var visitedRenderMeshes = new Dictionary<int, (MiniThing?[]? BoneThings, int EditorColor)>();
                        var visitedPositions = new Dictionary<int, Matrix3D>();
                        var visitedScriptNames = new Dictionary<int, string>();
                        var visitedStickers = new HashSet<int>();

                        MiniThing? ReadMiniThingRef()
                        {
                            int refId = r.ReadI32();
                            if (refId == 0) return null;
                            if (visitedThings.TryGetValue(refId, out var existing))
                                return existing;

                            var child = new MiniThing();
                            visitedThings[refId] = child;
                            visitedThingRefSet.Add(refId);

                            if (r.ReadByte() != 0xAA)
                                throw new InvalidOperationException("Invalid child Thing marker.");

                            if (version < 0x27f)
                            {
                                _ = ReadMiniThingRef(); // parent
                                _ = r.ReadI32();        // UID
                            }
                            else
                            {
                                _ = r.ReadI32();        // UID
                                _ = ReadMiniThingRef(); // parent
                            }
                            _ = ReadMiniThingRef(); // groupHead
                            _ = ReadMiniThingRef(); // oldEmitter
                            _ = r.ReadI16();        // createdBy
                            _ = r.ReadI16();        // changedBy
                            SkipThingTailFlags(r, version, subVersion, branchId, branchRev);

                            int childPartsRev = r.ReadS32();
                            if (childPartsRev < 0 || childPartsRev > 0x100)
                                throw new InvalidOperationException("Invalid child partsRevision.");

                            ulong childFlags = ReadPartFlagsU64(r, data);
                            if ((childFlags & ~AllowedChildThingPartsMask) != 0)
                                throw new InvalidOperationException("Unsupported child Thing part.");

                            ReadMiniThingParts(child, childFlags, PartGroupBit);
                            return child;
                        }

                        void ReadMiniThingParts(MiniThing target, ulong flags, int maxBitInclusive)
                        {
                            for (int bit = 0; bit <= maxBitInclusive; bit++)
                            {
                                if ((flags & (1UL << bit)) == 0) continue;

                                switch (bit)
                                {
                                    case PartBodyBit:
                                    {
                                        LbpPlanReader.SkipPBodyRef(r, version, subVersion, branchId, branchRev, visitedThingRefSet, visitedBodyPartRefs);
                                        break;
                                    }
                                    case PartRenderMeshBit:
                                    {
                                        int pmRef = r.ReadI32();
                                        if (pmRef == 0) break;
                                        if (!visitedRenderMeshes.TryGetValue(pmRef, out var rmInfo))
                                        {
                                            _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeMesh);
                                            int bc = r.ReadI32();
                                            if (bc < 0 || bc > 64)
                                                throw new InvalidOperationException("Invalid boneThings count.");
                                            var btArr = new MiniThing?[bc];
                                            visitedRenderMeshes[pmRef] = (btArr, -1);
                                            for (int bi = 0; bi < bc; bi++)
                                                btArr[bi] = ReadMiniThingRef();

                                            _ = r.ReadResourceDescriptor(version, 5);
                                            _ = r.ReadF32();
                                            _ = r.ReadF32();
                                            _ = r.ReadBool();
                                            _ = r.ReadF32();
                                            _ = r.ReadF32();

                                            int pmColor;
                                            if (version > 0x31a)
                                            {
                                                pmColor = r.ReadI32();
                                            }
                                            else
                                            {
                                                var c = r.ReadV4();
                                                int rv = Math.Clamp((int)Math.Round(c.X * 255.0), 0, 255);
                                                int gv = Math.Clamp((int)Math.Round(c.Y * 255.0), 0, 255);
                                                int bv = Math.Clamp((int)Math.Round(c.Z * 255.0), 0, 255);
                                                pmColor = unchecked((int)(0xFF000000u | ((uint)rv << 16) | ((uint)gv << 8) | (uint)bv));
                                            }

                                            _ = r.ReadByte();
                                            _ = r.ReadBool();
                                            _ = r.ReadByte();
                                            _ = r.ReadF32();

                                            if (version > 0x1f5 && version < 0x34d)
                                            {
                                                _ = r.ReadF32();
                                                _ = r.ReadF32();
                                            }
                                            rmInfo = (btArr, pmColor);
                                            visitedRenderMeshes[pmRef] = rmInfo;
                                        }
                                        target.BoneThings = rmInfo.BoneThings;
                                        target.EditorColor = rmInfo.EditorColor;
                                        break;
                                    }
                                    case PartPosBit:
                                    {
                                        int ppRef = r.ReadI32();
                                        if (ppRef == 0) break;
                                        if (!visitedPositions.TryGetValue(ppRef, out var wpos))
                                        {
                                            _ = ReadMiniThingRef(); // thingOfWhichIAmABone
                                            _ = r.ReadI32();        // animHash
                                            if (version < 0x341)
                                                _ = r.ReadM44();    // localPosition
                                            wpos = r.ReadM44();     // worldPosition
                                            visitedPositions[ppRef] = wpos;
                                        }
                                        target.WorldPos = wpos;
                                        break;
                                    }
                                    case PartScriptNameBit:
                                    {
                                        int psRef = r.ReadI32();
                                        if (psRef == 0) break;
                                        if (!visitedScriptNames.TryGetValue(psRef, out var sname))
                                        {
                                            sname = r.ReadString();
                                            visitedScriptNames[psRef] = sname;
                                        }
                                        target.ScriptName = sname;
                                        break;
                                    }
                                    case PartStickersBit:
                                    {
                                        int pstRef = r.ReadI32();
                                        if (pstRef != 0 && visitedStickers.Add(pstRef))
                                        {
                                            _ = ReadPStickersBody(r, version, subVersion, branchId, branchRev);
                                        }
                                        break;
                                    }
                                    case PartGroupBit:
                                    {
                                        SkipPGroupRef(r, version, visitedGroupPartRefs);
                                        break;
                                    }
                                    default:
                                        throw new InvalidOperationException($"Unexpected part bit {bit}.");
                                }
                            }
                        }

                        ReadMiniThingParts(rootThing, rootFlags, PartScriptNameBit);

                        if (r.Position == expectedEndPos &&
                            string.Equals(rootThing.ScriptName, expectedBodyName, StringComparison.Ordinal) &&
                            rootThing.WorldPos is Matrix3D rootWorldPos &&
                            rootWorldPos.HasInverse &&
                            rootThing.BoneThings is { Length: > 0 } boneThings)
                        {
                            Matrix3D invW0 = rootWorldPos;
                            invW0.Invert();
                            var poses = new Matrix3D[boneThings.Length];
                            for (int i = 0; i < boneThings.Length; i++)
                            {
                                poses[i] = boneThings[i]?.WorldPos is Matrix3D wi
                                    ? Matrix3D.Multiply(wi, invW0)
                                    : Matrix3D.Identity;
                            }
                            editorColor = rootThing.EditorColor;
                            return poses;
                        }
                    }
                    catch
                    {
                        // Candidate 0xAA byte was not the planet body header; keep scanning.
                    }
                }
            }
            catch
            {
                // Graceful fallback: caller uses rest-pose skeleton matrices from RMesh.
            }

            return null;
        }

        internal static void SkipThingTailFlags(
            LbpBinaryReader r,
            int version,
            int subVersion,
            short branchId,
            short branchRev)
        {
            if (version < 0x341)
            {
                if (version > 0x21a)
                    _ = r.ReadBool(); // isStamping
                if (version >= 0x254)
                    _ = r.ReadU32();  // planGUID
                if (version >= 0x2f2)
                    _ = r.ReadBool(); // hidden
            }
            else
            {
                _ = r.ReadU32(); // planGUID
                if (branchId == 0x4431 && branchRev >= 0x62)
                    _ = r.ReadI16();
                else
                    _ = r.ReadByte();
                if (subVersion >= 0x110)
                    _ = r.ReadByte();
            }
        }

        internal static ulong ReadPartFlagsU64(LbpBinaryReader r, byte[] data)
        {
            if (r.CompressedIntegers)
                return r.ReadUleb128();

            if (!r.CanRead(8))
                throw new InvalidOperationException("Unexpected EOF reading Thing part flags.");
            ulong flags = BinaryReadU64BE(data, r.Position);
            r.Position += 8;
            return flags;
        }

        private static ulong FindPrecedingPartFlags(LbpResourceContainer container, int beforeOffset)
        {
            byte[] data = container.Data;
            int version = container.Version;
            int subVersion = container.RevisionHead >> 16;
            short branchId = container.BranchId;
            short branchRev = container.BranchRevision;
            int searchFrom = Math.Max(0, beforeOffset - 1024);

            // Preferred path: parse real 0xAA Thing headers (supports arbitrary createdBy/planGUID/flags
            // and LBP3 extraFlags), keeping the nearest header carrying RENDER_MESH + SCRIPT_NAME + MATERIAL_OVERRIDE.
            if (version >= 0x2a1)
            {
                ulong bestParsed = 0;
                for (int pos = searchFrom; pos < beforeOffset; pos++)
                {
                    if (data[pos] != 0xAA) continue;
                    try
                    {
                        var r = new LbpBinaryReader(data, container.CompressionFlags) { Position = pos + 1 };
                        int uid, parentRef;
                        if (version < 0x27f)
                        {
                            parentRef = r.ReadI32();
                            uid = r.ReadI32();
                        }
                        else
                        {
                            uid = r.ReadI32();
                            parentRef = r.ReadI32();
                        }
                        if (uid <= 0 || uid > 10_000_000 || parentRef != 0) continue;
                        if (r.ReadI32() != 0) continue; // groupHead == null
                        if (r.ReadI32() != 0) continue; // oldEmitter == null

                        _ = r.ReadI16(); // createdBy
                        _ = r.ReadI16(); // changedBy
                        SkipThingTailFlags(r, version, subVersion, branchId, branchRev);

                        int partsRev = r.ReadS32();
                        if (partsRev < 0 || partsRev > 0x100) continue;

                        ulong flags = ReadPartFlagsU64(r, data);
                        if ((flags & PlanetBodyMask) == PlanetBodyMask)
                        {
                            bestParsed = flags;
                        }
                    }
                    catch
                    {
                        // Not a valid Thing header at this 0xAA byte; keep scanning.
                    }
                }

                if (bestParsed != 0)
                    return bestParsed;
            }

            // Fallback path for unusual/legacy headers: match the common LBP2 anchor pattern.
            ulong bestFlags = 0;
            int idx = searchFrom;
            while (idx < beforeOffset)
            {
                int found = IndexOf(data, ThingHeaderAnchor, idx);
                if (found < 0 || found >= beforeOffset) break;
                idx = found + 1;

                try
                {
                    var r = new LbpBinaryReader(data, container.CompressionFlags)
                    {
                        Position = found + ThingHeaderAnchor.Length
                    };
                    ulong flags = r.CompressedIntegers ? r.ReadUleb128() : BinaryReadU64BE(data, r.Position);
                    if ((flags & PlanetBodyMask) == PlanetBodyMask)
                        bestFlags = flags;
                }
                catch
                {
                    // Ignore malformed candidate anchors.
                }
            }

            return bestFlags;
        }

        private static ulong BinaryReadU64BE(byte[] data, int offset)
        {
            if (offset + 8 > data.Length) return 0;
            ulong v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | data[offset + i];
            return v;
        }

        private static List<PlanetDecalInfo> ReadPStickers(LbpBinaryReader r, int version, int subVersion, short branchId = 0, short branchRev = 0) =>
            ReadPStickersWithEyetoy(r, version, subVersion, branchId, branchRev).Decals;

        private static (List<PlanetDecalInfo> Decals, List<PlanetEyetoyData>? EyetoyData) ReadPStickersWithEyetoy(
            LbpBinaryReader r, int version, int subVersion, short branchId = 0, short branchRev = 0)
        {
            int refId = r.ReadI32();
            if (refId == 0) return ([], null);
            return ReadPStickersBodyWithEyetoy(r, version, subVersion, branchId, branchRev);
        }

        internal static List<PlanetDecalInfo> ReadPStickersBody(LbpBinaryReader r, int version, int subVersion, short branchId = 0, short branchRev = 0) =>
            ReadPStickersBodyWithEyetoy(r, version, subVersion, branchId, branchRev).Decals;

        private static (List<PlanetDecalInfo> Decals, List<PlanetEyetoyData>? EyetoyData) ReadPStickersBodyWithEyetoy(
            LbpBinaryReader r, int version, int subVersion, short branchId = 0, short branchRev = 0)
        {
            int decalCount = r.ReadI32();
            if (decalCount < 0 || decalCount > 4096)
                throw new InvalidOperationException($"Invalid decal count: {decalCount}");

            var decals = new List<PlanetDecalInfo>(decalCount);
            for (int i = 0; i < decalCount; i++)
            {
                var d = ReadDecal(r, version, subVersion, branchId, branchRev);
                if (d != null) decals.Add(d);
            }

            // Skip costumeDecals (array of Decal[] arrays, typically 14 or 15 entries).
            int costumeCount = r.ReadI32();
            if (costumeCount < 0 || costumeCount > 64)
                throw new InvalidOperationException($"Invalid costumeDecals count: {costumeCount}");
            for (int i = 0; i < costumeCount; i++)
            {
                int subCount = r.ReadI32();
                if (subCount < 0 || subCount > 2048)
                    throw new InvalidOperationException($"Invalid costumeDecal sub-count: {subCount}");
                for (int j = 0; j < subCount; j++)
                    _ = ReadDecal(r, version, subVersion, branchId, branchRev);
            }

            // paintControl (0x158..0x3ba)
            if (version >= 0x158 && version <= 0x3ba)
            {
                int pcCount = r.ReadI32();
                if (pcCount < 0 || pcCount > 100_000)
                    throw new InvalidOperationException($"Invalid paintControl count: {pcCount}");
                r.Position += pcCount * 4;
            }

            // eyetoyData (>= 0x15d)
            List<PlanetEyetoyData>? eyetoyList = null;
            if (version >= 0x15d)
            {
                int etCount = r.ReadI32();
                if (etCount < 0 || etCount > 256)
                    throw new InvalidOperationException($"Invalid eyetoyData count: {etCount}");
                if (etCount > 0)
                    eyetoyList = new List<PlanetEyetoyData>(etCount);
                for (int i = 0; i < etCount; i++)
                {
                    if (version >= 0x15e)
                    {
                        var frameRef = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture);
                        var maskRef = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture);
                        var mat = r.ReadM44();
                        var cc = new float[6];
                        for (int c = 0; c < 6; c++) cc[c] = r.ReadF32(); // ColorCorrection (6 floats)
                        LbpResourceRef? bgRef = version > 0x39f
                            ? r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture)
                            : null;
                        eyetoyList!.Add(new PlanetEyetoyData(frameRef, maskRef, mat, cc, bgRef));
                    }
                }
            }

            return (decals, eyetoyList);
        }

        private static PlanetDecalInfo? ReadDecal(LbpBinaryReader r, int version, int subVersion, short branchId = 0, short branchRev = 0)
        {
            var texRef = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture);
            float u = r.ReadF32();
            float v = r.ReadF32();
            float xvecu = r.ReadF32();
            float xvecv = r.ReadF32();
            float yvecu = r.ReadF32();
            float yvecv = r.ReadF32();

            ushort colorRgb565 = 0xAD55;
            if (version >= 0x14e && version < 0x25c)
            {
                uint c = r.ReadU32();
                colorRgb565 = (ushort)((((c >> 10) & 0x3Fu) << 5) | (((c >> 19) & 0x1Fu) << 11) | ((c >> 3) & 0x1Fu));
            }
            if (version >= 0x260)
            {
                colorRgb565 = r.ReadU16();
            }

            byte decalType = 0;
            if (version >= 0x158)
            {
                decalType = r.ReadByte();
                _ = r.ReadI16(); // metadataIndex
                if (version <= 0x3ba)
                    _ = r.ReadI16(); // numMetadata
            }

            if (version >= 0x214) _ = r.ReadI16(); // placedBy
            if (version >= 0x215) _ = r.ReadI32(); // playModeFrame
            bool scorchMark = version >= 0x219 && r.ReadBool();

            if (version >= 0x34c)
                _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true);
            else if (version >= 0x25b)
                _ = r.ReadU32();

            if (branchId == 0x4431 && branchRev >= 0x3f)
                _ = r.ReadV4(); // localHitPoint (Vita)
            if (branchId == 0x4431 && branchRev >= 0x7e)
                _ = r.ReadBool(); // dontWantGammaCorrection (Vita)

            if (!texRef.HasValue) return null;
            return new PlanetDecalInfo(texRef.Value, u, v, xvecu, xvecv, yvecu, yvecv, colorRgb565, decalType, scorchMark);
        }

        private static List<PlanetDecorationInfo> ReadPDecorations(
            LbpBinaryReader r,
            int version,
            int subVersion,
            short branchId,
            short branchRev,
            Dictionary<int, (LbpResourceRef? MeshRef, int EditorColor, byte CastShadows)> visitedRenderMeshes)
        {
            int refId = r.ReadI32();
            if (refId == 0) return [];

            int count = r.ReadI32();
            if (count < 0 || count > 2048)
                throw new InvalidOperationException($"Invalid decorations count: {count}");

            var list = new List<PlanetDecorationInfo>(count);
            for (int i = 0; i < count; i++)
            {
                var (meshRef, editorColor, castShadows) = ReadPRenderMeshRef(r, version, visitedRenderMeshes);
                var offset = r.ReadM44();
                int parentBone = r.ReadI32();
                int parentTriVert = r.ReadI32();
                float baryU = r.ReadF32();
                float baryV = r.ReadF32();
                float decorationAngle = r.ReadF32();
                _ = r.ReadS32(); // onCostumePiece
                int earthDecoration = r.ReadS32();
                float decorationScale = r.ReadF32();

                if (version >= 0x214) _ = r.ReadI16(); // placedBy
                bool reversed = r.ReadBool();
                bool hasShadow = subVersion < 0xc4 || r.ReadBool(); // hasShadow (default true before subVersion 0xc4)
                if (subVersion >= 0x16c) _ = r.ReadBool(); // isQuest
                if (version >= 0x215) _ = r.ReadI32(); // playModeFrame
                uint planGuid = version >= 0x25b ? r.ReadU32() : 0u;
                if (branchId == 0x4431 && branchRev >= 0x7c) _ = r.ReadF32(); // zBias (Vita)

                if (meshRef.HasValue)
                {
                    list.Add(new PlanetDecorationInfo(
                        meshRef.Value,
                        offset,
                        parentBone,
                        parentTriVert,
                        baryU,
                        baryV,
                        decorationAngle,
                        earthDecoration,
                        decorationScale,
                        reversed,
                        planGuid,
                        editorColor,
                        hasShadow,
                        castShadows));
                }
            }

            return list;
        }

        private static (LbpResourceRef? MeshRef, int EditorColor, byte CastShadows) ReadPRenderMeshRef(
            LbpBinaryReader r,
            int version,
            Dictionary<int, (LbpResourceRef? MeshRef, int EditorColor, byte CastShadows)> visited)
        {
            int refId = r.ReadI32();
            if (refId == 0) return (null, -1, 0);
            if (visited.TryGetValue(refId, out var existing))
                return existing;

            var meshRef = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeMesh);
            int boneCount = r.ReadI32();
            if (boneCount < 0 || boneCount > 256)
                throw new InvalidOperationException($"Invalid PRenderMesh boneCount: {boneCount}");
            for (int i = 0; i < boneCount; i++)
                _ = r.ReadI32(); // boneThing ref

            _ = r.ReadResourceDescriptor(version, 5 /* ANIMATION */);
            _ = r.ReadF32(); // animPos
            _ = r.ReadF32(); // animSpeed
            _ = r.ReadBool(); // animLoop
            _ = r.ReadF32(); // loopStart
            _ = r.ReadF32(); // loopEnd

            int editorColor = -1;
            if (version > 0x31a)
            {
                editorColor = r.ReadI32(); // ARGB packed editorColor
            }
            else
            {
                var c = r.ReadV4();
                int rv = Math.Clamp((int)Math.Round(c.X * 255.0), 0, 255);
                int g = Math.Clamp((int)Math.Round(c.Y * 255.0), 0, 255);
                int b = Math.Clamp((int)Math.Round(c.Z * 255.0), 0, 255);
                editorColor = (0xFF << 24) | (rv << 16) | (g << 8) | b;
            }

            byte castShadows = r.ReadByte(); // ShadowType: 0=ALWAYS, 1=NEVER, 2=IF_ON_SCREEN
            _ = r.ReadBool(); // RTTEnable
            _ = r.ReadByte(); // visibilityFlags
            _ = r.ReadF32();  // poppetRenderScale

            if (version > 0x1f5 && version < 0x34d)
            {
                _ = r.ReadF32(); // parentDistanceFront
                _ = r.ReadF32(); // parentDistanceSide
            }

            var result = (meshRef, editorColor, castShadows);
            visited[refId] = result;
            return result;
        }

        internal static void SkipPGroupRef(LbpBinaryReader r, int version, HashSet<int>? visitedPartRefs = null)
        {
            int refId = r.ReadI32();
            if (refId == 0) return;
            if (refId < 0 || refId > 1_000_000)
                throw new InvalidOperationException("Invalid PGroup ref.");
            if (visitedPartRefs != null && !visitedPartRefs.Add(refId))
                return;

            if (version >= 0x18e && version <= 0x1b0)
                throw new InvalidOperationException("Legacy PGroup.things array unsupported.");

            if (version >= 0x18e && version < 0x341)
                _ = r.ReadBool(); // COPYRIGHT

            if (version >= 0x18e)
            {
                // NetworkPlayerID (matching cwlib NetworkPlayerID.java / NetworkOnlineID.java)
                bool lenPrefixed = version < 0x234;
                if (lenPrefixed) _ = r.ReadI32(); // 16
                r.Position += 16; // handle.data
                _ = r.ReadByte(); // handle.term
                if (lenPrefixed) _ = r.ReadI32(); // 3
                r.Position += 3;  // handle.dummy
                if (lenPrefixed) _ = r.ReadI32(); // 8
                r.Position += 8;  // opt
                if (lenPrefixed) _ = r.ReadI32(); // 8
                r.Position += 8;  // reserved
            }

            if (version >= 0x25e || version == 0x252)
                _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true);

            if (version >= 0x25e && version < 0x341)
                _ = r.ReadBool(); // EDITABLE

            if (version >= 0x267)
            {
                _ = r.ReadI32(); // emitter Thing ref
                _ = r.ReadI32(); // lifetime
                _ = r.ReadI32(); // aliveFrames
            }

            if (version >= 0x26e && version < 0x341)
                _ = r.ReadBool(); // PICKUP_ALL_MEMBERS

            if (version >= 0x30f && version < 0x341)
                _ = r.ReadBool(); // mainSelectableObject

            if (version >= 0x341)
                _ = r.ReadByte(); // flags
        }

        private static (List<PlanetRegionOverride> Overrides, LbpResourceRef? MeshRef) ReadPMaterialOverride(
            LbpBinaryReader r,
            int version,
            int subVersion)
        {
            int refId = r.ReadI32();
            if (refId == 0) return ([], null);

            var overrides = new List<PlanetRegionOverride>();

            if (version >= 0x360)
            {
                int count = r.ReadI32();
                if (count < 0 || count > 256)
                    throw new InvalidOperationException($"Invalid RegionOverride count: {count}");

                for (int i = 0; i < count; i++)
                {
                    uint regionId = r.ReadU32();
                    var matPlan = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true);
                    var matRef = r.ReadResourceDescriptor(version, 7 /* GFX_MATERIAL */);
                    float sx = r.ReadF32();
                    float sy = r.ReadF32();
                    float sz = r.ReadF32();

                    int color = 0;
                    sbyte brightness = 0;
                    if (subVersion >= 0x158)
                    {
                        color = r.ReadI32();
                        brightness = unchecked((sbyte)r.ReadByte());
                    }

                    overrides.Add(new PlanetRegionOverride(
                        regionId, matPlan, matRef, sx, sy, sz, color, brightness, MapRegionToLayerIndex(regionId)));
                }

                var meshRef = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeMesh);
                if (subVersion >= 0x15f)
                {
                    _ = r.ReadI32(); // PMaterialOverride.color (LBP3)
                    if (subVersion >= 0x191)
                        _ = r.ReadByte(); // PMaterialOverride.brightness (LBP3)
                }
                return (overrides, meshRef);
            }

            // Legacy < 0x360 PMaterialOverride fallback (parallel arrays).
            int primCount = r.ReadI32();
            if (primCount < 0 || primCount > 256) return ([], null);
            var regionIds = new uint[primCount];
            for (int i = 0; i < primCount; i++)
            {
                _ = r.ReadResourceDescriptor(version, 7);
                if (version < 0x149) _ = r.ReadResourceDescriptor(version, 7);
                if (version >= 0x179) _ = r.ReadResourceDescriptor(version, 39);
                _ = r.ReadI32(); _ = r.ReadI32(); _ = r.ReadI32(); _ = r.ReadI32();
                regionIds[i] = r.ReadU32();
            }

            int matCount = r.ReadI32();
            var mats = new LbpResourceRef?[matCount];
            for (int i = 0; i < matCount; i++)
                mats[i] = r.ReadResourceDescriptor(version, 7, isDescriptor: true);

            int uvCount = version > 0x31b ? r.ReadI32() : 0;
            var scales = new (float X, float Y, float Z)[uvCount];
            for (int i = 0; i < uvCount; i++)
            {
                if (version > 0x32a)
                    scales[i] = (r.ReadF32(), r.ReadF32(), r.ReadF32());
                else
                {
                    float s = r.ReadF32();
                    scales[i] = (s, s, s);
                }
            }

            for (int i = 0; i < primCount; i++)
            {
                var mat = i < mats.Length ? mats[i] : null;
                var sc = i < scales.Length ? scales[i] : (10f, 10f, 10f);
                overrides.Add(new PlanetRegionOverride(
                    regionIds[i], null, mat, sc.Item1, sc.Item2, sc.Item3, 0, 0, MapRegionToLayerIndex(regionIds[i])));
            }

            var legacyMesh = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeMesh);
            return (overrides, legacyMesh);
        }

        /// <summary>
        /// Scans for the planet's backdrop Thing carrying <c>Part.LEVEL_SETTINGS</c> (bit 10)
        /// and extracts its <c>planGUID</c> (<c>PWorld.backdropPlan</c>) plus <c>PLevelSettings</c>
        /// lighting/fog parameters and presets (matching cwlib's PLevelSettings.java / LevelSettings.java).
        /// </summary>
        internal static PlanetBackdropData? TryParseBackdrop(LbpResourceContainer container)
        {
            int version = container.Version;
            if (version < 0x2a1) return null; // 0xAA Thing marker added in v0x2a1

            int subVersion = container.RevisionHead >> 16;
            short branchId = container.BranchId;
            short branchRev = container.BranchRevision;
            byte[] data = container.Data;

            const ulong preLevelSettingsMask = (1UL << PartLevelSettingsBit) - 1;
            const ulong allowedPreLevelSettingsBits = (1UL << 0 /* BODY */) | (1UL << PartPosBit);

            for (int pos = 0; pos < data.Length - 24; pos++)
            {
                if (data[pos] != 0xAA) continue;

                try
                {
                    var r = new LbpBinaryReader(data, container.CompressionFlags)
                    {
                        Position = pos
                    };

                    if (r.ReadByte() != 0xAA) continue;
                    int uid, parentRef;
                    if (version < 0x27f)
                    {
                        parentRef = r.ReadI32();
                        uid = r.ReadI32();
                    }
                    else
                    {
                        uid = r.ReadI32();
                        parentRef = r.ReadI32();
                    }
                    if (uid <= 0 || uid > 10_000_000) continue;
                    if (parentRef != 0) continue; // parent == null
                    if (r.ReadI32() != 0) continue; // groupHead == null
                    if (r.ReadI32() != 0) continue; // oldEmitter == null

                    _ = r.ReadI16(); // createdBy
                    _ = r.ReadI16(); // changedBy

                    uint planGuid = 0;
                    if (version < 0x341)
                    {
                        if (version > 0x21a)
                            _ = r.ReadBool(); // isStamping
                        if (version >= 0x254)
                            planGuid = r.ReadU32();
                        if (version >= 0x2f2)
                            _ = r.ReadBool(); // hidden
                    }
                    else
                    {
                        planGuid = r.ReadU32();
                        if (branchId == 0x4431 && branchRev >= 0x62)
                            _ = r.ReadI16();
                        else
                            _ = r.ReadByte();
                        if (subVersion >= 0x110)
                            _ = r.ReadByte();
                    }

                    int partsRev = r.ReadS32();
                    if (partsRev < 0 || partsRev > 0x100) continue;

                    ulong partFlags = ReadPartFlagsU64(r, data);
                    if ((partFlags & (1UL << PartLevelSettingsBit)) == 0) continue;
                    if ((partFlags & preLevelSettingsMask & ~allowedPreLevelSettingsBits) != 0) continue;

                    if ((partFlags & (1UL << 0 /* BODY */)) != 0)
                    {
                        var vt = new HashSet<int>();
                        var vp = new HashSet<int>();
                        int peekPos = r.Position;
                        int firstRef = r.ReadI32();
                        r.Position = peekPos;
                        if (firstRef > 1 && firstRef <= 1_000_000) vt.Add(firstRef - 1);
                        LbpPlanReader.SkipPBodyRef(r, version, subVersion, branchId, branchRev, vt, vp);
                    }

                    if ((partFlags & (1UL << PartPosBit)) != 0)
                    {
                        int posRef = r.ReadI32();
                        if (posRef < 0 || posRef > 1_000_000) continue;
                        if (posRef != 0)
                        {
                            _ = r.ReadI32(); // thingOfWhichIAmABone (expected null on backdrop)
                            _ = r.ReadI32(); // animHash
                            if (version < 0x341)
                                _ = r.ReadM44(); // localPosition
                            _ = r.ReadM44(); // worldPosition
                        }
                    }

                    int lsRef = r.ReadI32();
                    if (lsRef <= 0 || lsRef > 1_000_000) continue;

                    var mainSettings = ReadLevelSettings(r, version, subVersion);
                    if (!IsSaneLevelSettings(mainSettings)) continue;

                    var presets = new List<PlanetLevelSettingsData>();
                    if (version >= 0x153)
                    {
                        int presetCount = r.ReadI32();
                        if (presetCount < 0 || presetCount > 16) continue;
                        bool presetsOk = true;
                        for (int i = 0; i < presetCount; i++)
                        {
                            var preset = ReadLevelSettings(r, version, subVersion);
                            if (!IsSaneLevelSettings(preset))
                            {
                                presetsOk = false;
                                break;
                            }
                            presets.Add(preset);
                        }
                        if (!presetsOk) continue;
                    }

                    if (version > 0x152 && version < 0x15a)
                        _ = r.ReadF32();

                    if (branchId == 0x4431 && branchRev >= 0x78)
                        _ = r.ReadBool(); // nonLinearFog (Vita)

                    string ambience = r.ReadString();
                    if (version < 0x156)
                        _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture);

                    LbpResourceRef? backdropMesh = version >= 0x2f3
                        ? r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeStaticMesh)
                        : null;

                    int bgRepeatFlags = 0;
                    float bgSkyHeight = 0f;
                    if (subVersion >= 0xaf)
                    {
                        bgRepeatFlags = r.ReadI32(); // backgroundRepeatFlags
                        bgSkyHeight = r.ReadF32();   // backgroundSkyHeight
                    }

                    LbpResourceRef? planRef = planGuid != 0
                        ? new LbpResourceRef(planGuid, string.Empty, LbpResourceContainer.ResTypePlan)
                        : null;

                    // Pre-0x321 levels (or migrated levels with planGUID == 0) store the backdrop plan
                    // inside Part.REF (0x15 / PRef.plan) on the backdrop Thing (see cwlib RLevel.java).
                    const int partRefBit = 0x15;
                    const ulong partsBetweenLevelSettingsAndRef = ((1UL << partRefBit) - (1UL << (PartLevelSettingsBit + 1)));
                    if (!planRef.HasValue && !backdropMesh.HasValue &&
                        (partFlags & (1UL << partRefBit)) != 0 &&
                        (partFlags & partsBetweenLevelSettingsAndRef) == 0)
                    {
                        int refPartId = r.ReadI32();
                        if (refPartId > 0 && refPartId <= 1_000_000)
                        {
                            var pRefPlan = r.ReadResourceDescriptor(
                                version, LbpResourceContainer.ResTypePlan, isDescriptor: true, isClassPointer: false);
                            if (pRefPlan.HasValue)
                                planRef = pRefPlan;
                        }
                    }

                    string? diag = null;
                    if (!planRef.HasValue && !backdropMesh.HasValue)
                    {
                        var planDeps = container.Dependencies
                            .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypePlan)
                            .Select(d => d.DisplayKey)
                            .Take(10)
                            .ToArray();
                        var smhDeps = container.Dependencies
                            .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypeStaticMesh)
                            .Select(d => d.DisplayKey)
                            .Take(6)
                            .ToArray();
                        diag = $"rev=0x{container.RevisionHead:X} v=0x{version:X} sub=0x{subVersion:X} flags=0x{partFlags:X} amb='{ambience}' planDeps=[{string.Join(",", planDeps)}] smhDeps=[{string.Join(",", smhDeps)}]";
                    }

                    return new PlanetBackdropData(planRef, mainSettings, presets, ambience, backdropMesh, bgRepeatFlags, bgSkyHeight, DiagnosticInfo: diag);
                }
                catch
                {
                    // Not the backdrop Thing; keep scanning.
                }
            }

            return null;
        }

        /// <summary>
        /// Reads LBP2/LBP3 <c>PWorld.backdropPlan</c> (and <c>backdropNewPlan</c> fallback) for levels
        /// with <c>version &gt;= 0x321</c> where the backdrop Thing's <c>planGUID</c> is 0.
        /// Validates the deterministic PWorld tail fields from cwlib's <c>PWorld.java</c> to avoid false matches.
        /// </summary>
        internal static LbpResourceRef? TryParseWorldBackdropPlan(LbpResourceContainer container)
        {
            int version = container.Version;
            if (version < 0x321) return null;

            int subVersion = container.RevisionHead >> 16;
            byte[] data = container.Data;
            if (data.Length < 12) return null;

            var planDepKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dep in container.Dependencies)
            {
                if (dep.ResourceTypeId == LbpResourceContainer.ResTypePlan)
                    planDepKeys.Add(dep.DisplayKey);
            }
            if (planDepKeys.Count == 0) return null;

            for (int pos = 0; pos < data.Length - 6; pos++)
            {
                byte flag = data[pos];
                if (flag > 3) continue; // valid ResourceDescriptor flags: 0=none, 1=hash, 2=guid, 3=both

                try
                {
                    var r = new LbpBinaryReader(data, container.CompressionFlags) { Position = pos };
                    var candPlan = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true, isClassPointer: false);
                    if (candPlan.HasValue && !planDepKeys.Contains(candPlan.Value.DisplayKey))
                        continue;

                    var candNewPlan = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true, isClassPointer: false);
                    if (candNewPlan.HasValue && !planDepKeys.Contains(candNewPlan.Value.DisplayKey))
                        continue;

                    var chosen = candPlan ?? candNewPlan;
                    if (!chosen.HasValue) continue;

                    // Validate deterministic PWorld fields immediately following backdropNewPlan (cwlib PWorld.java L683-L750).
                    if (version >= 0x352 && r.ReadByte() > 1) continue; // subLevel
                    if (version >= 0x38a && r.ReadByte() > 1) continue; // scoreLocked
                    if (version >= 0x38b)
                    {
                        int debugTime = r.ReadS32();
                        if (debugTime < 0 || debugTime > 10_000_000) continue;
                    }
                    if (version >= 0x3ac && r.ReadByte() > 1) continue; // useEvenNewerCheckpointCode
                    if (version >= 0x3bd && subVersion <= 0x117)
                    {
                        int moveCursorCount = r.ReadI32();
                        if (moveCursorCount != 0) continue; // planets have no active Move cursors
                    }
                    if (subVersion > 0x215 && r.ReadByte() > 1) continue; // singlePlayer
                    if (version >= 0x3d0)
                    {
                        byte minPlayers = r.ReadByte();
                        byte maxPlayers = r.ReadByte();
                        byte moveRecommended = r.ReadByte();
                        if (minPlayers > 4 || maxPlayers > 4 || maxPlayers < minPlayers || moveRecommended > 1)
                            continue;
                    }
                    if (version >= 0x3dd && r.ReadByte() > 1) continue; // fixInvalidInOutMoverContacts
                    if (version >= 0x3f1 && r.ReadByte() > 1) continue; // continueMusic

                    return chosen;
                }
                catch
                {
                    // Not PWorld.backdropPlan; keep scanning.
                }
            }

            return null;
        }

        /// <summary>
        /// Reads LBP3 <c>PWorld.backdropOffsetX/Y/Z</c> (<c>subVersion &gt;= 0x6d</c>) from the world Thing.
        /// </summary>
        internal static (float X, float Y, float Z)? TryParseWorldBackdropOffset(LbpResourceContainer container)
        {
            int version = container.Version;
            int subVersion = container.RevisionHead >> 16;
            if (version < 0x2a1 || subVersion < 0x6d) return null;

            short branchId = container.BranchId;
            short branchRev = container.BranchRevision;
            byte[] data = container.Data;

            for (int pos = 0; pos < data.Length - 24; pos++)
            {
                if (data[pos] != 0xAA) continue;
                try
                {
                    var r = new LbpBinaryReader(data, container.CompressionFlags) { Position = pos };
                    if (r.ReadByte() != 0xAA) continue;
                    int uid = r.ReadI32();
                    int parentRef = r.ReadI32();
                    if (uid <= 0 || uid > 10_000_000 || parentRef != 0) continue;
                    if (r.ReadI32() != 0 || r.ReadI32() != 0) continue; // groupHead, oldEmitter
                    _ = r.ReadI16(); // createdBy
                    _ = r.ReadI16(); // changedBy
                    SkipThingTailFlags(r, version, subVersion, branchId, branchRev);

                    int partsRev = r.ReadS32();
                    if (partsRev < 0 || partsRev > 0x100) continue;
                    ulong partFlags = ReadPartFlagsU64(r, data);
                    if ((partFlags & (1UL << 2 /* WORLD */)) == 0) continue;
                    if ((partFlags & 0b11UL) != 0) continue; // keep scan strict without PBody/PJoint before PWorld

                    int worldRef = r.ReadI32();
                    if (worldRef <= 0 || worldRef > 1_000_000) continue;

                    float ox = r.ReadF32();
                    float oy = r.ReadF32();
                    float oz = r.ReadF32();
                    if (!float.IsFinite(ox) || !float.IsFinite(oy) || !float.IsFinite(oz)) continue;
                    if (MathF.Abs(ox) > 100_000f || MathF.Abs(oy) > 100_000f || MathF.Abs(oz) > 100_000f) continue;

                    return (ox, oy, oz);
                }
                catch
                {
                    // Not the world Thing; keep scanning.
                }
            }

            return null;
        }

        /// <summary>
        /// Reads LBP's <c>PWorld.targetGlobalSettings</c> / <c>fromGlobalSettings</c> (Global Controls popup:
        /// Darkness, Fogginess, Fog color) following cwlib's <c>PWorld.java</c> and <c>GlobalSettings.java</c>.
        /// </summary>
        internal static PlanetGlobalSettingsData? TryParseWorldGlobalSettings(LbpResourceContainer container)
        {
            if (container.Version < 0x25a) return null;
            byte[] d = container.Data;
            if (d.Length < 64) return null;

            static float ReadBeF32(byte[] buf, int off) =>
                BitConverter.Int32BitsToSingle(
                    (buf[off] << 24) | (buf[off + 1] << 16) | (buf[off + 2] << 8) | buf[off + 3]);

            static bool IsUnitFloat(float v, float max = 1.01f) =>
                float.IsFinite(v) && (v == 0f || (v >= 1e-4f && v <= max));

            // Anchor on CameraSettings' leading 4x 1.0f floats (0x3F800000) immediately following
            // targetGlobalSettings (20B), fromGlobalSettings (20B), blendFactor (4B),
            // hasLevelLightingBeenSetup (1B), and globalSettingsThingUID (1B varint=0 or 4B raw int).
            int uidTailBytes = (container.CompressionFlags & 1) != 0 ? 1 : 4;
            int headerTailLen = 40 + 4 + 1 + uidTailBytes;
            for (int i = headerTailLen; i <= d.Length - 16; i++)
            {
                if (d[i] != 0x3F || d[i + 1] != 0x80 || d[i + 2] != 0x00 || d[i + 3] != 0x00 ||
                    d[i + 4] != 0x3F || d[i + 5] != 0x80 || d[i + 6] != 0x00 || d[i + 7] != 0x00 ||
                    d[i + 8] != 0x3F || d[i + 9] != 0x80 || d[i + 10] != 0x00 || d[i + 11] != 0x00 ||
                    d[i + 12] != 0x3F || d[i + 13] != 0x80 || d[i + 14] != 0x00 || d[i + 15] != 0x00)
                    continue;

                int tBase = i - headerTailLen;
                int fBase = tBase + 20;
                float tl = ReadBeF32(d, tBase);
                float tc = ReadBeF32(d, tBase + 4);
                float tf = ReadBeF32(d, tBase + 8);
                float tt = ReadBeF32(d, tBase + 12);
                float td = ReadBeF32(d, tBase + 16);

                float fl = ReadBeF32(d, fBase);
                float fc = ReadBeF32(d, fBase + 4);
                float ff = ReadBeF32(d, fBase + 8);
                float ft = ReadBeF32(d, fBase + 12);
                float fd = ReadBeF32(d, fBase + 16);

                float blend = ReadBeF32(d, tBase + 40);
                if (!IsUnitFloat(tl, 2.0f) || !IsUnitFloat(tc) || !IsUnitFloat(tf) || !IsUnitFloat(tt) || !IsUnitFloat(td))
                    continue;
                if (!IsUnitFloat(fl, 2.0f) || !IsUnitFloat(fc) || !IsUnitFloat(ff) || !IsUnitFloat(ft) || !IsUnitFloat(fd))
                    continue;
                if (!IsUnitFloat(blend))
                    continue;

                return new PlanetGlobalSettingsData(
                    Math.Clamp(tl, 0f, 2f),
                    Math.Clamp(tc, 0f, 1f),
                    Math.Clamp(tf, 0f, 1f),
                    Math.Clamp(tt, 0f, 1f),
                    Math.Clamp(td, 0f, 1f));
            }

            return null;
        }

        private static PlanetLevelSettingsData ReadLevelSettings(LbpBinaryReader r, int version, int subVersion)
        {
            var sunPos = new Vector3D(r.ReadF32(), r.ReadF32(), r.ReadF32());
            float sunPosScale = r.ReadF32();
            var sunColor = ReadColorRgba(r);
            var ambientColor = ReadColorRgba(r);
            float sunMultiplier = r.ReadF32();
            float exposure = r.ReadF32();
            var fogColor = ReadColorRgba(r);
            float fogNear = r.ReadF32();
            float fogFar = r.ReadF32();
            var rimColor = ReadColorRgba(r);
            var rimColor2 = version >= 0x138 ? ReadColorRgba(r) : new PlanetColorRgba(0.3f, 0.4f, 0.5f, 1.0f);

            float bakedShadowAmount = 0f, bakedShadowBlur = 0.1f, bakedAOBias = 0f, bakedAOScale = 1f, dynamicAOAmount = 0.4f;
            float dofNear = 4000f, dofFar = 50000f;
            if (version >= 0x325)
            {
                bakedShadowAmount = r.ReadF32();
                bakedShadowBlur = r.ReadF32();
                bakedAOBias = r.ReadF32();
                bakedAOScale = r.ReadF32();
                dynamicAOAmount = r.ReadF32();
                dofNear = r.ReadF32();
            }

            if (version > 0x324 && version < 0x331)
                _ = r.ReadF32();

            if (version >= 0x326)
                dofFar = r.ReadF32();

            if (version > 0x324 && version < 0x331)
                _ = r.ReadF32();

            float zEffectAmount = 0f, zEffectBright = 0f, zEffectContrast = 0.333f;
            if (version >= 0x331)
            {
                zEffectAmount = r.ReadF32();
                zEffectBright = r.ReadF32();
                zEffectContrast = r.ReadF32();
            }

            if (subVersion >= 0x7a)
            {
                _ = r.ReadF32(); // dofNear2
                _ = r.ReadF32(); // dofFar2
                if (subVersion >= 0xce)
                    _ = r.ReadF32(); // dofFar3
            }

            return new PlanetLevelSettingsData(
                sunPos, sunPosScale, sunColor, ambientColor,
                sunMultiplier, exposure, fogColor, fogNear, fogFar,
                rimColor, rimColor2,
                bakedShadowAmount, bakedShadowBlur, bakedAOBias, bakedAOScale, dynamicAOAmount,
                dofNear, dofFar, zEffectAmount, zEffectBright, zEffectContrast);
        }

        private static PlanetColorRgba ReadColorRgba(LbpBinaryReader r) =>
            new(r.ReadF32(), r.ReadF32(), r.ReadF32(), r.ReadF32());

        private static bool IsSaneLevelSettings(PlanetLevelSettingsData s)
        {
            static bool FiniteInRange(float v, float min, float max) =>
                float.IsFinite(v) && v >= min && v <= max;

            return double.IsFinite(s.SunPosition.X) && Math.Abs(s.SunPosition.X) <= 10f &&
                   double.IsFinite(s.SunPosition.Y) && Math.Abs(s.SunPosition.Y) <= 10f &&
                   double.IsFinite(s.SunPosition.Z) && Math.Abs(s.SunPosition.Z) <= 10f &&
                   FiniteInRange(s.SunPositionScale, 0f, 1e8f) &&
                   FiniteInRange(s.SunMultiplier, -10f, 50f) &&
                   FiniteInRange(s.Exposure, 0f, 50f) &&
                   FiniteInRange(s.SunColor.R, -5f, 20f) &&
                   FiniteInRange(s.SunColor.G, -5f, 20f) &&
                   FiniteInRange(s.SunColor.B, -5f, 20f) &&
                   FiniteInRange(s.AmbientColor.R, -5f, 20f) &&
                   FiniteInRange(s.AmbientColor.G, -5f, 20f) &&
                   FiniteInRange(s.AmbientColor.B, -5f, 20f);
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int startIndex)
        {
            if (needle.Length == 0 || startIndex >= haystack.Length) return -1;
            int limit = haystack.Length - needle.Length;
            for (int i = startIndex; i <= limit; i++)
            {
                if (haystack[i] != needle[0]) continue;
                bool match = true;
                for (int j = 1; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return i;
            }
            return -1;
        }
    }
}
