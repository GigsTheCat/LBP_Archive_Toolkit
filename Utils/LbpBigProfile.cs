using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Exact C# serializer/deserializer for LittleBigPlanet RBigProfile (BPRb) resources,
    /// matching cwlib's RBigProfile, InventoryItem, InventoryItemDetails, StringLookupTable,
    /// and Slot binary formats. Preserves exact shared object reference identities so adding a
    /// new item never collides with references inside existing items or myMoonSlots.
    /// </summary>
    public sealed class LbpBigProfile
    {
        public const int ResTypeBigProfile = 28;
        public const uint InventoryObjectTypeUserPlanet = 1u << 24; // 0x01000000
        public const uint InventoryObjectSubTypeEarth = 0u;

        public sealed class CreationHistory
        {
            public List<string> Creators { get; set; } = [];
        }

        public sealed class UserCreatedDetails
        {
            public string Name { get; set; } = string.Empty;
            public string Description { get; set; } = string.Empty;
        }

        public sealed class PhotoUser
        {
            public string Psid { get; set; } = string.Empty;
            public string User { get; set; } = string.Empty;
            public byte[] Bounds16 { get; set; } = new byte[16];
        }

        public sealed class InventoryItemPhotoData
        {
            public LbpResourceRef? Icon { get; set; }
            public LbpResourceRef? Sticker { get; set; }
            public LbpResourceRef? Photo { get; set; }
            public int LevelSlotType { get; set; }
            public uint LevelSlotNumber { get; set; }
            public string LevelName { get; set; } = string.Empty;
            public byte[] LevelHash20 { get; set; } = new byte[20];
            public long Timestamp { get; set; }
            public List<PhotoUser> Users { get; set; } = [];
            public LbpResourceRef? Painting { get; set; }
        }

        public sealed class EyetoyData
        {
            public LbpResourceRef? Frame { get; set; }
            public LbpResourceRef? AlphaMask { get; set; }
            public byte[] RawMatrixAndTail { get; set; } = [];
            public float[] ColorCorrection6 { get; set; } = [1f, 0f, 0.5f, 0.5f, 0f, 0f];
            public LbpResourceRef? Outline { get; set; }
            public int FrameFlags { get; set; }
            public int AlphaMaskFlags { get; set; }
            public int OutlineFlags { get; set; }
        }

        public sealed class NetworkPlayerId
        {
            // 16B handle + 1B term + 3B dummy + 8B opt + 8B reserved = 36 bytes (version >= 0x234)
            public byte[] Raw36 { get; set; } = new byte[36];

            public static NetworkPlayerId FromHandle(string? handle)
            {
                var id = new NetworkPlayerId();
                if (!string.IsNullOrEmpty(handle))
                {
                    int len = Math.Min(16, handle.Length);
                    Encoding.ASCII.GetBytes(handle.AsSpan(0, len), id.Raw36.AsSpan(0, 16));
                }
                return id;
            }
        }

        public sealed class InventoryItem
        {
            public LbpResourceRef? Plan { get; set; }
            public uint Guid { get; set; }
            public long DateAdded { get; set; }
            public int SlotType { get; set; }
            public uint SlotNumber { get; set; }
            public uint HighlightSound { get; set; }
            public int Colour { get; set; } = -1;
            public uint Type { get; set; }
            public uint SubType { get; set; }
            public uint TitleKey { get; set; }
            public uint DescriptionKey { get; set; }
            public CreationHistory? CreationHistory { get; set; }
            public LbpResourceRef? Icon { get; set; }
            public UserCreatedDetails? UserCreatedDetails { get; set; }
            public InventoryItemPhotoData? PhotoData { get; set; }
            public EyetoyData? EyetoyData { get; set; }
            public short LocationIndex { get; set; } = -1;
            public short CategoryIndex { get; set; } = -1;
            public short PrimaryIndex { get; set; }
            public NetworkPlayerId? Creator { get; set; }
            public byte ToolType { get; set; }
            public byte DetailsFlags { get; set; }
            public uint Uid { get; set; }
            public uint ItemFlags { get; set; }
            public int UserCategoryIndex { get; set; }
        }

        public sealed class DataLabel
        {
            public int LabelIndex { get; set; }
            public string Name { get; set; } = string.Empty;
        }

        public sealed class SortString
        {
            public int LamsKeyId { get; set; }
            public string Value { get; set; } = string.Empty;
            public int Index { get; set; }
        }

        public sealed class RawMoonSlotEntry
        {
            public int KeySlotType { get; set; }
            public uint KeySlotNumber { get; set; }
            public byte[] RawSlotBytes { get; set; } = [];
        }

        public int RevisionHead { get; set; }
        public short BranchId { get; set; }
        public short BranchRev { get; set; }
        public byte CompressionFlags { get; set; }
        public List<LbpResourceRef> Dependencies { get; set; } = [];
        public List<InventoryItem> Inventory { get; set; } = [];
        public List<byte[]> VitaCrossDependencyHashes { get; set; } = [];
        public List<DataLabel> CreatorDataLabels { get; set; } = [];
        public bool StringTableUnsorted { get; set; }
        public bool StringTableSortEnabled { get; set; } = true;
        public int[] StringTableRawToSorted { get; set; } = [];
        public List<SortString> StringTableEntries { get; set; } = [];
        public bool FromProductionBuild { get; set; } = true;
        public List<RawMoonSlotEntry> MyMoonSlots { get; set; } = [];

        public uint GetNextUid()
        {
            uint maxClean = 1;
            foreach (var item in Inventory)
            {
                uint clean = item.Uid & 0x7FFFFFFFu;
                if (clean > maxClean)
                    maxClean = clean;
            }
            return (maxClean + 1) | 0x80000000u;
        }

        public void AddInventoryItem(InventoryItem item, string planSha1Hex)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (string.IsNullOrWhiteSpace(planSha1Hex) || planSha1Hex.Length != 40)
                throw new ArgumentException("Invalid plan SHA-1 hex string.", nameof(planSha1Hex));

            string lowerHex = planSha1Hex.ToLowerInvariant();
            item.Plan = new LbpResourceRef(0, lowerHex, LbpResourceContainer.ResTypePlan);
            if (item.Uid == 0)
                item.Uid = GetNextUid();

            Inventory.Add(item);

            bool hasPlanDep = false;
            foreach (var dep in Dependencies)
            {
                if (dep.ResourceTypeId == LbpResourceContainer.ResTypePlan &&
                    string.Equals(dep.Sha1Hex, lowerHex, StringComparison.OrdinalIgnoreCase))
                {
                    hasPlanDep = true;
                    break;
                }
            }
            if (!hasPlanDep)
                Dependencies.Add(new LbpResourceRef(0, lowerHex, LbpResourceContainer.ResTypePlan));
        }

        public static LbpBigProfile Parse(byte[] rawContainerBytes)
        {
            var container = LbpResourceContainer.TryParse(rawContainerBytes)
                ?? throw new InvalidDataException("Failed to parse RBigProfile (BPR) resource container.");
            if (!string.Equals(container.ResourceMagic, "BPR", StringComparison.Ordinal))
                throw new InvalidDataException($"Expected BPR resource, got '{container.ResourceMagic}'.");

            return Parse(container);
        }

        public static LbpBigProfile Parse(LbpResourceContainer container)
        {
            int version = container.Version;
            int subVersion = (container.RevisionHead >> 16) & 0xFFFF;
            if (version <= 0x37c)
                throw new NotSupportedException($"Legacy LBP1 RBigProfile version 0x{version:X} is not supported (requires LBP2/LBP3 > 0x37c).");

            var profile = new LbpBigProfile
            {
                RevisionHead = container.RevisionHead,
                BranchId = container.BranchId,
                BranchRev = container.BranchRevision,
                CompressionFlags = container.CompressionFlags,
                Dependencies = new List<LbpResourceRef>(container.Dependencies)
            };

            var r = new LbpBinaryReader(container.Data, container.CompressionFlags);
            var refs = new Dictionary<int, object>();

            T? ReadRef<T>(Func<T> readBody) where T : class
            {
                int idx = r.ReadI32();
                if (idx == 0) return null;
                if (refs.TryGetValue(idx, out var existing))
                    return (T)existing;

                T obj = readBody();
                refs[idx] = obj;
                return obj;
            }

            int invCount = r.ReadI32();
            if (invCount < 0 || invCount > 200_000)
                throw new InvalidDataException($"Invalid RBigProfile inventory count: {invCount}");

            profile.Inventory = new List<InventoryItem>(invCount);
            for (int i = 0; i < invCount; i++)
            {
                var item = new InventoryItem
                {
                    Plan = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true),
                    Guid = subVersion >= 0x106 ? r.ReadU32() : 0u,
                    DateAdded = ReadS64(r),
                    SlotType = r.ReadI32(),
                    SlotNumber = r.ReadU32(),
                    HighlightSound = r.ReadU32(),
                    Colour = r.ReadI32(),
                    Type = r.ReadU32(),
                    SubType = r.ReadU32(),
                    TitleKey = r.ReadU32(),
                    DescriptionKey = r.ReadU32(),
                    CreationHistory = ReadRef(() =>
                    {
                        int c = r.ReadI32();
                        var ch = new CreationHistory { Creators = new List<string>(c) };
                        for (int k = 0; k < c; k++)
                            ch.Creators.Add(r.ReadFixedString(0x14));
                        return ch;
                    }),
                    Icon = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture, isDescriptor: true),
                    UserCreatedDetails = ReadRef(() => new UserCreatedDetails
                    {
                        Name = ReadWstr(r),
                        Description = ReadWstr(r)
                    }),
                    PhotoData = ReadRef(() =>
                    {
                        var pd = new InventoryItemPhotoData
                        {
                            Icon = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture, isDescriptor: true),
                            Sticker = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture, isDescriptor: true),
                            Photo = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture, isDescriptor: true),
                            LevelSlotType = r.ReadI32(),
                            LevelSlotNumber = r.ReadU32(),
                            LevelName = ReadWstr(r),
                            LevelHash20 = r.ReadBytes(20),
                            Timestamp = ReadS64(r)
                        };
                        int uc = r.ReadI32();
                        pd.Users = new List<PhotoUser>(uc);
                        for (int u = 0; u < uc; u++)
                        {
                            pd.Users.Add(new PhotoUser
                            {
                                Psid = r.ReadFixedString(0x14),
                                User = ReadWstr(r),
                                Bounds16 = r.ReadBytes(16)
                            });
                        }
                        if (version > 0x3c7)
                            pd.Painting = r.ReadResourceDescriptor(version, 53, isDescriptor: true);
                        return pd;
                    }),
                    EyetoyData = ReadRef(() =>
                    {
                        var ed = new EyetoyData();
                        if (version >= 0x15e)
                        {
                            ed.FrameFlags = version > 0x22e ? r.ReadI32() : 0;
                            ed.Frame = ReadDescriptorBody(r, version, LbpResourceContainer.ResTypeTexture);
                            ed.AlphaMaskFlags = version > 0x22e ? r.ReadI32() : 0;
                            ed.AlphaMask = ReadDescriptorBody(r, version, LbpResourceContainer.ResTypeTexture);
                            int mStart = r.Position;
                            _ = r.ReadM44();
                            ed.RawMatrixAndTail = new byte[r.Position - mStart];
                            Buffer.BlockCopy(container.Data, mStart, ed.RawMatrixAndTail, 0, ed.RawMatrixAndTail.Length);
                            ed.ColorCorrection6 =
                            [
                                r.ReadF32(), r.ReadF32(), r.ReadF32(),
                                r.ReadF32(), r.ReadF32(), r.ReadF32()
                            ];
                            if (version > 0x39f)
                            {
                                ed.OutlineFlags = version > 0x22e ? r.ReadI32() : 0;
                                ed.Outline = ReadDescriptorBody(r, version, LbpResourceContainer.ResTypeTexture);
                            }
                        }
                        return ed;
                    }),
                    LocationIndex = r.ReadI16(),
                    CategoryIndex = r.ReadI16(),
                    PrimaryIndex = r.ReadI16(),
                    Creator = ReadRef(() => new NetworkPlayerId { Raw36 = r.ReadBytes(36) }),
                    ToolType = r.ReadByte(),
                    DetailsFlags = r.ReadByte(),
                    Uid = r.ReadU32(force32: true),
                    ItemFlags = r.ReadU32(force32: true),
                    UserCategoryIndex = version >= 842 ? r.ReadI32(force32: true) : 0
                };
                profile.Inventory.Add(item);
            }

            if (version > 0x3ea)
            {
                int vc = r.ReadI32();
                profile.VitaCrossDependencyHashes = new List<byte[]>(vc);
                for (int i = 0; i < vc; i++)
                    profile.VitaCrossDependencyHashes.Add(r.ReadBytes(20));
            }

            if (version >= 0x3ef)
            {
                int dc = r.ReadI32();
                profile.CreatorDataLabels = new List<DataLabel>(dc);
                for (int i = 0; i < dc; i++)
                {
                    profile.CreatorDataLabels.Add(new DataLabel
                    {
                        LabelIndex = r.ReadI32(),
                        Name = ReadWstr(r)
                    });
                }
            }

            profile.StringTableUnsorted = r.ReadBool();
            profile.StringTableSortEnabled = r.ReadBool();
            profile.StringTableRawToSorted = ReadIntVector(r, container.CompressionFlags);
            int strCount = r.ReadI32();
            profile.StringTableEntries = new List<SortString>(strCount);
            for (int i = 0; i < strCount; i++)
            {
                profile.StringTableEntries.Add(new SortString
                {
                    LamsKeyId = r.ReadI32(),
                    Value = ReadWstr(r),
                    Index = r.ReadI32()
                });
            }

            if (version >= 0x3b6)
                profile.FromProductionBuild = r.ReadBool();

            int moonCount = r.ReadI32();
            profile.MyMoonSlots = new List<RawMoonSlotEntry>(moonCount);
            for (int i = 0; i < moonCount; i++)
            {
                int keySt = r.ReadI32();
                uint keySn = r.ReadU32();
                int slotStart = r.Position;
                SkipSlot(r, version, subVersion);
                byte[] slotRaw = new byte[r.Position - slotStart];
                Buffer.BlockCopy(container.Data, slotStart, slotRaw, 0, slotRaw.Length);
                profile.MyMoonSlots.Add(new RawMoonSlotEntry
                {
                    KeySlotType = keySt,
                    KeySlotNumber = keySn,
                    RawSlotBytes = slotRaw
                });
            }

            if (r.Position != container.Data.Length)
            {
                throw new InvalidDataException(
                    $"RBigProfile did not parse cleanly to end of payload (pos={r.Position}, len={container.Data.Length}).");
            }

            return profile;
        }

        public byte[] BuildContainer()
        {
            int version = RevisionHead & 0xFFFF;
            int subVersion = (RevisionHead >> 16) & 0xFFFF;
            var w = new LbpBinaryWriter(CompressionFlags, initialCapacity: 128 * 1024);

            var writtenRefs = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            int nextRef = 1;

            void WriteRef<T>(T? obj, Action<T> writeBody) where T : class
            {
                if (obj == null)
                {
                    w.WriteI32(0);
                    return;
                }
                if (writtenRefs.TryGetValue(obj, out int existingId))
                {
                    w.WriteI32(existingId);
                    return;
                }
                int id = nextRef++;
                writtenRefs[obj] = id;
                w.WriteI32(id);
                writeBody(obj);
            }

            w.WriteI32(Inventory.Count);
            foreach (var item in Inventory)
            {
                w.WriteResourceDescriptor(item.Plan, version, isDescriptor: true);
                if (subVersion >= 0x106)
                    w.WriteU32(item.Guid);

                w.WriteS64(item.DateAdded);
                w.WriteI32(item.SlotType);
                w.WriteU32(item.SlotNumber);
                w.WriteU32(item.HighlightSound);
                w.WriteI32(item.Colour);
                w.WriteU32(item.Type);
                w.WriteU32(item.SubType);
                w.WriteU32(item.TitleKey);
                w.WriteU32(item.DescriptionKey);

                WriteRef(item.CreationHistory, ch =>
                {
                    w.WriteI32(ch.Creators.Count);
                    foreach (var creator in ch.Creators)
                        w.WriteFixedString(creator, 0x14);
                });

                w.WriteResourceDescriptor(item.Icon, version, isDescriptor: true);

                WriteRef(item.UserCreatedDetails, ucd =>
                {
                    w.WriteWstr(ucd.Name);
                    w.WriteWstr(ucd.Description);
                });

                WriteRef(item.PhotoData, pd =>
                {
                    w.WriteResourceDescriptor(pd.Icon, version, isDescriptor: true);
                    w.WriteResourceDescriptor(pd.Sticker, version, isDescriptor: true);
                    w.WriteResourceDescriptor(pd.Photo, version, isDescriptor: true);
                    w.WriteI32(pd.LevelSlotType);
                    w.WriteU32(pd.LevelSlotNumber);
                    w.WriteWstr(pd.LevelName);
                    w.WriteBytes(pd.LevelHash20.Length == 20 ? pd.LevelHash20 : new byte[20]);
                    w.WriteS64(pd.Timestamp);
                    w.WriteI32(pd.Users.Count);
                    foreach (var u in pd.Users)
                    {
                        w.WriteFixedString(u.Psid, 0x14);
                        w.WriteWstr(u.User);
                        w.WriteBytes(u.Bounds16.Length == 16 ? u.Bounds16 : new byte[16]);
                    }
                    if (version > 0x3c7)
                        w.WriteResourceDescriptor(pd.Painting, version, isDescriptor: true);
                });

                WriteRef(item.EyetoyData, ed =>
                {
                    if (version >= 0x15e)
                    {
                        w.WriteResourceDescriptor(ed.Frame, version, isDescriptor: false, resourceFlags: ed.FrameFlags);
                        w.WriteResourceDescriptor(ed.AlphaMask, version, isDescriptor: false, resourceFlags: ed.AlphaMaskFlags);
                        w.WriteBytes(ed.RawMatrixAndTail);
                        for (int i = 0; i < 6; i++)
                            w.WriteF32(i < ed.ColorCorrection6.Length ? ed.ColorCorrection6[i] : 0f);
                        if (version > 0x39f)
                            w.WriteResourceDescriptor(ed.Outline, version, isDescriptor: false, resourceFlags: ed.OutlineFlags);
                    }
                });

                w.WriteI16(item.LocationIndex);
                w.WriteI16(item.CategoryIndex);
                w.WriteI16(item.PrimaryIndex);

                WriteRef(item.Creator, c =>
                {
                    w.WriteBytes(c.Raw36.Length == 36 ? c.Raw36 : new byte[36]);
                });

                w.WriteByte(item.ToolType);
                w.WriteByte(item.DetailsFlags);
                w.WriteU32(item.Uid, force32: true);
                w.WriteU32(item.ItemFlags, force32: true);
                if (version >= 842)
                    w.WriteI32(item.UserCategoryIndex, force32: true);
            }

            if (version > 0x3ea)
            {
                w.WriteI32(VitaCrossDependencyHashes.Count);
                foreach (var hash in VitaCrossDependencyHashes)
                    w.WriteBytes(hash);
            }

            if (version >= 0x3ef)
            {
                w.WriteI32(CreatorDataLabels.Count);
                foreach (var dl in CreatorDataLabels)
                {
                    w.WriteI32(dl.LabelIndex);
                    w.WriteWstr(dl.Name);
                }
            }

            w.WriteBool(StringTableUnsorted);
            w.WriteBool(StringTableSortEnabled);
            w.WriteIntVector(StringTableRawToSorted);
            w.WriteI32(StringTableEntries.Count);
            foreach (var entry in StringTableEntries)
            {
                w.WriteI32(entry.LamsKeyId);
                w.WriteWstr(entry.Value);
                w.WriteI32(entry.Index);
            }

            if (version >= 0x3b6)
                w.WriteBool(FromProductionBuild);

            w.WriteI32(MyMoonSlots.Count);
            foreach (var slot in MyMoonSlots)
            {
                w.WriteI32(slot.KeySlotType);
                w.WriteU32(slot.KeySlotNumber);
                w.WriteBytes(slot.RawSlotBytes);
            }

            return LbpResourceContainer.BuildBinaryContainer(
                "BPR",
                RevisionHead,
                BranchId,
                BranchRev,
                CompressionFlags,
                w.ToArray(),
                Dependencies,
                compress: true);
        }

        private static long ReadS64(LbpBinaryReader r)
        {
            if (!r.CompressedIntegers)
            {
                var b = r.ReadBytes(8);
                return BinaryPrimitives.ReadInt64BigEndian(b);
            }
            ulong v = r.ReadUleb128();
            return unchecked((long)((v >> 1) ^ (ulong)(-(long)(v & 1))));
        }

        private static string ReadWstr(LbpBinaryReader r)
        {
            int len = r.ReadS32();
            if (len < 0 || len > 100_000)
                throw new InvalidDataException($"Invalid UTF-16 string length: {len}");
            return len == 0 ? string.Empty : Encoding.BigEndianUnicode.GetString(r.ReadBytes(len * 2)).TrimEnd('\0');
        }

        private static LbpResourceRef? ReadDescriptorBody(LbpBinaryReader r, int version, int resType)
        {
            byte ghFlag = r.ReadByte();
            if (ghFlag == 0) return null;
            byte hashBit = version < 0x191 ? (byte)2 : (byte)1;
            byte guidBit = version < 0x191 ? (byte)1 : (byte)2;
            uint guid = (ghFlag & guidBit) != 0 ? r.ReadU32() : 0u;
            string sha1 = (ghFlag & hashBit) != 0 ? Convert.ToHexStringLower(r.ReadBytes(20)) : string.Empty;
            if (guid == 0 && string.IsNullOrEmpty(sha1)) return null;
            return new LbpResourceRef(guid, sha1, resType);
        }

        private static int[] ReadIntVector(LbpBinaryReader r, byte cf, bool signed = false)
        {
            if ((cf & LbpResourceContainer.CompressionVectors) == 0)
            {
                int c = r.ReadI32();
                var arr = new int[c];
                for (int i = 0; i < c; i++)
                    arr[i] = signed ? r.ReadS32() : r.ReadI32();
                return arr;
            }
            int count = r.ReadI32();
            if (count == 0) return [];
            int bytes = r.ReadByte();
            var vec = new int[count];
            for (int b = 0; b < bytes; b++)
                for (int j = 0; j < count; j++)
                    vec[j] |= r.ReadByte() << (b * 8);
            if (signed)
                for (int i = 0; i < count; i++)
                    vec[i] = (vec[i] >> 1) ^ -(vec[i] & 1);
            return vec;
        }

        private static void SkipSlot(LbpBinaryReader r, int version, int subVersion)
        {
            _ = r.ReadI32(); _ = r.ReadU32(); // SlotID
            _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeLevel, isDescriptor: true);
            if (subVersion >= 325)
                _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeLevel, isDescriptor: true);
            _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypeTexture, isDescriptor: true);
            _ = r.ReadV4();
            _ = r.ReadBytes(20); // NetworkOnlineID
            if (version >= 0x13b) _ = ReadWstr(r);
            if (version >= 0x183) _ = r.ReadString();
            _ = ReadWstr(r); // name
            _ = ReadWstr(r); // description
            _ = r.ReadI32(); _ = r.ReadU32(); // primaryLinkLevel
            if (version >= 0x134) { _ = r.ReadI32(); _ = r.ReadU32(); } // group
            _ = r.ReadBool(); // initiallyLocked
            if (version > 0x237) { _ = r.ReadBool(); _ = r.ReadU32(); } // shareable, backgroundGUID
            if (version >= 0x333)
                _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true);
            if (version > 0x1de) _ = r.ReadI32(); // developerLevelType
            if (version >= 0x33c)
            {
                int lc = r.ReadI32();
                for (int i = 0; i < lc; i++) { _ = r.ReadI32(); _ = r.ReadI32(); }
            }
            if (version >= 0x2ea)
            {
                int cc = r.ReadI32();
                for (int i = 0; i < cc; i++)
                {
                    _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true);
                    _ = r.ReadI32();
                }
            }
            if (version >= 0x2f4)
            {
                int cc = r.ReadI32();
                for (int i = 0; i < cc; i++)
                {
                    _ = r.ReadResourceDescriptor(version, LbpResourceContainer.ResTypePlan, isDescriptor: true);
                    _ = r.ReadI32();
                }
            }
            if (version >= 0x352) _ = r.ReadBool(); // isSubLevel
            if (version >= 0x3d0)
            {
                _ = r.ReadByte(); _ = r.ReadByte();
                if (subVersion >= 533) _ = r.ReadBool();
                _ = r.ReadBool();
                if (version >= 0x3e9) _ = r.ReadBool();
                if (version >= 0x3d1) _ = r.ReadBool();
                if (version >= 0x3d2) _ = r.ReadByte();
            }
            if (subVersion > 0)
            {
                if (subVersion >= 18) _ = r.ReadByte();
                if (subVersion >= 210) _ = r.ReadBool();
                if (subVersion >= 283) { _ = ReadWstr(r); _ = r.ReadI32(); _ = r.ReadU32(); }
                if (subVersion >= 339) _ = r.ReadByte();
                if (subVersion >= 402) _ = r.ReadString();
                if (subVersion >= 518) _ = r.ReadString();
            }
        }
    }
}
