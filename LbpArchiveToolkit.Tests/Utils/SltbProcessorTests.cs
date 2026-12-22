using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Utils;
using Xunit;

namespace LbpArchiveToolkit.Tests.Utils;

public class SltbProcessorTests
{
    private static string MakeHexHash(string seed) =>
        Convert.ToHexStringLower(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(seed)));

    [Theory]
    [InlineData(1, LbpConstants.REV_LBP1_MAX, true, false, false)]
    [InlineData(2, LbpConstants.HEAD_LBP2_BETA_FALLBACK, false, true, true)]
    [InlineData(3, LbpConstants.HEAD_LBP3_BASE, true, true, false)]
    public void MakeSlotListAndReadSlotBools_RoundTripsFlagsAcrossGames(
        int gameVersion, uint head, bool locked, bool subLevel, bool shareable)
    {
        var info = new SlotInfo
        {
            NpHandle = "TestCreator",
            Name = "Test Level",
            Description = "Level description",
            RootLevelHash = MakeHexHash("root"),
            IconHash = MakeHexHash("icon"),
            GameVersion = gameVersion,
            InitiallyLocked = locked,
            IsSubLevel = subLevel,
            Shareable = shareable,
            MinPlayers = 1,
            MaxPlayers = 4
        };

        byte[] slt = SltbProcessor.MakeSlotList(head, 0, 0, info);
        var (readLocked, readSubLevel, readShareable) = SltbProcessor.ReadSlotBools(slt);

        Assert.Equal(locked, readLocked);
        Assert.Equal(subLevel, readSubLevel);
        Assert.Equal(shareable, readShareable);
    }

    [Fact]
    public void PatchSltb_UpdatesMetadataIconAndFlags()
    {
        string rootHash = MakeHexHash("root_level");
        string oldIconHash = MakeHexHash("old_icon");
        byte[] newIconHash = SHA1.HashData("new_icon"u8);

        var info = new SlotInfo
        {
            NpHandle = "SackCreator",
            Name = "Original Name",
            Description = "Original Desc",
            RootLevelHash = rootHash,
            IconHash = oldIconHash,
            GameVersion = 3,
            InitiallyLocked = false,
            IsSubLevel = false,
            Shareable = true
        };

        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, info);
        var (patched, npHandle, gameVersion) = SltbProcessor.PatchSltb(
            slt,
            "Updated Name",
            "Updated Desc",
            newIconHash,
            isLocked: true,
            isSubLevel: true,
            isShareable: false);

        Assert.Equal("SackCreator", npHandle);
        Assert.Equal(3, gameVersion);

        var (readLocked, readSubLevel, readShareable) = SltbProcessor.ReadSlotBools(patched);
        Assert.True(readLocked);
        Assert.True(readSubLevel);
        Assert.False(readShareable);

        var deps = SltbProcessor.GetDependenciesFast(patched);
        Assert.Contains(rootHash, deps);
        Assert.Contains(Convert.ToHexStringLower(newIconHash), deps);
        Assert.DoesNotContain(oldIconHash, deps);
    }

    [Fact]
    public void GetDependenciesFast_ReturnsExpectedHashesAndHandlesMalformedDataSafely()
    {
        string rootHash = MakeHexHash("dep_root");
        string iconHash = MakeHexHash("dep_icon");
        var info = new SlotInfo
        {
            NpHandle = "DepAuthor",
            Name = "Dep Level",
            RootLevelHash = rootHash,
            IconHash = iconHash,
            GameVersion = 2
        };

        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP2_BETA_FALLBACK, 0, 0, info);
        var deps = SltbProcessor.GetDependenciesFast(slt);

        Assert.Equal(2, deps.Count);
        Assert.Contains(rootHash, deps);
        Assert.Contains(iconHash, deps);

        // Short / corrupted buffers should return empty without throwing
        Assert.Empty(SltbProcessor.GetDependenciesFast(Array.Empty<byte>()));
        Assert.Empty(SltbProcessor.GetDependenciesFast("SLTb\x00\x00\x03\xb6\x7f\xff\xff\xff"u8.ToArray()));
    }

    [Fact]
    public void ReplaceHash_ReplacesMatchingBytesAndPreservesOriginalWhenMissing()
    {
        byte[] oldHash = SHA1.HashData("old"u8);
        byte[] newHash = SHA1.HashData("new"u8);
        byte[] unrelatedHash = SHA1.HashData("other"u8);

        byte[] source = new byte[44];
        oldHash.CopyTo(source, 4);
        oldHash.CopyTo(source, 24);

        byte[] replaced = SltbProcessor.ReplaceHash(source, oldHash, newHash);
        Assert.Equal(newHash, replaced[4..24]);
        Assert.Equal(newHash, replaced[24..44]);

        byte[] unchanged = SltbProcessor.ReplaceHash(source, unrelatedHash, newHash);
        Assert.Same(source, unchanged);
    }

    private static byte[] BuildBinaryResource(string magic3, uint head, ushort branchId, ushort branchRev, bool encrypt, int payloadSize = 24)
    {
        byte[] payload = new byte[Math.Max(12, payloadSize)];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), head);
        if (head >= LbpConstants.REV_DEPENDENCIES)
        {
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), (uint)payload.Length);
            if (magic3 != "SMH" && head >= LbpConstants.REV_BRANCHES)
            {
                BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(8, 2), branchId);
                BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(10, 2), branchRev);
            }
        }

        if (!encrypt)
        {
            byte[] unencrypted = new byte[4 + payload.Length];
            System.Text.Encoding.ASCII.GetBytes(magic3).CopyTo(unencrypted, 0);
            unencrypted[3] = (byte)'b';
            payload.CopyTo(unencrypted, 4);
            return unencrypted;
        }

        byte[] encryptedPayload = (byte[])payload.Clone();
        Far4Crypto.XxteaEncrypt(encryptedPayload, encryptedPayload.Length);

        byte[] encrypted = new byte[8 + encryptedPayload.Length];
        System.Text.Encoding.ASCII.GetBytes(magic3).CopyTo(encrypted, 0);
        encrypted[3] = (byte)'e';
        BinaryPrimitives.WriteUInt32BigEndian(encrypted.AsSpan(4, 4), (uint)encryptedPayload.Length);
        encryptedPayload.CopyTo(encrypted, 8);
        return encrypted;
    }

    [Theory]
    [InlineData("LVL", false, LbpConstants.REV_LBP1_MAX, 0, 0, 24)]
    [InlineData("LVL", false, LbpConstants.REV_LBP1_MAX, LbpConstants.BRANCH_LD_ID, LbpConstants.REV_LD_RESOURCES, 24)]
    [InlineData("LVL", false, LbpConstants.HEAD_LBP3_BASE, 0x1234, 0x0056, 24)]
    [InlineData("LVL", true, LbpConstants.REV_LBP1_MAX, 0, 0, 24)]
    [InlineData("LVL", true, LbpConstants.REV_LBP1_MAX, LbpConstants.BRANCH_LD_ID, LbpConstants.REV_LD_RESOURCES, 64)]
    [InlineData("LVL", true, LbpConstants.HEAD_LBP2_BETA_FALLBACK, 0x0001, 0x0002, 0x10004)]
    [InlineData("ADC", true, LbpConstants.HEAD_LBP3_BASE, 0x4c44, 0x0009, 256)]
    public void ParseResrcRevision_ParsesUnencryptedAndEncryptedHeaders(
        string magic3, bool encrypt, uint expectedHead, ushort expectedBranchId, ushort expectedBranchRev, int payloadSize)
    {
        byte[] res = BuildBinaryResource(magic3, expectedHead, expectedBranchId, expectedBranchRev, encrypt, payloadSize);
        byte[] snapshot = (byte[])res.Clone();

        SltbProcessor.ParseResrcRevision(res, out uint head, out ushort branchId, out ushort branchRev);

        Assert.Equal(expectedHead, head);
        Assert.Equal(expectedBranchId, branchId);
        Assert.Equal(expectedBranchRev, branchRev);
        Assert.Equal(snapshot, res);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseResrcRevision_SkipsBranchForSmhResources(bool encrypt)
    {
        byte[] payload = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), LbpConstants.HEAD_LBP3_BASE);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), 24);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(8, 2), 0x9999);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(10, 2), 0x8888);

        byte[] res;
        if (!encrypt)
        {
            res = new byte[4 + payload.Length];
            "SMHb"u8.CopyTo(res);
            payload.CopyTo(res, 4);
        }
        else
        {
            Far4Crypto.XxteaEncrypt(payload, payload.Length);
            res = new byte[8 + payload.Length];
            "SMHe"u8.CopyTo(res);
            BinaryPrimitives.WriteUInt32BigEndian(res.AsSpan(4, 4), (uint)payload.Length);
            payload.CopyTo(res, 8);
        }

        SltbProcessor.ParseResrcRevision(res, out uint head, out ushort branchId, out ushort branchRev);

        Assert.Equal(LbpConstants.HEAD_LBP3_BASE, head);
        Assert.Equal((ushort)0, branchId);
        Assert.Equal((ushort)0, branchRev);
    }

    [Fact]
    public void ParseResrcRevision_HandlesMalformedEncryptedDataSafely()
    {
        // Truncated header
        SltbProcessor.ParseResrcRevision("LVLe\x00\x00"u8.ToArray(), out uint head, out ushort branchId, out ushort branchRev);
        Assert.Equal(0u, head);
        Assert.Equal((ushort)0, branchId);
        Assert.Equal((ushort)0, branchRev);

        // Declared encrypted size exceeds buffer length
        byte[] truncatedPayload = new byte[16];
        "LVLe"u8.CopyTo(truncatedPayload);
        BinaryPrimitives.WriteUInt32BigEndian(truncatedPayload.AsSpan(4, 4), 1024);
        SltbProcessor.ParseResrcRevision(truncatedPayload, out head, out branchId, out branchRev);
        Assert.Equal(0u, head);
        Assert.Equal((ushort)0, branchId);
        Assert.Equal((ushort)0, branchRev);

        // Declared encrypted size smaller than 4 bytes
        byte[] tinyPayload = new byte[16];
        "LVLe"u8.CopyTo(tinyPayload);
        BinaryPrimitives.WriteUInt32BigEndian(tinyPayload.AsSpan(4, 4), 2);
        SltbProcessor.ParseResrcRevision(tinyPayload, out head, out branchId, out branchRev);
        Assert.Equal(0u, head);
        Assert.Equal((ushort)0, branchId);
        Assert.Equal((ushort)0, branchRev);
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

    private static byte[] BuildCompressedSlt(byte[] uncompressed, (byte[] payload, bool compress)[] chunks)
    {
        uint head = BinaryPrimitives.ReadUInt32BigEndian(uncompressed.AsSpan(4, 4));
        uint depOffset = BinaryPrimitives.ReadUInt32BigEndian(uncompressed.AsSpan(8, 4));
        int payloadStart = 12;
        ushort branchId = 0, branchRev = 0;
        if (head >= LbpConstants.REV_BRANCHES)
        {
            branchId = BinaryPrimitives.ReadUInt16BigEndian(uncompressed.AsSpan(payloadStart, 2));
            branchRev = BinaryPrimitives.ReadUInt16BigEndian(uncompressed.AsSpan(payloadStart + 2, 2));
            payloadStart += 4;
        }
        bool hasCompFlags = head >= LbpConstants.REV_SWITCHINPUT_VISIBILITY ||
            (head == LbpConstants.REV_LBP1_MAX && branchId == LbpConstants.BRANCH_LD_ID && branchRev >= LbpConstants.REV_LD_RESOURCES);
        if (hasCompFlags) payloadStart += 1;
        payloadStart += 1; // isCompressed byte

        byte[] depTable = depOffset > 0 && depOffset < uncompressed.Length
            ? uncompressed[(int)depOffset..]
            : Array.Empty<byte>();

        byte[][] encoded = chunks.Select(c => c.compress ? CompressBytes(c.payload) : c.payload).ToArray();
        int headerLength = payloadStart + 4 + chunks.Length * 4; // flag + numChunks + chunk table
        byte[] compressed = new byte[headerLength + encoded.Sum(e => e.Length) + depTable.Length];
        uncompressed[..payloadStart].CopyTo(compressed);
        compressed[payloadStart - 1] = 1; // isCompressed = true
        BinaryPrimitives.WriteUInt16BigEndian(compressed.AsSpan(payloadStart), 0); // flag
        BinaryPrimitives.WriteUInt16BigEndian(compressed.AsSpan(payloadStart + 2), (ushort)chunks.Length);
        int tablePos = payloadStart + 4;
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(compressed.AsSpan(tablePos), (ushort)encoded[i].Length); // comp
            BinaryPrimitives.WriteUInt16BigEndian(compressed.AsSpan(tablePos + 2), (ushort)chunks[i].payload.Length); // decomp
            tablePos += 4;
        }
        // The header depOffset points at the dependency table in the compressed file.
        BinaryPrimitives.WriteUInt32BigEndian(compressed.AsSpan(8, 4), (uint)(headerLength + encoded.Sum(e => e.Length)));

        int dataPos = headerLength;
        foreach (byte[] chunk in encoded)
        {
            chunk.CopyTo(compressed, dataPos);
            dataPos += chunk.Length;
        }
        depTable.CopyTo(compressed, dataPos);
        return compressed;
    }

    private static byte[] MakeUncompressedSlt()
    {
        var info = new SlotInfo
        {
            NpHandle = "ChunkAuthor",
            Name = "Chunk Level",
            Description = "Multi-chunk SLTb",
            RootLevelHash = MakeHexHash("chunk_root"),
            IconHash = MakeHexHash("chunk_icon"),
            GameVersion = 3
        };
        return SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, info);
    }

    private static byte[] PayloadOf(byte[] uncompressed)
    {
        uint head = BinaryPrimitives.ReadUInt32BigEndian(uncompressed.AsSpan(4, 4));
        uint depOffset = BinaryPrimitives.ReadUInt32BigEndian(uncompressed.AsSpan(8, 4));
        int start = 12 + (head >= LbpConstants.REV_BRANCHES ? 4 : 0)
            + (head >= LbpConstants.REV_SWITCHINPUT_VISIBILITY ? 1 : 0) + 1;
        return uncompressed[start..(int)depOffset];
    }

    // header(12) + branch(4) + compFlags(1) + isCompressed(1) + flag/numChunks(4) + 2 chunk entries(8)
    private const int TwoChunkDataStart = 12 + 4 + 1 + 1 + 4 + 2 * 4;
    private const int TwoChunkTableStart = 12 + 4 + 1 + 1 + 4;

    private static (byte[] original, byte[] payload) MakeTwoChunkCompressed(out byte[] compressed)
    {
        byte[] original = MakeUncompressedSlt();
        byte[] payload = PayloadOf(original);
        compressed = BuildCompressedSlt(original, [
            (payload[..32], compress: true),
            (payload[32..], compress: true),
        ]);
        return (original, payload);
    }

    [Fact]
    public void DecompressSltData_MultiChunkCompressed_RoundTrips()
    {
        byte[] original = MakeUncompressedSlt();
        byte[] payload = PayloadOf(original);
        byte[] compressed = BuildCompressedSlt(original, [
            (payload[..16], compress: true),
            (payload[16..48], compress: true),
            (payload[48..], compress: true),
        ]);

        byte[]? decompressed = SltbProcessor.DecompressSltData(compressed);

        Assert.Equal(original, decompressed);
    }

    [Fact]
    public void DecompressSltData_MixedCompressedAndUncompressedChunks_RoundTrips()
    {
        byte[] original = MakeUncompressedSlt();
        byte[] payload = PayloadOf(original);
        byte[] compressed = BuildCompressedSlt(original, [
            (payload[..16], compress: false),
            (payload[16..48], compress: true),
            (payload[48..], compress: true),
        ]);

        byte[]? decompressed = SltbProcessor.DecompressSltData(compressed);

        Assert.Equal(original, decompressed);
    }

    [Fact]
    public void DecompressSltData_Uncompressed_ReturnsInputUnchanged()
    {
        byte[] original = MakeUncompressedSlt();
        Assert.Same(original, SltbProcessor.DecompressSltData(original));
    }

    [Fact]
    public void DecompressSltData_CorruptCompressedChunk_ThrowsInvalidDataException()
    {
        MakeTwoChunkCompressed(out byte[] compressed);
        for (int i = 0; i < 8; i++) compressed[TwoChunkDataStart + i] = (byte)(0xDE + i);

        Assert.Throws<InvalidDataException>(() => SltbProcessor.DecompressSltData(compressed));
    }

    [Fact]
    public void DecompressSltData_TruncatedChunkPayload_ThrowsEndOfStreamException()
    {
        MakeTwoChunkCompressed(out byte[] compressed);
        byte[] truncated = compressed[..(TwoChunkDataStart + 2)];

        Assert.Throws<EndOfStreamException>(() => SltbProcessor.DecompressSltData(truncated));
    }

    [Fact]
    public void DecompressSltData_TruncatedZlibStream_ThrowsEndOfStreamException()
    {
        (_, byte[] payload) = MakeTwoChunkCompressed(out byte[] compressed);
        byte[] fullCompressed = CompressBytes(payload[..32]);
        byte[] truncatedChunk = fullCompressed[..(fullCompressed.Length / 2)];
        Array.Copy(truncatedChunk, 0, compressed, TwoChunkDataStart, truncatedChunk.Length);
        BinaryPrimitives.WriteUInt16BigEndian(compressed.AsSpan(TwoChunkTableStart, 2), (ushort)truncatedChunk.Length);

        Assert.Throws<EndOfStreamException>(() => SltbProcessor.DecompressSltData(compressed));
    }
}
