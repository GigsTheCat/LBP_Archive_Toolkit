using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Tests.TestHelpers;
using LbpArchiveToolkit.Utils;
using Xunit;

namespace LbpArchiveToolkit.Tests.Utils;

[Collection("ConfigManager")]
public class FileDbAndGameFarcTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _origRpcs3;
    private readonly string _origLbp1;
    private readonly string _origLbp2;
    private readonly string _origLbp3;

    public FileDbAndGameFarcTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_GameDataTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        _origRpcs3 = ConfigManager.Rpcs3GameDataPath;
        _origLbp1 = ConfigManager.Lbp1GamePath;
        _origLbp2 = ConfigManager.Lbp2GamePath;
        _origLbp3 = ConfigManager.Lbp3GamePath;
    }

    public void Dispose()
    {
        ConfigManager.Rpcs3GameDataPath = _origRpcs3;
        ConfigManager.Lbp1GamePath = _origLbp1;
        ConfigManager.Lbp2GamePath = _origLbp2;
        ConfigManager.Lbp3GamePath = _origLbp3;
        GameDataService.InvalidateCache();

        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class DecodingTestViewService : TestViewService
    {
        public byte[]? LastDecodedBytes { get; private set; }

        public override (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true)
        {
            int actualLen = length < 0 ? data.Length : length;
            LastDecodedBytes = data[..actualLen];
            var (bmp, w, h) = WpfImageHelper.DecodeToBitmapSourceCentered(data, actualLen, scaleAndCenter);
            return (bmp, w, h);
        }
    }

    private sealed class ThrowingHttpHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }

    private static byte[] BuildFileDb(int revision, params (string path, uint size, byte[] sha1, uint guid)[] entries)
    {
        bool isLbp3 = (revision >> 16) >= 0x148;
        using var ms = new MemoryStream();
        Span<byte> buf4 = stackalloc byte[4];
        Span<byte> buf2 = stackalloc byte[2];
        Span<byte> buf8 = stackalloc byte[8];

        BinaryPrimitives.WriteInt32BigEndian(buf4, revision);
        ms.Write(buf4);
        BinaryPrimitives.WriteInt32BigEndian(buf4, entries.Length);
        ms.Write(buf4);

        foreach (var (path, size, sha1, guid) in entries)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(path);
            if (isLbp3)
            {
                BinaryPrimitives.WriteInt16BigEndian(buf2, (short)pathBytes.Length);
                ms.Write(buf2);
            }
            else
            {
                BinaryPrimitives.WriteInt32BigEndian(buf4, pathBytes.Length);
                ms.Write(buf4);
            }

            ms.Write(pathBytes);

            if (isLbp3)
            {
                BinaryPrimitives.WriteUInt32BigEndian(buf4, 1700000000u);
                ms.Write(buf4);
            }
            else
            {
                BinaryPrimitives.WriteInt64BigEndian(buf8, 1700000000L);
                ms.Write(buf8);
            }

            BinaryPrimitives.WriteUInt32BigEndian(buf4, size);
            ms.Write(buf4);
            ms.Write(sha1, 0, 20);
            BinaryPrimitives.WriteUInt32BigEndian(buf4, guid);
            ms.Write(buf4);
        }

        return ms.ToArray();
    }

    private static byte[] BuildFarc(params byte[][] payloads)
    {
        using var ms = new MemoryStream();
        var fat = new List<(byte[] sha1, uint offset, uint size)>();
        foreach (var payload in payloads)
        {
            uint offset = (uint)ms.Position;
            ms.Write(payload);
            fat.Add((SHA1.HashData(payload), offset, (uint)payload.Length));
        }

        Span<byte> buf4 = stackalloc byte[4];
        foreach (var (sha1, offset, size) in fat)
        {
            ms.Write(sha1);
            BinaryPrimitives.WriteUInt32BigEndian(buf4, offset);
            ms.Write(buf4);
            BinaryPrimitives.WriteUInt32BigEndian(buf4, size);
            ms.Write(buf4);
        }

        BinaryPrimitives.WriteUInt32BigEndian(buf4, (uint)fat.Count);
        ms.Write(buf4);
        ms.Write("FARC"u8);
        return ms.ToArray();
    }

    private static byte[] MakeMinimalPng(byte r, byte g, byte b)
    {
        byte[] bgra = new byte[4 * 4 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 0] = b;
            bgra[i + 1] = g;
            bgra[i + 2] = r;
            bgra[i + 3] = 255;
        }
        return TextureDecoder.EncodeBgraToPng(bgra, 4, 4);
    }

    [Fact]
    public void FileDbReader_Lbp1AndLbp2Format_ParsesGuidsAndSkipsZeroAndDuplicates()
    {
        byte[] sha1A = SHA1.HashData("assetA"u8);
        byte[] sha1B = SHA1.HashData("assetB"u8);
        byte[] sha1Dup = SHA1.HashData("assetDup"u8);

        byte[] mapBytes = BuildFileDb(
            revision: 0x00000272, // LBP1/2 (< 0x148 << 16)
            ("gamedata/a.tex", 100, sha1A, 0x00001234),
            ("gamedata/zero.tex", 50, sha1B, 0x00000000),
            ("gamedata/dup.tex", 75, sha1Dup, 0x00001234), // duplicate GUID: first must win
            ("gamedata/b.tex", 200, sha1B, 0x00ABCDEF));

        using var ms = new MemoryStream(mapBytes);
        var db = FileDbReader.TryLoad(ms);

        Assert.NotNull(db);
        Assert.False(db.IsLbp3);
        Assert.Equal(2, db.GuidToSha1.Count);
        Assert.Equal(new Sha1Digest(sha1A), db.GuidToSha1[0x00001234]);
        Assert.Equal(new Sha1Digest(sha1B), db.GuidToSha1[0x00ABCDEF]);
    }

    [Fact]
    public void FileDbReader_Lbp3Format_ParsesShortLengthAnd32BitTimestamp()
    {
        byte[] sha1 = SHA1.HashData("lbp3Asset"u8);
        byte[] mapBytes = BuildFileDb(
            revision: 0x01480000, // LBP3 (>= 0x148 << 16)
            ("gamedata/icon.tex", 1234, sha1, 0x0001A2B3));

        using var ms = new MemoryStream(mapBytes);
        var db = FileDbReader.TryLoad(ms);

        Assert.NotNull(db);
        Assert.True(db.IsLbp3);
        Assert.Single(db.GuidToSha1);
        Assert.Equal(new Sha1Digest(sha1), db.GuidToSha1[0x0001A2B3]);
    }

    [Fact]
    public void FileDbReader_TruncatedOrCorrupt_ReturnsNull()
    {
        using var shortStream = new MemoryStream([1, 2, 3]);
        Assert.Null(FileDbReader.TryLoad(shortStream));

        byte[] badCount = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(badCount.AsSpan(4, 4), 1_000_000);
        using var badStream = new MemoryStream(badCount);
        Assert.Null(FileDbReader.TryLoad(badStream));
    }

    [Fact]
    public void GameFarcArchive_OpensAndExtractsBySha1()
    {
        byte[] p1 = Encoding.UTF8.GetBytes("hello-lbp-texture-1");
        byte[] p2 = Encoding.UTF8.GetBytes("hello-lbp-texture-2-longer");
        byte[] farcBytes = BuildFarc(p1, p2);

        string path = Path.Combine(_tempDir, "data.farc");
        File.WriteAllBytes(path, farcBytes);

        var archive = GameFarcArchive.TryOpen(path);
        Assert.NotNull(archive);
        Assert.Equal(2, archive.Entries.Count);

        byte[]? out1 = archive.TryExtract(new Sha1Digest(SHA1.HashData(p1)));
        byte[]? out2 = archive.TryExtract(new Sha1Digest(SHA1.HashData(p2)));
        byte[]? missing = archive.TryExtract(new Sha1Digest(SHA1.HashData("nope"u8)));

        Assert.Equal(p1, out1);
        Assert.Equal(p2, out2);
        Assert.Null(missing);
    }

    [Fact]
    public void GameFarcArchive_InvalidMagicOrTruncated_ReturnsNull()
    {
        string badPath = Path.Combine(_tempDir, "bad.farc");
        File.WriteAllBytes(badPath, Encoding.ASCII.GetBytes("NOT_A_VALID_FARC_ARCHIVE"));
        Assert.Null(GameFarcArchive.TryOpen(badPath));
    }

    [Fact]
    public void TryParseGuid_ValidatesHexAndRange()
    {
        Assert.True(GameDataService.TryParseGuid("00001a2b", out uint g1));
        Assert.Equal(0x00001A2Bu, g1);

        Assert.True(GameDataService.TryParseGuid("1a2b", out uint g2));
        Assert.Equal(0x1A2Bu, g2);

        Assert.False(GameDataService.TryParseGuid("00000000", out _));
        Assert.False(GameDataService.TryParseGuid("", out _));
        Assert.False(GameDataService.TryParseGuid("zzzz", out _));
        Assert.False(GameDataService.TryParseGuid("0123456789abcdef0123456789abcdef01234567", out _));
    }

    [Fact]
    public async Task GameDataService_And_IconLoaderService_ResolvePatchedGuidWithoutHttp()
    {
        // Build a synthetic RPCS3-style layout:
        // - Disc LBP1 base dump: lbp1_disc/PS3_GAME/USRDIR/{output/blurayguids.map, data.farc}
        // - RPCS3 patch overlay: rpcs3/dev_hdd0/game/BCUS98148/USRDIR/{output/brg_patch.map, patches/patch.farc}
        // - RPCS3 LBP3 digital:  rpcs3/dev_hdd0/game/NPUA81116/USRDIR/{output/blurayguids.map, data.farc}
        byte[] basePng = MakeMinimalPng(255, 0, 0);
        byte[] patchedPng = MakeMinimalPng(0, 255, 0);
        byte[] lbp3Png = MakeMinimalPng(0, 0, 255);

        string lbp1Disc = Path.Combine(_tempDir, "lbp1_disc");
        string lbp1UsrDir = Path.Combine(lbp1Disc, "PS3_GAME", "USRDIR");
        Directory.CreateDirectory(Path.Combine(lbp1UsrDir, "output"));
        File.WriteAllBytes(Path.Combine(lbp1UsrDir, "data.farc"), BuildFarc(basePng));
        File.WriteAllBytes(
            Path.Combine(lbp1UsrDir, "output", "blurayguids.map"),
            BuildFileDb(0x00000272, ("base.tex", (uint)basePng.Length, SHA1.HashData(basePng), 0x00001001)));

        string rpcs3Root = Path.Combine(_tempDir, "rpcs3");
        string lbp1PatchUsrDir = Path.Combine(rpcs3Root, "dev_hdd0", "game", "BCUS98148", "USRDIR");
        Directory.CreateDirectory(Path.Combine(lbp1PatchUsrDir, "output"));
        Directory.CreateDirectory(Path.Combine(lbp1PatchUsrDir, "patches"));
        File.WriteAllBytes(Path.Combine(lbp1PatchUsrDir, "patches", "patch.farc"), BuildFarc(patchedPng));
        File.WriteAllBytes(
            Path.Combine(lbp1PatchUsrDir, "output", "brg_patch.map"),
            BuildFileDb(0x00000272, ("patched.tex", (uint)patchedPng.Length, SHA1.HashData(patchedPng), 0x00001001)));

        string lbp3UsrDir = Path.Combine(rpcs3Root, "dev_hdd0", "game", "NPUA81116", "USRDIR");
        Directory.CreateDirectory(Path.Combine(lbp3UsrDir, "output"));
        File.WriteAllBytes(Path.Combine(lbp3UsrDir, "data.farc"), BuildFarc(lbp3Png));
        File.WriteAllBytes(
            Path.Combine(lbp3UsrDir, "output", "blurayguids.map"),
            BuildFileDb(0x01480000, ("lbp3.tex", (uint)lbp3Png.Length, SHA1.HashData(lbp3Png), 0x00001001)));

        ConfigManager.Rpcs3GameDataPath = rpcs3Root;
        ConfigManager.Lbp1GamePath = lbp1Disc;
        ConfigManager.Lbp2GamePath = "";
        ConfigManager.Lbp3GamePath = "";
        GameDataService.InvalidateCache();

        var detected = GameDataService.DetectLbpFoldersInRpcs3(rpcs3Root);
        Assert.Equal(Path.Combine(rpcs3Root, "dev_hdd0", "game", "BCUS98148"), detected.Lbp1Path);
        Assert.Equal(Path.Combine(rpcs3Root, "dev_hdd0", "game", "NPUA81116"), detected.Lbp3Path);
        Assert.Null(detected.Lbp2Path);

        // Preferred game LBP1 must return the PATCHED LBP1 asset (not base, not LBP3).
        byte[]? fromLbp1 = await GameDataService.TryExtractGuidAssetAsync("00001001", preferredGame: 1);
        Assert.Equal(patchedPng, fromLbp1);

        // Preferred game LBP3 must return the LBP3 asset even though GUID collides with LBP1.
        byte[]? fromLbp3 = await GameDataService.TryExtractGuidAssetAsync("00001001", preferredGame: 3);
        Assert.Equal(lbp3Png, fromLbp3);

        // IconLoaderService must decode the GUID locally without issuing any HTTP request.
        var handler = new ThrowingHttpHandler();
        using var httpClient = new HttpClient(handler);
        var viewService = new DecodingTestViewService();

        object? image = await IconLoaderService.LoadIconSourceAsync("00001001", httpClient, viewService, CancellationToken.None, preferredGame: 1);
        Assert.NotNull(image);
        Assert.Equal(patchedPng, viewService.LastDecodedBytes);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public void DecodeToBgraRaw_StandardCwlibGtf_ArgbAndDxt1_DecodeCorrectly()
    {
        // Standard cwlib PS3 GTFs (method 's', CellGcmTexture at offset 0x04, chunk table at 0x1C)
        const int argbLen = 4 * 4 * 4;
        byte[] gtfArgb = new byte[36 + argbLen];
        "GTFs"u8.CopyTo(gtfArgb);
        gtfArgb[0x04] = 0x85; // A8R8G8B8 (swizzled)
        gtfArgb[0x05] = 1;    // mipCount = 1
        gtfArgb[0x06] = 2;    // dimension = 2D
        BinaryPrimitives.WriteUInt16BigEndian(gtfArgb.AsSpan(0x0C, 2), 4); // width
        BinaryPrimitives.WriteUInt16BigEndian(gtfArgb.AsSpan(0x0E, 2), 4); // height
        BinaryPrimitives.WriteUInt16BigEndian(gtfArgb.AsSpan(0x1C, 2), 1); // zlib flag
        BinaryPrimitives.WriteUInt16BigEndian(gtfArgb.AsSpan(0x1E, 2), 1); // numChunks
        BinaryPrimitives.WriteUInt16BigEndian(gtfArgb.AsSpan(0x20, 2), argbLen); // comp
        BinaryPrimitives.WriteUInt16BigEndian(gtfArgb.AsSpan(0x22, 2), argbLen); // decomp

        for (int i = 0; i < argbLen; i += 4)
        {
            gtfArgb[36 + i + 0] = 0xFF; // A
            gtfArgb[36 + i + 1] = 0x11; // R
            gtfArgb[36 + i + 2] = 0x22; // G
            gtfArgb[36 + i + 3] = 0x33; // B
        }

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtfArgb, gtfArgb.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            Assert.Equal(0x33, pixels![0]); // B
            Assert.Equal(0x22, pixels[1]);  // G
            Assert.Equal(0x11, pixels[2]);  // R
            Assert.Equal(0xFF, pixels[3]);  // A
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }

        // Standard cwlib PS3 GTF DXT1 (little-endian DDS blocks, no byte-swap, no Morton unswizzle)
        byte[] gtfDxt1 = new byte[36 + 8];
        "GTF "u8.CopyTo(gtfDxt1);
        gtfDxt1[0x04] = 0x86; // DXT1
        gtfDxt1[0x05] = 1;    // mipCount = 1
        gtfDxt1[0x06] = 2;    // dimension = 2D
        BinaryPrimitives.WriteUInt16BigEndian(gtfDxt1.AsSpan(0x0C, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(gtfDxt1.AsSpan(0x0E, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(gtfDxt1.AsSpan(0x1C, 2), 1); // zlib flag
        BinaryPrimitives.WriteUInt16BigEndian(gtfDxt1.AsSpan(0x1E, 2), 1); // numChunks
        BinaryPrimitives.WriteUInt16BigEndian(gtfDxt1.AsSpan(0x20, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(gtfDxt1.AsSpan(0x22, 2), 8);
        // Little-endian RGB565 pure red (0xF800) in c0 and c1, all index bits 0 -> every pixel red.
        BinaryPrimitives.WriteUInt16LittleEndian(gtfDxt1.AsSpan(36, 2), 0xF800);
        BinaryPrimitives.WriteUInt16LittleEndian(gtfDxt1.AsSpan(38, 2), 0xF800);

        var (dxtPixels, dw, dh) = TextureDecoder.DecodeToBgraRaw(gtfDxt1, gtfDxt1.Length, scaleAndCenter: false);
        Assert.NotNull(dxtPixels);
        try
        {
            Assert.Equal(4, dw);
            Assert.Equal(4, dh);
            Assert.Equal(0, dxtPixels![0]);    // B
            Assert.Equal(0, dxtPixels[1]);     // G
            Assert.Equal(255, dxtPixels[2]);   // R
            Assert.Equal(255, dxtPixels[3]);   // A
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(dxtPixels!);
        }
    }

    [Theory]
    [InlineData(0x82, 0xFC00, 255, 0, 0, 255)]   // A1R5G5B5: opaque red
    [InlineData(0x82, 0x03E0, 0, 255, 0, 0)]     // A1R5G5B5: transparent green
    [InlineData(0x83, 0x8F00, 255, 0, 0, 0x88)]  // A4R4G4B4: semi-transparent red
    [InlineData(0x84, 0x001F, 0, 0, 255, 255)]   // R5G6B5: opaque blue
    public void DecodeToBgraRaw_16BitGtfAndDdsFormats_DecodeCorrectly(
        byte gtfFormat, ushort pixelValue, byte expectedR, byte expectedG, byte expectedB, byte expectedA)
    {
        // 1. Standard cwlib PS3 GTF (big-endian 16-bit pixels)
        const int pixelBytes = 4 * 4 * 2;
        byte[] gtf = new byte[36 + pixelBytes];
        "GTF "u8.CopyTo(gtf);
        gtf[0x04] = gtfFormat;
        gtf[0x05] = 1; // mipCount
        gtf[0x06] = 2; // dimension = 2D
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x0C, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x0E, 2), 4);
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x1C, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x1E, 2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x20, 2), pixelBytes);
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x22, 2), pixelBytes);
        for (int i = 0; i < 16; i++)
            BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(36 + i * 2, 2), pixelValue);

        var (gtfPixels, gw, gh) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);
        Assert.NotNull(gtfPixels);
        try
        {
            Assert.Equal(4, gw);
            Assert.Equal(4, gh);
            Assert.Equal(expectedB, gtfPixels![0]);
            Assert.Equal(expectedG, gtfPixels[1]);
            Assert.Equal(expectedR, gtfPixels[2]);
            Assert.Equal(expectedA, gtfPixels[3]);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(gtfPixels!);
        }

        // 2. Little-endian DDS with matching pixel format masks
        byte[] dds = new byte[128 + pixelBytes];
        "DDS "u8.CopyTo(dds);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124);
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(12, 4), 4);
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(16, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88, 4), 16);

        uint pfFlags = gtfFormat == 0x84 ? 0x40u : 0x41u;
        (uint rMask, uint gMask, uint bMask, uint aMask) = gtfFormat switch
        {
            0x82 => (0x7C00u, 0x03E0u, 0x001Fu, 0x8000u),
            0x83 => (0x0F00u, 0x00F0u, 0x000Fu, 0xF000u),
            _ => (0xF800u, 0x07E0u, 0x001Fu, 0u),
        };
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), pfFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(92, 4), rMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(96, 4), gMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(100, 4), bMask);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(104, 4), aMask);

        for (int i = 0; i < 16; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(dds.AsSpan(128 + i * 2, 2), pixelValue);

        var (ddsPixels, dw, dh) = TextureDecoder.DecodeToBgraRaw(dds, dds.Length, scaleAndCenter: false);
        Assert.NotNull(ddsPixels);
        try
        {
            Assert.Equal(4, dw);
            Assert.Equal(4, dh);
            Assert.Equal(expectedB, ddsPixels![0]);
            Assert.Equal(expectedG, ddsPixels[1]);
            Assert.Equal(expectedR, ddsPixels[2]);
            Assert.Equal(expectedA, ddsPixels[3]);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(ddsPixels!);
        }
    }

    private static byte[] BuildCompressedDds(uint fourCc, int width, int height, int mipCount, byte[] payload, uint caps2 = 0)
    {
        byte[] dds = new byte[128 + payload.Length];
        "DDS "u8.CopyTo(dds);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124);
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(12, 4), height);
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(28, 4), mipCount);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80, 4), 0x4u); // DDPF_FOURCC
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(84, 4), fourCc);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(112, 4), caps2);
        payload.CopyTo(dds, 128);
        return dds;
    }

    [Fact]
    public void TextureDecoder_TryDecodeToCompressed_Dxt1OpaqueAndTransparent_MatchesBgraRoundTrip()
    {
        const uint fourCcDxt1 = 0x31545844; // "DXT1"

        // 8x8 with full mip chain (8x8=32B, 4x4=8B, 2x2=8B, 1x1=8B -> 56B total).
        byte[] opaquePayload = new byte[56];
        for (int i = 0; i < 4; i++)
        {
            int o = i * 8;
            BinaryPrimitives.WriteUInt16LittleEndian(opaquePayload.AsSpan(o, 2), 0xF800); // c0 > c1 (4-color opaque)
            BinaryPrimitives.WriteUInt16LittleEndian(opaquePayload.AsSpan(o + 2, 2), 0x001F);
            BinaryPrimitives.WriteUInt32LittleEndian(opaquePayload.AsSpan(o + 4, 4), 0xFFFFFFFFu);
        }

        byte[] opaqueDds = BuildCompressedDds(fourCcDxt1, 8, 8, 4, opaquePayload);
        Assert.True(TextureDecoder.TryDecodeToCompressed(opaqueDds, opaqueDds.Length, out var opaqueBc));
        Assert.NotNull(opaqueBc);
        Assert.Equal(CompressedTextureFormat.Bc1, opaqueBc!.Format);
        Assert.Equal(4, opaqueBc.MipCount);
        Assert.False(opaqueBc.HasMeaningfulAlpha);

        var roundTrip = TextureDecoder.TryDecompressCompressedToBgra(opaqueBc);
        var (expected, ew, eh) = TextureDecoder.DecodeToBgraRaw(opaqueDds, opaqueDds.Length, scaleAndCenter: false);
        Assert.NotNull(roundTrip);
        Assert.NotNull(expected);
        try
        {
            Assert.Equal(ew, roundTrip!.Value.Width);
            Assert.Equal(eh, roundTrip.Value.Height);
            Assert.Equal(expected!.AsSpan(0, ew * eh * 4).ToArray(), roundTrip.Value.BgraPixels);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(expected!);
        }

        // Transparent DXT1 block (c0 <= c1 and index 3 present).
        byte[] transPayload = new byte[56];
        BinaryPrimitives.WriteUInt16LittleEndian(transPayload.AsSpan(0, 2), 0x001F);
        BinaryPrimitives.WriteUInt16LittleEndian(transPayload.AsSpan(2, 2), 0xF800);
        BinaryPrimitives.WriteUInt32LittleEndian(transPayload.AsSpan(4, 4), 0x00000003u); // pixel 0 has index 3 -> alpha 0
        byte[] transDds = BuildCompressedDds(fourCcDxt1, 8, 8, 4, transPayload);
        Assert.True(TextureDecoder.TryDecodeToCompressed(transDds, transDds.Length, out var transBc));
        Assert.True(transBc!.HasMeaningfulAlpha);
    }

    [Fact]
    public void TextureDecoder_TryDecodeToCompressed_Bc2AndBc3AlphaEdgeCases()
    {
        const uint fourCcDxt3 = 0x33545844; // "DXT3"
        const uint fourCcDxt5 = 0x35545844; // "DXT5"

        // BC2 opaque (all 0xFF nibbles) vs transparent (one 0xE nibble = 238 < 250).
        byte[] bc2Opaque = new byte[16];
        bc2Opaque.AsSpan(0, 8).Fill(0xFF);
        Assert.False(TextureDecoder.HasMeaningfulAlphaInCompressedMip0(CompressedTextureFormat.Bc2, bc2Opaque));
        bc2Opaque[0] = 0xFE;
        Assert.True(TextureDecoder.HasMeaningfulAlphaInCompressedMip0(CompressedTextureFormat.Bc2, bc2Opaque));

        // BC3 edge case: a0 == a1 == 255 with index 6 -> alpha 0!
        byte[] bc3Edge = new byte[16];
        bc3Edge[0] = 255;
        bc3Edge[1] = 255;
        bc3Edge[2] = 6; // pixel 0 index == 6 -> 0
        byte[] bc3Dds = BuildCompressedDds(fourCcDxt5, 4, 4, 1, bc3Edge);
        Assert.True(TextureDecoder.TryDecodeToCompressed(bc3Dds, bc3Dds.Length, out var bc3));
        Assert.Equal(CompressedTextureFormat.Bc3, bc3!.Format);
        Assert.True(bc3.HasMeaningfulAlpha);

        // BC3 opaque (a0 > a1 and both 255).
        byte[] bc3Opaque = new byte[16];
        bc3Opaque[0] = 255;
        bc3Opaque[1] = 250;
        Assert.False(TextureDecoder.HasMeaningfulAlphaInCompressedMip0(CompressedTextureFormat.Bc3, bc3Opaque));

        // Large single-mip DDS falls back to false so GPU GenerateMips runs instead.
        byte[] largeSingleMip = BuildCompressedDds(fourCcDxt3, 64, 64, 1, new byte[16 * 16 * 16]);
        Assert.False(TextureDecoder.TryDecodeToCompressed(largeSingleMip, largeSingleMip.Length, out _));

        // Non-multiple-of-4 dimensions fall back to false.
        byte[] oddDims = BuildCompressedDds(fourCcDxt3, 6, 6, 1, new byte[64]);
        Assert.False(TextureDecoder.TryDecodeToCompressed(oddDims, oddDims.Length, out _));
    }

    [Fact]
    public async Task GameFarcArchive_ConcurrentReadsAndDispose_Succeed()
    {
        byte[] p1 = Encoding.UTF8.GetBytes("concurrent-payload-alpha-123456");
        byte[] p2 = Encoding.UTF8.GetBytes("concurrent-payload-beta-7890123456");
        string path = Path.Combine(_tempDir, "concurrent.farc");
        File.WriteAllBytes(path, BuildFarc(p1, p2));

        using var archive = GameFarcArchive.TryOpen(path);
        Assert.NotNull(archive);
        var sha1 = new Sha1Digest(SHA1.HashData(p1));
        var sha2 = new Sha1Digest(SHA1.HashData(p2));

        var tasks = new Task[16];
        for (int i = 0; i < tasks.Length; i++)
        {
            int idx = i;
            tasks[i] = Task.Run(() =>
            {
                for (int j = 0; j < 20; j++)
                {
                    var expected = ((idx + j) & 1) == 0 ? p1 : p2;
                    var hash = ((idx + j) & 1) == 0 ? sha1 : sha2;
                    Assert.Equal(expected, archive!.TryExtract(hash));
                }
            });
        }
        await Task.WhenAll(tasks);
    }
}
