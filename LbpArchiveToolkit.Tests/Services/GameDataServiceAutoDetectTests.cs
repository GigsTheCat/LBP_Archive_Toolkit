using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using LbpArchiveToolkit.Services;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

public class GameDataServiceAutoDetectTests : IDisposable
{
    private readonly string _tempRoot;

    public GameDataServiceAutoDetectTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "LbpAutoDetectTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private static byte[] BuildMinimalParamSfo(string titleId)
    {
        byte[] key = Encoding.ASCII.GetBytes("TITLE_ID\0");
        byte[] val = Encoding.ASCII.GetBytes(titleId + "\0");
        int keyTableOff = 20 + 16;
        int dataTableOff = keyTableOff + key.Length;
        byte[] buf = new byte[dataTableOff + val.Length];

        buf[0] = 0x00; buf[1] = (byte)'P'; buf[2] = (byte)'S'; buf[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 0x00000101u);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), (uint)keyTableOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), (uint)dataTableOff);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 1u);

        // Single index entry
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22, 2), 0x0204);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), (uint)val.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), (uint)val.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), 0u);

        key.CopyTo(buf, keyTableOff);
        val.CopyTo(buf, dataTableOff);
        return buf;
    }

    private string CreateMockDisc(string folderName, string? titleId)
    {
        string ps3Game = Path.Combine(_tempRoot, "games", folderName, "PS3_GAME");
        string usrOut = Path.Combine(ps3Game, "USRDIR", "output");
        Directory.CreateDirectory(usrOut);
        File.WriteAllBytes(Path.Combine(usrOut, "blurayguids.map"), [0, 0, 0, 1]);
        if (titleId != null)
            File.WriteAllBytes(Path.Combine(ps3Game, "PARAM.SFO"), BuildMinimalParamSfo(titleId));
        return Path.Combine(ps3Game, "USRDIR");
    }

    [Fact]
    public void TryReadParamSfoTitleId_ParsesValidAndRejectsInvalid()
    {
        Assert.Equal("BCUS98362", GameDataService.TryReadParamSfoTitleId(BuildMinimalParamSfo("BCUS98362")));
        Assert.Equal("BCES01663", GameDataService.TryReadParamSfoTitleId(BuildMinimalParamSfo("BCES01663")));
        Assert.Null(GameDataService.TryReadParamSfoTitleId([0x41, 0x42, 0x43, 0x44]));
        Assert.Null(GameDataService.TryReadParamSfoTitleId([]));
    }

    [Fact]
    public void ResolveRpcs3Root_InfersFromPatchAndDiscFolders()
    {
        string patchDir = Path.Combine(_tempRoot, "dev_hdd0", "game", "BCUS98362");
        Directory.CreateDirectory(patchDir);
        string discUsr = CreateMockDisc("LittleBigPlanet 3 (USA)", "BCUS98362");

        Assert.Equal(_tempRoot, GameDataService.ResolveRpcs3Root(patchDir));
        Assert.Equal(_tempRoot, GameDataService.ResolveRpcs3Root(discUsr));
    }

    [Fact]
    public void FindDiscUsrDirs_DetectsAllRegions_PrefersMatchingTitleId_AndIgnoresSpinoffs()
    {
        string lbp1Usa = CreateMockDisc("LittleBigPlanet (USA)", "BCUS98148");
        string lbp2Eu = CreateMockDisc("Some Custom Dump Name", "BCES00850");
        string lbp3Usa = CreateMockDisc("LittleBigPlanet 3 (USA)", "BCUS98362");
        string lbp3Eu = CreateMockDisc("LittleBigPlanet 3 (Europe)", "BCES01663");
        _ = CreateMockDisc("LittleBigPlanet Karting (USA)", "BCUS98254");
        string lbp1NoSfo = CreateMockDisc("LittleBigPlanet (Japan)", null);

        string[] lbp1Ids = ["BCUS98148", "BCES00141", "BCJS30018"];
        string[] lbp2Ids = ["BCUS98245", "BCES00850"];
        string[] lbp3Ids = ["BCUS98362", "BCES01663"];

        // Prefers BCUS98148 over folder-name fallback when preferred matches
        Assert.Equal([lbp1Usa], GameDataService.FindDiscUsrDirs(_tempRoot, lbp1Ids, 1, "BCUS98148"));
        // Without preferred match, includes both PARAM.SFO and folder-name fallback
        Assert.Contains(lbp1NoSfo, GameDataService.FindDiscUsrDirs(_tempRoot, lbp1Ids, 1, null));
        // Detects EU LBP2 even when folder name gives zero hint (via PARAM.SFO!)
        Assert.Equal([lbp2Eu], GameDataService.FindDiscUsrDirs(_tempRoot, lbp2Ids, 2, "BCUS98245"));
        // When both USA and EU LBP3 exist, prefers the one matching configured BCUS98362
        Assert.Equal([lbp3Usa], GameDataService.FindDiscUsrDirs(_tempRoot, lbp3Ids, 3, "BCUS98362"));
        Assert.Equal([lbp3Eu], GameDataService.FindDiscUsrDirs(_tempRoot, lbp3Ids, 3, "BCES01663"));
    }
}
