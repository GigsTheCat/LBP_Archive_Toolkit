using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    public sealed record LbpPlanMeshInstance(
        LbpResourceRef MeshRef,
        Matrix3D WorldTransform,
        int EditorColor = -1,
        byte CastShadows = 0,
        LbpResourceRef? AnimRef = null,
        float AnimPos = 0f,
        float AnimSpeed = 1f,
        bool AnimLoop = true,
        float LoopStart = 0f,
        float LoopEnd = 1f);

    public sealed record LbpSpriteLightInfo(
        Point3D WorldPosition,
        PlanetColorRgba Color,
        float Multiplier,
        float GlowRadius,
        float SourceSize,
        PlanetColorRgba? ColorOff = null,
        float MultiplierOff = 0f,
        float OnSpeed = 1f,
        float OffSpeed = 1f,
        float FlickerProb = 0f,
        float FlickerAmount = 0f,
        LbpResourceRef? FalloffTexture = null,
        bool IsSpotlight = false,
        Vector3D? SpotDirection = null);

    public sealed record LbpPlanBackdropInfo(
        List<LbpResourceRef> StaticMeshRefs,
        List<LbpResourceRef> DynamicMeshRefs,
        List<LbpPlanMeshInstance>? DynamicMeshInstances = null,
        IReadOnlyList<LbpResourceRef>? SubPlanRefs = null,
        PlanetBackdropData? EmbeddedBackdrop = null,
        IReadOnlyList<LbpSpriteLightInfo>? SpriteLights = null,
        IReadOnlyList<string>? SkippedPartSummaries = null)
    {
        public bool HasAnyMesh => StaticMeshRefs.Count > 0 || DynamicMeshRefs.Count > 0 || (DynamicMeshInstances?.Count ?? 0) > 0;
    }

    /// <summary>
    /// Parser for LittleBigPlanet RPlan (.plan / PLN) resources to extract backdrop
    /// static/dynamic mesh references, nested sub-plans, embedded <c>PLevelSettings</c>,
    /// <c>PSpriteLight</c> glow emitters, and per-Thing <c>PPos.worldPosition</c> transforms
    /// (plus <c>PRenderMesh.editorColor</c>) from <c>thingData</c> (matching cwlib's RPlan.java /
    /// PPos.java / PRenderMesh.java / PSpriteLight.java).
    /// </summary>
    public static class LbpPlanReader
    {
        private const int PartBodyBit = 0;
        private const int PartJointBit = 1;
        private const int PartRenderMeshBit = 3;
        private const int PartPosBit = 4;
        private const int PartSpriteLightBit = 11;
        private const int PartScriptNameBit = 12;
        private const int PartStickersBit = 15;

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

            var subPlans = container.Dependencies
                .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypePlan)
                .DistinctBy(d => d.DisplayKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var (instances, spriteLights, embeddedBackdrop, skippedParts) = ExtractThingData(container);

            // Include any backdropMesh ref discovered inside an embedded PLevelSettings.
            if (embeddedBackdrop?.BackdropMeshRef is { } bmRef &&
                !staticMeshes.Any(s => string.Equals(s.DisplayKey, bmRef.DisplayKey, StringComparison.OrdinalIgnoreCase)))
            {
                staticMeshes.Add(bmRef);
            }

            return new LbpPlanBackdropInfo(
                staticMeshes,
                dynamicMeshes,
                instances.Count > 0 ? instances : null,
                subPlans.Count > 0 ? subPlans : null,
                embeddedBackdrop,
                spriteLights.Count > 0 ? spriteLights : null,
                skippedParts.Count > 0 ? skippedParts : null);
        }

        /// <summary>
        /// Scans serialized <c>RPlan.thingData</c> for Things carrying:
        /// - <c>[PBody] + [PJoint] + Part.RENDER_MESH</c> (bit 3) + <c>Part.POS</c> (bit 4) to preserve world transforms &amp; editorColor
        /// - <c>[PBody] + [PJoint] + Part.POS</c> (bit 4) + <c>Part.SPRITE_LIGHT</c> (bit 11) for additive glow lights
        /// - <c>Part.LEVEL_SETTINGS</c> (bit 10) for embedded backdrop lighting/fog presets
        /// </summary>
        internal static (List<LbpPlanMeshInstance> Meshes, List<LbpSpriteLightInfo> Lights, PlanetBackdropData? Backdrop, List<string> SkippedParts)
            ExtractThingData(LbpResourceContainer container)
        {
            var meshResults = new List<LbpPlanMeshInstance>();
            var lightResults = new List<LbpSpriteLightInfo>();
            var skippedParts = new List<string>();
            var skippedSet = new HashSet<ulong>();
            PlanetBackdropData? embeddedBackdrop = null;

            byte[] data = container.Data;
            int version = container.Version;
            int subVersion = container.RevisionHead >> 16;
            if (version < 0x2a1 || data.Length < 32)
                return (meshResults, lightResults, embeddedBackdrop, skippedParts);

            try
            {
                var r = new LbpBinaryReader(data, container.CompressionFlags);
                if (subVersion >= 0x168) // STREAMING_PLAN
                    _ = r.ReadBool();
                _ = r.ReadI32(); // embedded revision head (ignored per RPlan.java)
                int thingDataLen = r.ReadI32();
                if (thingDataLen <= 0 || thingDataLen > data.Length - r.Position)
                    return (meshResults, lightResults, embeddedBackdrop, skippedParts);

                int thingStart = r.Position;
                byte[] thingBytes = new byte[thingDataLen];
                Buffer.BlockCopy(data, thingStart, thingBytes, 0, thingDataLen);

                // Parse any embedded PLevelSettings inside the backdrop plan's thingData.
                try
                {
                    var thingContainer = new LbpResourceContainer
                    {
                        ResourceMagic = container.ResourceMagic,
                        RevisionHead = container.RevisionHead,
                        BranchId = container.BranchId,
                        BranchRevision = container.BranchRevision,
                        CompressionFlags = container.CompressionFlags,
                        Data = thingBytes,
                        Dependencies = container.Dependencies
                    };
                    embeddedBackdrop = PlanetLevelParser.TryParseBackdrop(thingContainer);
                }
                catch
                {
                    // Optional; ignore if no valid PLevelSettings exists in this plan.
                }

                const ulong renderAndPosMask = (1UL << PartRenderMeshBit) | (1UL << PartPosBit);
                const ulong prePosMask = (1UL << PartPosBit) - 1;
                const ulong allowedPrePosBits = (1UL << PartBodyBit) | (1UL << PartJointBit) | (1UL << PartRenderMeshBit);

                const ulong lightAndPosMask = (1UL << PartPosBit) | (1UL << PartSpriteLightBit);
                const ulong preLightMask = (1UL << PartSpriteLightBit) - 1;
                const ulong allowedPreLightBits = (1UL << PartBodyBit) | (1UL << PartJointBit) | (1UL << PartPosBit);

                var seenMeshKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenLightKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var posByThingRef = new Dictionary<int, Point3D>();
                var pendingLookAts = new List<(int LightIndex, int LookAtRef)>();

                for (int pos = 0; pos < thingBytes.Length - 24; pos++)
                {
                    if (thingBytes[pos] != 0xAA) continue;

                    ulong partFlags = 0;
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
                        if (parentRef < 0 || parentRef > 1_000_000) continue;
                        int groupHead = tr.ReadI32();
                        int oldEmitter = tr.ReadI32();
                        if (groupHead < 0 || groupHead > 1_000_000 || oldEmitter < 0 || oldEmitter > 1_000_000) continue;
                        _ = tr.ReadI16(); // createdBy
                        _ = tr.ReadI16(); // changedBy
                        PlanetLevelParser.SkipThingTailFlags(tr, version, subVersion, container.BranchId, container.BranchRevision);

                        int partsRev = tr.ReadS32();
                        if (partsRev < 0 || partsRev > 0x100) continue;

                        partFlags = PlanetLevelParser.ReadPartFlagsU64(tr, thingBytes);

                        // Case A: [PBody] + [PJoint] + PRenderMesh (bit 3) + PPos (bit 4)
                        if ((partFlags & renderAndPosMask) == renderAndPosMask &&
                            (partFlags & prePosMask & ~allowedPrePosBits) == 0 &&
                            meshResults.Count < 128)
                        {
                            var inst = TryReadRenderMeshAndPos(
                                tr, version, subVersion, container.BranchId, container.BranchRevision,
                                thingBytes, partFlags, posByThingRef, uid, allowedMeshKeys: null);
                            if (inst != null)
                            {
                                string dedupKey = $"{inst.MeshRef.DisplayKey}|{inst.WorldTransform.OffsetX:F1},{inst.WorldTransform.OffsetY:F1},{inst.WorldTransform.OffsetZ:F1}|{inst.EditorColor}";
                                if (seenMeshKeys.Add(dedupKey))
                                    meshResults.Add(inst);
                            }
                        }
                        // Case B: [PBody] + [PJoint] + PPos (bit 4) + PSpriteLight (bit 11)
                        else if ((partFlags & lightAndPosMask) == lightAndPosMask &&
                                 (partFlags & preLightMask & ~allowedPreLightBits) == 0 &&
                                 lightResults.Count < 64)
                        {
                            var visitedThingRefs = new HashSet<int>();
                            var visitedPartRefs = new HashSet<int>();
                            int posBeforeFirstPart = tr.Position;
                            int peekFirstPartRef = tr.ReadI32();
                            tr.Position = posBeforeFirstPart;
                            if (peekFirstPartRef > 1 && peekFirstPartRef <= 1_000_000)
                                visitedThingRefs.Add(peekFirstPartRef - 1);

                            if ((partFlags & (1UL << PartBodyBit)) != 0)
                                SkipPBodyRef(tr, version, subVersion, container.BranchId, container.BranchRevision, visitedThingRefs, visitedPartRefs);
                            if ((partFlags & (1UL << PartJointBit)) != 0)
                                SkipPJointRef(tr, version, subVersion, visitedThingRefs, visitedPartRefs);

                            int posRef = tr.ReadI32();
                            if (posRef <= 0 || posRef > 1_000_000) continue;
                            _ = tr.ReadI32(); // thingOfWhichIAmABone
                            _ = tr.ReadI32(); // animHash
                            if (version < 0x341)
                                _ = tr.ReadM44();
                            var worldPos = tr.ReadM44();
                            if (!IsSaneMatrix(worldPos)) continue;

                            int slRef = tr.ReadI32();
                            if (slRef <= 0 || slRef > 1_000_000) continue;
                            var color = new PlanetColorRgba(tr.ReadF32(), tr.ReadF32(), tr.ReadF32(), tr.ReadF32());
                            PlanetColorRgba? colorOff = null;
                            if (version >= 0x2fd)
                                colorOff = new PlanetColorRgba(tr.ReadF32(), tr.ReadF32(), tr.ReadF32(), tr.ReadF32()); // colorOff
                            float mult = tr.ReadF32();
                            float multOff = version >= 0x30a ? tr.ReadF32() : 0f; // multiplierOff
                            float glowRadius = tr.ReadF32();
                            _ = tr.ReadF32(); // farDist
                            float sourceSize = tr.ReadF32();
                            float onSpeed = 1f, offSpeed = 1f, flickerProb = 0f, flickerAmount = 0f;
                            LbpResourceRef? falloffTex = null;
                            int lookAtRef = 0;
                            bool isSpotlight = false;
                            Vector3D? spotDir = null;
                            try
                            {
                                falloffTex = tr.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture); // falloffTexture
                                int posBeforeLookAt = tr.Position;
                                lookAtRef = tr.ReadI32(); // lookAt
                                tr.Position = posBeforeLookAt;
                                SkipInlineThingRef(tr, version, subVersion, container.BranchId, container.BranchRevision, thingBytes, visitedThingRefs, visitedPartRefs);
                                isSpotlight = tr.ReadBool(); // spotlight
                                if (version < 0x337) { _ = tr.ReadBool(); _ = tr.ReadBool(); }
                                if (version >= 0x139) _ = tr.ReadF32(); // fogAmount
                                if (version >= 0x13a)
                                {
                                    if (version < 0x2c4) _ = tr.ReadF32(); // onDest
                                    onSpeed = tr.ReadF32();
                                    offSpeed = tr.ReadF32();
                                    flickerProb = tr.ReadF32();
                                    flickerAmount = tr.ReadF32();
                                }
                                if (version >= 0x2c4) _ = tr.ReadI32(); // behavior
                                if (subVersion >= 0x113) _ = tr.ReadBool(); // highBeam
                                if (subVersion >= 0x146) _ = tr.ReadBool(); // tracker
                                if (subVersion >= 0x14a) _ = tr.ReadByte(); // trackerType
                                if (subVersion >= 0x151) { _ = tr.ReadF32(); _ = tr.ReadF32(); } // causticStrength, causticWidth
                                if (subVersion >= 0x16f)
                                {
                                    _ = tr.ReadF32(); _ = tr.ReadF32(); _ = tr.ReadF32(); // trackingLimit/Accel/Speed
                                    _ = tr.ReadS32(); _ = tr.ReadS32(); // movementInput, lightingInput
                                    float bx = tr.ReadF32(), by = tr.ReadF32(), bz = tr.ReadF32();
                                    if (float.IsFinite(bx) && float.IsFinite(by) && float.IsFinite(bz))
                                    {
                                        var bd = new Vector3D(bx, by, bz);
                                        if (bd.LengthSquared > 1e-6) { bd.Normalize(); spotDir = bd; }
                                    }
                                }
                            }
                            catch
                            {
                                // Optional tail; keep static/parsed light fields if truncated.
                            }

                            if (!float.IsFinite(color.R) || !float.IsFinite(color.G) || !float.IsFinite(color.B) ||
                                !float.IsFinite(mult) || mult <= 0.01f || mult > 50f ||
                                !float.IsFinite(glowRadius) || glowRadius <= 0.1f || glowRadius > 50000f ||
                                !float.IsFinite(sourceSize) || sourceSize < 0f || sourceSize > 10000f)
                                continue;

                            if (!float.IsFinite(onSpeed) || onSpeed <= 0f) onSpeed = 1f;
                            if (!float.IsFinite(offSpeed) || offSpeed <= 0f) offSpeed = 1f;
                            if (!float.IsFinite(flickerProb)) flickerProb = 0f;
                            if (!float.IsFinite(flickerAmount)) flickerAmount = 0f;
                            if (!float.IsFinite(multOff)) multOff = 0f;

                            var wp = new Point3D(worldPos.OffsetX, worldPos.OffsetY, worldPos.OffsetZ);
                            posByThingRef.TryAdd(uid, wp);
                            if (posRef > 1) posByThingRef.TryAdd(posRef - 1, wp);
                            string dedupKey = $"{wp.X:F1},{wp.Y:F1},{wp.Z:F1}|{color.R:F2},{color.G:F2},{color.B:F2}";
                            if (seenLightKeys.Add(dedupKey))
                            {
                                int lightIdx = lightResults.Count;
                                lightResults.Add(new LbpSpriteLightInfo(wp, color, mult, glowRadius, sourceSize, colorOff, multOff, onSpeed, offSpeed, flickerProb, flickerAmount, falloffTex, isSpotlight, spotDir));
                                if (isSpotlight && !spotDir.HasValue && lookAtRef > 0)
                                    pendingLookAts.Add((lightIdx, lookAtRef));
                            }
                        }
                        else if (((partFlags & (1UL << PartRenderMeshBit)) != 0 || (partFlags & (1UL << PartSpriteLightBit)) != 0) &&
                                 (partFlags >> 56) == 0 &&
                                 (partFlags & 0xFFFFFFFFUL) != 0xFFFFFFFFUL &&
                                 skippedParts.Count < 16 &&
                                 skippedSet.Add(partFlags))
                        {
                            skippedParts.Add($"0x{partFlags:x}");
                        }
                    }
                    catch (Exception ex)
                    {
                        if (partFlags != 0 && ((partFlags & (1UL << PartRenderMeshBit)) != 0 || (partFlags & (1UL << PartSpriteLightBit)) != 0) &&
                            skippedParts.Count < 16 && skippedSet.Add(partFlags ^ 0xDEAD000000000000UL))
                        {
                            skippedParts.Add($"ERR@0x{partFlags:x}:{ex.Message}");
                        }
                    }
                }

                // Fallback scan for any ResTypeMesh dependency missed by the 0xAA marker scan
                // (e.g. env_pod_bg_avalonia.plan #102728, where cosmos_room_avalonia.mol #102722
                // is stored without a 0xAA test serialization marker before createdBy/changedBy).
                if (meshResults.Count < 128)
                {
                    var foundMeshKeys = new HashSet<string>(
                        meshResults.Select(m => m.MeshRef.DisplayKey),
                        StringComparer.OrdinalIgnoreCase);
                    var missingMeshKeys = container.Dependencies
                        .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypeMesh && !foundMeshKeys.Contains(d.DisplayKey))
                        .Select(d => d.DisplayKey)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    if (missingMeshKeys.Count > 0)
                    {
                        for (int pos = 0; pos <= thingBytes.Length - 24 && missingMeshKeys.Count > 0 && meshResults.Count < 128; pos++)
                        {
                            if (thingBytes[pos] != 0xFF || thingBytes[pos + 1] != 0xFF ||
                                thingBytes[pos + 2] != 0xFF || thingBytes[pos + 3] != 0xFF)
                                continue;

                            try
                            {
                                var tr = new LbpBinaryReader(thingBytes, container.CompressionFlags) { Position = pos };
                                _ = tr.ReadI16(); // createdBy
                                _ = tr.ReadI16(); // changedBy
                                PlanetLevelParser.SkipThingTailFlags(tr, version, subVersion, container.BranchId, container.BranchRevision);

                                int partsRev = tr.ReadS32();
                                if (partsRev < 0 || partsRev > 0x100) continue;

                                ulong fbFlags = PlanetLevelParser.ReadPartFlagsU64(tr, thingBytes);
                                if ((fbFlags & renderAndPosMask) != renderAndPosMask ||
                                    (fbFlags & prePosMask & ~allowedPrePosBits) != 0)
                                    continue;

                                var inst = TryReadRenderMeshAndPos(
                                    tr, version, subVersion, container.BranchId, container.BranchRevision,
                                    thingBytes, fbFlags, posByThingRef, uid: 0, allowedMeshKeys: missingMeshKeys);
                                if (inst == null) continue;

                                string dedupKey = $"{inst.MeshRef.DisplayKey}|{inst.WorldTransform.OffsetX:F1},{inst.WorldTransform.OffsetY:F1},{inst.WorldTransform.OffsetZ:F1}|{inst.EditorColor}";
                                if (seenMeshKeys.Add(dedupKey))
                                {
                                    meshResults.Add(inst);
                                    missingMeshKeys.Remove(inst.MeshRef.DisplayKey);
                                }
                            }
                            catch
                            {
                                // False-positive 0xFFFFFFFF run; keep scanning.
                            }
                        }
                    }
                }

                // Resolve PSpriteLight.lookAt spotlight directions against Thing positions collected in the same plan.
                foreach (var (lightIdx, lookAtRef) in pendingLookAts)
                {
                    if ((uint)lightIdx < (uint)lightResults.Count && posByThingRef.TryGetValue(lookAtRef, out var targetPos))
                    {
                        var l = lightResults[lightIdx];
                        var dir = targetPos - l.WorldPosition;
                        if (dir.LengthSquared > 1e-6)
                        {
                            dir.Normalize();
                            lightResults[lightIdx] = l with { SpotDirection = dir };
                        }
                    }
                }
            }
            catch
            {
                // Keep dependency-table fallback intact.
            }

            return (meshResults, lightResults, embeddedBackdrop, skippedParts);
        }

        private static LbpPlanMeshInstance? TryReadRenderMeshAndPos(
            LbpBinaryReader tr,
            int version,
            int subVersion,
            short branchId,
            short branchRev,
            byte[] thingBytes,
            ulong partFlags,
            Dictionary<int, Point3D> posByThingRef,
            int uid,
            HashSet<string>? allowedMeshKeys)
        {
            var visitedThingRefs = new HashSet<int>();
            var visitedPartRefs = new HashSet<int>();
            int posBeforeFirstPart = tr.Position;
            int peekFirstPartRef = tr.ReadI32();
            tr.Position = posBeforeFirstPart;
            if (peekFirstPartRef > 1 && peekFirstPartRef <= 1_000_000)
                visitedThingRefs.Add(peekFirstPartRef - 1);

            if ((partFlags & (1UL << PartBodyBit)) != 0)
                SkipPBodyRef(tr, version, subVersion, branchId, branchRev, visitedThingRefs, visitedPartRefs);
            if ((partFlags & (1UL << PartJointBit)) != 0)
                SkipPJointRef(tr, version, subVersion, visitedThingRefs, visitedPartRefs);

            int rmRef = tr.ReadI32();
            if (rmRef <= 0 || rmRef > 1_000_000) return null;
            visitedPartRefs.Add(rmRef);
            var meshRef = tr.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeMesh);
            if (!meshRef.HasValue) return null;
            if (allowedMeshKeys != null && !allowedMeshKeys.Contains(meshRef.Value.DisplayKey)) return null;

            int boneCount = tr.ReadI32();
            if (boneCount < 0 || boneCount > 256) return null;
            for (int b = 0; b < boneCount; b++)
            {
                SkipInlineThingRef(tr, version, subVersion, branchId, branchRev, thingBytes, visitedThingRefs, visitedPartRefs);
            }

            var animRef = tr.ReadResourceDescriptor(version, 5 /* ANIMATION */);
            float animPos = tr.ReadF32(); // animPos
            float animSpeed = tr.ReadF32(); // animSpeed
            bool animLoop = tr.ReadBool(); // animLoop
            float loopStart = tr.ReadF32(); // loopStart
            float loopEnd = tr.ReadF32(); // loopEnd

            int editorColor;
            if (version > 0x31a)
            {
                editorColor = tr.ReadI32();
            }
            else
            {
                var c = tr.ReadV4();
                int rv = Math.Clamp((int)Math.Round(c.X * 255.0), 0, 255);
                int gv = Math.Clamp((int)Math.Round(c.Y * 255.0), 0, 255);
                int bv = Math.Clamp((int)Math.Round(c.Z * 255.0), 0, 255);
                editorColor = unchecked((int)(0xFF000000u | ((uint)rv << 16) | ((uint)gv << 8) | (uint)bv));
            }

            byte castShadows = tr.ReadByte(); // ShadowType
            _ = tr.ReadBool(); // RTTEnable
            byte visFlags = tr.ReadByte(); // visibilityFlags
            _ = tr.ReadF32();  // poppetRenderScale
            if (version > 0x1f5 && version < 0x34d)
            {
                _ = tr.ReadF32();
                _ = tr.ReadF32();
            }

            // Skip invisible play-mode meshes (bit 0 = PLAY_MODE)
            if (visFlags != 0 && (visFlags & 1) == 0) return null;

            // Read PPos (bit 4)
            int posRef = tr.ReadI32();
            if (posRef <= 0 || posRef > 1_000_000) return null;
            if (visitedPartRefs.Contains(posRef)) return null;
            _ = tr.ReadI32(); // thingOfWhichIAmABone
            _ = tr.ReadI32(); // animHash
            if (version < 0x341)
                _ = tr.ReadM44(); // localPosition
            var worldPos = tr.ReadM44();

            if (!IsSaneMatrix(worldPos)) return null;
            if (rmRef > 1) posByThingRef.TryAdd(rmRef - 1, new Point3D(worldPos.OffsetX, worldPos.OffsetY, worldPos.OffsetZ));
            if (uid > 0) posByThingRef.TryAdd(uid, new Point3D(worldPos.OffsetX, worldPos.OffsetY, worldPos.OffsetZ));

            return new LbpPlanMeshInstance(meshRef.Value, worldPos, editorColor, castShadows, animRef, animPos, animSpeed, animLoop, loopStart, loopEnd);
        }

        internal static void SkipPJointRef(
            LbpBinaryReader r,
            int version,
            int subVersion,
            HashSet<int> visitedThingRefs,
            HashSet<int> visitedPartRefs)
        {
            int jointRef = r.ReadI32();
            if (jointRef == 0) return;
            if (jointRef < 0 || jointRef > 1_000_000)
                throw new InvalidOperationException("Invalid PJoint ref.");
            if (!visitedPartRefs.Add(jointRef)) return;

            int aRef = r.ReadI32();
            if (aRef != 0 && !visitedThingRefs.Contains(aRef))
                throw new InvalidOperationException("Inline joint Thing A unsupported.");
            int bRef = r.ReadI32();
            if (bRef != 0 && !visitedThingRefs.Contains(bRef))
                throw new InvalidOperationException("Inline joint Thing B unsupported.");

            _ = r.ReadF32(); _ = r.ReadF32(); _ = r.ReadF32(); // aContact
            _ = r.ReadF32(); _ = r.ReadF32(); _ = r.ReadF32(); // bContact
            _ = r.ReadF32(); _ = r.ReadF32(); _ = r.ReadF32(); // length, angle, offsetTime
            _ = r.ReadBool(); // invertAngle
            _ = r.ReadResourceDescriptor(version, 28 /* JOINT */);

            int boneIdxLen = r.ReadI32();
            if (boneIdxLen < 0 || boneIdxLen > 64)
                throw new InvalidOperationException("Invalid PJoint boneIdx length.");
            for (int i = 0; i < boneIdxLen; i++)
                _ = r.ReadI32();

            _ = r.ReadV4(); // boneLengths
            _ = r.ReadI32(); // type
            _ = r.ReadF32(); // strength
            if (version < 0x18d)
                _ = r.ReadF32();
            else
            {
                _ = r.ReadBool(); // stiff
                _ = r.ReadF32(); _ = r.ReadF32(); _ = r.ReadF32(); // slideDir
            }

            _ = r.ReadI32(); // animationPattern
            for (int i = 0; i < 10; i++) _ = r.ReadF32(); // animRange..modScale
            if (version < 0x2c4) _ = r.ReadBool();
            if (version < 0x307) { _ = r.ReadByte(); _ = r.ReadByte(); }
            _ = r.ReadF32(); // renderScale
            if (version > 0x169) _ = r.ReadI32(); // jointSoundEnum
            if (version > 0x280) { _ = r.ReadF32(); _ = r.ReadF32(); }
            else if (version > 0x21c) { _ = r.ReadI32(); _ = r.ReadI32(); }
            if (version > 0x21e) _ = r.ReadBool();
            if (version > 0x22f && version < 0x2c4) _ = r.ReadBool();
            if (version > 0x25c) _ = r.ReadBool();
            if (version > 0x2c3) _ = r.ReadI32();
            if (subVersion >= 0xed)
            {
                int railLen = r.ReadI32();
                if (railLen < 0 || railLen > 4096)
                    throw new InvalidOperationException("Invalid PJoint railKnotVector length.");
                for (int i = 0; i < railLen; i++)
                {
                    _ = r.ReadF32(); _ = r.ReadF32(); _ = r.ReadF32();
                }
            }
            if (subVersion >= 0x197) _ = r.ReadByte();
            if (subVersion >= 0x19f) { _ = r.ReadBool(); _ = r.ReadBool(); }
            if (subVersion >= 0x1a4) _ = r.ReadBool();
        }

        internal static void SkipPBodyRef(
            LbpBinaryReader r,
            int version,
            int subVersion,
            short branchId,
            short branchRev,
            HashSet<int> visitedThingRefs,
            HashSet<int> visitedPartRefs)
        {
            int bodyRef = r.ReadI32();
            if (bodyRef == 0) return;
            if (bodyRef < 0 || bodyRef > 1_000_000)
                throw new InvalidOperationException("Invalid PBody ref.");
            if (!visitedPartRefs.Add(bodyRef)) return;

            _ = r.ReadF32(); _ = r.ReadF32(); _ = r.ReadF32(); // posVel (V3)
            _ = r.ReadF32(); // angVel
            if (version >= 0x147)
                _ = r.ReadI32(); // frozen
            else
                _ = r.ReadBool();
            if ((version >= 0x22c && subVersion < 0x84) || subVersion >= 0x8b)
            {
                int editingPlayerRef = r.ReadI32();
                if (editingPlayerRef != 0 && !visitedThingRefs.Contains(editingPlayerRef))
                    throw new InvalidOperationException("Inline editingPlayer Thing unsupported in PBody skip.");
            }
            _ = branchId;
            _ = branchRev;
        }

        private static void SkipInlineThingRef(
            LbpBinaryReader r,
            int version,
            int subVersion,
            short branchId,
            short branchRev,
            byte[] data,
            HashSet<int> visitedThingRefs,
            HashSet<int> visitedPartRefs,
            int depth = 0)
        {
            if (depth > 8)
                throw new InvalidOperationException("Inline Thing nesting too deep.");
            int refId = r.ReadI32();
            if (refId == 0) return;
            if (refId < 0 || refId > 1_000_000)
                throw new InvalidOperationException("Invalid inline Thing ref.");
            if (!visitedThingRefs.Add(refId)) return;

            // When scanning mid-stream in thingData, a boneThing ref may point to an earlier
            // already-serialized Thing (no inline 0xAA body follows). Check before consuming.
            if (!r.CanRead(1) || data[r.Position] != 0xAA)
                return;

            if (r.ReadByte() != 0xAA)
                throw new InvalidOperationException("Invalid inline Thing marker.");

            if (version < 0x27f)
            {
                SkipInlineThingRef(r, version, subVersion, branchId, branchRev, data, visitedThingRefs, visitedPartRefs, depth + 1);
                _ = r.ReadI32(); // UID
            }
            else
            {
                _ = r.ReadI32(); // UID
                SkipInlineThingRef(r, version, subVersion, branchId, branchRev, data, visitedThingRefs, visitedPartRefs, depth + 1);
            }
            SkipInlineThingRef(r, version, subVersion, branchId, branchRev, data, visitedThingRefs, visitedPartRefs, depth + 1); // groupHead
            SkipInlineThingRef(r, version, subVersion, branchId, branchRev, data, visitedThingRefs, visitedPartRefs, depth + 1); // oldEmitter
            _ = r.ReadI16(); // createdBy
            _ = r.ReadI16(); // changedBy
            PlanetLevelParser.SkipThingTailFlags(r, version, subVersion, branchId, branchRev);

            int partsRev = r.ReadS32();
            if (partsRev < 0 || partsRev > 0x100)
                throw new InvalidOperationException("Invalid inline Thing partsRev.");

            ulong flags = PlanetLevelParser.ReadPartFlagsU64(r, data);
            const ulong supported =
                (1UL << PartBodyBit) | (1UL << PartJointBit) | (1UL << PartRenderMeshBit) | (1UL << PartPosBit) | (1UL << PartScriptNameBit) | (1UL << PartStickersBit);
            if ((flags & ~supported) != 0)
                throw new InvalidOperationException($"Unsupported inline bone Thing part flags: 0x{flags:x}");

            if ((flags & (1UL << PartBodyBit)) != 0)
                SkipPBodyRef(r, version, subVersion, branchId, branchRev, visitedThingRefs, visitedPartRefs);
            if ((flags & (1UL << PartJointBit)) != 0)
                SkipPJointRef(r, version, subVersion, visitedThingRefs, visitedPartRefs);

            if ((flags & (1UL << PartRenderMeshBit)) != 0)
            {
                int rmRef = r.ReadI32();
                if (rmRef != 0 && visitedPartRefs.Add(rmRef))
                {
                    _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeMesh);
                    int bc = r.ReadI32();
                    if (bc < 0 || bc > 64)
                        throw new InvalidOperationException("Invalid inline boneThings count.");
                    for (int i = 0; i < bc; i++)
                        SkipInlineThingRef(r, version, subVersion, branchId, branchRev, data, visitedThingRefs, visitedPartRefs, depth + 1);
                    _ = r.ReadResourceDescriptor(version, 5);
                    _ = r.ReadF32(); _ = r.ReadF32(); _ = r.ReadBool(); _ = r.ReadF32(); _ = r.ReadF32();
                    if (version > 0x31a) _ = r.ReadI32(); else _ = r.ReadV4();
                    _ = r.ReadByte(); _ = r.ReadBool(); _ = r.ReadByte(); _ = r.ReadF32();
                    if (version > 0x1f5 && version < 0x34d) { _ = r.ReadF32(); _ = r.ReadF32(); }
                }
            }

            if ((flags & (1UL << PartPosBit)) != 0)
            {
                int ppRef = r.ReadI32();
                if (ppRef != 0 && visitedPartRefs.Add(ppRef))
                {
                    SkipInlineThingRef(r, version, subVersion, branchId, branchRev, data, visitedThingRefs, visitedPartRefs, depth + 1);
                    _ = r.ReadI32();
                    if (version < 0x341) _ = r.ReadM44();
                    _ = r.ReadM44();
                }
            }

            if ((flags & (1UL << PartScriptNameBit)) != 0)
            {
                int psRef = r.ReadI32();
                if (psRef != 0 && visitedPartRefs.Add(psRef))
                    _ = r.ReadString();
            }

            if ((flags & (1UL << PartStickersBit)) != 0)
            {
                int pstRef = r.ReadI32();
                if (pstRef != 0 && visitedPartRefs.Add(pstRef))
                    _ = PlanetLevelParser.ReadPStickersBody(r, version, subVersion, branchId, branchRev);
            }
        }

        private static bool IsSaneMatrix(Matrix3D m) =>
            double.IsFinite(m.M11) && double.IsFinite(m.M22) && double.IsFinite(m.M33) &&
            double.IsFinite(m.OffsetX) && double.IsFinite(m.OffsetY) && double.IsFinite(m.OffsetZ) &&
            Math.Abs(m.OffsetX) < 1_000_000 && Math.Abs(m.OffsetY) < 1_000_000 && Math.Abs(m.OffsetZ) < 1_000_000;
    }
}
