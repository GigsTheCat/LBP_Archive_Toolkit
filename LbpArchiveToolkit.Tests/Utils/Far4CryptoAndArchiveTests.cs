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
}
