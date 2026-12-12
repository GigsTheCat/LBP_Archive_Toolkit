using System;
using System.Collections.Generic;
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
}
