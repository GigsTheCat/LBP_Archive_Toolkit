using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Tests.TestHelpers;
using LbpArchiveToolkit.ViewModels;
using Microsoft.Data.Sqlite;
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

public class EarthPatchUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public EarthPatchUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_EarthPatchTests_" + Guid.NewGuid().ToString("N"));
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

    private static string CreateUltimateSchemaDb(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE slot (
                id UINT32 NOT NULL UNIQUE,
                npHandle TEXT NOT NULL,
                PRIMARY KEY(id)
            );
            CREATE TABLE user (
                npHandle TEXT NOT NULL UNIQUE,
                icon BLOB,
                lbp1UsedSlots UINT32 NOT NULL,
                lbp2UsedSlots UINT32 NOT NULL,
                lbp3UsedSlots UINT32 NOT NULL,
                heartCount INT64 NOT NULL,
                PRIMARY KEY(npHandle)
            );
            INSERT INTO slot VALUES (56, 'alice');
            INSERT INTO slot VALUES (100, 'alice');
            INSERT INTO slot VALUES (101045, 'bob');
            INSERT INTO user VALUES ('alice', NULL, 1, 0, 0, 10);
            INSERT INTO user VALUES ('bob', NULL, 0, 1, 0, 5);
            INSERT INTO user VALUES ('charlie', NULL, 0, 0, 1, 2);
            INSERT INTO user VALUES ('dave', NULL, 1, 1, 0, 1);
            """;
        cmd.ExecuteNonQuery();
        return dbPath;
    }

    /// <summary>Builds a minimal valid EARTHP01 patch matching the rows in CreateUltimateSchemaDb.</summary>
    private static byte[] BuildSyntheticPatchBytes()
    {
        static byte[] Zlib(byte[] raw)
        {
            using var ms = new MemoryStream();
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            return ms.ToArray();
        }

        static uint Crc32(ReadOnlySpan<byte> data)
        {
            uint crc = 0xFFFFFFFFu;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? (0xEDB88320u ^ (crc >> 1)) : (crc >> 1);
            }
            return crc ^ 0xFFFFFFFFu;
        }

        static byte[] EncodeVarints(params ulong[] deltas)
        {
            using var ms = new MemoryStream();
            foreach (ulong d0 in deltas)
            {
                ulong d = d0;
                while (d >= 0x80)
                {
                    ms.WriteByte((byte)((d & 0x7F) | 0x80));
                    d >>= 7;
                }
                ms.WriteByte((byte)d);
            }
            return ms.ToArray();
        }

        // Dict: entry 0 = (42119, 17458)
        byte[] dict = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(dict.AsSpan(0, 4), 42119);
        BinaryPrimitives.WriteUInt32LittleEndian(dict.AsSpan(4, 4), 17458);

        // Slots: 56 -> (0,0) [extra], 100 -> (42119,17458) [dict 0], 101045 -> (84563,63534) [extra + overflow]
        byte[] idDeltas = EncodeVarints(56, 44, 100945);
        byte[] codes = [255, 0, 255];
        byte[] extras = [0, 0, 0, 0, 0, 0, 0, 0];

        byte[] overflow = new byte[4 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(overflow.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(overflow.AsSpan(4, 8), 101045);
        BinaryPrimitives.WriteUInt32LittleEndian(overflow.AsSpan(12, 4), 84563);
        BinaryPrimitives.WriteUInt32LittleEndian(overflow.AsSpan(16, 4), 63534);

        // Users: alice (SHA1 20B, c=1), bob (NULL, c=0), charlie (empty 0B, c=1), dave (GUID 4B, c=0)
        byte[] handles = Encoding.UTF8.GetBytes("alice\nbob\ncharlie\ndave");
        byte[] ux = new byte[8];
        byte[] uy = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(ux.AsSpan(0, 2), 12345);
        BinaryPrimitives.WriteUInt16LittleEndian(uy.AsSpan(0, 2), 23456);
        BinaryPrimitives.WriteUInt16LittleEndian(ux.AsSpan(4, 2), 65535);
        BinaryPrimitives.WriteUInt16LittleEndian(uy.AsSpan(4, 2), 32767);
        BinaryPrimitives.WriteUInt16LittleEndian(ux.AsSpan(6, 2), 500);
        BinaryPrimitives.WriteUInt16LittleEndian(uy.AsSpan(6, 2), 600);

        byte[] comments = [0b0000_0101]; // alice=1, bob=0, charlie=1, dave=0
        byte[] plens = [20, 255, 0, 4];
        byte[] sha20 = new byte[20];
        Array.Fill(sha20, (byte)0xAA);
        byte[] guid4 = [0x00, 0x02, 0xA5, 0x02];
        byte[] pbytes = [.. sha20, .. guid4];

        (byte[] Raw, bool Compress)[] rawSections =
        [
            (dict, false),
            (idDeltas, true),
            (codes, true),
            (extras, true),
            (overflow, true),
            (handles, true),
            (ux, true),
            (uy, true),
            (comments, true),
            (plens, true),
            (pbytes, true),
        ];

        using var ms = new MemoryStream();
        byte[] header = new byte[48];
        "EARTHP01"u8.CopyTo(header.AsSpan(0, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 1);  // version
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 3); // slot_count
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20, 4), 4); // user_count
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), 1); // dict_count
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), 11); // section_count
        ms.Write(header);

        var payloads = new byte[rawSections.Length][];
        Span<byte> entry = stackalloc byte[24];
        for (int i = 0; i < rawSections.Length; i++)
        {
            var (raw, compress) = rawSections[i];
            byte[] payload = compress ? Zlib(raw) : raw;
            payloads[i] = payload;

            BinaryPrimitives.WriteUInt64LittleEndian(entry[0..8], (ulong)raw.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[8..16], (ulong)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[16..20], Crc32(raw));
            BinaryPrimitives.WriteUInt32LittleEndian(entry[20..24], compress ? 1u : 0u);
            ms.Write(entry);
        }

        foreach (var p in payloads)
            ms.Write(p);

        byte[] body = ms.ToArray();
        byte[] sha = SHA256.HashData(body);
        ms.Write(sha);
        return ms.ToArray();
    }

    [Fact]
    public void ParsePatchAssetFromReleasesJson_SkipsDraftAndFindsOlderReleaseAsset()
    {
        const string json = """
            [
              {
                "tag_name": "v2.7.0",
                "draft": false,
                "assets": [
                  { "name": "LbpArchiveToolkit-v2.7.0.zip", "browser_download_url": "https://example/app.zip", "size": 123 }
                ]
              },
              {
                "tag_name": "v2.6.1-draft",
                "draft": true,
                "assets": [
                  { "name": "earth_viewer_update.earthpatch", "browser_download_url": "https://example/draft.earthpatch", "size": 999 }
                ]
              },
              {
                "tag_name": "v2.6.0",
                "draft": false,
                "assets": [
                  {
                    "name": "earth_viewer_update.earthpatch",
                    "browser_download_url": "https://example/v2.6.0/earth_viewer_update.earthpatch",
                    "size": 50205983,
                    "digest": "sha256:390e1976c70edd6f2e37ca1a8413d97710a93f5bccc87b98489f590a3eb18ace"
                  }
                ]
              }
            ]
            """;

        var asset = EarthPatchUpdateService.ParsePatchAssetFromReleasesJson(json);

        Assert.NotNull(asset);
        Assert.Equal("v2.6.0", asset!.ReleaseTag);
        Assert.Equal("https://example/v2.6.0/earth_viewer_update.earthpatch", asset.DownloadUrl);
        Assert.Equal(50205983, asset.SizeBytes);
        Assert.Equal("390e1976c70edd6f2e37ca1a8413d97710a93f5bccc87b98489f590a3eb18ace", asset.Sha256DigestHex);
    }

    [Fact]
    public void ParsePatchAssetFromReleasesJson_ReturnsNullWhenMissing()
    {
        const string json = """
            [ { "tag_name": "v2.5.0", "draft": false, "assets": [] } ]
            """;

        Assert.Null(EarthPatchUpdateService.ParsePatchAssetFromReleasesJson(json));
    }

    [Fact]
    public async Task DownloadPatchAsync_ValidatesDigestAndChecksum()
    {
        byte[] patchBytes = BuildSyntheticPatchBytes();
        string expectedHex = Convert.ToHexStringLower(SHA256.HashData(patchBytes));
        string destPath = Path.Combine(_tempDir, "downloaded.earthpatch");

        using var goodClient = new HttpClient(new StubHandler(patchBytes));
        var goodAsset = new EarthPatchAssetInfo("https://example/patch", EarthPatchUpdateService.PatchAssetFileName, patchBytes.Length, expectedHex, "v2.6.0");
        await EarthPatchUpdateService.DownloadPatchAsync(goodClient, goodAsset, destPath);
        Assert.True(File.Exists(destPath));
        Assert.Equal(patchBytes.Length, new FileInfo(destPath).Length);

        string badDest = Path.Combine(_tempDir, "bad.earthpatch");
        using var badClient = new HttpClient(new StubHandler(patchBytes));
        var badAsset = goodAsset with { Sha256DigestHex = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => EarthPatchUpdateService.DownloadPatchAsync(badClient, badAsset, badDest));
        Assert.False(File.Exists(badDest));
        Assert.False(File.Exists(badDest + ".part"));
    }

    [Fact]
    public async Task DatabaseService_DetectsMissingData_AndPatcherUpgradesLosslesslyAndIdempotently()
    {
        string dbPath = CreateUltimateSchemaDb(Path.Combine(_tempDir, "fastdry.db"));
        string patchPath = Path.Combine(_tempDir, "earth_viewer_update.earthpatch");
        await File.WriteAllBytesAsync(patchPath, BuildSyntheticPatchBytes());

        using var db = new DatabaseService(dbPath);
        Assert.False(db.HasEarthViewerData);
        Assert.True(db.CanApplyEarthViewerPatch);

        db.ReleaseConnectionsForPatch();
        await EarthDatabasePatcher.ApplyPatchAsync(patchPath, dbPath, progress: (IProgress<EarthPatchProgress>?)null, batchSize: 2);
        db.RefreshSchema();

        Assert.True(db.HasEarthViewerData);
        Assert.False(db.CanApplyEarthViewerPatch);

        // Idempotent re-apply
        db.ReleaseConnectionsForPatch();
        await EarthDatabasePatcher.ApplyPatchAsync(patchPath, dbPath, progress: (IProgress<EarthPatchProgress>?)null, batchSize: 2);

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, locationX, locationY FROM slot ORDER BY id";
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal((56L, 0L, 0L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.True(r.Read());
            Assert.Equal((100L, 42119L, 17458L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.True(r.Read());
            Assert.Equal((101045L, 84563L, 63534L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT npHandle, locationX, locationY, planets, commentsEnabled FROM user ORDER BY npHandle";
            using var r = cmd.ExecuteReader();

            Assert.True(r.Read());
            Assert.Equal("alice", r.GetString(0));
            Assert.Equal(20, ((byte[])r.GetValue(3)).Length);
            Assert.Equal(1L, r.GetInt64(4));

            Assert.True(r.Read());
            Assert.Equal("bob", r.GetString(0));
            Assert.True(r.IsDBNull(3));
            Assert.Equal(0L, r.GetInt64(4));

            Assert.True(r.Read());
            Assert.Equal("charlie", r.GetString(0));
            Assert.False(r.IsDBNull(3));
            Assert.Empty((byte[])r.GetValue(3));
            Assert.Equal(1L, r.GetInt64(4));

            Assert.True(r.Read());
            Assert.Equal("dave", r.GetString(0));
            Assert.Equal(new byte[] { 0x00, 0x02, 0xA5, 0x02 }, (byte[])r.GetValue(3));
            Assert.Equal(0L, r.GetInt64(4));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_slot_nphandle_nocase','idx_user_nphandle_nocase')";
            Assert.Equal(2L, (long)cmd.ExecuteScalar()!);
        }
    }

    [Fact]
    public async Task ApplyPatchAsync_MidInstallCancellation_LeavesRetryableState_AndRetryCompletes()
    {
        string dbPath = CreateUltimateSchemaDb(Path.Combine(_tempDir, "cancel-retry.db"));
        string patchPath = Path.Combine(_tempDir, "cancel-retry.earthpatch");
        await File.WriteAllBytesAsync(patchPath, BuildSyntheticPatchBytes());

        using var db = new DatabaseService(dbPath);
        using var cts = new CancellationTokenSource();
        var progress = new CancellingProgress(cts);

        db.ReleaseConnectionsForPatch();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            EarthDatabasePatcher.ApplyPatchAsync(patchPath, dbPath, progress, batchSize: 1, cancellationToken: cts.Token));
        db.RefreshSchema();

        Assert.False(db.HasEarthViewerData);
        Assert.True(db.CanApplyEarthViewerPatch);

        using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='_earth_patch_state'";
            Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
        }

        db.ReleaseConnectionsForPatch();
        await EarthDatabasePatcher.ApplyPatchAsync(patchPath, dbPath, progress: (IProgress<EarthPatchProgress>?)null, batchSize: 1);
        db.RefreshSchema();

        Assert.True(db.HasEarthViewerData);
        Assert.False(db.CanApplyEarthViewerPatch);

        using var verify = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
        verify.Open();

        using (var cmd = verify.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='_earth_patch_state'";
            Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
        }

        using (var cmd = verify.CreateCommand())
        {
            cmd.CommandText = "SELECT id, locationX, locationY FROM slot ORDER BY id";
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal((56L, 0L, 0L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.True(r.Read());
            Assert.Equal((100L, 42119L, 17458L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.True(r.Read());
            Assert.Equal((101045L, 84563L, 63534L), (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
        }

        using (var cmd = verify.CreateCommand())
        {
            cmd.CommandText = "SELECT npHandle, locationX, locationY, planets, commentsEnabled FROM user ORDER BY npHandle";
            using var r = cmd.ExecuteReader();

            Assert.True(r.Read());
            Assert.Equal(("alice", 12345L, 23456L), (r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.Equal(20, ((byte[])r.GetValue(3)).Length);
            Assert.Equal(1L, r.GetInt64(4));

            Assert.True(r.Read());
            Assert.Equal(("bob", 0L, 0L), (r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.True(r.IsDBNull(3));
            Assert.Equal(0L, r.GetInt64(4));

            Assert.True(r.Read());
            Assert.Equal(("charlie", 65535L, 32767L), (r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.False(r.IsDBNull(3));
            Assert.Empty((byte[])r.GetValue(3));
            Assert.Equal(1L, r.GetInt64(4));

            Assert.True(r.Read());
            Assert.Equal(("dave", 500L, 600L), (r.GetString(0), r.GetInt64(1), r.GetInt64(2)));
            Assert.Equal(new byte[] { 0x00, 0x02, 0xA5, 0x02 }, (byte[])r.GetValue(3));
            Assert.Equal(0L, r.GetInt64(4));
        }

        using (var cmd = verify.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_slot_nphandle_nocase','idx_user_nphandle_nocase')";
            Assert.Equal(2L, (long)cmd.ExecuteScalar()!);
        }
    }

    [Fact]
    public async Task PromptDownloadAndInstallAsync_HttpClientTimeout_ReportsErrorAndReturnsTrue()
    {
        string dbPath = CreateUltimateSchemaDb(Path.Combine(_tempDir, "timeout.db"));
        string cachedPatchPath = Path.Combine(_tempDir, "timeout.earthpatch");
        byte[] patchBytes = BuildSyntheticPatchBytes();

        using var db = new DatabaseService(dbPath);
        using var dialogCts = new CancellationTokenSource();
        using var client = new HttpClient(new ReleasesThenDelayHandler(patchBytes.Length, cancelOnDownload: false))
        {
            Timeout = TimeSpan.FromMilliseconds(50)
        };
        var viewService = new PatchTestViewService(db, client, dialogCts);

        bool result = await EarthPatchUpdateService.PromptDownloadAndInstallAsync(viewService, cachedPatchPath);

        Assert.True(result);
        string alert = Assert.Single(viewService.Alerts);
        Assert.StartsWith("Earth Viewer Update: Failed to download the Earth Viewer update:", alert);
        Assert.Contains("The download timed out. Please check your internet connection and try again.", alert);
        Assert.False(dialogCts.IsCancellationRequested);
        Assert.False(File.Exists(cachedPatchPath));
        Assert.False(File.Exists(cachedPatchPath + ".part"));
    }

    [Fact]
    public async Task PromptDownloadAndInstallAsync_UserCancelDuringDownload_ReturnsFalseWithoutAlert()
    {
        string dbPath = CreateUltimateSchemaDb(Path.Combine(_tempDir, "cancel-download.db"));
        string cachedPatchPath = Path.Combine(_tempDir, "cancel-download.earthpatch");
        byte[] patchBytes = BuildSyntheticPatchBytes();

        using var db = new DatabaseService(dbPath);
        using var dialogCts = new CancellationTokenSource();
        using var client = new HttpClient(new ReleasesThenDelayHandler(patchBytes.Length, cancelOnDownload: true, dialogCts))
        {
            Timeout = TimeSpan.FromMinutes(1)
        };
        var viewService = new PatchTestViewService(db, client, dialogCts);

        bool result = await EarthPatchUpdateService.PromptDownloadAndInstallAsync(viewService, cachedPatchPath);

        Assert.False(result);
        Assert.Empty(viewService.Alerts);
        Assert.True(dialogCts.IsCancellationRequested);
        Assert.False(File.Exists(cachedPatchPath));
        Assert.False(File.Exists(cachedPatchPath + ".part"));
    }

    private sealed class CancellingProgress(CancellationTokenSource cts) : IProgress<EarthPatchProgress>
    {
        public void Report(EarthPatchProgress value)
        {
            if (value.MainMessage is "Updating level coordinates..." or "Updating creator Earth data...")
                cts.Cancel();
        }
    }

    private sealed class PatchTestViewService(DatabaseService db, HttpClient httpClient, CancellationTokenSource dialogCts) : TestViewService
    {
        public override DatabaseService DatabaseService => db;
        public override HttpClient HttpClient { get; set; } = httpClient;

        public override bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked)
        {
            isChecked = false;
            return true;
        }

        public override IProgressDialog ShowProgressWindow(string title) => new TestProgressDialog(dialogCts);
    }

    private sealed class TestProgressDialog(CancellationTokenSource cts) : IProgressDialog
    {
        public CancellationToken Token => cts.Token;
        public void UpdateProgress(int current, int max, string mainMessage, string subMessage) { }
        public void Dispose() { }
    }

    private sealed class ReleasesThenDelayHandler(long patchSize, bool cancelOnDownload, CancellationTokenSource? dialogCts = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsoluteUri == EarthPatchUpdateService.ReleasesApiUrl)
            {
                string json = $$"""
                    [
                      {
                        "tag_name": "v2.6.0",
                        "draft": false,
                        "assets": [
                          { "name": "earth_viewer_update.earthpatch", "browser_download_url": "https://example.test/earth_viewer_update.earthpatch", "size": {{patchSize}} }
                        ]
                      }
                    ]
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }

            if (cancelOnDownload)
            {
                dialogCts?.Cancel();
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            };
        }
    }

    private sealed class StubHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            };
            msg.Content.Headers.ContentLength = body.Length;
            return Task.FromResult(msg);
        }
    }
}
