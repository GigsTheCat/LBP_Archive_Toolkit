using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

public sealed class Rpcs3PlanetImporterTests : IDisposable
{
    private readonly string _tempDir;

    public Rpcs3PlanetImporterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_PlanetImportTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void RawFar4_RoundTripsSaveKeyEntriesAndPadding()
    {
        string path = Path.Combine(_tempDir, "bigfart12");
        byte[] blobA = [0x01, 0x02, 0x03]; // unaligned length 3 to exercise 4B padding
        byte[] blobB = [0xDE, 0xAD, 0xBE, 0xEF, 0x42];
        string hashA = Convert.ToHexStringLower(SHA1.HashData(blobA));
        string hashB = Convert.ToHexStringLower(SHA1.HashData(blobB));

        var saveKey = new byte[132];
        BinaryPrimitives.WriteUInt32BigEndian(saveKey.AsSpan(0, 4), 0x3F8);
        BinaryPrimitives.WriteUInt32BigEndian(saveKey.AsSpan(0x38, 4), (uint)LbpBigProfile.ResTypeBigProfile);
        var arc = new Far4Archive.RawSaveArchive
        {
            Head = 0x3F8,
            RootType = LbpBigProfile.ResTypeBigProfile,
            RootHash = Convert.FromHexString(hashA),
            RawSaveKey = saveKey
        };
        arc.Entries[hashA] = blobA;
        arc.Entries[hashB] = blobB;

        Far4Archive.WriteRawSaveArchive(arc, path);

        var (head, _, _, rootType, rootHex, hashes) = Far4Archive.ReadRawSaveArchiveIndex(path);
        Assert.Equal(0x3F8u, head);
        Assert.Equal(LbpBigProfile.ResTypeBigProfile, rootType);
        Assert.Equal(hashA, rootHex);
        Assert.Equal(2, hashes.Count);

        var readBack = Far4Archive.ReadRawSaveArchive(path);
        Assert.Equal(blobA, readBack.Entries[hashA]);
        Assert.Equal(blobB, readBack.Entries[hashB]);
    }

    [Fact]
    public void BigProfile_RoundTripsSharedRefsStringsAndMoonSlots()
    {
        var sharedCreator = LbpBigProfile.NetworkPlayerId.FromHandle("CreatorOne");
        var sharedHistory = new LbpBigProfile.CreationHistory { Creators = ["CreatorOne"] };

        var profile = new LbpBigProfile
        {
            RevisionHead = 0x3F8,
            CompressionFlags = 0x7,
            FromProductionBuild = true,
            StringTableSortEnabled = true,
            StringTableRawToSorted = [1, 0],
            StringTableEntries =
            [
                new() { LamsKeyId = 0, Value = "Beta", Index = 1 },
                new() { LamsKeyId = 0, Value = "Alpha", Index = 0 }
            ]
        };

        string planHash1 = new('a', 40);
        profile.AddInventoryItem(new LbpBigProfile.InventoryItem
        {
            Type = 0x00000080,
            Uid = 0x80000042u,
            CreationHistory = sharedHistory,
            Creator = sharedCreator,
            UserCreatedDetails = new LbpBigProfile.UserCreatedDetails { Name = "Item 1", Description = "Desc 1" }
        }, planHash1);

        profile.Inventory.Add(new LbpBigProfile.InventoryItem
        {
            Plan = new LbpResourceRef(0, new string('b', 40), LbpResourceContainer.ResTypePlan),
            Type = 0x00000080,
            Uid = 0x80000099u,
            CreationHistory = sharedHistory,
            Creator = sharedCreator
        });

        Assert.Equal(0x8000009Au, profile.GetNextUid());

        string newPlanHash = new('c', 40);
        profile.AddInventoryItem(new LbpBigProfile.InventoryItem
        {
            Type = LbpBigProfile.InventoryObjectTypeUserPlanet,
            SubType = LbpBigProfile.InventoryObjectSubTypeEarth,
            UserCreatedDetails = new LbpBigProfile.UserCreatedDetails { Name = "My Imported Earth", Description = "Hello" }
        }, newPlanHash);

        byte[] built = profile.BuildContainer();
        var reparsed = LbpBigProfile.Parse(built);

        Assert.Equal(3, reparsed.Inventory.Count);
        Assert.Same(reparsed.Inventory[0].Creator, reparsed.Inventory[1].Creator);
        Assert.Same(reparsed.Inventory[0].CreationHistory, reparsed.Inventory[1].CreationHistory);
        Assert.Equal(2, reparsed.StringTableEntries.Count);
        Assert.Equal(LbpBigProfile.InventoryObjectTypeUserPlanet, reparsed.Inventory[2].Type);
        Assert.Equal(LbpBigProfile.InventoryObjectSubTypeEarth, reparsed.Inventory[2].SubType);
        Assert.Equal(0x8000009Au, reparsed.Inventory[2].Uid);
        Assert.Equal("My Imported Earth", reparsed.Inventory[2].UserCreatedDetails?.Name);
        Assert.Contains(reparsed.Dependencies, d => d.ResourceTypeId == LbpResourceContainer.ResTypePlan && d.Sha1Hex == newPlanHash);
    }

    [Fact]
    public void DetectAvailableProfiles_FindsLbp2AndLbp3OnlyAndIgnoresBackups()
    {
        string gameRoot = Path.Combine(_tempDir, "dev_hdd0", "game");
        byte[] dummyBpr = new LbpBigProfile { RevisionHead = 0x3F8, CompressionFlags = 0x7 }.BuildContainer();
        string bprHash = Convert.ToHexStringLower(SHA1.HashData(dummyBpr));

        void WriteProfile(string folder, string fileName, uint head)
        {
            string usrDir = Path.Combine(gameRoot, folder, "USRDIR");
            Directory.CreateDirectory(usrDir);
            var key = new byte[132];
            BinaryPrimitives.WriteUInt32BigEndian(key.AsSpan(0, 4), head);
            BinaryPrimitives.WriteUInt32BigEndian(key.AsSpan(0x38, 4), (uint)LbpBigProfile.ResTypeBigProfile);
            var arc = new Far4Archive.RawSaveArchive
            {
                Head = head,
                RootType = LbpBigProfile.ResTypeBigProfile,
                RootHash = Convert.FromHexString(bprHash),
                RawSaveKey = key
            };
            arc.Entries[bprHash] = dummyBpr;
            Far4Archive.WriteRawSaveArchive(arc, Path.Combine(usrDir, fileName));
        }

        WriteProfile("BCUS98148_USER1", "bigfart100", 0x272); // LBP1 - ignored
        WriteProfile("BCUS98245_USER1", "bigfart50", 0x3F8);  // LBP2 older
        WriteProfile("BCUS98245_USER1", "bigfart55", 0x3F8);  // LBP2 latest
        File.Copy(
            Path.Combine(gameRoot, "BCUS98245_USER1", "USRDIR", "bigfart55"),
            Path.Combine(gameRoot, "BCUS98245_USER1", "USRDIR", "bigfart999.bak.20261229_120000"));
        WriteProfile("BCUS98362_USER1", "bigfart12", 0x021803F9); // LBP3

        var profiles = Rpcs3PlanetImporter.DetectAvailableProfiles(_tempDir);
        Assert.Equal(2, profiles.Count);
        Assert.Contains(profiles, p => p.GameVersion == 2 && p.BigfartPath.EndsWith("bigfart55", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(profiles, p => p.GameVersion == 3 && p.BigfartPath.EndsWith("bigfart12", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ImportEarthAsync_BlocksLbp3RevisionIntoLbp2()
    {
        byte[] fakeLbp3Lvl = LbpResourceContainer.BuildBinaryContainer("LVL", 0x021803F9, 0, 0, 0x7, [0x00]);
        var target = new Rpcs3ProfileTarget(
            "BCUS98245", "USER1", 2, "LittleBigPlanet 2",
            Path.Combine(_tempDir, "bigfart1"), 10, 1024, DateTime.Now, 0x3F8);
        File.WriteAllBytes(target.BigfartPath, [0x00]);

        string? warning = Rpcs3PlanetImporter.CheckRevisionCompatibilityWarning(fakeLbp3Lvl, target);
        Assert.NotNull(warning);
        Assert.Contains("LBP3", warning);

        using var http = new HttpClient();
        var result = await Rpcs3PlanetImporter.ImportEarthAsync(
            new PlanetImportRequest(target, fakeLbp3Lvl, "Test", "Desc", "User", CreateBackup: false, AllowWhenRpcs3Running: true),
            http);

        Assert.False(result.Success);
        Assert.Contains("LBP3", result.Message);
    }

    [Fact]
    public async Task ImportEarthAsync_WritesPlanBprAndBackupIntoSyntheticSave()
    {
        byte[] synthLvl = BuildMinimalEarthLevel(0x3F8);
        var profile = new LbpBigProfile { RevisionHead = 0x3F8, CompressionFlags = 0x7 };
        byte[] bprBytes = profile.BuildContainer();
        string bprHash = Convert.ToHexStringLower(SHA1.HashData(bprBytes));

        string saveDir = Path.Combine(_tempDir, "dev_hdd0", "game", "BCUS98245_USER1", "USRDIR");
        Directory.CreateDirectory(saveDir);
        string bigfartPath = Path.Combine(saveDir, "bigfart7");

        var key = new byte[132];
        BinaryPrimitives.WriteUInt32BigEndian(key.AsSpan(0, 4), 0x3F8);
        BinaryPrimitives.WriteUInt32BigEndian(key.AsSpan(0x38, 4), (uint)LbpBigProfile.ResTypeBigProfile);
        var arc = new Far4Archive.RawSaveArchive
        {
            Head = 0x3F8,
            RootType = LbpBigProfile.ResTypeBigProfile,
            RootHash = Convert.FromHexString(bprHash),
            RawSaveKey = key
        };
        arc.Entries[bprHash] = bprBytes;
        Far4Archive.WriteRawSaveArchive(arc, bigfartPath);

        var target = Rpcs3PlanetImporter.DetectAvailableProfiles(_tempDir)[0];
        using var http = new HttpClient();
        var result = await Rpcs3PlanetImporter.ImportEarthAsync(
            new PlanetImportRequest(target, synthLvl, "Unit Test Earth", "Nice planet", "TestCreator", CreateBackup: true, AllowWhenRpcs3Running: true),
            http);

        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));

        var updatedArc = Far4Archive.ReadRawSaveArchive(bigfartPath);
        Assert.Equal(3, updatedArc.Entries.Count); // old BPR + new PLN + new BPR
        var updatedBpr = LbpBigProfile.Parse(updatedArc.Entries[Convert.ToHexStringLower(updatedArc.RootHash)]);
        Assert.Single(updatedBpr.Inventory);
        Assert.Equal(LbpBigProfile.InventoryObjectTypeUserPlanet, updatedBpr.Inventory[0].Type);
        Assert.Equal(LbpBigProfile.InventoryObjectSubTypeEarth, updatedBpr.Inventory[0].SubType);
        Assert.Equal("Unit Test Earth", updatedBpr.Inventory[0].UserCreatedDetails?.Name);

        var planContainer = LbpResourceContainer.TryParse(updatedArc.Entries[result.PlanSha1Hex!]);
        Assert.NotNull(planContainer);
        Assert.Equal("PLN", planContainer.ResourceMagic);
    }

    private static byte[] BuildMinimalEarthLevel(int revHead)
    {
        // Minimal LVLb payload containing an earth2 Thing with RENDER_MESH, POS, SCRIPT_NAME, MATERIAL_OVERRIDE.
        var w = new LbpBinaryWriter(0x7);
        w.WriteByte(0xAA);
        w.WriteI32(10); // UID
        w.WriteI32(0);  // parent
        w.WriteI32(0);  // groupHead
        w.WriteI32(0);  // oldEmitter
        w.WriteI16(-1); // createdBy
        w.WriteI16(-1); // changedBy
        w.WriteU32(0);  // planGUID
        w.WriteByte(0); // flags
        w.WriteS32(0x2F); // partsRev
        ulong pf = (1UL << 3) | (1UL << 4) | (1UL << 12) | (1UL << 35);
        w.WriteUleb128(pf);

        // PRenderMesh (ref 2)
        w.WriteI32(2);
        w.WriteResourceDescriptor(new LbpResourceRef(10173, "", LbpResourceContainer.ResTypeMesh), 0x3F8);
        w.WriteI32(0); // boneCount
        w.WriteResourceDescriptor(null, 0x3F8); // anim
        w.WriteF32(0f); w.WriteF32(1f); w.WriteBool(true); w.WriteF32(0f); w.WriteF32(1f);
        w.WriteI32(-1); // editorColor
        w.WriteByte(0); w.WriteBool(false); w.WriteByte(7); w.WriteF32(1f);

        // PPos (ref 3)
        w.WriteI32(3);
        w.WriteI32(0); // thingOfWhichIAmABone
        w.WriteI32(0); // animHash
        w.WriteRawM44([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);

        // PScriptName (ref 4)
        w.WriteI32(4);
        w.WriteString("earth2");

        // PMaterialOverride (ref 5)
        w.WriteI32(5);
        w.WriteI32(0); // 0 overrides
        w.WriteResourceDescriptor(new LbpResourceRef(10173, "", LbpResourceContainer.ResTypeMesh), 0x3F8);

        return LbpResourceContainer.BuildBinaryContainer(
            "LVL", revHead, 0, 0, 0x7, w.ToArray(),
            [new LbpResourceRef(10173, "", LbpResourceContainer.ResTypeMesh)],
            compress: true);
    }
}
