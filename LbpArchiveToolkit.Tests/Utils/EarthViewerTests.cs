using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media.Media3D;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Tests.TestHelpers;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LbpArchiveToolkit.Tests.Utils;

public sealed class EarthViewerTests : IDisposable
{
    private readonly string _tempDir;

    public EarthViewerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_EarthTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void CraterTables_Have82UnitVectorsEach()
    {
        Assert.Equal(82, EarthGeometryHelper.Lbp1Craters.Length);
        Assert.Equal(82, EarthGeometryHelper.Lbp3Craters.Length);

        for (int i = 0; i < 82; i++)
        {
            Assert.InRange(EarthGeometryHelper.Lbp1Craters[i].Length, 0.99, 1.01);
            Assert.InRange(EarthGeometryHelper.Lbp3Craters[i].Length, 0.99, 1.01);
        }
    }

    [Theory]
    [InlineData(EarthProjectionMode.SphericalUInt16, 0, 32768)]
    [InlineData(EarthProjectionMode.SphericalUInt16, 16384, 49152)]
    [InlineData(EarthProjectionMode.SignedInt16, 65000, 1000)]
    [InlineData(EarthProjectionMode.CraterRing, 0, 0)]
    public void LocationToUnitVector_AlwaysReturnsUnitLength(EarthProjectionMode mode, ushort x, ushort y)
    {
        var v = EarthGeometryHelper.LocationToUnitVector(x, y, mode, slotIndex: 5, gameVersion: 2, hasLocation: true, out _);
        Assert.InRange(v.Length, 0.9999, 1.0001);
    }

    [Fact]
    public void ResolveSlotPositions_SeparatesOverlappingSlots()
    {
        var slots = new List<EarthSlotItem>
        {
            new() { Level = new LevelItem { Id = 1, LevelName = "A" }, LocationX = 12345, LocationY = 32000, HasLocation = true, GameVersion = 2 },
            new() { Level = new LevelItem { Id = 2, LevelName = "B" }, LocationX = 12345, LocationY = 32000, HasLocation = true, GameVersion = 2 },
            new() { Level = new LevelItem { Id = 3, LevelName = "C" }, LocationX = 12345, LocationY = 32000, HasLocation = true, GameVersion = 2 }
        };

        var resolved = EarthGeometryHelper.ResolveSlotPositions(slots, EarthProjectionMode.SphericalUInt16, globeRadius: 1.65);

        Assert.Equal(3, resolved.Count);
        for (int i = 0; i < resolved.Count; i++)
        {
            for (int j = i + 1; j < resolved.Count; j++)
            {
                double dist = (resolved[i].BadgeCenter - resolved[j].BadgeCenter).Length;
                Assert.True(dist > 0.1, $"Expected overlapping badges {i} and {j} to be separated, got distance {dist}.");
            }
        }
    }

    [Fact]
    public void BuildSphereMeshData_HasOutwardWinding()
    {
        var mesh = EarthGeometryHelper.BuildSphereMeshData(radius: 2.0, lonSegments: 16, latSegments: 8);

        Assert.Equal(17 * 9, mesh.Positions.Length);
        Assert.Equal(16 * 8 * 6, mesh.TriangleIndices.Length);

        int checkedTris = 0;
        for (int i = 0; i < mesh.TriangleIndices.Length; i += 3)
        {
            var p0 = mesh.Positions[mesh.TriangleIndices[i]];
            var p1 = mesh.Positions[mesh.TriangleIndices[i + 1]];
            var p2 = mesh.Positions[mesh.TriangleIndices[i + 2]];

            var faceNormal = Vector3D.CrossProduct(p1 - p0, p2 - p0);
            if (faceNormal.LengthSquared < 1e-10) continue; // Degenerate pole cap triangle

            var centroid = new Vector3D((p0.X + p1.X + p2.X) / 3.0, (p0.Y + p1.Y + p2.Y) / 3.0, (p0.Z + p1.Z + p2.Z) / 3.0);
            Assert.True(Vector3D.DotProduct(faceNormal, centroid) > 0, $"Triangle {i / 3} has inward winding.");
            checkedTris++;
        }

        Assert.True(checkedTris > 0);
    }

    [Fact]
    public void BuildOrientedQuad_HasOutwardWindingMatchingNormal()
    {
        var normal = new Vector3D(0.3, 0.5, 0.81);
        normal.Normalize();
        EarthGeometryHelper.ComputeTangentBasis(normal, out var right, out var up);

        var quad = EarthGeometryHelper.BuildOrientedQuad(new Point3D(normal.X, normal.Y, normal.Z), normal, right, up, 0.2, 0.2);

        var faceNormal = Vector3D.CrossProduct(quad.Positions[1] - quad.Positions[0], quad.Positions[2] - quad.Positions[0]);
        faceNormal.Normalize();

        Assert.True(Vector3D.DotProduct(faceNormal, normal) > 0.9999);
    }

    [Fact]
    public void OrbitCamera_RoundTripsDirectionAndWrapsAngles()
    {
        var dir = new Vector3D(-0.6, 0.35, -0.72);
        dir.Normalize();

        var (yaw, pitch) = EarthGeometryHelper.VectorToYawPitch(dir);
        var (pos, look, _) = EarthGeometryHelper.BuildOrbitCamera(yaw, pitch, distance: 5.0);

        var actualDir = new Vector3D(pos.X, pos.Y, pos.Z);
        actualDir.Normalize();

        Assert.True(Vector3D.DotProduct(actualDir, dir) > 0.9999);
        Assert.True(Vector3D.DotProduct(look, dir) < -0.9999);

        double delta = EarthGeometryHelper.ShortestAngleDelta(Math.PI - 0.1, -Math.PI + 0.1);
        Assert.InRange(delta, 0.19, 0.21);
    }

    [Fact]
    public void EarthTextureGenerator_ProducesDeterministicOpaqueSeamlessBgra()
    {
        byte[] a = EarthTextureGenerator.GeneratePlanetBgra("CreatorOne", width: 256, height: 128);
        byte[] b = EarthTextureGenerator.GeneratePlanetBgra("CreatorOne", width: 256, height: 128);

        Assert.Equal(256 * 128 * 4, a.Length);
        Assert.Equal(a, b);

        // Verify opaque alpha channel and reasonable seam continuity across lon 0 / 2pi.
        for (int i = 3; i < a.Length; i += 4)
        {
            Assert.Equal(255, a[i]);
        }

        int seamMaxDiff = 0;
        int interiorMaxDiff = 0;
        for (int y = 0; y < 128; y++)
        {
            int left = (y * 256) * 4;
            int right = (y * 256 + 255) * 4;
            int seamDiff = Math.Abs(a[left + 2] - a[right + 2]);
            if (seamDiff > seamMaxDiff) seamMaxDiff = seamDiff;

            for (int x = 0; x < 255; x++)
            {
                int i0 = (y * 256 + x) * 4;
                int i1 = (y * 256 + x + 1) * 4;
                int diff = Math.Abs(a[i0 + 2] - a[i1 + 2]);
                if (diff > interiorMaxDiff) interiorMaxDiff = diff;
            }
        }
        Assert.True(seamMaxDiff <= interiorMaxDiff, $"Texture seam diff ({seamMaxDiff}) exceeded max interior adjacent diff ({interiorMaxDiff}).");
    }

    [Fact]
    public async Task GetCreatorEarthDataAsync_ReadsExtendedColumnsAndPlanetsBlob()
    {
        string dbPath = Path.Combine(_tempDir, "earth_full.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE user (
                    npHandle TEXT PRIMARY KEY,
                    icon BLOB,
                    heartCount INTEGER,
                    lbp1UsedSlots INTEGER,
                    lbp2UsedSlots INTEGER,
                    lbp3UsedSlots INTEGER,
                    locationX INTEGER,
                    locationY INTEGER,
                    planets BLOB,
                    commentsEnabled INTEGER
                );
                CREATE TABLE slot (
                    id INTEGER PRIMARY KEY,
                    npHandle TEXT,
                    name TEXT,
                    game INTEGER,
                    firstPublished INTEGER,
                    playCount INTEGER,
                    completionCount INTEGER,
                    heartCount INTEGER,
                    thumbsup INTEGER,
                    genre TEXT,
                    rootLevel BLOB,
                    icon BLOB,
                    mmpick INTEGER,
                    initiallyLocked INTEGER,
                    isSubLevel INTEGER,
                    shareable INTEGER,
                    locationX INTEGER,
                    locationY INTEGER,
                    background INTEGER,
                    isAdventurePlanet INTEGER,
                    description TEXT
                );
                INSERT INTO user VALUES ('TestCreator', X'01020304', 42, 1, 2, 0, 1234, 5678, X'AABBCCDDEEFF00112233445566778899AABBCCDD', 1);
                INSERT INTO slot VALUES (101, 'TestCreator', 'Main Level', 1, 1700000000000, 500, 100, 50, 20, 'Platform', X'1111111111111111111111111111111111111111', X'00000999', 1, 0, 0, 1, 22222, 33333, 555, 0, 'Hello Earth');
                INSERT INTO slot VALUES (102, 'TestCreator', 'Sub Stage', 2, 1700000000000, 80, 20, 10, 5, 'Puzzle', X'2222222222222222222222222222222222222222', NULL, 0, 1, 1, 1, 44444, 55555, 0, 1, 'Adventure sub');
                """;
            cmd.ExecuteNonQuery();
        }

        using var db = new DatabaseService(dbPath);
        var data = await db.GetCreatorEarthDataAsync("testcreator");

        Assert.True(data.HasUserTable);
        Assert.True(data.HasUserLocationColumns);
        Assert.True(data.HasPlanetsColumn);
        Assert.True(data.HasSlotLocationColumns);
        Assert.Equal("TestCreator", data.User.NpHandle);
        Assert.Equal((ushort)1234, data.User.LocationX);
        Assert.Equal((ushort)5678, data.User.LocationY);
        Assert.Equal("aabbccddeeff00112233445566778899aabbccdd", data.User.PlanetsResourceRef);

        Assert.Equal(2, data.Slots.Count);
        Assert.Equal(101, data.Slots[0].Level.Id);
        Assert.Equal((ushort)22222, data.Slots[0].LocationX);
        Assert.Equal((ushort)33333, data.Slots[0].LocationY);
        Assert.Equal(2, data.Slots[0].GameVersion);
        Assert.True(data.Slots[0].Level.IsMmPick);
        Assert.Equal("Hello Earth", data.Slots[0].Level.Description);

        Assert.Equal(102, data.Slots[1].Level.Id);
        Assert.True(data.Slots[1].IsAdventurePlanet);
        Assert.True(data.Slots[1].Level.IsSubLevel);
        Assert.Equal(3, data.Slots[1].GameVersion);
    }

    [Fact]
    public async Task EarthViewerViewModel_FallsBackToCraterRingWhenCoordsMissingAndFilters()
    {
        string dbPath = Path.Combine(_tempDir, "earth_minimal.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE slot (
                    id INTEGER PRIMARY KEY,
                    npHandle TEXT,
                    name TEXT,
                    game INTEGER,
                    heartCount INTEGER,
                    isSubLevel INTEGER
                );
                INSERT INTO slot VALUES (1, 'MinimalUser', 'Alpha Level', 0, 10, 0);
                INSERT INTO slot VALUES (2, 'MinimalUser', 'Beta Sub', 1, 5, 1);
                """;
            cmd.ExecuteNonQuery();
        }

        using var db = new DatabaseService(dbPath);
        var viewService = new FakeDbTestViewService(db);
        var vm = new EarthViewerViewModel("MinimalUser", viewService);
        try
        {
            await vm.LoadAsync();

            Assert.Equal(2, vm.ProjectionModeIndex); // Auto-fallback to Crater Ring
            Assert.Equal(2, vm.VisibleSlots.Count);

            vm.ShowSubLevels = false;
            Assert.Single(vm.VisibleSlots);
            Assert.Equal("Alpha Level", vm.VisibleSlots[0].Level.LevelName);

            vm.ShowSubLevels = true;
            vm.GameFilterIndex = 2; // LBP2
            Assert.Single(vm.VisibleSlots);
            Assert.Equal("Beta Sub", vm.VisibleSlots[0].Level.LevelName);

            vm.GameFilterIndex = 0;
            vm.FilterText = "alpha";
            Assert.Single(vm.VisibleSlots);
            Assert.Equal(1, vm.VisibleSlots[0].Level.Id);
        }
        finally
        {
            vm.Cleanup();
        }
    }

    [Theory]
    [InlineData(0, 0x00000272, 1)] // Auto on LBP1 planet
    [InlineData(0, 0x000003F8, 2)] // Auto on LBP2 planet
    [InlineData(0, 0x000003F9, 3)] // Auto on LBP3 planet
    [InlineData(1, 0x000003F9, 2)] // Force LBP2
    [InlineData(2, 0x000003F8, 3)] // Force LBP3
    public void ResolveRenderPreferredGame_RespectsAutoLbp2AndLbp3Modes(int modeIndex, int revisionHead, int expectedGame)
    {
        Assert.Equal(expectedGame, EarthViewerViewModel.ResolveRenderPreferredGame(modeIndex, revisionHead));
    }

    private sealed class FakeDbTestViewService(DatabaseService db) : TestViewService
    {
        public override DatabaseService DatabaseService => db;
    }

    [Fact]
    public void BuildOrientedDisc_HasOutwardWindingAndCircularUvs()
    {
        var normal = new Vector3D(0.0, 0.4, 0.9165);
        normal.Normalize();
        EarthGeometryHelper.ComputeTangentBasis(normal, out var right, out var up);
        var center = new Point3D(normal.X * 1.8, normal.Y * 1.8, normal.Z * 1.8);

        var disc = EarthGeometryHelper.BuildOrientedDisc(center, normal, right, up, radius: 0.25, segments: 24);

        Assert.Equal(25, disc.Positions.Count);
        Assert.Equal(24 * 3, disc.TriangleIndices.Count);
        Assert.Equal(new System.Windows.Point(0.5, 0.5), disc.TextureCoordinates[0]);

        for (int i = 0; i < disc.TriangleIndices.Count; i += 3)
        {
            var p0 = disc.Positions[disc.TriangleIndices[i]];
            var p1 = disc.Positions[disc.TriangleIndices[i + 1]];
            var p2 = disc.Positions[disc.TriangleIndices[i + 2]];
            var triN = Vector3D.CrossProduct(p1 - p0, p2 - p0);
            triN.Normalize();
            Assert.True(Vector3D.DotProduct(triN, normal) > 0.9999);
        }

        // Verify rim distance from center.
        for (int i = 1; i < disc.Positions.Count; i++)
        {
            Assert.InRange((disc.Positions[i] - center).Length, 0.2499, 0.2501);
        }
    }

    [Fact]
    public void BuildOrientedScallopedDisc_HasOutwardWindingAndAlternatingRadii()
    {
        var normal = new Vector3D(0.2, 0.3, 0.9327);
        normal.Normalize();
        EarthGeometryHelper.ComputeTangentBasis(normal, out var right, out var up);
        var center = new Point3D(0, 0, 2.0);

        var mesh = EarthGeometryHelper.BuildOrientedScallopedDisc(center, normal, right, up, baseRadius: 0.20, bumpAmplitude: 0.04, lobes: 12);

        double minR = double.MaxValue, maxR = double.MinValue;
        for (int i = 1; i < mesh.Positions.Count; i++)
        {
            double r = (mesh.Positions[i] - center).Length;
            minR = Math.Min(minR, r);
            maxR = Math.Max(maxR, r);
        }

        Assert.InRange(minR, 0.199, 0.201);
        Assert.InRange(maxR, 0.239, 0.241);

        var triN = Vector3D.CrossProduct(
            mesh.Positions[mesh.TriangleIndices[1]] - mesh.Positions[mesh.TriangleIndices[0]],
            mesh.Positions[mesh.TriangleIndices[2]] - mesh.Positions[mesh.TriangleIndices[0]]);
        triN.Normalize();
        Assert.True(Vector3D.DotProduct(triN, normal) > 0.9999);
    }

    [Fact]
    public void LbpResourceContainer_And_PlanetStickerParser_ParseZlibCompressedDecalRun()
    {
        uint stickerGuid = 0x00001234u;
        byte[] sha1Bytes = new byte[20];
        for (int i = 0; i < 20; i++) sha1Bytes[i] = (byte)(0xA0 + i);
        string expectedSha1 = Convert.ToHexStringLower(sha1Bytes);

        // Build payload with noise prefix + 2 consecutive LBP2 decals (v0x3f9, compressionFlags=1).
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            // Leading unrelated bytes
            ms.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x11 });

            // Decal 1: GUID sticker
            WriteUleb128(ms, 0); // resource flags
            ms.WriteByte(2); // GUID flag
            WriteUleb128(ms, stickerGuid);
            WriteFloatBE(ms, 0.5f); WriteFloatBE(ms, 0.5f);
            WriteFloatBE(ms, 0.1f); WriteFloatBE(ms, 0.0f);
            WriteFloatBE(ms, 0.0f); WriteFloatBE(ms, 0.1f);
            WriteUInt16BE(ms, 0xAD55); // colorRgb565 neutral
            ms.WriteByte(0); // DecalType.STICKER
            WriteUInt16BE(ms, 0xFFFF); // metadataIndex
            WriteUInt16BE(ms, 0); // numMetadata (<= 0x3ba only; skipped at 0x3f9)
            ms.SetLength(ms.Length - 2);
            WriteUInt16BE(ms, 0xFFFF); // placedBy
            WriteUleb128(ms, 0); // playModeFrame
            ms.WriteByte(1); // scorchMark = true
            ms.WriteByte(0); // plan descriptor = NONE

            // Decal 2: SHA-1 custom sticker immediately after Decal 1
            WriteUleb128(ms, 0); // resource flags
            ms.WriteByte(1); // HASH flag
            ms.Write(sha1Bytes);
            WriteFloatBE(ms, 0.25f); WriteFloatBE(ms, 0.4f);
            WriteFloatBE(ms, 0.08f); WriteFloatBE(ms, 0.0f);
            WriteFloatBE(ms, 0.0f); WriteFloatBE(ms, 0.08f);
            WriteUInt16BE(ms, 0xFFFF); // colorRgb565
            ms.WriteByte(0); // DecalType.STICKER
            WriteUInt16BE(ms, 0xFFFF); // metadataIndex
            WriteUInt16BE(ms, 0xFFFF); // placedBy
            WriteUleb128(ms, 12); // playModeFrame
            ms.WriteByte(0); // scorchMark = false
            ms.WriteByte(0); // plan descriptor = NONE

            payload = ms.ToArray();
        }

        byte[] lvl = BuildSyntheticLvl(0x000003F9, compFlags: 1, payload,
        [
            new LbpResourceRef(stickerGuid, string.Empty, LbpResourceContainer.ResTypeTexture),
            new LbpResourceRef(0, expectedSha1, LbpResourceContainer.ResTypeTexture),
            new LbpResourceRef(0x00009999u, string.Empty, LbpResourceContainer.ResTypeMesh)
        ]);

        var container = LbpResourceContainer.TryParse(lvl);
        Assert.NotNull(container);
        Assert.Equal("LVL", container!.ResourceMagic);
        Assert.Equal(3, container.Dependencies.Count);

        var parsed = PlanetStickerParser.Parse(container);
        Assert.Equal(2, parsed.Decals.Count);
        Assert.Equal(2, parsed.TextureDependencyCount);
        Assert.Equal(1, parsed.MeshDependencyCount);

        Assert.Equal(stickerGuid, parsed.Decals[0].TextureRef.Guid);
        Assert.Equal(0.5f, parsed.Decals[0].U);
        Assert.True(parsed.Decals[0].ScorchMark);

        Assert.Equal(expectedSha1, parsed.Decals[1].TextureRef.Sha1Hex);
        Assert.Equal(0.25f, parsed.Decals[1].U);
        Assert.False(parsed.Decals[1].ScorchMark);
    }

    [Fact]
    public void PlanetTextureCompositor_UsesHalfExtentsAndWrapsAcrossLongitudeSeam()
    {
        int w = 64, h = 32;
        byte[] baseCanvas = new byte[w * h * 4];
        for (int i = 0; i < baseCanvas.Length; i += 4)
        {
            baseCanvas[i + 0] = 100; // B
            baseCanvas[i + 1] = 100; // G
            baseCanvas[i + 2] = 100; // R
            baseCanvas[i + 3] = 255; // A
        }

        // Solid bright red 4x4 sticker.
        byte[] redSticker = new byte[4 * 4 * 4];
        for (int i = 0; i < redSticker.Length; i += 4)
        {
            redSticker[i + 0] = 0;
            redSticker[i + 1] = 0;
            redSticker[i + 2] = 255;
            redSticker[i + 3] = 255;
        }

        var texRef = new LbpResourceRef(0x1234, string.Empty, LbpResourceContainer.ResTypeTexture);
        var decal = new PlanetDecalInfo(
            texRef,
            U: 0.0f, // Centered directly on the longitude seam!
            V: 0.5f,
            XVecU: 0.1f, // Half-extent = 0.1 -> wraps to [0.9..1.0] and [0.0..0.1]
            XVecV: 0.0f,
            YVecU: 0.0f,
            YVecV: 0.2f,
            ColorRgb565: 0xAD55,
            DecalType: 0,
            ScorchMark: false);

        var cache = new Dictionary<string, DecodedStickerImage>
        {
            [texRef.DisplayKey] = new(redSticker, 4, 4)
        };

        byte[] result = PlanetTextureCompositor.CompositeBgra(baseCanvas, w, h, [decal], cache, out int applied);
        Assert.Equal(1, applied);

        // Both edges (x=0 and x=w-1 at y=h/2) should be painted red.
        int leftIdx = ((h / 2) * w + 0) * 4;
        int rightIdx = ((h / 2) * w + (w - 1)) * 4;
        int midIdx = ((h / 2) * w + (w / 2)) * 4;

        Assert.Equal(255, result[leftIdx + 2]);
        Assert.Equal(255, result[rightIdx + 2]);
        // Center opposite side (u=0.5) must remain untouched.
        Assert.Equal(100, result[midIdx + 2]);
    }

    private static byte[] BuildSyntheticLvl(int revisionHead, byte compFlags, byte[] payload, List<LbpResourceRef> deps)
    {
        byte[] compressedPayload;
        using (var compMs = new MemoryStream())
        {
            using (var z = new System.IO.Compression.ZLibStream(compMs, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                z.Write(payload, 0, payload.Length);
            compressedPayload = compMs.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write("LVLb"u8);
        WriteInt32BE(ms, revisionHead);
        int depOffsetPos = (int)ms.Position;
        WriteInt32BE(ms, 0); // placeholder
        if (revisionHead >= 0x271)
        {
            WriteUInt16BE(ms, 0); // branchId
            WriteUInt16BE(ms, 0); // branchRev
        }
        ms.WriteByte(compFlags);
        ms.WriteByte(1); // isCompressed = true

        // 1 zlib chunk
        WriteUInt16BE(ms, 1); // flag
        WriteUInt16BE(ms, 1); // chunk count
        WriteUInt16BE(ms, (ushort)compressedPayload.Length);
        WriteUInt16BE(ms, (ushort)payload.Length);
        ms.Write(compressedPayload);

        int depTableOffset = (int)ms.Position;
        WriteInt32BE(ms, deps.Count);
        foreach (var dep in deps)
        {
            byte flags = (byte)((dep.Guid != 0 ? 2 : 0) | (!string.IsNullOrEmpty(dep.Sha1Hex) ? 1 : 0));
            ms.WriteByte(flags);
            if (dep.Guid != 0) WriteInt32BE(ms, unchecked((int)dep.Guid));
            if (!string.IsNullOrEmpty(dep.Sha1Hex)) ms.Write(Convert.FromHexString(dep.Sha1Hex));
            WriteInt32BE(ms, dep.ResourceTypeId);
        }

        byte[] bytes = ms.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(depOffsetPos, 4), depTableOffset);
        return bytes;
    }

    private static void WriteInt32BE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt16BE(Stream s, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteFloatBE(Stream s, float value)
    {
        WriteInt32BE(s, BitConverter.SingleToInt32Bits(value));
    }

    private static void WriteUleb128(Stream s, uint value)
    {
        do
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) b |= 0x80;
            s.WriteByte(b);
        } while (value != 0);
    }

    [Fact]
    public void LbpBinaryReader_UnpackNormal24_ReturnsUnitVectors()
    {
        var nZero = LbpBinaryReader.UnpackNormal24(0);
        Assert.InRange(nZero.Z, 0.9999, 1.0001);

        var nNegZ = LbpBinaryReader.UnpackNormal24(1 << 23);
        Assert.InRange(nNegZ.Z, -1.0001, -0.9999);

        var nDiag = LbpBinaryReader.UnpackNormal24(0x200 | (0x100 << 12));
        Assert.InRange(nDiag.Length, 0.9999, 1.0001);
        Assert.True(nDiag.X > 0 && nDiag.Y > 0 && nDiag.Z > 0);
    }

    [Fact]
    public void LbpMeshData_ParsesTriangleStripAndBuildsWpfMesh()
    {
        const int numVerts = 4;
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            // Header (version 0x3f9, compressionFlags = 0 for clean synthetic layout)
            WriteInt32BE(ms, numVerts);
            WriteInt32BE(ms, 4); // numIndices
            WriteInt32BE(ms, 0); // numEdgeIndices
            WriteInt32BE(ms, 2); // numTris
            WriteInt32BE(ms, 2); // streamCount (pos + skin)
            WriteInt32BE(ms, 1); // attributeCount (UV0)
            WriteInt32BE(ms, 0); // morphCount

            // 32 morph names (16 bytes each)
            ms.Write(new byte[32 * 16]);

            // minUV, maxUV, areaScaleFactor (version >= 0x239)
            WriteInt32BE(ms, 2); WriteFloatBE(ms, 0); WriteFloatBE(ms, 0);
            WriteInt32BE(ms, 2); WriteFloatBE(ms, 1); WriteFloatBE(ms, 1);
            WriteFloatBE(ms, 100.0f);

            // Stream offsets (streamCount + 2)
            WriteInt32BE(ms, 0);
            WriteInt32BE(ms, numVerts * 16);
            WriteInt32BE(ms, numVerts * 32);
            WriteInt32BE(ms, numVerts * 32);

            // Stream 0: quad positions + 4-byte bone indices
            float[][] verts = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0]];
            foreach (var v in verts)
            {
                WriteFloatBE(ms, v[0]); WriteFloatBE(ms, v[1]); WriteFloatBE(ms, v[2]);
                WriteInt32BE(ms, 0x000000FF);
            }
            // Stream 1: skinning + packed +Z normal (0x000000)
            for (int i = 0; i < numVerts; i++)
                ms.Write(new byte[16]);

            // Attributes: UV0 (8 bytes per vertex)
            WriteInt32BE(ms, numVerts * 8);
            float[][] uvs = [[0, 1], [1, 1], [0, 0], [1, 0]];
            foreach (var uv in uvs)
            {
                WriteFloatBE(ms, uv[0]); WriteFloatBE(ms, uv[1]);
            }

            // Indices: 4-vert triangle strip (0, 1, 2, 3)
            WriteInt32BE(ms, 8);
            WriteUInt16BE(ms, 0); WriteUInt16BE(ms, 1); WriteUInt16BE(ms, 2); WriteUInt16BE(ms, 3);

            // 1 Primitive referencing material GUID 0x4321
            WriteInt32BE(ms, 1);
            WriteInt32BE(ms, 0); // mat resource flags
            ms.WriteByte(2); WriteInt32BE(ms, 0x4321); // mat GUID
            WriteInt32BE(ms, 0); ms.WriteByte(0); // textureAlternatives = NONE
            WriteInt32BE(ms, 0); // minVert
            WriteInt32BE(ms, 3); // maxVert
            WriteInt32BE(ms, 0); // firstIndex
            WriteInt32BE(ms, 4); // numIndices
            WriteInt32BE(ms, 0); // region

            // 0 bones, 0 mirrorBones, 0 mirrorBoneFlipTypes, 0 mirrorMorphs, primitiveType = TRIANGLE_STRIP (6)
            WriteInt32BE(ms, 0);
            WriteInt32BE(ms, 0);
            WriteInt32BE(ms, 0);
            WriteInt32BE(ms, 0);
            ms.WriteByte(LbpMeshData.PrimitiveTriangleStrip);

            payload = ms.ToArray();
        }

        byte[] msh = BuildSyntheticResource("MSHb", 0x000003F9, compFlags: 0, payload,
            [new LbpResourceRef(0x4321, string.Empty, 7)]);

        var mesh = LbpMeshData.TryParse(msh);
        Assert.NotNull(mesh);
        Assert.True(mesh!.IsStripped);
        Assert.Equal(4, mesh.NumVerts);
        Assert.Single(mesh.Primitives);
        Assert.Equal(0x4321u, mesh.Primitives[0].MaterialRef!.Value.Guid);

        var wpfMesh = mesh.BuildWpfMesh(mesh.Primitives[0]);
        Assert.NotNull(wpfMesh);
        Assert.Equal(6, wpfMesh!.TriangleIndices.Count); // 2 triangles from 4-vert strip
        Assert.Equal(4, wpfMesh.Positions.Count);
    }

    [Fact]
    public void LbpMaterialData_ExtractsPrimaryDiffuseTextureRef()
    {
        uint texGuid = 0x00007777;
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            // version 0x3f9 -> sourceOffsets = 0xA (10)
            WriteInt32BE(ms, 0); // flags
            WriteFloatBE(ms, 0.5f); // alphaTestLevel
            ms.WriteByte(0); // alphaLayer
            ms.WriteByte(0); // alphaMode
            ms.WriteByte(1); // shadowCastMode
            WriteFloatBE(ms, 0.2f); // bumpLevel
            WriteFloatBE(ms, 1.0f); // cosinePower
            WriteFloatBE(ms, 1.0f); // reflectionBlur
            WriteFloatBE(ms, 0.01f); // refractiveIndex

            for (int i = 0; i < 10; i++) WriteInt32BE(ms, 0); // blob offsets
            WriteInt32BE(ms, 4); ms.Write(new byte[] { 1, 2, 3, 4 }); // ps3BinaryCode

            // Texture slot 0 = GUID 0x7777, slots 1..7 = NONE
            WriteInt32BE(ms, 0); ms.WriteByte(2); WriteInt32BE(ms, unchecked((int)texGuid));
            for (int i = 1; i < 8; i++)
            {
                WriteInt32BE(ms, 0); ms.WriteByte(0);
            }

            payload = ms.ToArray();
        }

        byte[] gmt = BuildSyntheticResource("GMTb", 0x000003F9, compFlags: 0, payload,
            [new LbpResourceRef(texGuid, string.Empty, LbpResourceContainer.ResTypeTexture)]);

        var mat = LbpMaterialData.TryParse(gmt);
        Assert.NotNull(mat);
        Assert.NotNull(mat!.PrimaryTextureRef);
        Assert.Equal(texGuid, mat.PrimaryTextureRef!.Value.Guid);
    }

    [Fact]
    public void PlanetDecorationParser_ExtractsAnchoredDecorationRecord()
    {
        uint meshGuid = 0x00008888;
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            ms.Write(new byte[] { 0x11, 0x22, 0x33 }); // noise prefix

            // PRenderMesh (version 0x3f9, uncompressed)
            WriteInt32BE(ms, 0); ms.WriteByte(2); WriteInt32BE(ms, unchecked((int)meshGuid)); // mesh
            WriteInt32BE(ms, 0); // boneThings count = 0
            WriteInt32BE(ms, 0); ms.WriteByte(0); // anim = NONE
            WriteFloatBE(ms, 0.0f); // animPos
            WriteFloatBE(ms, 1.0f); // animSpeed
            ms.WriteByte(1); // animLoop
            WriteFloatBE(ms, 0.0f); // loopStart
            WriteFloatBE(ms, 1.0f); // loopEnd
            WriteInt32BE(ms, -1); // editorColor
            ms.WriteByte(1); // castShadows
            ms.WriteByte(0); // RTTEnable
            ms.WriteByte(3); // visibilityFlags
            WriteFloatBE(ms, 1.0f); // poppetRenderScale

            // Decoration fields: offset identity matrix with translation (0, 1, 0)
            float[] m = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 1, 0, 1];
            foreach (float f in m) WriteFloatBE(ms, f);
            WriteInt32BE(ms, -1); // parentBone
            WriteInt32BE(ms, 42); // parentTriVert
            WriteFloatBE(ms, 0.25f); // baryU
            WriteFloatBE(ms, 0.5f);  // baryV
            WriteFloatBE(ms, 1.25f); // decorationAngle
            WriteInt32BE(ms, -1); // onCostumePiece
            WriteInt32BE(ms, 7);  // earthDecoration
            WriteFloatBE(ms, 1.5f); // decorationScale
            WriteUInt16BE(ms, 0xFFFF); // placedBy
            ms.WriteByte(1); // reversed = true
            WriteInt32BE(ms, 0); // playModeFrame
            WriteInt32BE(ms, 0x5555); // planGUID

            payload = ms.ToArray();
        }

        byte[] lvl = BuildSyntheticLvl(0x000003F9, compFlags: 0, payload,
            [new LbpResourceRef(meshGuid, string.Empty, LbpResourceContainer.ResTypeMesh)]);

        var container = LbpResourceContainer.TryParse(lvl)!;
        var decors = PlanetDecorationParser.Parse(container);

        Assert.Single(decors);
        Assert.Equal(meshGuid, decors[0].MeshRef.Guid);
        Assert.Equal(42, decors[0].ParentTriVert);
        Assert.Equal(7, decors[0].EarthDecoration);
        Assert.Equal(1.25f, decors[0].DecorationAngle);
        Assert.Equal(1.5f, decors[0].DecorationScale);
        Assert.True(decors[0].Reversed);
        Assert.Equal(1.0, decors[0].Offset.OffsetY);
    }

    [Fact]
    public void LbpCommonMeshes_SurfacePlacementTransform_OrientsLocalZAlongNormal()
    {
        var normal = new Vector3D(0.0, 0.6, 0.8);
        normal.Normalize();
        EarthGeometryHelper.ComputeTangentBasis(normal, out var right, out var up);
        var surface = new Point3D(normal.X * 1.65, normal.Y * 1.65, normal.Z * 1.65);

        var t = LbpCommonMeshes.BuildSurfacePlacementTransform(surface, normal, right, up, spinAngleRad: 0.4, uniformScale: 1.0);
        var origin = t.Transform(new Point3D(0, 0, 0));
        var tip = t.Transform(new Point3D(0, 0, 1));
        var actualDir = tip - origin;
        actualDir.Normalize();

        Assert.InRange((origin - surface).Length, 0, 1e-6);
        Assert.True(Vector3D.DotProduct(actualDir, normal) > 0.9999);
    }

    private static byte[] BuildSyntheticResource(string magic4, int revisionHead, byte compFlags, byte[] payload, List<LbpResourceRef> deps)
    {
        byte[] compressedPayload;
        using (var compMs = new MemoryStream())
        {
            using (var z = new System.IO.Compression.ZLibStream(compMs, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                z.Write(payload, 0, payload.Length);
            compressedPayload = compMs.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write(System.Text.Encoding.ASCII.GetBytes(magic4));
        WriteInt32BE(ms, revisionHead);
        int depOffsetPos = (int)ms.Position;
        WriteInt32BE(ms, 0);
        if (revisionHead >= 0x271)
        {
            WriteUInt16BE(ms, 0);
            WriteUInt16BE(ms, 0);
        }
        if (revisionHead >= 0x297)
        {
            ms.WriteByte(compFlags);
        }
        ms.WriteByte(1);

        WriteUInt16BE(ms, 1);
        WriteUInt16BE(ms, 1);
        WriteUInt16BE(ms, (ushort)compressedPayload.Length);
        WriteUInt16BE(ms, (ushort)payload.Length);
        ms.Write(compressedPayload);

        int depTableOffset = (int)ms.Position;
        WriteInt32BE(ms, deps.Count);
        foreach (var dep in deps)
        {
            byte flags = (byte)((dep.Guid != 0 ? 2 : 0) | (!string.IsNullOrEmpty(dep.Sha1Hex) ? 1 : 0));
            ms.WriteByte(flags);
            if (dep.Guid != 0) WriteInt32BE(ms, unchecked((int)dep.Guid));
            if (!string.IsNullOrEmpty(dep.Sha1Hex)) ms.Write(Convert.FromHexString(dep.Sha1Hex));
            WriteInt32BE(ms, dep.ResourceTypeId);
        }

        byte[] bytes = ms.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(depOffsetPos, 4), depTableOffset);
        return bytes;
    }

    [Fact]
    public void PlanetLevelParser_MapsVerifiedEarthAndMoonRegionIds()
    {
        Assert.Equal(0, PlanetLevelParser.MapRegionToLayerIndex(0xE41840BCu));
        Assert.Equal(1, PlanetLevelParser.MapRegionToLayerIndex(0x1B4F77F4u));
        Assert.Equal(2, PlanetLevelParser.MapRegionToLayerIndex(0x1B4F77F8u));
        Assert.Equal(3, PlanetLevelParser.MapRegionToLayerIndex(0x1B4F77FCu));
        Assert.Equal(4, PlanetLevelParser.MapRegionToLayerIndex(0x1B4F7800u));
        Assert.Equal(-1, PlanetLevelParser.MapRegionToLayerIndex(0xF505E7FCu));
        Assert.Equal(-2, PlanetLevelParser.MapRegionToLayerIndex(0xF505E800u));
    }

    [Fact]
    public void PlanetTextureCompositor_WrapsTiledEarth2UvSpace()
    {
        int w = 64, h = 32;
        byte[] baseCanvas = new byte[w * h * 4];
        byte[] greenSticker = new byte[4 * 4 * 4];
        for (int i = 0; i < greenSticker.Length; i += 4)
        {
            greenSticker[i + 0] = 0;
            greenSticker[i + 1] = 220;
            greenSticker[i + 2] = 0;
            greenSticker[i + 3] = 255;
        }

        var texRef = new LbpResourceRef(0x2222, string.Empty, LbpResourceContainer.ResTypeTexture);
        var decal = new PlanetDecalInfo(
            texRef,
            U: 2.5f, // wraps to 0.5
            V: 1.5f, // wraps to 0.5
            XVecU: 0.1f,
            XVecV: 0.0f,
            YVecU: 0.0f,
            YVecV: 0.1f,
            ColorRgb565: 0xAD55,
            DecalType: 0,
            ScorchMark: false);

        var cache = new Dictionary<string, DecodedStickerImage>
        {
            [texRef.DisplayKey] = new(greenSticker, 4, 4)
        };

        byte[] outPx = PlanetTextureCompositor.CompositeBgra(baseCanvas, w, h, [decal], cache, out int applied);
        Assert.Equal(1, applied);

        int mid = ((h / 2) * w + (w / 2)) * 4;
        Assert.Equal(220, outPx[mid + 1]);
    }

    [Fact]
    public void EarthTextureGenerator_AppliesLayerTexturesToElevationBands()
    {
        byte[] oceanBlue = new byte[2 * 2 * 4];
        for (int i = 0; i < oceanBlue.Length; i += 4)
        {
            oceanBlue[i + 0] = 255; oceanBlue[i + 1] = 0; oceanBlue[i + 2] = 0; oceanBlue[i + 3] = 255;
        }

        var layers = new Dictionary<int, DecodedStickerImage>
        {
            [0] = new(oceanBlue, 2, 2)
        };

        byte[] px = EarthTextureGenerator.GeneratePlanetBgra("LayerTest", width: 64, height: 32, layerTextures: layers);
        int pureBlueCount = 0;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i + 0] > 200 && px[i + 2] < 40)
                pureBlueCount++;
        }

        Assert.True(pureBlueCount > 0, "Expected ocean layer 0 pixels to use the provided custom blue texture.");
    }

    [Fact]
    public void LbpMeshData_BoundsRadiusUsesTrueMaxVertexDistance()
    {
        var mesh = new LbpMeshData
        {
            BoundsMin = new Point3D(-10, -10, -10),
            BoundsMax = new Point3D(10, 10, 10),
            MaxVertexRadius = 10.0 // Sphere of radius 10 (NOT cube half-diagonal ~17.32)
        };

        Assert.InRange(mesh.BoundsRadius, 9.999, 10.001);
    }

    [Fact]
    public void PlanetTextureCompositor_TransparentOverlayPreservesClearBackground()
    {
        byte[] redSticker = new byte[2 * 2 * 4];
        for (int i = 0; i < redSticker.Length; i += 4)
        {
            redSticker[i + 0] = 0; redSticker[i + 1] = 0; redSticker[i + 2] = 255; redSticker[i + 3] = 255;
        }

        var texRef = new LbpResourceRef(0x3333, string.Empty, LbpResourceContainer.ResTypeTexture);
        var decal = new PlanetDecalInfo(texRef, 0.5f, 0.5f, 0.1f, 0f, 0f, 0.1f, 0xAD55, 0, false);
        var cache = new Dictionary<string, DecodedStickerImage> { [texRef.DisplayKey] = new(redSticker, 2, 2) };

        var bmp = PlanetTextureCompositor.CompositeStickersTransparentToBitmap(64, 32, [decal], cache, out int applied);
        Assert.Equal(1, applied);

        byte[] px = new byte[64 * 32 * 4];
        bmp.CopyPixels(px, 64 * 4, 0);

        // Corner outside decal stays fully transparent.
        Assert.Equal(0, px[3]);
        // Center inside decal is opaque red.
        int mid = ((16 * 64) + 32) * 4;
        Assert.Equal(255, px[mid + 2]);
        Assert.Equal(255, px[mid + 3]);
    }

    [Fact]
    public void PlanetLevelParser_ParsesRealArchiveFiles_WhenConfigured()
    {
        string? uploadDir = Environment.GetEnvironmentVariable("LBP_REAL_PLANET_DIR");
        if (string.IsNullOrWhiteSpace(uploadDir) || !Directory.Exists(uploadDir)) return;

        var cases = new (string File, int EarthStickers, int EarthDecors, int EarthOverrides, int MoonOverrides)[]
        {
            ("media_1798225567756_7bf828b8.bin", 10, 92, 9, 0),
            ("media_1798225572627_edcec1f2.bin", 26, 70, 8, 2),
            ("media_1798225576519_21b75837.bin", 72, 88, 9, 3)
        };

        foreach (var c in cases)
        {
            string fullPath = Path.Combine(uploadDir, c.File);
            if (!File.Exists(fullPath)) continue;

            var raw = File.ReadAllBytes(fullPath);
            var parsed = PlanetLevelParser.Parse(raw);

            Assert.NotNull(parsed);
            Assert.True(parsed!.UsedExactParse, $"{c.File} should use exact parse.");
            Assert.NotNull(parsed.Earth);
            Assert.Equal(LbpCommonMeshes.EarthMeshGuid, parsed.Earth!.MeshRef!.Value.Guid);
            Assert.Equal(c.EarthStickers, parsed.Earth.Stickers.Count);
            Assert.Equal(c.EarthDecors, parsed.Earth.Decorations.Count);
            Assert.Equal(c.EarthOverrides, parsed.Earth.MaterialOverrides.Count);

            Assert.NotNull(parsed.Moon);
            Assert.Equal(LbpCommonMeshes.MoonMeshGuid, parsed.Moon!.MeshRef!.Value.Guid);
            Assert.Equal(c.MoonOverrides, parsed.Moon.MaterialOverrides.Count);
        }
    }

    [Fact]
    public void PlanetTextureCompositor_WrapsVerticallyAcrossTileSeam()
    {
        int w = 64, h = 64;
        byte[] baseCanvas = new byte[w * h * 4];
        for (int i = 0; i < baseCanvas.Length; i += 4)
        {
            baseCanvas[i + 0] = 80;
            baseCanvas[i + 1] = 80;
            baseCanvas[i + 2] = 80;
            baseCanvas[i + 3] = 255;
        }

        byte[] greenSticker = new byte[4 * 4 * 4];
        for (int i = 0; i < greenSticker.Length; i += 4)
        {
            greenSticker[i + 0] = 0;
            greenSticker[i + 1] = 255;
            greenSticker[i + 2] = 0;
            greenSticker[i + 3] = 255;
        }

        var texRef = new LbpResourceRef(0x4444, string.Empty, LbpResourceContainer.ResTypeTexture);
        var decal = new PlanetDecalInfo(
            texRef,
            U: 0.5f,
            V: 1.0f, // Centered directly on vertical tile seam (wraps to 0.0 -> touches top y=0 and bottom y=h-1)
            XVecU: 0.1f,
            XVecV: 0.0f,
            YVecU: 0.0f,
            YVecV: 0.15f,
            ColorRgb565: 0xAD55,
            DecalType: 0,
            ScorchMark: false);

        var cache = new Dictionary<string, DecodedStickerImage>
        {
            [texRef.DisplayKey] = new(greenSticker, 4, 4)
        };

        byte[] result = PlanetTextureCompositor.CompositeBgra(baseCanvas, w, h, [decal], cache, out int applied);
        Assert.Equal(1, applied);

        int topIdx = (0 * w + (w / 2)) * 4;
        int bottomIdx = ((h - 1) * w + (w / 2)) * 4;
        int midIdx = ((h / 2) * w + (w / 2)) * 4;

        Assert.Equal(255, result[topIdx + 1]);
        Assert.Equal(255, result[bottomIdx + 1]);
        Assert.Equal(80, result[midIdx + 1]);
    }

    [Fact]
    public void PlanetTextureCompositor_TransparentOverlayUsesPremultipliedPbgra32()
    {
        byte[] semiRed = new byte[2 * 2 * 4];
        for (int i = 0; i < semiRed.Length; i += 4)
        {
            semiRed[i + 0] = 0;
            semiRed[i + 1] = 0;
            semiRed[i + 2] = 255;
            semiRed[i + 3] = 128; // ~50% alpha
        }

        var texRef = new LbpResourceRef(0x5555, string.Empty, LbpResourceContainer.ResTypeTexture);
        var decal = new PlanetDecalInfo(texRef, 0.5f, 0.5f, 0.2f, 0f, 0f, 0.2f, 0xAD55, 0, false);
        var cache = new Dictionary<string, DecodedStickerImage> { [texRef.DisplayKey] = new(semiRed, 2, 2) };

        var bmp = PlanetTextureCompositor.CompositeStickersTransparentToBitmap(32, 32, [decal], cache, out int applied);
        Assert.Equal(1, applied);
        Assert.Equal(System.Windows.Media.PixelFormats.Pbgra32, bmp.Format);

        byte[] px = new byte[32 * 32 * 4];
        bmp.CopyPixels(px, 32 * 4, 0);
        int mid = ((16 * 32) + 16) * 4;
        Assert.InRange(px[mid + 3], 125, 131);
        // Premultiplied red channel should be ~half of 255 (<= alpha).
        Assert.True(px[mid + 2] <= px[mid + 3]);
        Assert.InRange(px[mid + 2], 120, 131);
    }

    [Fact]
    public void LbpMeshData_DecodesLastUvChannelAndIgnoresUnreferencedVerticesInBounds()
    {
        // 4 verts: 0..2 form a triangle centered at origin; vertex 3 is an unreferenced outlier at (999, 999, 999).
        const int numVerts = 4;
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            WriteInt32BE(ms, numVerts);
            WriteInt32BE(ms, 3); // numIndices
            WriteInt32BE(ms, 0); // numEdgeIndices
            WriteInt32BE(ms, 1); // numTris
            WriteInt32BE(ms, 2); // streamCount
            WriteInt32BE(ms, 2); // attributeCount (UV0 + decal UV1)
            WriteInt32BE(ms, 0); // morphCount
            ms.Write(new byte[32 * 16]);
            WriteInt32BE(ms, 2); WriteFloatBE(ms, 0); WriteFloatBE(ms, 0);
            WriteInt32BE(ms, 2); WriteFloatBE(ms, 1); WriteFloatBE(ms, 1);
            WriteFloatBE(ms, 100.0f);
            WriteInt32BE(ms, 0);
            WriteInt32BE(ms, numVerts * 16);
            WriteInt32BE(ms, numVerts * 32);
            WriteInt32BE(ms, numVerts * 32);

            float[][] verts = [[-1, 0, 0], [1, 0, 0], [0, 1, 0], [999, 999, 999]];
            foreach (var v in verts)
            {
                WriteFloatBE(ms, v[0]); WriteFloatBE(ms, v[1]); WriteFloatBE(ms, v[2]);
                WriteInt32BE(ms, 0x000000FF);
            }
            for (int i = 0; i < numVerts; i++) ms.Write(new byte[16]);

            // Attributes: UV0 = (0.1, 0.2), UV1 (decal) = (0.75, 0.85)
            WriteInt32BE(ms, numVerts * 16);
            for (int i = 0; i < numVerts; i++)
            {
                WriteFloatBE(ms, 0.1f); WriteFloatBE(ms, 0.2f);
                WriteFloatBE(ms, 0.75f); WriteFloatBE(ms, 0.85f);
            }

            WriteInt32BE(ms, 6);
            WriteUInt16BE(ms, 0); WriteUInt16BE(ms, 1); WriteUInt16BE(ms, 2);

            WriteInt32BE(ms, 1);
            WriteInt32BE(ms, 0); ms.WriteByte(0); // mat = NONE
            WriteInt32BE(ms, 0); ms.WriteByte(0); // textureAlternatives = NONE
            WriteInt32BE(ms, 0); WriteInt32BE(ms, 2);
            WriteInt32BE(ms, 0); WriteInt32BE(ms, 3);
            WriteInt32BE(ms, 0);

            WriteInt32BE(ms, 0); WriteInt32BE(ms, 0); WriteInt32BE(ms, 0); WriteInt32BE(ms, 0);
            ms.WriteByte(LbpMeshData.PrimitiveTriangles);

            payload = ms.ToArray();
        }

        byte[] msh = BuildSyntheticResource("MSHb", 0x000003F9, compFlags: 0, payload, []);
        var mesh = LbpMeshData.TryParse(msh);
        Assert.NotNull(mesh);

        // Outlier vertex 3 must not pollute bounds.
        Assert.InRange(mesh!.BoundsMax.X, 0.99, 1.01);
        Assert.InRange(mesh.BoundsMax.Y, 0.99, 1.01);

        // UV0 vs decal UV channel (attributeCount - 1)
        var uv0Mesh = mesh.BuildWpfMesh(mesh.Primitives[0], useDecalUv: false)!;
        var decalMesh = mesh.BuildWpfMesh(mesh.Primitives[0], useDecalUv: true)!;
        Assert.InRange(uv0Mesh.TextureCoordinates[0].X, 0.09, 0.11);
        Assert.InRange(decalMesh.TextureCoordinates[0].X, 0.74, 0.76);
        Assert.InRange(decalMesh.TextureCoordinates[0].Y, 0.84, 0.86);

        // BuildStickerOverlayGroup must use DecalGeometry UVs.
        var asset = new LbpCommonMeshes.LoadedLbpMeshAsset(
            [new LbpCommonMeshes.LoadedMeshPrimitive(uv0Mesh, decalMesh, null)],
            mesh.BoundsCenter,
            mesh.BoundsRadius,
            mesh.Bones);
        var atlas = System.Windows.Media.Imaging.BitmapSource.Create(
            2, 2, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null, new byte[16], 8);
        atlas.Freeze();
        var overlay = LbpCommonMeshes.BuildStickerOverlayGroup(asset, atlas, targetRadius: 1.65, normalLiftWorldUnits: 0.01);
        var overlayGeom = (MeshGeometry3D)((GeometryModel3D)overlay.Children[0]).Geometry;
        Assert.InRange(overlayGeom.TextureCoordinates[0].X, 0.74, 0.76);
    }

    [Fact]
    public void LbpCommonMeshes_SampleSurfaceRadius_HitsTransformedTriangle()
    {
        var geom = new MeshGeometry3D();
        geom.Positions.Add(new Point3D(-10, -10, 50));
        geom.Positions.Add(new Point3D(10, -10, 50));
        geom.Positions.Add(new Point3D(0, 10, 50));
        geom.TriangleIndices.Add(0);
        geom.TriangleIndices.Add(1);
        geom.TriangleIndices.Add(2);
        geom.Freeze();

        var asset = new LbpCommonMeshes.LoadedLbpMeshAsset(
            [new LbpCommonMeshes.LoadedMeshPrimitive(geom, geom, null)],
            new Point3D(0, 0, 0),
            BoundsRadius: 100.0,
            []);

        // With targetRadius = 2.0 and BoundsRadius = 100.0 (scale = 0.02), z=50 maps to z=1.0.
        double hitR = LbpCommonMeshes.SampleSurfaceRadius(asset, new Vector3D(0, 0, 1), targetRadius: 2.0);
        Assert.InRange(hitR, 0.999, 1.001);

        // Missing ray falls back to targetRadius.
        double missR = LbpCommonMeshes.SampleSurfaceRadius(asset, new Vector3D(0, 0, -1), targetRadius: 2.0);
        Assert.InRange(missR, 1.999, 2.001);
    }

    [Fact]
    public void EarthGeometryHelper_SphericalUInt16_MapsColatitudeYAndSentinel()
    {
        var north = EarthGeometryHelper.LocationToUnitVector(0, 0, EarthProjectionMode.SphericalUInt16, 0, 2, true, out _);
        var equator = EarthGeometryHelper.LocationToUnitVector(0, 16384, EarthProjectionMode.SphericalUInt16, 0, 2, true, out _);
        var south = EarthGeometryHelper.LocationToUnitVector(0, 32767, EarthProjectionMode.SphericalUInt16, 0, 2, true, out _);
        var sentinel = EarthGeometryHelper.LocationToUnitVector(0, 34000, EarthProjectionMode.SphericalUInt16, 3, 1, true, out bool usedFallback);

        Assert.True(north.Y > 0.99);
        Assert.InRange(equator.Y, -0.01, 0.01);
        Assert.True(equator.Z < -0.99); // lon=0 faces -Z to align with LBP's earth2 mesh
        Assert.True(south.Y < -0.99);
        Assert.True(usedFallback);
        Assert.True(Vector3D.DotProduct(sentinel, EarthGeometryHelper.GetCraterNormal(3, 1)) > 0.9999);
    }

    [Fact]
    public void LbpCommonMeshes_SurfacePlacementTransform_LocalNegYOutward()
    {
        var normal = new Vector3D(0.3, 0.6, -0.74);
        normal.Normalize();
        EarthGeometryHelper.ComputeTangentBasis(normal, out var right, out var up);
        var surface = new Point3D(normal.X * 1.65, normal.Y * 1.65, normal.Z * 1.65);

        var t = LbpCommonMeshes.BuildSurfacePlacementTransform(
            surface, normal, right, up, spinAngleRad: 0.25, uniformScale: 1.0, localNegYOutward: true);
        var origin = t.Transform(new Point3D(0, 0, 0));
        var negYTip = t.Transform(new Point3D(0, -1, 0));
        var actualDir = negYTip - origin;
        actualDir.Normalize();

        Assert.InRange((origin - surface).Length, 0, 1e-6);
        Assert.True(Vector3D.DotProduct(actualDir, normal) > 0.9999);
    }

    [Fact]
    public void LbpCommonMeshes_BuildDecorationMatrix_IgnoresDecorInvSkinPoseAndAppliesParentBonePose()
    {
        // Case 1: decoration's own root bone InvSkinPoseMatrix (e.g., export rotation/scale on rabbit_ear.mol)
        // must NOT be applied on top of d.Info.Offset.
        var geom1 = new MeshGeometry3D();
        geom1.Positions.Add(new Point3D(0, 10, 0));
        geom1.Positions.Add(new Point3D(0, -100, 0));
        geom1.Freeze();

        var bogusInvSkin = Matrix3D.Identity;
        bogusInvSkin.Scale(new Vector3D(4, 4, 4));
        bogusInvSkin.Rotate(new Quaternion(new Vector3D(1, 0, 0), 90));
        var rootBone = new LbpMeshBone("root", -1, Matrix3D.Identity, bogusInvSkin);
        var asset1 = new LbpCommonMeshes.LoadedLbpMeshAsset(
            [new LbpCommonMeshes.LoadedMeshPrimitive(geom1, geom1, null)],
            new Point3D(0, -45, 0),
            55,
            [rootBone]);

        var offset = Matrix3D.Identity;
        offset.Translate(new Vector3D(0, 1576, -54));

        var m1 = LbpCommonMeshes.BuildDecorationMatrix(asset1, offset);
        Assert.Equal(offset, m1);

        // Case 2: vertices with Y < 0 are NOT artificially ground-shifted; offset is preserved verbatim when parent pose is identity.
        var geom2 = new MeshGeometry3D();
        geom2.Positions.Add(new Point3D(0, -80, 0));
        geom2.Positions.Add(new Point3D(0, -160, 0));
        geom2.Freeze();
        var asset2 = new LbpCommonMeshes.LoadedLbpMeshAsset(
            [new LbpCommonMeshes.LoadedMeshPrimitive(geom2, geom2, null)],
            new Point3D(0, -120, 0),
            40,
            []);

        var m2 = LbpCommonMeshes.BuildDecorationMatrix(asset2, offset, Matrix3D.Identity);
        Assert.Equal(offset, m2);

        // Case 3: parentBoneLocalPose (e.g. cloth_earth_land / cloth_earth_sea diag(1.01516, 1.03972, 1.0))
        // is post-multiplied into earth2's root-locator space.
        var parentPose = new Matrix3D(
            1.01516, 0, 0, 0,
            0, 1.03972, 0, 0,
            0, 0, 1.0, 0,
            0, 0, 0, 1);
        var m3 = LbpCommonMeshes.BuildDecorationMatrix(asset1, offset, parentPose);
        var transformedOrigin = m3.Transform(new Point3D(0, 0, 0));
        Assert.InRange(transformedOrigin.Y, 1576 * 1.03972 - 1e-3, 1576 * 1.03972 + 1e-3);
        Assert.InRange(transformedOrigin.Z, -54.001, -53.999);
    }

    [Fact]
    public void LbpMeshData_ParsesLbp1FourByteMirrorFlipTypesAndPreservesBonesAndStrip()
    {
        const int numVerts = 4;
        byte[] payload;
        using (var ms = new MemoryStream())
        {
            // LBP1 MSHb header (v0x239, compFlags = 0) matching cloth_earth.mol
            WriteInt32BE(ms, numVerts);
            WriteInt32BE(ms, 4); // numIndices
            WriteInt32BE(ms, 0); // numEdgeIndices
            WriteInt32BE(ms, 2); // numTris
            WriteInt32BE(ms, 2); // streamCount
            WriteInt32BE(ms, 1); // attributeCount
            WriteInt32BE(ms, 0); // morphCount
            ms.Write(new byte[32 * 16]);

            // minUV, maxUV, areaScaleFactor (v >= 0x239)
            WriteInt32BE(ms, 2); WriteFloatBE(ms, 0); WriteFloatBE(ms, 0);
            WriteInt32BE(ms, 2); WriteFloatBE(ms, 1); WriteFloatBE(ms, 1);
            WriteFloatBE(ms, 500.0f);

            WriteInt32BE(ms, 0);
            WriteInt32BE(ms, numVerts * 16);
            WriteInt32BE(ms, numVerts * 32);
            WriteInt32BE(ms, numVerts * 32);

            float[][] verts = [[0, 0, 0], [1, 0, 0], [0, 1, 0], [1, 1, 0]];
            foreach (var v in verts)
            {
                WriteFloatBE(ms, v[0]); WriteFloatBE(ms, v[1]); WriteFloatBE(ms, v[2]);
                WriteInt32BE(ms, 0x000000FF);
            }
            for (int i = 0; i < numVerts; i++) ms.Write(new byte[16]);

            WriteInt32BE(ms, numVerts * 8);
            for (int i = 0; i < numVerts; i++) { WriteFloatBE(ms, 0); WriteFloatBE(ms, 0); }

            WriteInt32BE(ms, 8);
            WriteUInt16BE(ms, 0); WriteUInt16BE(ms, 1); WriteUInt16BE(ms, 2); WriteUInt16BE(ms, 3);

            // 1 Primitive
            WriteInt32BE(ms, 1);
            WriteInt32BE(ms, 0); ms.WriteByte(0); // mat = NONE
            WriteInt32BE(ms, 0); ms.WriteByte(0); // textureAlternatives = NONE
            WriteInt32BE(ms, 0); WriteInt32BE(ms, 3);
            WriteInt32BE(ms, 0); WriteInt32BE(ms, 4);
            WriteInt32BE(ms, 0);

            // 3 Bones matching cloth_earth.mol hierarchy
            string[] boneNames = ["cloth_earth_master_dummy", "cloth_earth_land", "cloth_earth_sea"];
            int[] parents = [-1, 0, 0];
            float[] ident = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            WriteInt32BE(ms, 3);
            for (int b = 0; b < 3; b++)
            {
                byte[] nameBuf = new byte[32];
                var ascii = System.Text.Encoding.ASCII.GetBytes(boneNames[b]);
                Array.Copy(ascii, nameBuf, ascii.Length);
                ms.Write(nameBuf);
                WriteInt32BE(ms, 0); // flags
                WriteInt32BE(ms, b + 1); // animHash
                WriteInt32BE(ms, parents[b]); // parent
                WriteInt32BE(ms, b == 0 ? 2 : -1); // firstChild
                WriteInt32BE(ms, b == 2 ? 1 : -1); // nextSibling
                foreach (float f in ident) WriteFloatBE(ms, f); // skinPose
                foreach (float f in ident) WriteFloatBE(ms, f); // invSkinPose
                ms.Write(new byte[32]); // obbMin, obbMax
                WriteInt32BE(ms, 0); // shapeVerts
                WriteInt32BE(ms, 0); // shapeInfos
                WriteFloatBE(ms, 0); WriteFloatBE(ms, 0); // shapeMinZ, shapeMaxZ
                ms.Write(new byte[48]); // boundBoxMin, boundBoxMax, boundSphere
            }

            // mirrorBones: short[3]
            WriteInt32BE(ms, 3);
            WriteUInt16BE(ms, 0); WriteUInt16BE(ms, 1); WriteUInt16BE(ms, 2);

            // mirrorBoneFlipTypes: 3 x 4-byte int32 (LBP1 uncompressed FlipType.MAX = 4)
            WriteInt32BE(ms, 3);
            WriteInt32BE(ms, 4); WriteInt32BE(ms, 4); WriteInt32BE(ms, 4);

            // mirrorMorphs: short[0]
            WriteInt32BE(ms, 0);

            // primitiveType = TRIANGLE_STRIP (6)
            ms.WriteByte(LbpMeshData.PrimitiveTriangleStrip);
            // Trailing softbody count = 0
            WriteInt32BE(ms, 0);

            payload = ms.ToArray();
        }

        byte[] msh = BuildSyntheticResource("MSHb", 0x00000239, compFlags: 0, payload, []);
        var mesh = LbpMeshData.TryParse(msh);

        Assert.NotNull(mesh);
        Assert.Equal(3, mesh!.Bones.Length);
        Assert.Equal("cloth_earth_master_dummy", mesh.Bones[0].Name);
        Assert.Equal("cloth_earth_land", mesh.Bones[1].Name);
        Assert.Equal("cloth_earth_sea", mesh.Bones[2].Name);
        Assert.True(mesh.IsStripped);

        var wpf = mesh.BuildWpfMesh(mesh.Primitives[0]);
        Assert.NotNull(wpf);
        Assert.Equal(6, wpf!.TriangleIndices.Count);
    }

    [Fact]
    public void LbpMeshData_ApplySkinning_TransformsZUpBindSpaceToYUpSphereAndRotatesNormals()
    {
        // Match cloth_earth.mol's 3ds Max Z-up ~0.7116-scale bind pose and non-uniform land bone squash.
        var invSkin0 = new Matrix3D(
            1.4052, 0, 0, 0,
            0, 0, -1.4052, 0,
            0, 1.4052, 0, 0,
            -0.6234, -3.6460, -56.4497, 1);
        var skin0 = invSkin0;
        skin0.Invert();

        var localPose1 = new Matrix3D(
            1.01516, 0, 0, 0,
            0, 1.03972, 0, 0,
            0, 0, 1.0, 0,
            0, 0, 0, 1);
        var invLocal1 = localPose1;
        invLocal1.Invert();
        // invSkin1 * localPose1 == invSkin0
        var invSkin1 = Matrix3D.Multiply(invSkin0, invLocal1);
        var skin1 = invSkin1;
        skin1.Invert();

        // Symmetric 4-point cardinal shell in 3ds Max bind space (+Z/-Z/+X/-X = 1193.7 around bind origin), weighted 100% to bone 1.
        var bindOrigin = skin0.Transform(new Point3D(0, 0, 0));
        var northBind = new Point3D(bindOrigin.X, bindOrigin.Y, bindOrigin.Z + 1193.7);
        var southBind = new Point3D(bindOrigin.X, bindOrigin.Y, bindOrigin.Z - 1193.7);
        var eastBind = new Point3D(bindOrigin.X + 1193.7, bindOrigin.Y, bindOrigin.Z);
        var westBind = new Point3D(bindOrigin.X - 1193.7, bindOrigin.Y, bindOrigin.Z);

        byte[] skinStream = new byte[4 * 16];
        for (int i = 0; i < 4; i++)
        {
            skinStream[i * 16 + 2] = 0xFF; // rw0 = 1.0
            skinStream[i * 16 + 3] = 1;    // joint 0 = bone 1 (cloth_earth_land)
        }

        var rawMesh = new LbpMeshData
        {
            NumVerts = 4,
            NumIndices = 6,
            AttributeCount = 1,
            PrimitiveType = LbpMeshData.PrimitiveTriangles,
            Positions = [northBind, southBind, eastBind, westBind],
            Normals = [new Vector3D(0, 0, 1), new Vector3D(0, 0, -1), new Vector3D(1, 0, 0), new Vector3D(-1, 0, 0)],
            Uv0 = [new(0, 0), new(0, 1), new(1, 0), new(1, 1)],
            UvDecal = [new(0, 0), new(0, 1), new(1, 0), new(1, 1)],
            RawIndices = [0, 1, 2, 0, 3, 1],
            SkinStream = skinStream,
            Primitives = [new LbpMeshPrimitive(null, 0, 3, 0, 6, 0)],
            Bones =
            [
                new LbpMeshBone("cloth_earth_master_dummy", -1, skin0, invSkin0),
                new LbpMeshBone("cloth_earth_land", 0, skin1, invSkin1)
            ],
            BoundsMin = new Point3D(-1193.3, -40.2, -1191.1),
            BoundsMax = new Point3D(1194.1, -40.2, 1196.3),
            MaxVertexRadius = 1193.7
        };

        var skinned = rawMesh.ApplySkinning([Matrix3D.Identity, localPose1]);

        // North pole in 3ds Max (+Z) becomes LBP north pole (+Y) at radius ~1677.4!
        Assert.InRange(skinned.Positions[0].X, -0.05, 0.05);
        Assert.InRange(skinned.Positions[0].Y, 1677.0, 1677.8);
        Assert.InRange(skinned.Positions[0].Z, -0.05, 0.05);

        // Normal (0, 0, +1) rotates to (0, +1, 0).
        Assert.InRange(skinned.Normals[0].Y, 0.999, 1.001);
        Assert.InRange(skinned.BoundsRadius, 1677.0, 1677.8);
    }

    [Fact]
    public void LbpCommonMeshes_MapDefaultPlanetMaterialToRegion_MapsLbp1ClothEarthMaterials()
    {
        Assert.Equal(PlanetLevelParser.EarthLayer0OceanRegion, LbpCommonMeshes.MapDefaultPlanetMaterialToRegion(15758u));
        Assert.Equal(PlanetLevelParser.EarthLayer1Region, LbpCommonMeshes.MapDefaultPlanetMaterialToRegion(15760u));
        Assert.Equal(0u, LbpCommonMeshes.MapDefaultPlanetMaterialToRegion(15762u)); // cloth_earth_stitching.gmat
        Assert.Equal(PlanetLevelParser.EarthLayer2Region, LbpCommonMeshes.MapDefaultPlanetMaterialToRegion(15764u));
        Assert.Equal(PlanetLevelParser.EarthLayer3Region, LbpCommonMeshes.MapDefaultPlanetMaterialToRegion(15766u));
        Assert.Equal(PlanetLevelParser.EarthLayer4Region, LbpCommonMeshes.MapDefaultPlanetMaterialToRegion(15768u));
        Assert.Equal(0u, LbpCommonMeshes.MapDefaultPlanetMaterialToRegion(99999u));
    }

    [Fact]
    public void PlanetLevelParser_ExtractsEarthEditorColor_FromSamplePlanets()
    {
        string? workspaceDir = FindSamplePlanetsDirectory();
        if (workspaceDir == null) return;

        string imaPath = Path.Combine(workspaceDir, "ima_taka_planet_20ebf65d.bin");
        if (File.Exists(imaPath))
        {
            var ima = PlanetLevelParser.Parse(File.ReadAllBytes(imaPath));
            Assert.NotNull(ima?.Earth);
            Assert.Equal(unchecked((int)0xFF272B40u), ima!.Earth!.EditorColor);
        }

        string chPath = Path.Combine(workspaceDir, "CH7MY_planet_784ffee0.bin");
        if (File.Exists(chPath))
        {
            var ch = PlanetLevelParser.Parse(File.ReadAllBytes(chPath));
            Assert.NotNull(ch?.Earth);
            Assert.Equal(unchecked((int)0xFF000000u), ch!.Earth!.EditorColor);
        }
    }

    [Fact]
    public void PlanetLevelParser_PreservesNullStitchingOverrides_OnImaTakaAndAbsenceOnCh7my()
    {
        string? workspaceDir = FindSamplePlanetsDirectory();
        if (workspaceDir == null) return;

        uint[] stitchRegions = [0xD9E6B274u, 0xD9E6B278u, 0xD9E6B27Cu, 0xD9E6B280u];

        string imaPath = Path.Combine(workspaceDir, "ima_taka_planet_20ebf65d.bin");
        if (File.Exists(imaPath))
        {
            var ima = PlanetLevelParser.Parse(File.ReadAllBytes(imaPath));
            Assert.NotNull(ima?.Earth);
            foreach (uint rid in stitchRegions)
            {
                Assert.True(ima!.Earth!.OverridesByRegion.TryGetValue(rid, out var ov), $"Expected stitching override 0x{rid:X8} on ima_taka.");
                Assert.Null(ov.MaterialRef);
                Assert.Null(ov.MaterialPlanRef);
            }
        }

        string chPath = Path.Combine(workspaceDir, "CH7MY_planet_784ffee0.bin");
        if (File.Exists(chPath))
        {
            var ch = PlanetLevelParser.Parse(File.ReadAllBytes(chPath));
            Assert.NotNull(ch?.Earth);
            foreach (uint rid in stitchRegions)
                Assert.False(ch!.Earth!.OverridesByRegion.ContainsKey(rid));
        }
    }

    [Fact]
    public void PlanetLevelParser_ExtractsBoneLocalPosesAndUniformDecorationScales_FromSamplePlanets()
    {
        string? workspaceDir = FindSamplePlanetsDirectory();
        if (workspaceDir == null) return;

        string[] sampleFiles =
        [
            "I6v6I_planet_f90ca502.bin",
            "ILoveI6v6I_planet_4a410766.bin",
            "ima_taka_planet_20ebf65d.bin"
        ];

        var dummyGeom = new MeshGeometry3D();
        dummyGeom.Positions.Add(new Point3D(0, 0, 0));
        dummyGeom.Freeze();
        var dummyAsset = new LbpCommonMeshes.LoadedLbpMeshAsset(
            [new LbpCommonMeshes.LoadedMeshPrimitive(dummyGeom, dummyGeom, null)],
            new Point3D(0, 0, 0),
            1.0,
            []);

        int verifiedFiles = 0;
        foreach (string fileName in sampleFiles)
        {
            string path = Path.Combine(workspaceDir, fileName);
            if (!File.Exists(path)) continue;
            verifiedFiles++;

            var parsed = PlanetLevelParser.Parse(File.ReadAllBytes(path));
            Assert.NotNull(parsed);
            Assert.True(parsed!.UsedExactParse, $"Expected exact parse for {fileName}.");
            Assert.NotNull(parsed.Earth);
            Assert.NotNull(parsed.Earth!.BoneLocalPoses);
            Assert.Equal(3, parsed.Earth.BoneLocalPoses!.Count);

            var p0 = parsed.Earth.BoneLocalPoses[0];
            Assert.InRange(p0.M11, 0.999, 1.001);
            Assert.InRange(p0.M22, 0.999, 1.001);
            Assert.InRange(p0.M33, 0.999, 1.001);

            for (int bi = 1; bi <= 2; bi++)
            {
                var pb = parsed.Earth.BoneLocalPoses[bi];
                Assert.InRange(pb.M11, 1.014, 1.016);
                Assert.InRange(pb.M22, 1.039, 1.041);
                Assert.InRange(pb.M33, 0.999, 1.001);
            }

            Assert.NotEmpty(parsed.Earth.Decorations);
            foreach (var dec in parsed.Earth.Decorations)
            {
                Assert.InRange(dec.ParentBone, 0, parsed.Earth.BoneLocalPoses.Count - 1);
                var m = LbpCommonMeshes.BuildDecorationMatrix(dummyAsset, dec.Offset, parsed.Earth.BoneLocalPoses[dec.ParentBone]);
                double lenX = new Vector3D(m.M11, m.M12, m.M13).Length;
                double lenY = new Vector3D(m.M21, m.M22, m.M23).Length;
                double lenZ = new Vector3D(m.M31, m.M32, m.M33).Length;
                double maxAxis = Math.Max(lenX, Math.Max(lenY, lenZ));
                double minAxis = Math.Min(lenX, Math.Min(lenY, lenZ));
                Assert.True(maxAxis - minAxis < 1e-3,
                    $"{fileName} mesh {dec.MeshRef.Guid}: expected uniform 3D decoration basis after parentBone pose, got ({lenX:F5}, {lenY:F5}, {lenZ:F5}).");
            }
        }

        Assert.Equal(3, verifiedFiles);
    }

    [Fact]
    public void PlanetLevelParser_ExtractsBackdropPlanAndLighting_FromSamplePlanets()
    {
        string? workspaceDir = FindSamplePlanetsDirectory();
        if (workspaceDir == null) return;

        var i6 = PlanetLevelParser.Parse(File.ReadAllBytes(Path.Combine(workspaceDir, "I6v6I_planet_f90ca502.bin")));
        Assert.NotNull(i6?.Backdrop);
        Assert.Equal(102704u, i6!.Backdrop!.BackdropPlanRef?.Guid);
        Assert.NotNull(i6.Backdrop.MainSettings);
        Assert.InRange(i6.Backdrop.MainSettings!.SunColor.R, 0.99f, 1.01f);
        Assert.InRange(i6.Backdrop.MainSettings.AmbientColor.B, 0.39f, 0.41f);
        Assert.Single(i6.Backdrop.Presets);

        var ilove = PlanetLevelParser.Parse(File.ReadAllBytes(Path.Combine(workspaceDir, "ILoveI6v6I_planet_4a410766.bin")));
        Assert.NotNull(ilove?.Backdrop);
        Assert.Equal(105587u, ilove!.Backdrop!.BackdropPlanRef?.Guid);
        Assert.NotNull(ilove.Backdrop.MainSettings);
        Assert.InRange(ilove.Backdrop.MainSettings!.SunColor.R, 0.90f, 0.92f);
        Assert.InRange(ilove.Backdrop.MainSettings.SunMultiplier, 1.34f, 1.36f);
        Assert.InRange(ilove.Backdrop.MainSettings.FogColor.B, 0.92f, 0.94f);
        Assert.Single(ilove.Backdrop.Presets);

        var ima = PlanetLevelParser.Parse(File.ReadAllBytes(Path.Combine(workspaceDir, "ima_taka_planet_20ebf65d.bin")));
        Assert.NotNull(ima?.Backdrop);
        Assert.Equal(102704u, ima!.Backdrop!.BackdropPlanRef?.Guid);
        Assert.NotNull(ima.Backdrop.MainSettings);
        Assert.Single(ima.Backdrop.Presets);
    }

    [Theory]
    [InlineData(320, 176, 72, 0, 176)]
    [InlineData(120, 200, 0, 40, 120)]
    [InlineData(256, 256, 0, 0, 256)]
    [InlineData(0, 100, 0, 0, 0)]
    public void ComputeCenteredSquareCrop_CentersAlongLongAxis(int w, int h, int expX, int expY, int expSize)
    {
        var (x, y, size) = EarthGeometryHelper.ComputeCenteredSquareCrop(w, h);
        Assert.Equal(expX, x);
        Assert.Equal(expY, y);
        Assert.Equal(expSize, size);
    }

    [Fact]
    public void BuildOrientedSlab_HasOutwardWindingOnAllSixFaces()
    {
        var slab = EarthGeometryHelper.BuildOrientedSlab(
            new Point3D(0, 0, 0),
            new Vector3D(0, 0, 1),
            new Vector3D(1, 0, 0),
            new Vector3D(0, 1, 0),
            halfWidth: 0.4,
            halfHeight: 0.45,
            halfThickness: 0.02);

        Assert.Equal(24, slab.Positions.Count);
        Assert.Equal(36, slab.TriangleIndices.Count);

        for (int i = 0; i < slab.TriangleIndices.Count; i += 3)
        {
            var p0 = slab.Positions[slab.TriangleIndices[i]];
            var p1 = slab.Positions[slab.TriangleIndices[i + 1]];
            var p2 = slab.Positions[slab.TriangleIndices[i + 2]];
            var faceNormal = Vector3D.CrossProduct(p1 - p0, p2 - p0);
            var centroid = new Vector3D((p0.X + p1.X + p2.X) / 3.0, (p0.Y + p1.Y + p2.Y) / 3.0, (p0.Z + p1.Z + p2.Z) / 3.0);
            Assert.True(Vector3D.DotProduct(faceNormal, centroid) > 0, $"Triangle {i / 3} has inward winding.");
        }
    }

    [Fact]
    public void LbpMaterialData_ParsesUvAndColorParameterAnimations()
    {
        static void WriteBE32(List<byte> buf, int value)
        {
            buf.Add((byte)((value >> 24) & 0xFF));
            buf.Add((byte)((value >> 16) & 0xFF));
            buf.Add((byte)((value >> 8) & 0xFF));
            buf.Add((byte)(value & 0xFF));
        }

        static void WriteF32(List<byte> buf, float value) =>
            WriteBE32(buf, BitConverter.SingleToInt32Bits(value));

        static void WriteParamAnim(List<byte> buf, string name, byte mask, float[] baseV, float[] flatKeys)
        {
            foreach (float v in baseV) WriteF32(buf, v);
            WriteBE32(buf, flatKeys.Length);
            foreach (float v in flatKeys) WriteF32(buf, v);
            WriteBE32(buf, name.Length);
            foreach (char ch in name) buf.Add((byte)ch);
            buf.Add(mask);
        }

        var data = new List<byte>();
        WriteBE32(data, 0);        // flags
        WriteF32(data, 0.5f);      // alphaTestLevel
        data.Add(0);               // alphaLayer
        data.Add(0);               // alphaMode (v >= 0x2fa)
        data.Add(0);               // shadowCastMode
        WriteF32(data, 1.0f);      // bumpLevel
        WriteF32(data, 10.0f);     // cosinePower
        WriteF32(data, 0.0f);      // reflectionBlur
        WriteF32(data, 1.0f);      // refractiveIndex

        // v0x34f..0x392 -> 8 blobOffsets
        for (int i = 0; i < 8; i++) WriteBE32(data, 0);
        WriteBE32(data, 0);        // ps3BinaryCode empty

        // 8 texture slots: slot 0 = GUID 12345, slots 1..7 = null
        WriteBE32(data, 0);        // resource flags (v > 0x22e)
        data.Add(2);               // GUID flag
        WriteBE32(data, 12345);
        for (int i = 1; i < 8; i++)
        {
            WriteBE32(data, 0);
            data.Add(0);
        }

        // wrapS, wrapT (empty enum arrays)
        WriteBE32(data, 0);
        WriteBE32(data, 0);

        // 2 MaterialBoxes: TEXTURE_SAMPLE (with UV offset X/Y animation) + COLOR (with RGB pulse)
        WriteBE32(data, 2);

        // Box 0: TEXTURE_SAMPLE
        WriteBE32(data, 1);        // type = TEXTURE_SAMPLE
        WriteBE32(data, 8);        // PARAMETER_COUNT
        WriteF32(data, 2.0f);      // scaleX
        WriteF32(data, 4.0f);      // scaleY
        WriteF32(data, 0.0f);      // offsetX
        WriteF32(data, 0.0f);      // offsetY
        WriteBE32(data, 0);        // channel
        WriteBE32(data, 0);        // textureUnit = 0
        WriteBE32(data, 0);
        WriteBE32(data, 0);
        WriteF32(data, 0); WriteF32(data, 0); WriteF32(data, 1); WriteF32(data, 1); // x,y,w,h
        WriteBE32(data, 0);        // subType = 0
        // anim1 animates Z (offsetX) across 2 keyframes: 0.0 -> 1.0
        WriteParamAnim(data, "off", 0b0100, [2f, 4f, 0f, 0f], [0.0f, 1.0f]);
        WriteParamAnim(data, "", 0, [0f, 0f, 0f, 0f], []);

        // Box 1: COLOR
        WriteBE32(data, 3);        // type = COLOR
        WriteBE32(data, 8);
        for (int p = 0; p < 8; p++) WriteBE32(data, 0);
        WriteF32(data, 0); WriteF32(data, 0); WriteF32(data, 1); WriteF32(data, 1);
        WriteBE32(data, 0);        // subType
        // anim1 animates R (bit 0) across 2 keyframes: 0.0 -> 1.0
        WriteParamAnim(data, "col", 0b0001, [0f, 0.5f, 1f, 1f], [0.0f, 1.0f]);
        WriteParamAnim(data, "", 0, [0f, 0f, 0f, 0f], []);

        // wires (0), soundEnum (0), parameterAnimations (0)
        WriteBE32(data, 0);
        WriteBE32(data, 0);
        WriteBE32(data, 0);

        var container = new LbpResourceContainer
        {
            RevisionHead = 0x00000360,
            CompressionFlags = 0,
            Data = [.. data]
        };

        var mat = LbpMaterialData.TryParse(container);
        Assert.NotNull(mat);
        Assert.Equal(12345u, mat!.PrimaryTextureRef?.Guid);
        Assert.True(mat.HasUvAnimation);
        Assert.True(mat.HasColorAnimation);
        Assert.True(mat.HasAnimation);

        // At t = 0.0s (frame 0): offsetX = 0.0, red = 0
        var s0 = mat.SampleAnimation(0.0);
        Assert.True(s0.HasUv);
        Assert.InRange(s0.ViewportX, -0.001, 0.001);
        Assert.InRange(s0.ViewportW, 0.499, 0.501);
        Assert.InRange(s0.ViewportH, 0.249, 0.251);
        Assert.True(s0.HasColor);
        Assert.Equal(0, s0.ColorR);
        Assert.Equal(128, s0.ColorG);
        Assert.Equal(255, s0.ColorB);

        // At half frame (1 / 48s): offsetX = 0.5 -> shifted by half a tile (-0.5 * vw = -0.25), red ~128
        var sMid = mat.SampleAnimation(1.0 / 48.0);
        Assert.InRange(sMid.ViewportX, -0.26, -0.24);
        Assert.InRange(sMid.ColorR, 126, 129);

        // With PMaterialOverride UV scale (10x10 on earth2), box scale multiplies with override scale
        // and offset scales proportionally with tile width instead of zooming in 10x.
        var sOverride = mat.SampleAnimation(1.0 / 48.0, overrideUvScaleX: 10.0f, overrideUvScaleY: 10.0f);
        Assert.InRange(sOverride.ViewportW, 0.049, 0.051);
        Assert.InRange(sOverride.ViewportH, 0.024, 0.026);
        Assert.InRange(sOverride.ViewportX, -0.026, -0.024);
    }

    [Fact]
    public void LbpMaterialData_PreservesTextures_WhenAnimationTailIsTruncated()
    {
        static void WriteBE32(List<byte> buf, int value)
        {
            buf.Add((byte)((value >> 24) & 0xFF));
            buf.Add((byte)((value >> 16) & 0xFF));
            buf.Add((byte)((value >> 8) & 0xFF));
            buf.Add((byte)(value & 0xFF));
        }

        var data = new List<byte>();
        WriteBE32(data, 0); // flags
        WriteBE32(data, 0); // alphaTest
        data.Add(0); data.Add(0); data.Add(0); // alphaLayer, alphaMode, shadowCast
        WriteBE32(data, 0); WriteBE32(data, 0); WriteBE32(data, 0); WriteBE32(data, 0); // bump, cos, refl, refr
        for (int i = 0; i < 8; i++) WriteBE32(data, 0); // 8 blobOffsets (v0x360)
        WriteBE32(data, 0); // empty code
        WriteBE32(data, 0); data.Add(2); WriteBE32(data, 54321); // slot 0 GUID
        for (int i = 1; i < 8; i++) { WriteBE32(data, 0); data.Add(0); }
        // Truncate right here (no wrapS/wrapT/boxes/wires)!

        var mat = LbpMaterialData.TryParse(new LbpResourceContainer
        {
            RevisionHead = 0x00000360,
            CompressionFlags = 0,
            Data = [.. data]
        });

        Assert.NotNull(mat);
        Assert.Equal(54321u, mat!.PrimaryTextureRef?.Guid);
        Assert.False(mat.HasAnimation);
    }

    [Fact]
    public void LbpMaterialData_DistinguishesMatteNormalMapFromReflectiveCrystal()
    {
        static void WriteBE32(List<byte> buf, int value)
        {
            buf.Add((byte)((value >> 24) & 0xFF));
            buf.Add((byte)((value >> 16) & 0xFF));
            buf.Add((byte)((value >> 8) & 0xFF));
            buf.Add((byte)(value & 0xFF));
        }

        static void WriteF32(List<byte> buf, float value) =>
            WriteBE32(buf, BitConverter.SingleToInt32Bits(value));

        static void WriteEmptyAnim(List<byte> buf)
        {
            for (int i = 0; i < 4; i++) WriteF32(buf, 0f);
            WriteBE32(buf, 0); // keys
            WriteBE32(buf, 0); // name len
            buf.Add(0);        // mask
        }

        static LbpResourceContainer BuildMaterial(int flags, float cosinePower, float reflectionBlur, float refractiveIndex, bool wireSpecAndReflect)
        {
            var data = new List<byte>();
            WriteBE32(data, flags);
            WriteF32(data, 0.5f); // alphaTestLevel
            data.Add(0); data.Add(0); data.Add(0); // alphaLayer, alphaMode, shadowCast
            WriteF32(data, 0.2f);
            WriteF32(data, cosinePower);
            WriteF32(data, reflectionBlur);
            WriteF32(data, refractiveIndex);
            for (int i = 0; i < 8; i++) WriteBE32(data, 0); // blobOffsets (v0x360)
            WriteBE32(data, 0); // empty code

            // Texture slot 0 = diffuse (111), slot 1 = specular (222)
            WriteBE32(data, 0); data.Add(2); WriteBE32(data, 111);
            WriteBE32(data, 0); data.Add(2); WriteBE32(data, 222);
            for (int i = 2; i < 8; i++) { WriteBE32(data, 0); data.Add(0); }

            WriteBE32(data, 0); // wrapS
            WriteBE32(data, 0); // wrapT

            // 2 boxes: [0] OUTPUT, [1] TEXTURE_SAMPLE (unit 1)
            WriteBE32(data, 2);
            // Box 0: OUTPUT
            WriteBE32(data, 0);
            WriteBE32(data, 8);
            for (int p = 0; p < 8; p++) WriteBE32(data, 0);
            for (int f = 0; f < 4; f++) WriteF32(data, 0);
            WriteBE32(data, 0); WriteEmptyAnim(data); WriteEmptyAnim(data);
            // Box 1: TEXTURE_SAMPLE unit 1
            WriteBE32(data, 1);
            WriteBE32(data, 8);
            WriteF32(data, 1); WriteF32(data, 1); WriteF32(data, 0); WriteF32(data, 0);
            WriteBE32(data, 0); WriteBE32(data, 1); WriteBE32(data, 0); WriteBE32(data, 0);
            for (int f = 0; f < 4; f++) WriteF32(data, 0);
            WriteBE32(data, 0); WriteEmptyAnim(data); WriteEmptyAnim(data);

            if (wireSpecAndReflect)
            {
                WriteBE32(data, 2); // 2 wires (CompressionFlags == 0 -> raw big-endian i32)
                // Wire 0: box 1 -> box 0 port 2 (SPECULAR)
                WriteBE32(data, 1); WriteBE32(data, 0); data.Add(0); data.Add(2);
                for (int s = 0; s < 5; s++) data.Add(0);
                // Wire 1: box 1 -> box 0 port 6 (REFLECT)
                WriteBE32(data, 1); WriteBE32(data, 0); data.Add(0); data.Add(6);
                for (int s = 0; s < 5; s++) data.Add(0);
            }
            else
            {
                WriteBE32(data, 0);
            }

            WriteBE32(data, 0); // soundEnum
            WriteBE32(data, 0); // parameterAnimations
            return new LbpResourceContainer { RevisionHead = 0x00000360, CompressionFlags = 0, Data = [.. data] };
        }

        // Matte normal-mapped material (NORMAL_MAP = 0xC0, default gloss values) must stay matte.
        var matte = LbpMaterialData.TryParse(BuildMaterial(0xC0, 1.0f, 1.0f, 0.01f, wireSpecAndReflect: false));
        Assert.NotNull(matte);
        Assert.False(matte!.IsSpecular);
        Assert.False(matte.IsReflectiveOrGlassy);

        // Reflective crystal material (low blur, high cosinePower/IOR, SPECULAR+REFLECT wired) must shine.
        var crystal = LbpMaterialData.TryParse(BuildMaterial(0x40, 64.0f, 0.05f, 1.5f, wireSpecAndReflect: true));
        Assert.NotNull(crystal);
        Assert.True(crystal!.HasSpecularPort);
        Assert.True(crystal.HasReflectPort);
        Assert.Equal(1, crystal.SpecularTextureSlot);
        Assert.Equal(222u, crystal.SpecularTextureRef?.Guid);
        Assert.True(crystal.IsSpecular);
        Assert.True(crystal.IsReflectiveOrGlassy);
        Assert.True(crystal.ComputeSpecularPower() >= 64.0);
        Assert.True(crystal.ComputeSpecularIntensity() > 0.8);
        Assert.True(crystal.ComputeReflectiveSheen() > 0.15);

        // BuildModelGroupUnscaled should emit Diffuse + Specular + Emissive for crystal, Diffuse-only for matte.
        var dummyGeom = new MeshGeometry3D();
        dummyGeom.Positions.Add(new Point3D(0, 0, 0));
        dummyGeom.Freeze();

        var matteGroup = LbpCommonMeshes.BuildModelGroupUnscaled(
            new LbpCommonMeshes.LoadedLbpMeshAsset(
                [new LbpCommonMeshes.LoadedMeshPrimitive(dummyGeom, dummyGeom, null, MaterialData: matte)],
                new Point3D(0, 0, 0), 1.0, []),
            System.Windows.Media.Colors.Gray);
        Assert.IsType<System.Windows.Media.Media3D.DiffuseMaterial>(((GeometryModel3D)matteGroup.Children[0]).Material);

        var crystalGroup = LbpCommonMeshes.BuildModelGroupUnscaled(
            new LbpCommonMeshes.LoadedLbpMeshAsset(
                [new LbpCommonMeshes.LoadedMeshPrimitive(dummyGeom, dummyGeom, null, MaterialData: crystal)],
                new Point3D(0, 0, 0), 1.0, []),
            System.Windows.Media.Colors.LightBlue);
        var mg = Assert.IsType<MaterialGroup>(((GeometryModel3D)crystalGroup.Children[0]).Material);
        Assert.Contains(mg.Children, m => m is DiffuseMaterial);
        Assert.Contains(mg.Children, m => m is SpecularMaterial);
        Assert.Contains(mg.Children, m => m is EmissiveMaterial);
    }

    [Fact]
    public void LbpStaticMeshData_ParsesSmhbContainerAndBuildsTriangleMesh()
    {
        static void WriteBE32(List<byte> buf, int value)
        {
            buf.Add((byte)((value >> 24) & 0xFF));
            buf.Add((byte)((value >> 16) & 0xFF));
            buf.Add((byte)((value >> 8) & 0xFF));
            buf.Add((byte)(value & 0xFF));
        }
        static void WriteBE16(List<byte> buf, ushort value)
        {
            buf.Add((byte)((value >> 8) & 0xFF));
            buf.Add((byte)(value & 0xFF));
        }
        static void WriteF32(List<byte> buf, float value) =>
            WriteBE32(buf, BitConverter.SingleToInt32Bits(value));
        static void WriteF16(List<byte> buf, float value) =>
            WriteBE16(buf, BitConverter.HalfToUInt16Bits((Half)value));

        // 3 vertices * 32 bytes = 96 bytes, 3 indices * 2 bytes = 6 bytes
        var payload = new List<byte>();
        (float X, float Y, float Z, float U, float V)[] verts =
        [
            (-10f, 0f, 0f, 0f, 0f),
            ( 10f, 0f, 0f, 1f, 0f),
            (  0f, 10f, 0f, 0.5f, 1f)
        ];
        uint packedUpY = 1023u << 11; // y=+1, x=0, z=0
        foreach (var (vx, vy, vz, u, v) in verts)
        {
            WriteF32(payload, vx);
            WriteF32(payload, vy);
            WriteF32(payload, vz);
            WriteBE32(payload, unchecked((int)packedUpY));
            WriteF16(payload, u);
            WriteF16(payload, v);
            WriteBE32(payload, 0); // tangent
            WriteF16(payload, 0f); WriteF16(payload, 0f); // uv1
            WriteBE32(payload, unchecked((int)packedUpY)); // smoothNormal
        }
        WriteBE16(payload, 0); WriteBE16(payload, 1); WriteBE16(payload, 2);

        // Build uncompressed SMHb container with StaticMeshInfo header
        var file = new List<byte>();
        file.AddRange([(byte)'S', (byte)'M', (byte)'H', (byte)'b']);
        WriteBE32(file, 0x00000272); // head >= 0x189
        int depOffsetPos = file.Count;
        WriteBE32(file, 0); // placeholder for depTableOffset

        // StaticMeshInfo: lightmap/risemap/fallmap = null (version > 0x22e: flags+0)
        for (int i = 0; i < 3; i++) { WriteBE32(file, 0); file.Add(0); }
        WriteBE32(file, 1); // primitiveCount
        WriteBE32(file, 1); // nodeCount
        WriteBE32(file, 6); // indexBufferSize
        WriteBE32(file, 96); // vertexStreamSize

        // StaticPrimitive (preceded by serializer.arraylist i32 count)
        WriteBE32(file, 1); // primitives arraylist count
        for (int i = 0; i < 8; i++) WriteF32(file, 0f); // min/max v4
        WriteBE32(file, 0); file.Add(2); WriteBE32(file, 77777); // gmat GUID 77777
        WriteBE32(file, 0); // vertexStart
        WriteBE32(file, 0); // indexStart
        WriteBE32(file, 3); // numIndices
        file.Add(LbpStaticMeshData.PrimitiveTriangles);

        // 1 StaticMeshTreeNode (preceded by serializer.arraylist i32 count, 32 bytes each)
        WriteBE32(file, 1); // nodes arraylist count
        for (int i = 0; i < 32; i++) file.Add(0);
        WriteBE32(file, 0x48454C50); // "HELP"

        // Uncompressed payload header is NOT present when isComp=false, wait: SMH defaults isComp=true,
        // so wrap payload in a single zlib stream matching LbpResourceContainer.ExtractPayload!
        using (var zlibMs = new MemoryStream())
        {
            using (var z = new System.IO.Compression.ZLibStream(zlibMs, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
            {
                byte[] pBytes = [.. payload];
                z.Write(pBytes, 0, pBytes.Length);
            }
            byte[] compressed = zlibMs.ToArray();
            WriteBE16(file, 1); // unk
            WriteBE16(file, 1); // streamCount
            WriteBE16(file, (ushort)compressed.Length);
            WriteBE16(file, (ushort)payload.Count);
            file.AddRange(compressed);
        }

        int depOffset = file.Count;
        file[depOffsetPos] = (byte)((depOffset >> 24) & 0xFF);
        file[depOffsetPos + 1] = (byte)((depOffset >> 16) & 0xFF);
        file[depOffsetPos + 2] = (byte)((depOffset >> 8) & 0xFF);
        file[depOffsetPos + 3] = (byte)(depOffset & 0xFF);
        WriteBE32(file, 0); // 0 deps

        var staticMesh = LbpStaticMeshData.TryParse([.. file]);
        Assert.NotNull(staticMesh);
        Assert.Equal(3, staticMesh!.NumVerts);
        Assert.Single(staticMesh.Primitives);
        Assert.Equal(77777u, staticMesh.Primitives[0].MaterialRef?.Guid);
        Assert.InRange(staticMesh.Normals[0].Y, 0.99, 1.01);

        var geom = staticMesh.BuildWpfMesh(staticMesh.Primitives[0]);
        Assert.NotNull(geom);
        Assert.Equal(3, geom!.Positions.Count);
        Assert.Equal(3, geom.TriangleIndices.Count);
        Assert.InRange(geom.Positions[2].Y, 9.99, 10.01);
        Assert.InRange(geom.TextureCoordinates[2].X, 0.49, 0.51);
        Assert.InRange(geom.TextureCoordinates[2].Y, 0.99, 1.01);
    }

    [Fact]
    public void LbpPlanReader_ExtractsDistinctStaticAndDynamicMeshDependencies()
    {
        var container = new LbpResourceContainer
        {
            Dependencies =
            [
                new LbpResourceRef(100, string.Empty, LbpResourceContainer.ResTypeTexture),
                new LbpResourceRef(200, string.Empty, LbpResourceContainer.ResTypeStaticMesh),
                new LbpResourceRef(200, string.Empty, LbpResourceContainer.ResTypeStaticMesh),
                new LbpResourceRef(300, string.Empty, LbpResourceContainer.ResTypeMesh)
            ]
        };

        var info = LbpPlanReader.TryParseBackdrop(container);
        Assert.True(info.HasAnyMesh);
        Assert.Single(info.StaticMeshRefs);
        Assert.Equal(200u, info.StaticMeshRefs[0].Guid);
        Assert.Single(info.DynamicMeshRefs);
        Assert.Equal(300u, info.DynamicMeshRefs[0].Guid);
    }

    [Fact]
    public void PlanetTextureCompositor_MultiTileUvBounds_DoesNotWrapOrCollide()
    {
        int w = 256, h = 256;
        var uvBounds = new System.Windows.Rect(0, 0, 4.0, 3.6);
        byte[] redSticker = new byte[4 * 4 * 4];
        for (int i = 0; i < redSticker.Length; i += 4)
        {
            redSticker[i + 0] = 0;
            redSticker[i + 1] = 0;
            redSticker[i + 2] = 255;
            redSticker[i + 3] = 255;
        }

        var texRef = new LbpResourceRef(0xE735, string.Empty, LbpResourceContainer.ResTypeTexture);
        var decal = new PlanetDecalInfo(
            texRef,
            U: 2.27f,
            V: 0.92f,
            XVecU: 0.20f,
            XVecV: 0.0f,
            YVecU: 0.0f,
            YVecV: 0.20f,
            ColorRgb565: 0xAD55,
            DecalType: 0,
            ScorchMark: false);

        var cache = new Dictionary<string, DecodedStickerImage>
        {
            [texRef.DisplayKey] = new(redSticker, 4, 4)
        };

        var bmp = PlanetTextureCompositor.CompositeStickersTransparentToBitmap(w, h, [decal], cache, out int applied, uvBounds);
        Assert.Equal(1, applied);

        byte[] px = new byte[w * h * 4];
        bmp.CopyPixels(px, w * 4, 0);

        byte AlphaAt(double u, double v)
        {
            int x = Math.Clamp((int)(u / uvBounds.Width * w), 0, w - 1);
            int y = Math.Clamp((int)(v / uvBounds.Height * h), 0, h - 1);
            return px[(y * w + x) * 4 + 3];
        }

        // True decal location in [0..4] x [0..3.6] is painted opaque red.
        Assert.Equal(255, AlphaAt(2.27, 0.92));

        // Modulo-1.0 aliased tiles across earth2 must stay completely transparent.
        Assert.Equal(0, AlphaAt(0.27, 0.92));
        Assert.Equal(0, AlphaAt(1.27, 0.92));
        Assert.Equal(0, AlphaAt(3.27, 0.92));
        Assert.Equal(0, AlphaAt(2.27, 1.92));
        Assert.Equal(0, AlphaAt(2.27, 2.92));
    }

    [Fact]
    public void BuildStickerOverlayGroup_RemapsMultiTileUvBoundsAndDisablesTiling()
    {
        var geom = new MeshGeometry3D();
        geom.Positions.Add(new Point3D(0, 0, 1));
        geom.Positions.Add(new Point3D(1, 0, 1));
        geom.Positions.Add(new Point3D(0, 1, 1));
        geom.Normals.Add(new Vector3D(0, 0, 1));
        geom.Normals.Add(new Vector3D(0, 0, 1));
        geom.Normals.Add(new Vector3D(0, 0, 1));
        geom.TextureCoordinates.Add(new System.Windows.Point(2.27, 0.92));
        geom.TextureCoordinates.Add(new System.Windows.Point(0.27, 0.92));
        geom.TextureCoordinates.Add(new System.Windows.Point(2.27, 1.92));
        geom.TriangleIndices.Add(0);
        geom.TriangleIndices.Add(1);
        geom.TriangleIndices.Add(2);

        var asset = new LbpCommonMeshes.LoadedLbpMeshAsset(
            [new LbpCommonMeshes.LoadedMeshPrimitive(geom, geom, null)],
            new Point3D(0, 0, 0),
            1.0,
            [],
            DecalUvBounds: new System.Windows.Rect(0, 0, 4.0, 3.6));
        var atlas = System.Windows.Media.Imaging.BitmapSource.Create(
            2, 2, 96, 96, System.Windows.Media.PixelFormats.Pbgra32, null, new byte[16], 8);
        atlas.Freeze();

        var overlay = LbpCommonMeshes.BuildStickerOverlayGroup(asset, atlas, targetRadius: 1.65, normalLiftWorldUnits: 0.01);
        var model = (GeometryModel3D)overlay.Children[0];
        var overlayGeom = (MeshGeometry3D)model.Geometry;
        var brush = (System.Windows.Media.ImageBrush)((DiffuseMaterial)model.Material).Brush;

        Assert.Equal(System.Windows.Media.TileMode.None, brush.TileMode);
        Assert.InRange(overlayGeom.TextureCoordinates[0].X, 2.27 / 4.0 - 0.001, 2.27 / 4.0 + 0.001);
        Assert.InRange(overlayGeom.TextureCoordinates[0].Y, 0.92 / 3.6 - 0.001, 0.92 / 3.6 + 0.001);
        Assert.InRange(overlayGeom.TextureCoordinates[1].X, 0.27 / 4.0 - 0.001, 0.27 / 4.0 + 0.001);
        Assert.InRange(overlayGeom.TextureCoordinates[2].Y, 1.92 / 3.6 - 0.001, 1.92 / 3.6 + 0.001);
    }

    [Fact]
    public void PlanetLevelParser_ParsesJimmyJ75WithPGroupAndAllMoonBonePoses()
    {
        string? dir = FindSamplePlanetsDirectory();
        if (dir == null) return;

        var jimmy = PlanetLevelParser.Parse(File.ReadAllBytes(Path.Combine(dir, "JimmyJ75_planet_062525a5.bin")));
        Assert.NotNull(jimmy);
        Assert.True(jimmy!.UsedExactParse);
        Assert.NotNull(jimmy.Earth);
        Assert.Equal(LbpCommonMeshes.EarthMeshGuid, jimmy.Earth!.MeshRef!.Value.Guid);
        Assert.Equal(14, jimmy.Earth.Stickers.Count);
        Assert.Equal(28, jimmy.Earth.Decorations.Count);
        Assert.NotNull(jimmy.Earth.BoneLocalPoses);
        Assert.NotEmpty(jimmy.Earth.BoneLocalPoses!);

        foreach (string file in Directory.GetFiles(dir, "*.bin"))
        {
            var parsed = PlanetLevelParser.Parse(File.ReadAllBytes(file));
            Assert.NotNull(parsed);
            Assert.NotNull(parsed!.Moon);
            Assert.NotNull(parsed.Moon!.BoneLocalPoses);
            Assert.NotEmpty(parsed.Moon.BoneLocalPoses!);
        }

        var v0rtex = PlanetLevelParser.Parse(File.ReadAllBytes(Path.Combine(dir, "v0rtex2002_planet_2d02e944.bin")));
        Assert.Equal(26, v0rtex!.Moon!.Stickers.Count);

        var apple = PlanetLevelParser.Parse(File.ReadAllBytes(Path.Combine(dir, "Apple-hime_planet_9ed32296.bin")));
        Assert.Single(apple!.Moon!.Decorations);
    }

    [Fact]
    public void LbpResourceContainer_LeerdammerBranch_RoundTripsCompressionFlags()
    {
        byte[] payload = [0x00, 0x00, 0x00, 0x03, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88];
        byte[] raw = LbpResourceContainer.BuildBinaryContainer(
            magic: "MSH",
            revisionHead: 0x272,
            branchId: 0x4C44, // "LD" (Leerdammer)
            branchRev: 0x0013,
            compressionFlags: 0x07,
            payload: payload,
            compress: true);

        var parsed = LbpResourceContainer.TryParse(raw);
        Assert.NotNull(parsed);
        Assert.Equal("MSH", parsed!.ResourceMagic);
        Assert.Equal(0x272, parsed.RevisionHead);
        Assert.Equal((short)0x4C44, parsed.BranchId);
        Assert.Equal((short)0x0013, parsed.BranchRevision);
        Assert.Equal((byte)0x07, parsed.CompressionFlags);
        Assert.True(parsed.IsCompressed);
        Assert.Equal(payload, parsed.Data);
    }

    [Fact]
    public void ResolveSlotPositions_SeparatesOverlappingBadgesAndAvoidsPolaroid()
    {
        var slots = Enumerable.Range(0, 4).Select(i => new EarthSlotItem
        {
            Level = new LbpArchiveToolkit.Models.LevelItem { LevelName = $"L{i}" },
            LocationX = 32768,
            LocationY = 32768,
            HasLocation = true,
            GameVersion = 2
        }).ToList();

        double globeRadius = 1.65;
        var polaroidNormal = EarthGeometryHelper.LocationToUnitVector(32768, 32768, EarthProjectionMode.SphericalUInt16, 0, 2, true, out _);
        double polaroidAvoid = 0.48 / globeRadius;

        var resolved = EarthGeometryHelper.ResolveSlotPositions(
            slots,
            EarthProjectionMode.SphericalUInt16,
            globeRadius,
            avoidNormal: polaroidNormal,
            avoidAngularRadius: polaroidAvoid);

        Assert.Equal(4, resolved.Count);
        for (int i = 0; i < resolved.Count; i++)
        {
            double ri = (resolved[i].HalfWidth * 1.16) / globeRadius;
            double angP = Math.Acos(Math.Clamp(Vector3D.DotProduct(resolved[i].UnitNormal, polaroidNormal), -1.0, 1.0));
            Assert.True(angP >= polaroidAvoid + ri - 0.01, $"Badge {i} overlaps polaroid (ang={angP:F3} < {polaroidAvoid + ri:F3})");

            for (int j = i + 1; j < resolved.Count; j++)
            {
                double rj = (resolved[j].HalfWidth * 1.16) / globeRadius;
                double ang = Math.Acos(Math.Clamp(Vector3D.DotProduct(resolved[i].UnitNormal, resolved[j].UnitNormal), -1.0, 1.0));
                Assert.True(ang >= ri + rj - 0.01, $"Badges {i} and {j} overlap (ang={ang:F3} < {ri + rj:F3})");
            }
        }
    }

    [Fact]
    public void PlanetLevelParser_Adria22GlobalSettings_SkipsSubnormalFalsePositive()
    {
        string? workspaceDir = FindSamplePlanetsDirectory();
        if (workspaceDir == null) return;
        string path = Path.Combine(workspaceDir, "Adria22-12-2002_planet_b88d6ee2.bin");
        if (!File.Exists(path)) return;

        var parsed = PlanetLevelParser.Parse(File.ReadAllBytes(path));
        Assert.NotNull(parsed?.GlobalSettings);
        var gs = parsed!.GlobalSettings!;
        Assert.Equal(1.0f, gs.LightingFactor, 3);
        Assert.Equal(0.1f, gs.ColorCorrectionFactor, 3);
        Assert.Equal(0.0f, gs.FogFactor, 3);
        Assert.Equal(0.375f, gs.FogTintFactor, 3);
        Assert.Equal(0.0f, gs.DarknessFactor, 3);

        var eff = parsed.Backdrop?.GetEffectiveSettings();
        Assert.NotNull(eff);
        var (rawNear, rawFar, _, _) = LbpArchiveToolkit.Rendering.EarthD3D11Renderer.ComputePlanetFogParams(eff!.FogNear, eff.FogFar, 1.65f);
        var (fogNear, fogFar) = LbpArchiveToolkit.Rendering.EarthD3D11Renderer.PushFogBehindGlobe(rawNear, rawFar, 1.65f);
        Assert.True(fogNear >= 1.65f * 6f - 0.01f, $"Expected short 2D fog range pushed behind globe, got near={fogNear}");
        Assert.True(fogFar > fogNear, $"Expected fogFar > fogNear, got {fogNear}..{fogFar}");
    }

    private static string? FindSamplePlanetsDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "I6v6I_planet_f90ca502.bin")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
