using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LbpArchiveToolkit.Utils
{
    public sealed record ConvertedEarthPlan(
        byte[] PlanContainerBytes,
        string PlanSha1Hex,
        int RevisionHead,
        short BranchId,
        short BranchRev,
        int ThingCount,
        bool HasMoon,
        List<LbpResourceRef> Dependencies);

    /// <summary>
    /// Converts a creator's user.planets (LVLb) resource into an RPlan (PLNb) resource
    /// with InventoryObjectType.USER_PLANET / InventoryObjectSubType.EARTH suitable for
    /// insertion into RBigProfile (My Planets -> My Earths).
    /// Copies earth2 (and moon2 when present) along with all bone Things, stickers,
    /// decorations, groups, and material overrides, renumbering every object reference
    /// densely starting at 1 so there are zero collisions with cwlib/game ref tables.
    /// </summary>
    public static class PlanetPlanConverter
    {
        public const uint DefaultPlanetIconGuid = 11749u; // gamedata/texture_library/stickers/planetearth.tex

        private const int PartBodyBit = 0;
        private const int PartJointBit = 1;
        private const int PartRenderMeshBit = 3;
        private const int PartPosBit = 4;
        private const int PartScriptNameBit = 12;
        private const int PartStickersBit = 15;
        private const int PartDecorationsBit = 16;
        private const int PartGroupBit = 29;
        private const int PartMaterialOverrideBit = 35;

        private const ulong PlanetBodyMask =
            (1UL << PartRenderMeshBit) | (1UL << PartScriptNameBit) | (1UL << PartMaterialOverrideBit);

        private const ulong SupportedPartsMask =
            (1UL << PartBodyBit) |
            (1UL << PartRenderMeshBit) |
            (1UL << PartPosBit) |
            (1UL << PartScriptNameBit) |
            (1UL << PartStickersBit) |
            (1UL << PartDecorationsBit) |
            (1UL << PartGroupBit) |
            (1UL << PartMaterialOverrideBit);

        private static readonly byte[] Earth2Marker = Encoding.ASCII.GetBytes("earth2");
        private static readonly byte[] Moon2Marker = Encoding.ASCII.GetBytes("moon2");

        public static ConvertedEarthPlan ConvertLevelToEarthPlan(
            byte[] rawLevelBytes,
            string planetName,
            string description,
            string creatorHandle,
            LbpResourceRef? iconRef = null)
        {
            var container = LbpResourceContainer.TryParse(rawLevelBytes)
                ?? throw new InvalidDataException("Could not parse the planet .LVL resource container.");
            if (!string.Equals(container.ResourceMagic, "LVL", StringComparison.Ordinal))
                throw new InvalidDataException($"Expected LVL resource, got '{container.ResourceMagic}'.");

            int version = container.Version;
            int subVersion = (container.RevisionHead >> 16) & 0xFFFF;
            if (version < 0x37d)
                throw new NotSupportedException($"Planet revision 0x{version:X} is too old for LBP2/LBP3 My Earths (requires > 0x37C).");

            var earthLoc = FindRootPlanetBodyHeader(container, Earth2Marker, "earth2")
                ?? throw new InvalidDataException("Could not locate 'earth2' Thing inside the planet level.");
            var moonLoc = FindRootPlanetBodyHeader(container, Moon2Marker, "moon2");

            var copier = new ThingGraphCopier(container);
            var rootNewRefs = new List<int>();

            int earthNewRef = copier.CopyThingAtOffset(earthLoc.Offset, earthLoc.SelfRefGuess);
            rootNewRefs.Add(earthNewRef);

            bool hasMoon = false;
            if (moonLoc.HasValue)
            {
                try
                {
                    int moonNewRef = copier.CopyThingAtOffset(moonLoc.Value.Offset, moonLoc.Value.SelfRefGuess);
                    rootNewRefs.Add(moonNewRef);
                    hasMoon = true;
                }
                catch (Exception ex)
                {
                    LogManager.Log("PlanetPlanConverter.CopyMoon (continuing with Earth only)", ex);
                }
            }

            // Build thingData: [count] [inline root Things...] [back-refs for any child/bone Things encountered].
            // Matches cwlib's RPlan.setThings() format where every Thing in the graph is in the array.
            var allThingRefs = new List<int>(copier.NewThingRefs);
            var thingDataWriter = new LbpBinaryWriter(container.CompressionFlags, initialCapacity: container.Data.Length + 256);
            thingDataWriter.WriteI32(allThingRefs.Count);
            byte[] copiedBody = copier.Writer.ToArray();
            thingDataWriter.WriteBytes(copiedBody);
            // Append back-references for every Thing that was serialized inline inside earth2/moon2.
            foreach (int tid in allThingRefs)
            {
                if (!rootNewRefs.Contains(tid))
                    thingDataWriter.WriteI32(tid);
            }
            byte[] thingData = thingDataWriter.ToArray();

            // Build RPlan body (matches RPlan.java + InventoryItemDetails.java).
            var pw = new LbpBinaryWriter(container.CompressionFlags, initialCapacity: thingData.Length + 512);
            if (subVersion >= 0x109) // Revisions.STREAMING_PLAN
                pw.WriteBool(false); // isUsedForStreaming

            pw.WriteI32(container.RevisionHead);
            pw.WriteByteArray(thingData);

            long dateAdded = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var resolvedIcon = iconRef ?? new LbpResourceRef(DefaultPlanetIconGuid, string.Empty, LbpResourceContainer.ResTypeTexture);
            string safeName = string.IsNullOrWhiteSpace(planetName) ? "Imported Earth" : planetName.Trim();
            string safeDesc = description?.Trim() ?? string.Empty;
            string safeCreator = SanitizeHandle(creatorHandle);

            var planDeps = new List<LbpResourceRef>(copier.Dependencies);
            AddDepIfNeeded(planDeps, resolvedIcon, isDescriptor: true);

            // InventoryItemDetails (version > 0x37c)
            pw.WriteS64(dateAdded);
            pw.WriteI32(0); // levelUnlockSlotID.slotType
            pw.WriteU32(0); // levelUnlockSlotID.slotNumber
            pw.WriteU32(0); // highlightSound
            pw.WriteI32(-1); // colour
            pw.WriteU32(LbpBigProfile.InventoryObjectTypeUserPlanet);
            pw.WriteU32(LbpBigProfile.InventoryObjectSubTypeEarth);
            pw.WriteU32(0); // titleKey
            pw.WriteU32(0); // descriptionKey

            // Reference table inside RPlan starts at 1 independently of thingData.
            int refIdx = 1;
            // CreationHistory
            if (!string.IsNullOrEmpty(safeCreator))
            {
                pw.WriteI32(refIdx++);
                pw.WriteI32(1);
                pw.WriteFixedString(safeCreator, 0x14);
            }
            else
            {
                pw.WriteI32(0);
            }

            // icon
            pw.WriteResourceDescriptor(resolvedIcon, version, isDescriptor: true);

            // UserCreatedDetails
            pw.WriteI32(refIdx++);
            pw.WriteWstr(safeName);
            pw.WriteWstr(safeDesc);

            // photoData, eyetoyData
            pw.WriteI32(0);
            pw.WriteI32(0);

            // locationIndex, categoryIndex, primaryIndex
            pw.WriteI16(-1);
            pw.WriteI16(-1);
            pw.WriteI16(0);

            // creator (NetworkPlayerID, 36B)
            pw.WriteI32(refIdx++);
            pw.WriteBytes(LbpBigProfile.NetworkPlayerId.FromHandle(safeCreator).Raw36);

            pw.WriteByte(0); // toolType
            pw.WriteByte(0); // flags

            // RPlan tail: location, category (LAMS keys, 0 for user-created)
            pw.WriteU32(0);
            pw.WriteU32(0);

            byte[] planContainer = LbpResourceContainer.BuildBinaryContainer(
                "PLN",
                container.RevisionHead,
                container.BranchId,
                container.BranchRevision,
                container.CompressionFlags,
                pw.ToArray(),
                planDeps,
                compress: true);

            string sha1Hex = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(planContainer));
            return new ConvertedEarthPlan(
                planContainer,
                sha1Hex,
                container.RevisionHead,
                container.BranchId,
                container.BranchRevision,
                allThingRefs.Count,
                hasMoon,
                planDeps);
        }

        private static string SanitizeHandle(string? handle)
        {
            if (string.IsNullOrWhiteSpace(handle)) return string.Empty;
            var sb = new StringBuilder(Math.Min(handle.Length, 16));
            foreach (char c in handle)
            {
                if (c >= 32 && c < 127)
                    sb.Append(c);
                if (sb.Length >= 16)
                    break;
            }
            return sb.ToString();
        }

        private static void AddDepIfNeeded(List<LbpResourceRef> deps, LbpResourceRef? r, bool isDescriptor)
        {
            if (!r.HasValue || (!r.Value.IsGuid && !r.Value.IsSha1)) return;
            var val = r.Value;
            if (!val.IsSha1 && isDescriptor && val.ResourceTypeId == LbpResourceContainer.ResTypePlan)
                return;

            foreach (var existing in deps)
            {
                if (existing.ResourceTypeId == val.ResourceTypeId &&
                    existing.Guid == val.Guid &&
                    string.Equals(existing.Sha1Hex, val.Sha1Hex, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            deps.Add(val);
        }

        private static (int Offset, int SelfRefGuess)? FindRootPlanetBodyHeader(
            LbpResourceContainer container,
            byte[] marker,
            string expectedName)
        {
            byte[] data = container.Data;
            int version = container.Version;
            int subVersion = (container.RevisionHead >> 16) & 0xFFFF;
            short branchId = container.BranchId;
            short branchRev = container.BranchRevision;

            int searchFrom = 0;
            while (searchFrom < data.Length)
            {
                int namePos = IndexOf(data, marker, searchFrom);
                if (namePos < 0) return null;
                searchFrom = namePos + 1;

                // Validate preceding 0xAA Thing header whose SCRIPT_NAME matches expectedName.
                int candStart = Math.Max(0, namePos - 1024);
                for (int pos = namePos - 1; pos >= candStart; pos--)
                {
                    if (data[pos] != 0xAA) continue;
                    try
                    {
                        var r = new LbpBinaryReader(data, container.CompressionFlags) { Position = pos + 1 };
                        int uid = version < 0x27f ? ReadSkipParentThenUid(r) : ReadUidThenCheckParentZero(r);
                        if (uid <= 0 || uid > 10_000_000) continue;
                        if (r.ReadI32() != 0 || r.ReadI32() != 0) continue; // groupHead, oldEmitter
                        _ = r.ReadI16(); _ = r.ReadI16();
                        PlanetLevelParser.SkipThingTailFlags(r, version, subVersion, branchId, branchRev);
                        int partsRev = r.ReadS32();
                        if (partsRev < 0 || partsRev > 0x100) continue;
                        ulong pf = PlanetLevelParser.ReadPartFlagsU64(r, data);
                        if ((pf & PlanetBodyMask) != PlanetBodyMask) continue;
                        if ((pf & ~SupportedPartsMask) != 0) continue;

                        int peekPos = r.Position;
                        int firstPartRef = r.ReadI32();
                        r.Position = peekPos;
                        if (firstPartRef <= 1 || firstPartRef > 1_000_000) continue;

                        // Confirm we are actually the Thing whose scriptName sits at namePos.
                        var probe = new ThingGraphCopier(container);
                        int probeEnd = probe.ProbeScriptNameEnd(pos, firstPartRef - 1, out string? parsedName);
                        if (string.Equals(parsedName, expectedName, StringComparison.Ordinal) &&
                            probeEnd == namePos + marker.Length)
                        {
                            return (pos, firstPartRef - 1);
                        }
                    }
                    catch
                    {
                        // Keep scanning candidate headers.
                    }
                }
            }

            return null;
        }

        private static int ReadUidThenCheckParentZero(LbpBinaryReader r)
        {
            int uid = r.ReadI32();
            int parent = r.ReadI32();
            return parent == 0 ? uid : -1;
        }

        private static int ReadSkipParentThenUid(LbpBinaryReader r)
        {
            int parent = r.ReadI32();
            int uid = r.ReadI32();
            return parent == 0 ? uid : -1;
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int startIndex)
        {
            int limit = haystack.Length - needle.Length;
            for (int i = startIndex; i <= limit; i++)
            {
                if (haystack[i] != needle[0]) continue;
                bool ok = true;
                for (int j = 1; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        private sealed class ThingGraphCopier
        {
            private readonly LbpResourceContainer _container;
            private readonly LbpBinaryReader _r;
            private readonly int _version;
            private readonly int _subVersion;
            private readonly short _branchId;
            private readonly short _branchRev;

            private readonly Dictionary<int, int> _refMap = new();
            private readonly HashSet<int> _oldThingRefs = [];
            private int _nextNewRef = 1;

            public LbpBinaryWriter Writer { get; }
            public List<int> NewThingRefs { get; } = [];
            public List<LbpResourceRef> Dependencies { get; } = [];

            public ThingGraphCopier(LbpResourceContainer container)
            {
                _container = container;
                _r = new LbpBinaryReader(container.Data, container.CompressionFlags);
                _version = container.Version;
                _subVersion = (container.RevisionHead >> 16) & 0xFFFF;
                _branchId = container.BranchId;
                _branchRev = container.BranchRevision;
                Writer = new LbpBinaryWriter(container.CompressionFlags, initialCapacity: container.Data.Length + 256);
            }

            public int CopyThingAtOffset(int offset, int oldSelfRef)
            {
                _r.Position = offset;
                int newRef = AllocateRef(oldSelfRef, isThing: true);
                Writer.WriteI32(newRef);
                CopyThingBody(depth: 0);
                return newRef;
            }

            public int ProbeScriptNameEnd(int offset, int oldSelfRef, out string? scriptName)
            {
                scriptName = null;
                _r.Position = offset;
                if (_r.ReadByte() != 0xAA) return -1;
                if (_version < 0x27f) { _ = _r.ReadI32(); _ = _r.ReadI32(); }
                else { _ = _r.ReadI32(); _ = _r.ReadI32(); }
                _ = _r.ReadI32(); _ = _r.ReadI32();
                _ = _r.ReadI16(); _ = _r.ReadI16();
                PlanetLevelParser.SkipThingTailFlags(_r, _version, _subVersion, _branchId, _branchRev);
                _ = _r.ReadS32();
                ulong flags = PlanetLevelParser.ReadPartFlagsU64(_r, _container.Data);
                _oldThingRefs.Add(oldSelfRef);
                var visited = new HashSet<int> { oldSelfRef };
                var visitedParts = new HashSet<int>();

                for (int bit = 0; bit <= PartScriptNameBit; bit++)
                {
                    if ((flags & (1UL << bit)) == 0) continue;
                    switch (bit)
                    {
                        case PartBodyBit:
                            LbpPlanReader.SkipPBodyRef(_r, _version, _subVersion, _branchId, _branchRev, visited, visitedParts);
                            break;
                        case PartRenderMeshBit:
                        {
                            int rmRef = _r.ReadI32();
                            if (rmRef != 0 && visitedParts.Add(rmRef))
                            {
                                _ = _r.ReadResourceDescriptor(_version, LbpResourceContainer.ResTypeMesh);
                                int bc = _r.ReadI32();
                                for (int i = 0; i < bc; i++) SkipInlineThingRef(visited, visitedParts, 1);
                                _ = _r.ReadResourceDescriptor(_version, 5);
                                _ = _r.ReadF32(); _ = _r.ReadF32(); _ = _r.ReadBool(); _ = _r.ReadF32(); _ = _r.ReadF32();
                                if (_version > 0x31a) _ = _r.ReadI32(); else _ = _r.ReadV4();
                                _ = _r.ReadByte(); _ = _r.ReadBool(); _ = _r.ReadByte(); _ = _r.ReadF32();
                                if (_version > 0x1f5 && _version < 0x34d) { _ = _r.ReadF32(); _ = _r.ReadF32(); }
                            }
                            break;
                        }
                        case PartPosBit:
                        {
                            int ppRef = _r.ReadI32();
                            if (ppRef != 0 && visitedParts.Add(ppRef))
                            {
                                SkipInlineThingRef(visited, visitedParts, 1);
                                _ = _r.ReadI32();
                                if (_version < 0x341) _ = _r.ReadM44();
                                _ = _r.ReadM44();
                            }
                            break;
                        }
                        case PartScriptNameBit:
                        {
                            int psRef = _r.ReadI32();
                            if (psRef != 0 && visitedParts.Add(psRef))
                            {
                                scriptName = _r.ReadString();
                                return _r.Position;
                            }
                            break;
                        }
                    }
                }
                return -1;
            }

            private void SkipInlineThingRef(HashSet<int> visitedThings, HashSet<int> visitedParts, int depth)
            {
                if (depth > 8) throw new InvalidOperationException("Thing recursion too deep.");
                int refId = _r.ReadI32();
                if (refId == 0 || !visitedThings.Add(refId)) return;
                if (_r.ReadByte() != 0xAA) throw new InvalidOperationException("Invalid inline Thing marker.");
                if (_version < 0x27f)
                {
                    SkipInlineThingRef(visitedThings, visitedParts, depth + 1);
                    _ = _r.ReadI32();
                }
                else
                {
                    _ = _r.ReadI32();
                    SkipInlineThingRef(visitedThings, visitedParts, depth + 1);
                }
                SkipInlineThingRef(visitedThings, visitedParts, depth + 1);
                SkipInlineThingRef(visitedThings, visitedParts, depth + 1);
                _ = _r.ReadI16(); _ = _r.ReadI16();
                PlanetLevelParser.SkipThingTailFlags(_r, _version, _subVersion, _branchId, _branchRev);
                _ = _r.ReadS32();
                ulong flags = PlanetLevelParser.ReadPartFlagsU64(_r, _container.Data);
                for (int bit = 0; bit <= PartGroupBit; bit++)
                {
                    if ((flags & (1UL << bit)) == 0) continue;
                    switch (bit)
                    {
                        case PartBodyBit:
                            LbpPlanReader.SkipPBodyRef(_r, _version, _subVersion, _branchId, _branchRev, visitedThings, visitedParts);
                            break;
                        case PartJointBit:
                            throw new NotSupportedException("PJoint unsupported inside planet body.");
                        case PartRenderMeshBit:
                            int rmRef = _r.ReadI32();
                            if (rmRef != 0 && visitedParts.Add(rmRef))
                            {
                                _ = _r.ReadResourceDescriptor(_version, LbpResourceContainer.ResTypeMesh);
                                int bc = _r.ReadI32();
                                for (int i = 0; i < bc; i++) SkipInlineThingRef(visitedThings, visitedParts, depth + 1);
                                _ = _r.ReadResourceDescriptor(_version, 5);
                                _ = _r.ReadF32(); _ = _r.ReadF32(); _ = _r.ReadBool(); _ = _r.ReadF32(); _ = _r.ReadF32();
                                if (_version > 0x31a) _ = _r.ReadI32(); else _ = _r.ReadV4();
                                _ = _r.ReadByte(); _ = _r.ReadBool(); _ = _r.ReadByte(); _ = _r.ReadF32();
                                if (_version > 0x1f5 && _version < 0x34d) { _ = _r.ReadF32(); _ = _r.ReadF32(); }
                            }
                            break;
                        case PartPosBit:
                            int ppRef = _r.ReadI32();
                            if (ppRef != 0 && visitedParts.Add(ppRef))
                            {
                                SkipInlineThingRef(visitedThings, visitedParts, depth + 1);
                                _ = _r.ReadI32();
                                if (_version < 0x341) _ = _r.ReadM44();
                                _ = _r.ReadM44();
                            }
                            break;
                        case PartScriptNameBit:
                            int psRef = _r.ReadI32();
                            if (psRef != 0 && visitedParts.Add(psRef)) _ = _r.ReadString();
                            break;
                        case PartStickersBit:
                            int pstRef = _r.ReadI32();
                            if (pstRef != 0 && visitedParts.Add(pstRef))
                                _ = PlanetLevelParser.ReadPStickersBody(_r, _version, _subVersion, _branchId, _branchRev);
                            break;
                        case PartGroupBit:
                            PlanetLevelParser.SkipPGroupRef(_r, _version, visitedParts);
                            break;
                        default:
                            throw new NotSupportedException($"Unsupported child part bit {bit}.");
                    }
                }
            }

            private int AllocateRef(int oldRef, bool isThing)
            {
                int newRef = _nextNewRef++;
                _refMap[oldRef] = newRef;
                if (isThing)
                {
                    _oldThingRefs.Add(oldRef);
                    NewThingRefs.Add(newRef);
                }
                return newRef;
            }

            private void CopyThingRef(int depth)
            {
                if (depth > 8) throw new InvalidOperationException("Thing nesting exceeded safety limit.");
                int oldRef = _r.ReadI32();
                if (oldRef == 0)
                {
                    Writer.WriteI32(0);
                    return;
                }
                if (_refMap.TryGetValue(oldRef, out int existing))
                {
                    Writer.WriteI32(existing);
                    return;
                }
                int newRef = AllocateRef(oldRef, isThing: true);
                Writer.WriteI32(newRef);
                CopyThingBody(depth + 1);
            }

            private void CopyThingBody(int depth)
            {
                byte marker = _r.ReadByte();
                if (marker != 0xAA)
                    throw new InvalidDataException($"Expected 0xAA Thing marker at {_r.Position - 1}, got 0x{marker:X2}.");
                Writer.WriteByte(0xAA);

                if (_version < 0x27f)
                {
                    CopyThingRef(depth); // parent
                    CopyI32();           // UID
                }
                else
                {
                    CopyI32();           // UID
                    CopyThingRef(depth); // parent
                }

                CopyThingRef(depth); // groupHead
                CopyThingRef(depth); // oldEmitter
                CopyRawBytes(4);     // createdBy, changedBy
                CopyThingTailFlags();

                int partsRevStart = _r.Position;
                _ = _r.ReadS32();
                CopySpan(partsRevStart, _r.Position);

                int pfStart = _r.Position;
                ulong flags = PlanetLevelParser.ReadPartFlagsU64(_r, _container.Data);
                CopySpan(pfStart, _r.Position);

                if ((flags & ~SupportedPartsMask) != 0)
                    throw new NotSupportedException($"Unsupported planet Thing part flags 0x{flags:X}.");

                for (int bit = 0; bit <= PartMaterialOverrideBit; bit++)
                {
                    if ((flags & (1UL << bit)) == 0) continue;
                    switch (bit)
                    {
                        case PartBodyBit: CopyPBodyRef(); break;
                        case PartRenderMeshBit: CopyPRenderMeshRef(depth); break;
                        case PartPosBit: CopyPPosRef(depth); break;
                        case PartScriptNameBit: CopyPScriptNameRef(); break;
                        case PartStickersBit: CopyPStickersRef(); break;
                        case PartDecorationsBit: CopyPDecorationsRef(depth); break;
                        case PartGroupBit: CopyPGroupRef(); break;
                        case PartMaterialOverrideBit: CopyPMaterialOverrideRef(); break;
                    }
                }
            }

            private bool BeginPartRef(out int oldRef)
            {
                oldRef = _r.ReadI32();
                if (oldRef == 0)
                {
                    Writer.WriteI32(0);
                    return false;
                }
                if (_refMap.TryGetValue(oldRef, out int existing))
                {
                    Writer.WriteI32(existing);
                    return false;
                }
                int newRef = AllocateRef(oldRef, isThing: false);
                Writer.WriteI32(newRef);
                return true;
            }

            private void CopyPBodyRef()
            {
                if (!BeginPartRef(out _)) return;
                CopyRawBytes(16); // posVel(v3) + angVel(f32)
                if (_version >= 0x147) CopyI32(); else CopyRawBytes(1); // frozen
                if ((_version >= 0x22c && _subVersion < 0x84) || _subVersion >= 0x8b)
                {
                    int editingRef = _r.ReadI32();
                    Writer.WriteI32(editingRef != 0 && _refMap.TryGetValue(editingRef, out int mapped) ? mapped : 0);
                }
            }

            private void CopyPRenderMeshRef(int depth)
            {
                if (!BeginPartRef(out _)) return;
                CopyResourceDescriptor(LbpResourceContainer.ResTypeMesh, isDescriptor: false);
                int boneCount = _r.ReadI32();
                Writer.WriteI32(boneCount);
                for (int i = 0; i < boneCount; i++)
                    CopyThingRef(depth);
                CopyResourceDescriptor(5 /* ANIMATION */, isDescriptor: false);
                CopyRawBytes(9); // animPos(4) + animSpeed(4) + animLoop(1)
                CopyRawBytes(8); // loopStart(4) + loopEnd(4)
                if (_version > 0x31a) CopyI32(); else CopyRawBytes(16); // editorColor
                CopyRawBytes(7); // castShadows(1) + RTTEnable(1) + visibilityFlags(1) + poppetRenderScale(4)
                if (_version > 0x1f5 && _version < 0x34d)
                    CopyRawBytes(8);
            }

            private void CopyPPosRef(int depth)
            {
                if (!BeginPartRef(out _)) return;
                CopyThingRef(depth); // thingOfWhichIAmABone
                CopyI32();           // animHash
                if (_version < 0x341) CopyM44();
                CopyM44();
            }

            private void CopyPScriptNameRef()
            {
                if (!BeginPartRef(out _)) return;
                int start = _r.Position;
                _ = _r.ReadString();
                CopySpan(start, _r.Position);
            }

            private void CopyPStickersRef()
            {
                if (!BeginPartRef(out _)) return;
                int decalCount = _r.ReadI32();
                Writer.WriteI32(decalCount);
                for (int i = 0; i < decalCount; i++) CopyDecal();

                int costumeCount = _r.ReadI32();
                Writer.WriteI32(costumeCount);
                for (int i = 0; i < costumeCount; i++)
                {
                    int subCount = _r.ReadI32();
                    Writer.WriteI32(subCount);
                    for (int j = 0; j < subCount; j++) CopyDecal();
                }

                if (_version >= 0x158 && _version <= 0x3ba)
                {
                    int pcCount = _r.ReadI32();
                    Writer.WriteI32(pcCount);
                    CopyRawBytes(pcCount * 4);
                }

                if (_version >= 0x15d)
                {
                    int etCount = _r.ReadI32();
                    Writer.WriteI32(etCount);
                    for (int i = 0; i < etCount; i++)
                    {
                        if (_version >= 0x15e)
                        {
                            CopyResourceDescriptor(LbpResourceContainer.ResTypeTexture, isDescriptor: false);
                            CopyResourceDescriptor(LbpResourceContainer.ResTypeTexture, isDescriptor: false);
                            CopyM44();
                            CopyRawBytes(24); // ColorCorrection (6 floats)
                            if (_version > 0x39f)
                                CopyResourceDescriptor(LbpResourceContainer.ResTypeTexture, isDescriptor: false);
                        }
                    }
                }
            }

            private void CopyDecal()
            {
                CopyResourceDescriptor(LbpResourceContainer.ResTypeTexture, isDescriptor: false);
                CopyRawBytes(24); // u, v, xvecu, xvecv, yvecu, yvecv
                if (_version >= 0x14e && _version < 0x25c) CopyU32();
                if (_version >= 0x260) CopyRawBytes(2); // RGB565
                if (_version >= 0x158)
                {
                    CopyRawBytes(3); // type(1) + metadataIndex(2)
                    if (_version <= 0x3ba) CopyRawBytes(2); // numMetadata(2)
                }
                if (_version >= 0x214) CopyRawBytes(2); // placedBy
                if (_version >= 0x215) CopyI32();       // playModeFrame
                if (_version >= 0x219) CopyRawBytes(1); // scorchMark
                if (_version >= 0x34c) CopyResourceDescriptor(LbpResourceContainer.ResTypePlan, isDescriptor: true);
                else if (_version >= 0x25b) CopyU32();
                if (_branchId == 0x4431 && _branchRev >= 0x3f) CopyRawBytes(16);
                if (_branchId == 0x4431 && _branchRev >= 0x7e) CopyRawBytes(1);
            }

            private void CopyPDecorationsRef(int depth)
            {
                if (!BeginPartRef(out _)) return;
                int count = _r.ReadI32();
                Writer.WriteI32(count);
                for (int i = 0; i < count; i++)
                {
                    CopyPRenderMeshRef(depth);
                    CopyM44();       // offset
                    CopyI32();       // parentBone
                    CopyI32();       // parentTriVert
                    CopyRawBytes(12); // baryU, baryV, decorationAngle
                    CopyS32();       // onCostumePiece
                    CopyS32();       // earthDecoration
                    CopyRawBytes(4); // decorationScale
                    if (_version >= 0x214) CopyRawBytes(2); // placedBy
                    CopyRawBytes(1); // reversed
                    if (_subVersion >= 0xc4) CopyRawBytes(1); // hasShadow
                    if (_subVersion >= 0x16c) CopyRawBytes(1); // isQuest
                    if (_version >= 0x215) CopyI32(); // playModeFrame
                    if (_version >= 0x25b) CopyU32(); // planGUID
                    if (_branchId == 0x4431 && _branchRev >= 0x7c) CopyRawBytes(4);
                }
            }

            private void CopyPGroupRef()
            {
                if (!BeginPartRef(out _)) return;
                if (_version >= 0x18e && _version <= 0x1b0)
                    throw new NotSupportedException("Legacy PGroup.things unsupported.");
                if (_version >= 0x18e && _version < 0x341) CopyRawBytes(1);
                if (_version >= 0x18e)
                {
                    bool lenPrefixed = _version < 0x234;
                    if (lenPrefixed) CopyI32();
                    CopyRawBytes(16);
                    CopyRawBytes(1);
                    if (lenPrefixed) CopyI32();
                    CopyRawBytes(3);
                    if (lenPrefixed) CopyI32();
                    CopyRawBytes(8);
                    if (lenPrefixed) CopyI32();
                    CopyRawBytes(8);
                }
                if (_version >= 0x25e || _version == 0x252)
                    CopyResourceDescriptor(LbpResourceContainer.ResTypePlan, isDescriptor: true);
                if (_version >= 0x25e && _version < 0x341) CopyRawBytes(1);
                if (_version >= 0x267)
                {
                    int emitterRef = _r.ReadI32();
                    Writer.WriteI32(emitterRef != 0 && _refMap.TryGetValue(emitterRef, out int mapped) ? mapped : 0);
                    CopyI32(); // lifetime
                    CopyI32(); // aliveFrames
                }
                if (_version >= 0x26e && _version < 0x341) CopyRawBytes(1);
                if (_version >= 0x30f && _version < 0x341) CopyRawBytes(1);
                if (_version >= 0x341) CopyRawBytes(1);
            }

            private void CopyPMaterialOverrideRef()
            {
                if (!BeginPartRef(out _)) return;
                if (_version >= 0x360)
                {
                    int count = _r.ReadI32();
                    Writer.WriteI32(count);
                    for (int i = 0; i < count; i++)
                    {
                        CopyU32(); // regionId
                        CopyResourceDescriptor(LbpResourceContainer.ResTypePlan, isDescriptor: true);
                        CopyResourceDescriptor(7 /* GFX_MATERIAL */, isDescriptor: false);
                        CopyRawBytes(12); // uvScale x,y,z
                        if (_subVersion >= 0x158)
                            CopyRawBytes(5); // color(4) + brightness(1)
                    }
                    CopyResourceDescriptor(LbpResourceContainer.ResTypeMesh, isDescriptor: false);
                    if (_subVersion >= 0x15f)
                    {
                        CopyI32();
                        if (_subVersion >= 0x191) CopyRawBytes(1);
                    }
                }
                else
                {
                    throw new NotSupportedException("Legacy PMaterialOverride < 0x360 unsupported.");
                }
            }

            private void CopyThingTailFlags()
            {
                int start = _r.Position;
                PlanetLevelParser.SkipThingTailFlags(_r, _version, _subVersion, _branchId, _branchRev);
                CopySpan(start, _r.Position);
            }

            private void CopyResourceDescriptor(int resourceTypeId, bool isDescriptor)
            {
                int start = _r.Position;
                var desc = _r.ReadResourceDescriptor(_version, resourceTypeId, isDescriptor);
                CopySpan(start, _r.Position);
                AddDepIfNeeded(Dependencies, desc, isDescriptor);
            }

            private void CopyI32()
            {
                int start = _r.Position;
                _ = _r.ReadI32();
                CopySpan(start, _r.Position);
            }

            private void CopyS32()
            {
                int start = _r.Position;
                _ = _r.ReadS32();
                CopySpan(start, _r.Position);
            }

            private void CopyU32()
            {
                int start = _r.Position;
                _ = _r.ReadU32();
                CopySpan(start, _r.Position);
            }

            private void CopyM44()
            {
                int start = _r.Position;
                _ = _r.ReadM44();
                CopySpan(start, _r.Position);
            }

            private void CopyRawBytes(int count)
            {
                int start = _r.Position;
                _r.Position += count;
                if (_r.Position > _container.Data.Length)
                    throw new EndOfStreamException();
                CopySpan(start, _r.Position);
            }

            private void CopySpan(int start, int end)
            {
                Writer.WriteBytes(_container.Data.AsSpan(start, end - start));
            }
        }
    }
}
