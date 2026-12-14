using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.Utils;

public class SaveFormatterAndTextureTests : IDisposable
{
    private readonly string _tempDir;

    public SaveFormatterAndTextureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_FormatterTests_" + Guid.NewGuid().ToString("N"));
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
    public void Ps3MakeSfo_RoundTripsThroughSfoReader()
    {
        byte[] sfoBytes = Ps3SaveFormatter.MakeSfo(
            "My Cool Level",
            "BCES01663LEVEL00000001",
            "CreatorOne",
            "A detailed description of the level.",
            gameVersion: 3);

        string sfoPath = Path.Combine(_tempDir, "PARAM.SFO");
        File.WriteAllBytes(sfoPath, sfoBytes);

        SfoData parsed = SfoReader.GetLevelData(sfoPath);
        Assert.Equal("My Cool Level by CreatorOne", parsed.Title);
        Assert.Equal("A detailed description of the level.", parsed.Description);

        byte[] pfd = Ps3SaveFormatter.MakePfd(4, sfoBytes, _tempDir);
        Assert.True(pfd.Length > 100);
        Assert.Equal("PFDB"u8.ToArray(), pfd[4..8]);
    }

    [Fact]
    public void Ps4MakeSfo_WritesValidPsfHeaderAndExpectedStrings()
    {
        byte[] sfoBytes = Ps4SaveFormatter.MakeSfo(
            "PS4 Level",
            "CUSA00063x00LEVEL00000001",
            "CreatorPs4",
            "PS4 description",
            "CUSA00063",
            512);

        Assert.Equal([0x00, 0x50, 0x53, 0x46], sfoBytes[0..4]);
        string ascii = Encoding.UTF8.GetString(sfoBytes);
        Assert.Contains("MAINTITLE", ascii);
        Assert.Contains("SUBTITLE", ascii);
        Assert.Contains("PS4 Level", ascii);
        Assert.Contains("CUSA00063", ascii);
    }

    [Fact]
    public void Ps4MakeSfo_RoundTripsThroughSfoReader()
    {
        byte[] sfoBytes = Ps4SaveFormatter.MakeSfo(
            "My Cool Level",
            "CUSA00063x00LEVEL00000001",
            "CreatorPs4",
            "A detailed description of the level.",
            "CUSA00063",
            512);

        string sceSysDir = Path.Combine(_tempDir, "sce_sys");
        Directory.CreateDirectory(sceSysDir);
        string sfoPath = Path.Combine(sceSysDir, "param.sfo");
        File.WriteAllBytes(sfoPath, sfoBytes);

        SfoData parsed = SfoReader.GetLevelData(sfoPath);
        Assert.Equal("My Cool Level by CreatorPs4", parsed.Title);
        Assert.Equal("A detailed description of the level.", parsed.Description);
    }

    [Fact]
    public void EncodeBgraToPng_AndCreateIconFromBytes_ProduceValidNonEmptyPng()
    {
        const int w = 32;
        const int h = 32;
        byte[] bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i + 0] = 0x20; // B
            bgra[i + 1] = 0x80; // G
            bgra[i + 2] = 0xF0; // R
            bgra[i + 3] = 0xFF; // A
        }

        byte[] png = TextureDecoder.EncodeBgraToPng(bgra, w, h);
        Assert.True(png.Length > 32);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[0..8]);

        // Regression test: passing raw PNG bytes to CreateIconFromBytes must return a valid centered 320x176 PNG (never 0 bytes)
        byte[] centeredPng = WpfImageHelper.CreateIconFromBytes(png);
        Assert.True(centeredPng.Length > 32);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], centeredPng[0..8]);

        var (decoded, outW, outH) = WpfImageHelper.DecodeToBitmapSourceCentered(centeredPng, centeredPng.Length, scaleAndCenter: false);
        Assert.NotNull(decoded);
        Assert.Equal(320, outW);
        Assert.Equal(176, outH);
    }

    [Fact]
    public void DecodeToBitmapSourceCentered_RawPng_NoScale_PreservesOriginalResolution()
    {
        // Regression test: PNG/JPG bytes decoded without scaling must keep their
        // full resolution instead of being forced down to a 320px preview width.
        const int w = 640;
        const int h = 360;
        byte[] bgra = new byte[w * h * 4];
        byte[] png = TextureDecoder.EncodeBgraToPng(bgra, w, h);

        var (decoded, outW, outH) = WpfImageHelper.DecodeToBitmapSourceCentered(png, png.Length, scaleAndCenter: false);
        Assert.NotNull(decoded);
        Assert.Equal(w, outW);
        Assert.Equal(h, outH);
    }

    [Fact]
    public void UpdateLevelInfo_UpdatesBackupAtomicallyAndPreservesContent()
    {
        string bkpDir = Path.Combine(_tempDir, "BCES01663LEVEL00000042");
        Directory.CreateDirectory(bkpDir);

        var info = new SlotInfo
        {
            NpHandle = "OriginalAuthor",
            Name = "Before Edit",
            Description = "Old Desc",
            RootLevelHash = Convert.ToHexStringLower(SHA1.HashData("root"u8)),
            GameVersion = 3,
            InitiallyLocked = false,
            IsSubLevel = false,
            Shareable = true
        };

        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, info);
        byte[] sltHash = SHA1.HashData(slt);
        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Convert.ToHexStringLower(sltHash)] = slt
        };

        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, sltHash, resources, bkpDir, isPs4: false);
        byte[] origSfo = Ps3SaveFormatter.MakeSfo("Before Edit", Path.GetFileName(bkpDir), "OriginalAuthor", "Old Desc", 3);
        File.WriteAllBytes(Path.Combine(bkpDir, "PARAM.SFO"), origSfo);
        File.WriteAllBytes(Path.Combine(bkpDir, "PARAM.PFD"), Ps3SaveFormatter.MakePfd(4, origSfo, bkpDir));

        SaveDataBuilder.UpdateLevelInfo(
            bkpDir,
            "After Edit",
            "New Desc",
            newIconPath: null,
            isLocked: true,
            isSubLevel: true,
            isShareable: false,
            viewService: null!);

        Assert.False(Directory.Exists(Path.Combine(bkpDir, "temp_repack")));
        Assert.False(Directory.Exists(Path.Combine(bkpDir, "temp_backup")));
        Assert.True(File.Exists(Path.Combine(bkpDir, "0")));
        Assert.True(File.Exists(Path.Combine(bkpDir, "PARAM.SFO")));
        Assert.True(File.Exists(Path.Combine(bkpDir, "PARAM.PFD")));

        SfoData updatedSfo = SfoReader.GetLevelData(Path.Combine(bkpDir, "PARAM.SFO"));
        Assert.Equal("After Edit by OriginalAuthor", updatedSfo.Title);
        Assert.Equal("New Desc", updatedSfo.Description);

        var (_, _, _, updatedSltHash, updatedHashes) = Far4Archive.ReadSaveArchive(bkpDir);
        byte[] updatedSlt = SltbProcessor.DecompressSltData(updatedHashes[Convert.ToHexStringLower(updatedSltHash)])!;
        var (locked, subLevel, shareable) = SltbProcessor.ReadSlotBools(updatedSlt);
        Assert.True(locked);
        Assert.True(subLevel);
        Assert.False(shareable);
    }

    [Fact]
    public void Unswizzle_MultiMipGtf_DoesNotOverwriteMip0()
    {
        const byte FMT_A8R8G8B8 = 0x85;
        // Mip 0: 4x4 (16 pixels * 4 bytes = 64 bytes), Mip 1: 2x2 (4 pixels * 4 bytes = 16 bytes)
        byte[] swizzled = new byte[80];
        Array.Fill(swizzled, (byte)0xAA, 0, 64);
        Array.Fill(swizzled, (byte)0x55, 64, 16);

        byte[] unswizzled = TextureDecoder.Unswizzle(swizzled, FMT_A8R8G8B8, width: 4, height: 4, mipCount: 2);
        try
        {
            for (int i = 0; i < 64; i++)
                Assert.Equal(0xAA, unswizzled[i]);

            for (int i = 64; i < 80; i++)
                Assert.Equal(0x55, unswizzled[i]);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(unswizzled);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_MultiMipGtf_PreservesMip0Pixels()
    {
        // Build a minimal GTF texture: 4x4 FMT_A8R8G8B8 (0x85) swizzled, 2 mipmaps, 1 uncompressed chunk
        const int mip0Bytes = 4 * 4 * 4; // 64
        const int mip1Bytes = 2 * 2 * 4; // 16
        int payloadLen = mip0Bytes + mip1Bytes;

        byte[] gtf = new byte[44 + 8 + payloadLen];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x85; // FMT_A8R8G8B8 (swizzled)
        gtf[0x15] = 2;    // mipCount = 2
        // width = 4, height = 4 at offset 0x1C..0x1F (big-endian)
        gtf[0x1C] = 0; gtf[0x1D] = 4;
        gtf[0x1E] = 0; gtf[0x1F] = 4;

        // numChunks = 1 at offset 46..47
        gtf[46] = 0; gtf[47] = 1;
        // chunk 0: comp == decomp == payloadLen at 48..51
        gtf[48] = 0; gtf[49] = (byte)payloadLen;
        gtf[50] = 0; gtf[51] = (byte)payloadLen;

        int dataStart = 52;
        // Mip 0 ARGB pixels: A=0xFF, R=0x11, G=0x22, B=0x33
        for (int i = 0; i < mip0Bytes; i += 4)
        {
            gtf[dataStart + i + 0] = 0xFF;
            gtf[dataStart + i + 1] = 0x11;
            gtf[dataStart + i + 2] = 0x22;
            gtf[dataStart + i + 3] = 0x33;
        }
        // Mip 1 ARGB pixels: A=0xFF, R=0xEE, G=0xDD, B=0xCC
        for (int i = mip0Bytes; i < payloadLen; i += 4)
        {
            gtf[dataStart + i + 0] = 0xFF;
            gtf[dataStart + i + 1] = 0xEE;
            gtf[dataStart + i + 2] = 0xDD;
            gtf[dataStart + i + 3] = 0xCC;
        }

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            for (int i = 0; i < mip0Bytes; i += 4)
            {
                Assert.Equal(0x33, pixels![i + 0]); // B
                Assert.Equal(0x22, pixels[i + 1]);  // G
                Assert.Equal(0x11, pixels[i + 2]);  // R
                Assert.Equal(0xFF, pixels[i + 3]);  // A
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_GtfXrgb_SwapsEndiannessAndForcesOpaqueAlpha()
    {
        // GTF FMT_X8R8G8B8 (0x89): big-endian XRGB pixels must be byte-reversed to BGRA with A=255
        const int mip0Bytes = 4 * 4 * 4;

        byte[] gtf = new byte[44 + 8 + mip0Bytes];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x89; // FMT_X8R8G8B8 (swizzled)
        gtf[0x15] = 1;    // mipCount = 1
        gtf[0x1C] = 0; gtf[0x1D] = 4;
        gtf[0x1E] = 0; gtf[0x1F] = 4;

        gtf[46] = 0; gtf[47] = 1;
        gtf[48] = 0; gtf[49] = (byte)mip0Bytes;
        gtf[50] = 0; gtf[51] = (byte)mip0Bytes;

        int dataStart = 52;
        // Big-endian XRGB: X=0x00, R=0x11, G=0x22, B=0x33
        for (int i = 0; i < mip0Bytes; i += 4)
        {
            gtf[dataStart + i + 0] = 0x00; // X
            gtf[dataStart + i + 1] = 0x11; // R
            gtf[dataStart + i + 2] = 0x22; // G
            gtf[dataStart + i + 3] = 0x33; // B
        }

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            for (int i = 0; i < mip0Bytes; i += 4)
            {
                Assert.Equal(0x33, pixels![i + 0]); // B
                Assert.Equal(0x22, pixels[i + 1]);  // G
                Assert.Equal(0x11, pixels[i + 2]);  // R
                Assert.Equal(0xFF, pixels[i + 3]);  // A forced opaque
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_DdsBgrx_KeepsChannelOrderAndForcesOpaqueAlpha()
    {
        // DDS with 32-bit X8R8G8B8 (no fourCC): little-endian BGRX bytes must stay in place with A=255
        byte[] dds = new byte[128 + 16];
        "DDS "u8.CopyTo(dds);
        BitConverter.GetBytes((uint)124).CopyTo(dds, 4); // headerSize
        BitConverter.GetBytes(4).CopyTo(dds, 12);        // height
        BitConverter.GetBytes(4).CopyTo(dds, 16);        // width
        BitConverter.GetBytes((uint)0x00000040).CopyTo(dds, 80); // pfFlags: DDPF_RGB only (bit 2 = fourCC must be clear)
        BitConverter.GetBytes(32u).CopyTo(dds, 88);      // bitCount

        // Little-endian BGRX: B=0x33, G=0x22, R=0x11, X unused (test both zero and set garbage byte)
        for (int i = 0; i < 16; i += 4)
        {
            dds[128 + i + 0] = 0x33; // B
            dds[128 + i + 1] = 0x22; // G
            dds[128 + i + 2] = 0x11; // R
            dds[128 + i + 3] = (byte)(i == 0 ? 0x00 : 0xAB); // X byte varies
        }

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(dds, dds.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            for (int i = 0; i < 16; i += 4)
            {
                Assert.Equal(0x33, pixels![i + 0]); // B
                Assert.Equal(0x22, pixels[i + 1]);  // G
                Assert.Equal(0x11, pixels[i + 2]);  // R
                Assert.Equal(0xFF, pixels[i + 3]);  // A forced opaque regardless of X
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_DdsArgb_PreservesChannelsAndAlpha()
    {
        // DDS with DDPF_RGB | DDPF_ALPHAPIXELS and bitCount 32: little-endian [B, G, R, A]
        // bytes are already Bgra32 order and must be copied through unchanged, alpha included.
        byte[] dds = new byte[128 + 16];
        "DDS "u8.CopyTo(dds);
        BitConverter.GetBytes((uint)124).CopyTo(dds, 4); // headerSize
        BitConverter.GetBytes(4).CopyTo(dds, 12);        // height
        BitConverter.GetBytes(4).CopyTo(dds, 16);        // width
        BitConverter.GetBytes((uint)0x41).CopyTo(dds, 80); // pfFlags: DDPF_RGB | DDPF_ALPHAPIXELS
        BitConverter.GetBytes(32u).CopyTo(dds, 88);      // bitCount

        for (int i = 0; i < 16; i += 4)
        {
            dds[128 + i + 0] = 0x33; // B
            dds[128 + i + 1] = 0x22; // G
            dds[128 + i + 2] = 0x11; // R
            dds[128 + i + 3] = (byte)(i == 0 ? 0x80 : 0x00); // non-opaque alpha (both values)
        }

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(dds, dds.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            for (int i = 0; i < 16; i += 4)
            {
                Assert.Equal(0x33, pixels![i + 0]); // B preserved in place
                Assert.Equal(0x22, pixels[i + 1]);  // G preserved in place
                Assert.Equal(0x11, pixels[i + 2]);  // R preserved in place
                Assert.Equal(i == 0 ? (byte)0x80 : (byte)0x00, pixels[i + 3]); // exact alpha
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_GtfArgb_SwapsEndiannessAndPreservesAlpha()
    {
        // Big-endian PS3 GTF FMT_A8R8G8B8 (0x85): [A, R, G, B] bytes must be reversed to
        // [B, G, R, A] with the alpha value (including semi-transparent) preserved.
        const int mip0Bytes = 4 * 4 * 4;

        byte[] gtf = new byte[44 + 8 + mip0Bytes];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x85; // FMT_A8R8G8B8 (swizzled)
        gtf[0x15] = 1;    // mipCount = 1
        gtf[0x1C] = 0; gtf[0x1D] = 4;
        gtf[0x1E] = 0; gtf[0x1F] = 4;

        gtf[46] = 0; gtf[47] = 1;
        gtf[48] = 0; gtf[49] = (byte)mip0Bytes;
        gtf[50] = 0; gtf[51] = (byte)mip0Bytes;

        int dataStart = 52;
        // Big-endian ARGB with a semi-transparent alpha of 0x80
        for (int i = 0; i < mip0Bytes; i += 4)
        {
            gtf[dataStart + i + 0] = 0x80; // A (first byte big-endian)
            gtf[dataStart + i + 1] = 0x11; // R
            gtf[dataStart + i + 2] = 0x22; // G
            gtf[dataStart + i + 3] = 0x33; // B
        }

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            for (int i = 0; i < mip0Bytes; i += 4)
            {
                Assert.Equal(0x33, pixels![i + 0]); // B
                Assert.Equal(0x22, pixels[i + 1]);  // G
                Assert.Equal(0x11, pixels[i + 2]);  // R
                Assert.Equal(0x80, pixels[i + 3]);  // semi-transparent alpha preserved
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    public void DecodeToBgraRaw_DdsUnsupportedBitCount_ReturnsNull(uint bitCount)
    {
        // Uncompressed 16/24-bit DDS headers must not be misread as 32-bit pixels.
        byte[] dds = new byte[128 + 64];
        "DDS "u8.CopyTo(dds);
        BitConverter.GetBytes((uint)124).CopyTo(dds, 4); // headerSize
        BitConverter.GetBytes(4).CopyTo(dds, 12);        // height
        BitConverter.GetBytes(4).CopyTo(dds, 16);        // width
        BitConverter.GetBytes((uint)0x40).CopyTo(dds, 80); // pfFlags: DDPF_RGB only
        BitConverter.GetBytes(bitCount).CopyTo(dds, 88);   // bitCount

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(dds, dds.Length, scaleAndCenter: false);
        Assert.Null(pixels);
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }

    [Theory]
    [InlineData(0x80000000u)] // 4 + headerSize would wrap to a negative int
    [InlineData(0xFFFCu)]     // 4 + headerSize would wrap uint to a value <= headerSize
    [InlineData(uint.MaxValue)]
    public void DecodeToBgraRaw_DdsMalformedHeaderSize_RejectsInsteadOfOverflowing(uint badHeaderSize)
    {
        // Malformed DDS whose declared headerSize would overflow (int)(4 + headerSize).
        // Must return (null, 0, 0) like any other invalid texture, never throw.
        byte[] dds = new byte[144];
        "DDS "u8.CopyTo(dds);
        BitConverter.GetBytes(badHeaderSize).CopyTo(dds, 4); // headerSize
        BitConverter.GetBytes(4).CopyTo(dds, 12);            // height (valid-looking)
        BitConverter.GetBytes(4).CopyTo(dds, 16);            // width

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(dds, dds.Length, scaleAndCenter: false);
        Assert.Null(pixels);
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }
}
