using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LbpArchiveToolkit.Utils;
using Xunit;

namespace LbpArchiveToolkit.Tests.Utils;

public class Far4CryptoAndArchiveTests : IDisposable
{
    private readonly string _tempDir;

    public Far4CryptoAndArchiveTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_Far4Tests_" + Guid.NewGuid().ToString("N"));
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

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(260)]
    [InlineData(4096)]
    public void XxteaEncryptAndDecrypt_RoundTripsAcrossAllSimdWidths(int length)
    {
        byte[] original = new byte[length];
        Random.Shared.NextBytes(original);
        byte[] work = (byte[])original.Clone();

        Far4Crypto.XxteaEncrypt(work, work.Length);

        if (length >= 8)
        {
            Assert.NotEqual(original, work);
        }
        else
        {
            Assert.Equal(original, work);
        }

        Far4Crypto.XxteaDecrypt(work, work.Length);

        Assert.Equal(original, work);
    }

    [Fact]
    public void XxteaEncryptAndDecrypt_OnlyTouchesAlignedPrefixOfEnd()
    {
        byte[] original = new byte[23];
        Random.Shared.NextBytes(original);
        byte[] work = (byte[])original.Clone();

        Far4Crypto.XxteaEncrypt(work, 19); // aligns down to 16 bytes
        Assert.Equal(original[16..], work[16..]);

        Far4Crypto.XxteaDecrypt(work, 19);
        Assert.Equal(original, work);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MakeAndReadSaveArchive_RoundTripsResourcesAndMetadata(bool isPs4)
    {
        string saveDir = Path.Combine(_tempDir, isPs4 ? "ps4_save" : "ps3_save");
        Directory.CreateDirectory(saveDir);

        byte[] sltPayload = "SLTb_dummy_payload_for_far4_test"u8.ToArray();
        byte[] sltHash = SHA1.HashData(sltPayload);
        byte[] levelPayload = new byte[1024];
        Random.Shared.NextBytes(levelPayload);
        byte[] levelHash = SHA1.HashData(levelPayload);

        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Convert.ToHexStringLower(sltHash)] = sltPayload,
            [Convert.ToHexStringLower(levelHash)] = levelPayload
        };

        uint head = isPs4 ? LbpConstants.HEAD_LBP3_PS4_BASE : LbpConstants.HEAD_LBP3_BASE;
        ushort branchId = 0x1234;
        ushort branchRev = 0x0007;

        Far4Archive.MakeSaveArchive(head, branchId, branchRev, sltHash, resources, saveDir, isPs4);

        string firstChunkName = isPs4 ? "L0" : "0";
        Assert.True(File.Exists(Path.Combine(saveDir, firstChunkName)));

        var (readHead, readBranchId, readBranchRev, readSltHash, readHashes) = Far4Archive.ReadSaveArchive(saveDir);

        Assert.Equal(head, readHead);
        Assert.Equal(branchId, readBranchId);
        Assert.Equal(branchRev, readBranchRev);
        Assert.Equal(sltHash, readSltHash);
        Assert.Equal(resources.Count, readHashes.Count);
        foreach (var kvp in resources)
        {
            Assert.True(readHashes.TryGetValue(kvp.Key, out byte[]? actual));
            Assert.Equal(kvp.Value, actual);
        }
    }

    [Fact]
    public void MakeAndReadSaveArchive_Ps3MultiChunk_RoundTripsOverChunkBoundary()
    {
        string saveDir = Path.Combine(_tempDir, "ps3_multichunk");
        Directory.CreateDirectory(saveDir);

        // Exceeds 0x240000 (2,359,296 bytes) so PS3 archive splits across multiple chunk files (0, 1)
        byte[] largeBlob = new byte[2_500_000];
        Random.Shared.NextBytes(largeBlob);
        byte[] largeHash = SHA1.HashData(largeBlob);

        byte[] sltPayload = "SLTb_multichunk_payload"u8.ToArray();
        byte[] sltHash = SHA1.HashData(sltPayload);

        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Convert.ToHexStringLower(sltHash)] = sltPayload,
            [Convert.ToHexStringLower(largeHash)] = largeBlob
        };

        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP2_BETA_FALLBACK, 0, 0, sltHash, resources, saveDir, isPs4: false);

        Assert.True(File.Exists(Path.Combine(saveDir, "0")));
        Assert.True(File.Exists(Path.Combine(saveDir, "1")));

        var (readHead, _, _, readSltHash, readHashes) = Far4Archive.ReadSaveArchive(saveDir);

        Assert.Equal(LbpConstants.HEAD_LBP2_BETA_FALLBACK, readHead);
        Assert.Equal(sltHash, readSltHash);
        Assert.Equal(largeBlob, readHashes[Convert.ToHexStringLower(largeHash)]);
    }

    // Creates a single-chunk PS3 (non-Vita) archive chunk buffer of at least 160 bytes.
    // entryCount is written big-endian at bufferLength - 8; "FAR4" magic in the last 4 bytes.
    // Bytes are deterministic, and the chunk is XXTEA-encrypted (like MakeSaveArchive, the
    // reader decrypts everything except the last 4 bytes) so ReadSaveArchive observes the
    // exact entryCount value instead of scrambled garbage. Pass encrypt: false to write
    // more fields into the plaintext buffer and encrypt once at the end.
    private static byte[] BuildCorruptChunk(int length, uint entryCount, bool encrypt = true)
    {
        byte[] chunk = new byte[length];
        for (int i = 0; i < length; i++)
            chunk[i] = (byte)((i * 113 + 37) & 0xFF);
        chunk[length - 8] = (byte)(entryCount >> 24);
        chunk[length - 7] = (byte)(entryCount >> 16);
        chunk[length - 6] = (byte)(entryCount >> 8);
        chunk[length - 5] = (byte)entryCount;
        chunk[length - 4] = (byte)'F';
        chunk[length - 3] = (byte)'A';
        chunk[length - 2] = (byte)'R';
        chunk[length - 1] = (byte)'4';

        if (encrypt)
            Far4Crypto.XxteaEncrypt(chunk, length - 4);
        return chunk;
    }

    // Creates a single-chunk PS3 archive chunk where the first (and only valid) FAT
    // entry has crafted offset/size values that must not overflow uint addition.
    private static byte[] BuildChunkWithOverflowingFatEntry(uint offset, uint size)
    {
        int length = 0x200;
        // saveKeySize = 132 -> fatOffset = 0x200 - 8 - 20 - 0x1C = 0x1C8; saveKeyOffset = 0x144.
        // Build the plaintext chunk with entryCount = 1, overwrite the FAT entry below,
        // then encrypt once at the end (encryption is handled by the caller-visible tail).
        byte[] fat = BuildCorruptChunk(length, entryCount: 1, encrypt: false);
        int fatOffset = 0x1C8;

        fat[fatOffset] = 0xAA; // 20-byte hash bytes
        fat[fatOffset + 20] = (byte)(offset >> 24);
        fat[fatOffset + 21] = (byte)(offset >> 16);
        fat[fatOffset + 22] = (byte)(offset >> 8);
        fat[fatOffset + 23] = (byte)offset;
        fat[fatOffset + 24] = (byte)(size >> 24);
        fat[fatOffset + 25] = (byte)(size >> 16);
        fat[fatOffset + 26] = (byte)(size >> 8);
        fat[fatOffset + 27] = (byte)size;

        // Reader decrypts the whole chunk and skips the last 4 bytes, while the writer
        // leaves the last 4 bytes (the magic) unencrypted. Encrypt our fixture the same
        // way so the decrypted bytes match this buffer.
        Far4Crypto.XxteaEncrypt(fat, length - 4);

        return fat;
    }

    [Fact]
    public void ReadSaveArchive_EmptyDirectory_ThrowsInvalidData()
    {
        string saveDir = Path.Combine(_tempDir, "empty_dir");
        Directory.CreateDirectory(saveDir);

        var ex = Record.Exception(() => Far4Archive.ReadSaveArchive(saveDir));
        Assert.NotNull(ex);
        Assert.IsType<InvalidDataException>(ex);
    }

    [Fact]
    public void ReadSaveArchive_DirectoryWithOnlyParamSfo_ThrowsInvalidData()
    {
        string saveDir = Path.Combine(_tempDir, "param_sfo_only");
        Directory.CreateDirectory(Path.Combine(saveDir, "sce_sys"));
        File.WriteAllBytes(Path.Combine(saveDir, "sce_sys", "param.sfo"), new byte[64]);

        var ex = Record.Exception(() => Far4Archive.ReadSaveArchive(saveDir));
        Assert.NotNull(ex);
        Assert.IsType<InvalidDataException>(ex);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public void ReadSaveArchive_TruncatedChunk_ThrowsInvalidData(int chunkLength)
    {
        string saveDir = Path.Combine(_tempDir, "truncated_" + chunkLength);
        Directory.CreateDirectory(saveDir);
        File.WriteAllBytes(Path.Combine(saveDir, "0"), new byte[chunkLength]);

        var ex = Record.Exception(() => Far4Archive.ReadSaveArchive(saveDir));
        Assert.NotNull(ex);
        Assert.IsType<InvalidDataException>(ex);
    }

    [Fact]
    public void ReadSaveArchive_InvalidFooterMagic_ThrowsInvalidData()
    {
        string saveDir = Path.Combine(_tempDir, "bad_magic");
        Directory.CreateDirectory(saveDir);
        byte[] chunk = BuildCorruptChunk(200, entryCount: 1, encrypt: false); // >= 160 bytes
        chunk[196] = (byte)'X'; // last 4 bytes: "XAR4" instead of "FAR4"
        chunk[197] = (byte)'A';
        chunk[198] = (byte)'R';
        chunk[199] = (byte)'4';
        Far4Crypto.XxteaEncrypt(chunk, chunk.Length - 4);
        File.WriteAllBytes(Path.Combine(saveDir, "0"), chunk);

        var ex = Record.Exception(() => Far4Archive.ReadSaveArchive(saveDir));
        Assert.NotNull(ex);
        Assert.IsType<InvalidDataException>(ex);
        Assert.False(ex is ArgumentOutOfRangeException or IndexOutOfRangeException);
    }

    [Theory]
    [InlineData(0x10000000u)] // entryCount * 0x1c overflows/underflows long-derived offsets
    [InlineData(0xFFFFFFFFu)] // > int.MaxValue, and corrupting saveKeyOffset
    public void ReadSaveArchive_CorruptedEntryCount_ThrowsInvalidData(uint entryCount)
    {
        string saveDir = Path.Combine(_tempDir, "corrupt_entrycount_" + entryCount);
        Directory.CreateDirectory(saveDir);
        File.WriteAllBytes(Path.Combine(saveDir, "0"), BuildCorruptChunk(176, entryCount));

        var ex = Record.Exception(() => Far4Archive.ReadSaveArchive(saveDir));
        Assert.NotNull(ex);
        Assert.IsType<InvalidDataException>(ex);
        Assert.False(ex is ArgumentOutOfRangeException or IndexOutOfRangeException);
    }

    [Theory]
    [InlineData(0xFFFFFFF0u, 0x20u)]       // offset + size wraps around uint addition
    [InlineData(0x00000020u, 0xFFFFFFE0u)] // sum wraps to 0 in uint; long arithmetic reveals it as huge
    [InlineData(0x80000000u, 0x80000000u)] // sum overflows to 0 in uint
    [InlineData(0x00000010u, 0x80000020u)] // no wrap, but size exceeds saveKeyOffset
    public void ReadSaveArchive_FatEntryWithOverflowingOffsetSize_SkippedWithoutThrowing(uint offset, uint size)
    {
        string saveDir = Path.Combine(_tempDir, "fat_overflow_" + offset + "_" + size);
        Directory.CreateDirectory(saveDir);
        byte[] chunk = BuildChunkWithOverflowingFatEntry(offset, size);
        File.WriteAllBytes(Path.Combine(saveDir, "0"), chunk);

        // The overflowing offset + size must be skipped cleanly rather than wrapping
        // around the uint addition or throwing; parsing itself succeeds.
        var (head, _, _, sltHash, hashes) = Far4Archive.ReadSaveArchive(saveDir);
        Assert.NotEqual(0u, head);
        Assert.Equal(20, sltHash.Length);
        Assert.Empty(hashes);
    }
}
