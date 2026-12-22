using System;
using System.Buffers.Binary;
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
    public void Ps3MakeSfo_MultiByteStringsCrossingTruncationBoundary_DecodeCleanly()
    {
        // 42 x 3-byte CJK chars = 126 UTF-8 bytes; with " by XY" the SUB_TITLE
        // (maxLen 128) hits the truncation boundary mid-character.
        string displayName = new string('\u661F', 42);
        byte[] sfoBytes = Ps3SaveFormatter.MakeSfo(
            displayName,
            "BCES01663LEVEL00000001",
            "XY",
            new string('\u661F', 42) + " description",
            gameVersion: 3);

        string sfoPath = Path.Combine(_tempDir, "PARAM.SFO");
        File.WriteAllBytes(sfoPath, sfoBytes);

        SfoData parsed = SfoReader.GetLevelData(sfoPath);

        Assert.NotNull(parsed.Title);
        Assert.EndsWith("...", parsed.Title);
        Assert.DoesNotContain('\uFFFD', parsed.Title);

        string description = new string('\u661F', 42) + " description";
        Assert.NotNull(parsed.Description);
        Assert.DoesNotContain('\uFFFD', parsed.Description);
    }

    [Fact]
    public void Ps4MakeSfo_MultiByteStringsCrossingTruncationBoundary_DecodeCleanly()
    {
        // SUBTITLE (maxLen 128) truncation lands inside the last multi-byte character.
        string displayName = new string('\u661F', 42);
        byte[] sfoBytes = Ps4SaveFormatter.MakeSfo(
            displayName,
            "CUSA00063x00LEVEL00000001",
            "XY",
            new string('\u661F', 42) + " description",
            "CUSA00063",
            512);

        string sceSysDir = Path.Combine(_tempDir, "sce_sys");
        Directory.CreateDirectory(sceSysDir);
        string sfoPath = Path.Combine(sceSysDir, "param.sfo");
        File.WriteAllBytes(sfoPath, sfoBytes);

        SfoData parsed = SfoReader.GetLevelData(sfoPath);

        Assert.NotNull(parsed.Title);
        Assert.EndsWith("...", parsed.Title);
        Assert.DoesNotContain('\uFFFD', parsed.Title);

        Assert.NotNull(parsed.Description);
        Assert.DoesNotContain('\uFFFD', parsed.Description);
    }

    [Fact]
    public void DecodeToBgraRaw_TruncatedDds_DoesNotExposeStaleArrayPoolBytes()
    {
        // Minimal 128-byte DDS header describing a 4x4 A8R8G8B8 texture, followed by
        // only 4 bytes of pixel data (a truncated texture). The decoder must not leak
        // stale ArrayPool bytes into the unwritten trailing pixels.
        byte[] dds = new byte[128 + 4];
        "DDS "u8.CopyTo(dds);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4), 124);   // header size
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(12), 4);     // height
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(16), 4);     // width
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80), 0x1);  // DDPF_ALPHAPIXELS
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88), 32);   // pitch/bpp bit count
        for (int i = 0; i < 4; i++) dds[128 + i] = 0x11;

        // Pollute the pool: rent + fill + immediately return so the next same-size rent
        // likely hands back this dirty buffer.
        byte[] polluted = System.Buffers.ArrayPool<byte>.Shared.Rent(64);
        Array.Fill<byte>(polluted, 0xAA);
        System.Buffers.ArrayPool<byte>.Shared.Return(polluted);

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(dds, scaleAndCenter: false);

        Assert.NotNull(pixels);
        Assert.Equal(4, w);
        Assert.Equal(4, h);
        // The first pixel came from the truncated source; every unwritten byte must be zero.
        for (int i = 4; i < pixels.Length; i++) Assert.Equal(0, pixels[i]);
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
    public void Unswizzle_CorruptHugeMipCount_DoesNotThrowOrOverAllocate()
    {
        // A corrupt GTF claiming 255 mips on a 4x4 texture used to balloon the allocation via
        // wrapped shift math. The loop now stops at the first 1x1 mip, so the result stays small.
        byte[] data = new byte[80]; // mip0 (64) + mip1 (16) of an A8R8G8B8 4x4 texture
        const byte FMT_A8R8G8B8 = 0x85;

        byte[] unswizzled = TextureDecoder.Unswizzle(data, FMT_A8R8G8B8, width: 4, height: 4, mipCount: 255);

        Assert.NotNull(unswizzled);
        Assert.True(unswizzled.Length <= 128, $"Over-allocated for a 4x4 texture with mipCount=255: {unswizzled.Length} bytes.");
    }

    [Fact]
    public void Unswizzle_CorruptMipCount_OverflowBoundReturnsOriginalData()
    {
        // 4096x8192 DXT5 with mipCount=255: the old size accumulation overflowed int (and would
        // have attempted a multi-gigabyte rental). The 32 MiB sane bound returns the input instead.
        byte[] data = new byte[64];
        const byte FMT_DXT5 = 0x88;

        byte[] result = TextureDecoder.Unswizzle(data, FMT_DXT5, width: 4096, height: 8192, mipCount: 255);

        Assert.Same(data, result);
    }

    [Fact]
    public void DecodeToBgraRaw_GtfWithCorruptMipCount_DoesNotThrow()
    {
        // 4x4 FMT_A8R8G8B8 GTF whose header claims mipCount=255 while the payload only holds
        // 2 mips worth of data: decoding must complete cleanly instead of throwing or over-allocating.
        const int mip0Bytes = 4 * 4 * 4;
        const int mip1Bytes = 2 * 2 * 4;
        int payloadLen = mip0Bytes + mip1Bytes;

        byte[] gtf = new byte[44 + 8 + payloadLen];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x85;    // FMT_A8R8G8B8 (swizzled)
        gtf[0x15] = 255;     // corrupt mipCount
        gtf[0x1C] = 0; gtf[0x1D] = 4;
        gtf[0x1E] = 0; gtf[0x1F] = 4;
        gtf[46] = 0; gtf[47] = 1; // numChunks = 1
        gtf[48] = 0; gtf[49] = (byte)payloadLen;
        gtf[50] = 0; gtf[51] = (byte)payloadLen;

        // A throw here fails the test, matching the "does not throw" requirement.
        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);

        Assert.NotNull(pixels);
        Assert.Equal(4, w);
        Assert.Equal(4, h);
        Assert.True(pixels!.Length <= 128, $"Over-allocated for a 4x4 GTF with mipCount=255: {pixels.Length} bytes.");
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

    private static (byte[]? pixels, int width, int height) AssertRejected(byte[] data)
    {
        // Malformed inputs must never surface an exception; they must be rejected.
        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(data, data.Length, scaleAndCenter: false);
        Assert.Null(pixels);
        Assert.Equal(0, w);
        Assert.Equal(0, h);
        return (pixels, w, h);
    }

    private static void InitTextureHeader(byte[] data, string magic)
    {
        // Writes the magic plus the method byte (' '), which the decoder requires to be
        // 0x20 or 0x62, and the GTF dimension/mip fields so GTF passes the dimension check.
        for (int i = 0; i < 3; i++) data[i] = (byte)magic[i];
        data[3] = (byte)' ';
        if (magic == "GTF")
        {
            data[0x14] = 0x85; // FMT_A8R8G8B8
            data[0x15] = 1;    // mipCount = 1
            data[0x1C] = 0; data[0x1D] = 4; // width = 4
            data[0x1E] = 0; data[0x1F] = 4; // height = 4
        }
    }

    private static byte[] MakeTexWithSingleUncompressedChunk(byte[] payload)
    {
        // Builds a minimal valid "TEX " resource with one uncompressed chunk.
        // TEX layout: seek to 4, padding ushort at 4..5, numChunks at 6..7, chunk table at 8.
        // The decoder also requires an overall buffer length of at least 44 bytes; 52 keeps
        // room for callers that reuse the buffer with GTF-style offsets (numChunks at 46).
        byte[] tex = new byte[Math.Max(52, 12 + payload.Length)];
        "TEX "u8.CopyTo(tex);
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(6), 1);    // numChunks = 1
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(8), (ushort)payload.Length);  // comp
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(10), (ushort)payload.Length); // decomp
        payload.CopyTo(tex, 12);
        return tex;
    }

    [Fact]
    public void DecodeToBgraRaw_NullInput_ReturnsNullInsteadOfThrowing()
    {
        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(null!, -1, scaleAndCenter: false);
        Assert.Null(pixels);
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }

    [Fact]
    public void DecodeToBgraRaw_DataLengthBeyondBuffer_IsRejected()
    {
        byte[] tex = MakeTexWithSingleUncompressedChunk(new byte[16]);
        // Declaring more data than the buffer actually holds must be rejected, not overrun.
        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(tex, tex.Length + 1, scaleAndCenter: false);
        Assert.Null(pixels);
        Assert.Equal(0, w);
        Assert.Equal(0, h);
    }

    [Theory]
    [InlineData(44)]
    [InlineData(45)]
    [InlineData(46)]
    [InlineData(47)]
    public void DecodeToBgraRaw_TruncatedGtfHeader_ReturnsNullWithoutThrowing(int length)
    {
        // GTF headers need bytes through 47 (chunk-count/mip fields); 44-47 byte inputs
        // must be rejected instead of throwing EndOfStreamException.
        byte[] full = new byte[44 + 8];
        "GTF "u8.CopyTo(full);
        full[0x14] = 0x85;
        full[0x15] = 1;
        full[0x1C] = 0; full[0x1D] = 0;
        full[0x1E] = 0; full[0x1F] = 0;
        full[46] = 0; full[47] = 0;

        byte[] truncated = new byte[length];
        Array.Copy(full, truncated, length);
        AssertRejected(truncated);
    }

    [Theory]
    [InlineData("TEXe")]
    [InlineData("GTFe")]
    [InlineData("GTFt")]
    [InlineData("TEXt")]
    public void DecodeToBgraRaw_EncryptedOrUnsupportedMethodBytes_ReturnsNull(string header)
    {
        // Encrypted ('e')/text ('t') resources are unsupported; only the 0x20 and 0x62
        // method bytes are decodable.
        byte[] data = MakeTexWithSingleUncompressedChunk(new byte[16]);
        for (int i = 0; i < 4; i++) data[i] = (byte)header[i];
        AssertRejected(data);
    }

    [Fact]
    public void DecodeToBgraRaw_GtfWithBinaryMethodByte_IsStillDecoded()
    {
        // Binary GTF resources use the 0x62 ('b') method byte and keep decoding.
        // Same 4x4 A8R8G8B8 layout as DecodeToBgraRaw_MultiMipGtf, single mip.
        const int payload = 4 * 4 * 4;
        byte[] gtf = new byte[44 + 8 + payload];
        "GTF "u8.CopyTo(gtf);
        gtf[3] = (byte)'b'; // binary method byte instead of 0x20
        gtf[0x14] = 0x85;   // FMT_A8R8G8B8
        gtf[0x15] = 1;      // mipCount
        gtf[0x1C] = 0; gtf[0x1D] = 4; // width
        gtf[0x1E] = 0; gtf[0x1F] = 4; // height
        gtf[46] = 0; gtf[47] = 1;
        gtf[49] = (byte)payload; gtf[51] = (byte)payload;
        for (int i = 0; i < payload; i += 4)
        {
            gtf[52 + i + 0] = 0xFF; // A (big-endian ARGB)
            gtf[52 + i + 1] = 0x11; // R
            gtf[52 + i + 2] = 0x22; // G
            gtf[52 + i + 3] = 0x33; // B
        }

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);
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
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(65535)]
    public void DecodeToBgraRaw_NumChunksExceedsRemainingStream_ReturnsNull(ushort declaredChunks)
    {
        foreach (string magic in new[] { "TEX", "GTF" })
        {
            // TEX keeps numChunks at 6..7, GTF moves it to 46..47. Buffers stay >= 44 bytes
            // so the declared chunk count (not the overall length check) triggers rejection.
            bool isTex = magic == "TEX";
            byte[] tex = MakeTexWithSingleUncompressedChunk(new byte[16]);
            InitTextureHeader(tex, magic);
            int numChunksOffset = isTex ? 6 : 46;
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(numChunksOffset), declaredChunks);
            AssertRejected(tex);
        }
    }

    [Theory]
    [InlineData(600, 65535)] // chunk table total is ~39 MB, just over the 32 MB safety limit
    [InlineData(600, 0)]     // zero-size payload chunks carry nothing
    [InlineData(0, 16)]      // zero chunks => zero total decompressed size
    public void DecodeToBgraRaw_TotalDecompSizeOutOfRange_ReturnsNull(int numChunks, ushort chunkSize)
    {
        foreach (string magic in new[] { "TEX", "GTF" })
        {
            bool isTex = magic == "TEX";
            int numChunksOffset = isTex ? 6 : 46;
            int tableStart = isTex ? 8 : 48;
            byte[] data = new byte[Math.Max(44, tableStart + numChunks * 4)];
            InitTextureHeader(data, magic);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(numChunksOffset), (ushort)numChunks);
            for (int c = 0; c < numChunks; c++)
            {
                int tableOffset = tableStart + c * 4;
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(tableOffset, 2), chunkSize);     // comp (big-endian)
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(tableOffset + 2, 2), chunkSize); // decomp (big-endian)
            }
            AssertRejected(data);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_TruncatedChunkPayload_ReturnsNullWithoutThrowing()
    {
        foreach (string magic in new[] { "TEX", "GTF" })
        {
            // Chunk table promises 64 compressed bytes but the buffer only holds 4 trailing
            // bytes (TEX: 32 remaining after the table, GTF: 4), so both fall short of comp.
            // TEX buffers must be at least 44 bytes long for the decoder's overall length gate.
            bool isTex = magic == "TEX";
            int numChunksOffset = isTex ? 6 : 46;
            int tableStart = isTex ? 8 : 48;
            byte[] tex = new byte[Math.Max(44, tableStart + 4 + 4)];
            InitTextureHeader(tex, magic);
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(numChunksOffset), 1);
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(tableStart, 2), 64);          // comp = 64 (> remaining bytes)
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(tableStart + 2, 2), 128);     // decomp = 128 (> comp => zlib path)
            Array.Fill(tex, (byte)0xDE, tableStart + 4, 4);
            AssertRejected(tex);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_CorruptZlibChunk_ReturnsNullWithoutThrowing()
    {
        foreach (string magic in new[] { "TEX", "GTF" })
        {
            // Compressed chunk: comp != decomp, payload is not valid zlib data.
            ushort decompSize = 64;
            byte[] garbage = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 };
            bool isTex = magic == "TEX";
            int numChunksOffset = isTex ? 6 : 46;
            int tableStart = isTex ? 8 : 48;
            byte[] tex = new byte[Math.Max(44, tableStart + 4 + garbage.Length)];
            InitTextureHeader(tex, magic);
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(numChunksOffset), 1);
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(tableStart, 2), (ushort)garbage.Length); // comp
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(tableStart + 2, 2), decompSize);         // decomp (> comp => zlib path)
            Array.Copy(garbage, 0, tex, tableStart + 4, garbage.Length);
            AssertRejected(tex);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_TruncatedZlibStream_ReturnsNullWithoutThrowing()
    {
        // Valid zlib stream truncated mid-data: comp < decomp but the stream ends early.
        byte[] raw = new byte[256];
        using var ms = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }
        byte[] compressed = ms.ToArray();
        byte[] truncatedCompressed = new byte[compressed.Length / 2];
        Array.Copy(compressed, truncatedCompressed, truncatedCompressed.Length);

        // GTF keeps the decode path; declare decomp 256 with the truncated comp size.
        byte[] gtf = new byte[52 + truncatedCompressed.Length];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x85;
        gtf[0x15] = 1;
        gtf[0x1C] = 0; gtf[0x1D] = 16;
        gtf[0x1E] = 0; gtf[0x1F] = 16;
        gtf[46] = 0; gtf[47] = 1;
        gtf[49] = (byte)truncatedCompressed.Length;
        gtf[50] = 1; gtf[51] = 0; // decomp = 256
        Array.Copy(truncatedCompressed, 0, gtf, 52, truncatedCompressed.Length);
        AssertRejected(gtf);
    }

    [Theory]
    [InlineData(0, 4, 1)]  // zero width
    [InlineData(4, 0, 1)]  // zero height
    [InlineData(0, 0, 0)]  // zero dimensions and zero mipmaps
    [InlineData(4, 4, 0)]  // zero mipmaps
    [InlineData(0x7FFF, 0x7FFF, 1)] // 32767 x 32767 overflows every buffer the decoder can carve
    public void DecodeToBgraRaw_GtfBadDimensions_ReturnsNullWithoutThrowing(int width, int height, int mipCount)
    {
        byte[] gtf = new byte[44 + 8];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x85; // FMT_A8R8G8B8 (swizzled)
        gtf[0x15] = (byte)mipCount;
        gtf[0x1C] = (byte)(width >> 8); gtf[0x1D] = (byte)width;
        gtf[0x1E] = (byte)(height >> 8); gtf[0x1F] = (byte)height;
        gtf[46] = 0; gtf[47] = 1;
        gtf[49] = 0x08; gtf[51] = 0x08; // 8-byte uncompressed chunk
        AssertRejected(gtf);
    }

    private static byte[] CompressBytes(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(data, 0, data.Length);
        }
        return ms.ToArray();
    }

    private static byte[] BuildMultiChunkGtf(int width, int height, (byte[] payload, bool compress)[] chunks)
    {
        byte[][] encoded = chunks.Select(c => c.compress ? CompressBytes(c.payload) : c.payload).ToArray();
        int headerLength = 48 + chunks.Length * 4; // numChunks at 46..47, chunk table at 48..
        byte[] gtf = new byte[headerLength + encoded.Sum(e => e.Length)];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x85; // FMT_A8R8G8B8 (swizzled)
        gtf[0x15] = 1;    // mipCount = 1
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x1C), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(0x1E), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(46), (ushort)chunks.Length);

        int tablePos = 48;
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(tablePos), (ushort)encoded[i].Length); // comp
            BinaryPrimitives.WriteUInt16BigEndian(gtf.AsSpan(tablePos + 2), (ushort)chunks[i].payload.Length); // decomp
            tablePos += 4;
        }
        int dataPos = headerLength;
        foreach (byte[] chunk in encoded)
        {
            chunk.CopyTo(gtf, dataPos);
            dataPos += chunk.Length;
        }
        return gtf;
    }

    private static byte[] MakeArgbPayload(int pixelCount, byte a, byte r, byte g, byte b)
    {
        byte[] payload = new byte[pixelCount * 4];
        for (int i = 0; i < pixelCount; i++)
        {
            payload[i * 4 + 0] = a;
            payload[i * 4 + 1] = r;
            payload[i * 4 + 2] = g;
            payload[i * 4 + 3] = b;
        }
        return payload;
    }

    private static void AssertBgraPixels(byte[] pixels, int pixelCount, byte b, byte g, byte r, byte a)
    {
        Assert.True(pixels.Length >= pixelCount * 4);
        for (int i = 0; i < pixelCount; i++)
        {
            Assert.Equal(b, pixels[i * 4 + 0]);
            Assert.Equal(g, pixels[i * 4 + 1]);
            Assert.Equal(r, pixels[i * 4 + 2]);
            Assert.Equal(a, pixels[i * 4 + 3]);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_GtfMultiChunkCompressed_DecodesAllChunks()
    {
        byte[] payload = MakeArgbPayload(16, 0xFF, 0x11, 0x22, 0x33);
        byte[] gtf = BuildMultiChunkGtf(4, 4, [
            (payload[..32], compress: true),
            (payload[32..], compress: true),
        ]);

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            AssertBgraPixels(pixels, 16, 0x33, 0x22, 0x11, 0xFF);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }
    }

    [Fact]
    public void DecodeToBgraRaw_GtfMixedCompressedAndUncompressedChunks_DecodesAllChunks()
    {
        byte[] payload = MakeArgbPayload(16, 0x80, 0x44, 0x55, 0x66);
        byte[] gtf = BuildMultiChunkGtf(4, 4, [
            (payload[..16], compress: false),
            (payload[16..48], compress: true),
            (payload[48..], compress: true),
        ]);

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(gtf, gtf.Length, scaleAndCenter: false);
        Assert.NotNull(pixels);
        try
        {
            Assert.Equal(4, w);
            Assert.Equal(4, h);
            AssertBgraPixels(pixels, 16, 0x66, 0x55, 0x44, 0x80);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(pixels!);
        }
    }

    private static byte[] BuildMultiChunkTex((byte[] payload, bool compress)[] chunks)
    {
        byte[][] encoded = chunks.Select(c => c.compress ? CompressBytes(c.payload) : c.payload).ToArray();
        int headerLength = 8 + chunks.Length * 4; // numChunks at 6..7, chunk table at 8..
        byte[] tex = new byte[Math.Max(44, headerLength + encoded.Sum(e => e.Length))];
        "TEX "u8.CopyTo(tex);
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(6), (ushort)chunks.Length);

        int tablePos = 8;
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(tablePos), (ushort)encoded[i].Length); // comp
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(tablePos + 2), (ushort)chunks[i].payload.Length); // decomp
            tablePos += 4;
        }
        int dataPos = headerLength;
        foreach (byte[] chunk in encoded)
        {
            chunk.CopyTo(tex, dataPos);
            dataPos += chunk.Length;
        }
        return tex;
    }

    [Fact]
    public void DecodeToBgraRaw_TexMultiChunkCompressed_ReturnsDecompressedPayload()
    {
        byte[] payload = new byte[32];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(0x10 + i);
        byte[] tex = BuildMultiChunkTex([
            (payload[..16], compress: true),
            (payload[16..], compress: true),
        ]);

        var (pixels, w, h) = TextureDecoder.DecodeToBgraRaw(tex, tex.Length, scaleAndCenter: false);

        Assert.Equal(0, w);
        Assert.Equal(0, h);
        Assert.Equal(payload, pixels);
    }

    private static byte[] BuildTexWrappedPng(int width, int height)
    {
        byte[] png = TextureDecoder.EncodeBgraToPng(new byte[width * height * 4], width, height);
        int third = png.Length / 3;
        return BuildMultiChunkTex([
            (png[..third], compress: true),
            (png[third..(2 * third)], compress: true),
            (png[(2 * third)..], compress: true),
        ]);
    }

    [Fact]
    public void DecodeToBitmapSourceCentered_TexWrappedPng_NoScale_PreservesOriginalResolution()
    {
        byte[] tex = BuildTexWrappedPng(64, 32);

        var (decoded, outW, outH) = WpfImageHelper.DecodeToBitmapSourceCentered(tex, tex.Length, scaleAndCenter: false);

        Assert.NotNull(decoded);
        Assert.Equal(64, outW);
        Assert.Equal(32, outH);
    }

    [Fact]
    public void DecodeToBitmapSourceCentered_TexWrappedPng_ScaleAndCenter_Gives320x176()
    {
        byte[] tex = BuildTexWrappedPng(64, 32);

        var (decoded, outW, outH) = WpfImageHelper.DecodeToBitmapSourceCentered(tex, tex.Length, scaleAndCenter: true);

        Assert.NotNull(decoded);
        Assert.Equal(320, outW);
        Assert.Equal(176, outH);
    }

    [Fact]
    public void DecodeToBitmapSourceCentered_TexWrappedDds_DecodesEmbeddedDds()
    {
        byte[] dds = new byte[128 + 4 * 4 * 4];
        "DDS "u8.CopyTo(dds);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4), 124);
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(12), 4); // height
        BinaryPrimitives.WriteInt32LittleEndian(dds.AsSpan(16), 4); // width
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(80), 0x1); // DDPF_ALPHAPIXELS
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88), 32);
        for (int i = 0; i < 4 * 4 * 4; i++) dds[128 + i] = (byte)(0x11 * (i % 16) + 1);

        byte[] tex = BuildMultiChunkTex([(dds, compress: true)]);

        var (decoded, outW, outH) = WpfImageHelper.DecodeToBitmapSourceCentered(tex, tex.Length, scaleAndCenter: false);
        Assert.NotNull(decoded);
        Assert.Equal(4, outW);
        Assert.Equal(4, outH);

        var (centered, centeredW, centeredH) = WpfImageHelper.DecodeToBitmapSourceCentered(tex, tex.Length, scaleAndCenter: true);
        Assert.NotNull(centered);
        Assert.Equal(320, centeredW);
        Assert.Equal(176, centeredH);
    }

    [Fact]
    public void DecodeToBitmapSourceCentered_OversizedBuffer_HonorsDataLength()
    {
        byte[] png = TextureDecoder.EncodeBgraToPng(new byte[32 * 16 * 4], 32, 16);
        byte[] oversized = new byte[png.Length + 512];
        png.CopyTo(oversized, 0);
        Array.Fill(oversized, (byte)0xFF, png.Length, 512);

        var (decoded, outW, outH) = WpfImageHelper.DecodeToBitmapSourceCentered(oversized, png.Length, scaleAndCenter: false);

        Assert.NotNull(decoded);
        Assert.Equal(32, outW);
        Assert.Equal(16, outH);
    }

    [Fact]
    public void DecodeToBitmapSourceCentered_CorruptGtfOrTex_ReturnsNullWithoutThrowing()
    {
        byte[] badDimensionsGtf = new byte[52];
        "GTF "u8.CopyTo(badDimensionsGtf);
        badDimensionsGtf[0x14] = 0x85; // FMT_A8R8G8B8
        badDimensionsGtf[0x15] = 1;    // mipCount
        badDimensionsGtf[0x1C] = 0; badDimensionsGtf[0x1D] = 0; // width = 0
        badDimensionsGtf[0x1E] = 0; badDimensionsGtf[0x1F] = 4; // height = 4
        badDimensionsGtf[46] = 0; badDimensionsGtf[47] = 1;
        badDimensionsGtf[49] = 8; badDimensionsGtf[51] = 8;

        byte[] corruptZlibGtf = new byte[52 + 8];
        "GTF "u8.CopyTo(corruptZlibGtf);
        corruptZlibGtf[0x14] = 0x85;
        corruptZlibGtf[0x15] = 1;
        corruptZlibGtf[0x1C] = 0; corruptZlibGtf[0x1D] = 16;
        corruptZlibGtf[0x1E] = 0; corruptZlibGtf[0x1F] = 16;
        corruptZlibGtf[46] = 0; corruptZlibGtf[47] = 1;
        corruptZlibGtf[49] = 8; // comp
        corruptZlibGtf[50] = 1; corruptZlibGtf[51] = 0; // decomp = 256
        for (int i = 0; i < 8; i++) corruptZlibGtf[52 + i] = 0xDE;

        byte[] encryptedTex = MakeTexWithSingleUncompressedChunk(new byte[16]);
        encryptedTex[3] = (byte)'e';

        byte[] corruptZlibTex = new byte[Math.Max(44, 12 + 8)];
        "TEX "u8.CopyTo(corruptZlibTex);
        BinaryPrimitives.WriteUInt16BigEndian(corruptZlibTex.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16BigEndian(corruptZlibTex.AsSpan(8), 8);   // comp
        BinaryPrimitives.WriteUInt16BigEndian(corruptZlibTex.AsSpan(10), 64); // decomp
        for (int i = 0; i < 8; i++) corruptZlibTex[12 + i] = 0xDE;

        foreach (byte[] data in new[] { badDimensionsGtf, corruptZlibGtf, encryptedTex, corruptZlibTex })
        {
            foreach (bool scaleAndCenter in new[] { false, true })
            {
                var (decoded, outW, outH) = WpfImageHelper.DecodeToBitmapSourceCentered(data, data.Length, scaleAndCenter: scaleAndCenter);
                Assert.Null(decoded);
                Assert.Equal(0, outW);
                Assert.Equal(0, outH);
            }
        }
    }
}
