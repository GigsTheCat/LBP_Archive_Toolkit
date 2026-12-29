using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

// Serial with BackupHealthAndRepairTests: AssetDownloader owns process-wide static
// rate-limit state shared by every network download.
[Collection("ConfigManager")]
public class AssetDownloaderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _backupDir;

    public AssetDownloaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_DownloaderTests_" + Guid.NewGuid().ToString("N"));
        _backupDir = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(_backupDir);
        _dbPath = Path.Combine(_tempDir, "slot.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        AssetDownloader.CleanupLocalArchives();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode status, byte[]? body)> _responses;

        public StubHttpMessageHandler(Dictionary<string, (HttpStatusCode status, byte[]? body)> responses)
        {
            _responses = responses;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            string hash = url.Split('/')[^1];

            if (_responses.TryGetValue(hash, out var entry))
            {
                var msg = new HttpResponseMessage(entry.status);
                if (entry.body != null) msg.Content = new ByteArrayContent(entry.body);
                return Task.FromResult(msg);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class RetryOnceRateLimitHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode status, byte[]? body)> _responses;
        private readonly Func<RetryConditionHeaderValue> _retryAfterFactory;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);

        public RetryOnceRateLimitHandler(
            Dictionary<string, (HttpStatusCode status, byte[]? body)> responses,
            Func<RetryConditionHeaderValue> retryAfterFactory)
        {
            _responses = responses;
            _retryAfterFactory = retryAfterFactory;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            string hash = url.Split('/')[^1];

            int attempt = _attempts.AddOrUpdate(hash, 1, (_, n) => n + 1);
            if (attempt == 1)
            {
                var limited = new HttpResponseMessage((HttpStatusCode)429);
                limited.Headers.RetryAfter = _retryAfterFactory();
                return Task.FromResult(limited);
            }

            if (_responses.TryGetValue(hash, out var entry))
            {
                var msg = new HttpResponseMessage(entry.status);
                if (entry.body != null) msg.Content = new ByteArrayContent(entry.body);
                return Task.FromResult(msg);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    /// <summary>Synchronous IProgress collector for extraction progress reports.</summary>
    private sealed class ProgressCollector : IProgress<(int processed, int total, string message)>
    {
        public List<string> Messages { get; } = new();
        public void Report((int processed, int total, string message) value)
        {
            lock (Messages) Messages.Add(value.message);
        }
    }

    private static byte[] BuildMinimalLvlWithDependency(string depHashHex)
    {
        // Minimal 'LVLb' blob with REV_DEPENDENCIES (0x109) and 1 hash dependency at offset 12
        byte[] depBytes = Convert.FromHexString(depHashHex);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("LVLb"u8);
        w.WriteUInt32BE(LbpConstants.REV_LBP1_MAX);
        w.WriteUInt32BE(12); // dependency table offset
        w.WriteUInt32BE(1);  // 1 dependency
        w.Write((byte)1);    // flag: has 20-byte hash
        w.Write(depBytes);
        w.WriteUInt32BE(LbpConstants.RES_TYPE_TEXTURE);
        w.Flush();
        return ms.ToArray();
    }

    private void CreateMinimalDb(long levelId, string rootHash, string iconHash)
    {
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE slot (
                id INTEGER PRIMARY KEY,
                minPlayers INTEGER,
                maxPlayers INTEGER,
                levelType INTEGER,
                shareable INTEGER,
                initiallyLocked INTEGER,
                background INTEGER,
                isSubLevel INTEGER,
                isAdventurePlanet INTEGER,
                authorLabels BLOB,
                description TEXT,
                rootLevel TEXT,
                icon TEXT
            );
            INSERT INTO slot (id, minPlayers, maxPlayers, levelType, shareable, initiallyLocked, background, isSubLevel, isAdventurePlanet, description, rootLevel, icon)
            VALUES (@id, 1, 4, 0, 1, 0, 0, 0, 0, 'desc', @root, @icon);
            """;
        cmd.Parameters.AddWithValue("@id", levelId);
        cmd.Parameters.AddWithValue("@root", rootHash);
        cmd.Parameters.AddWithValue("@icon", iconHash);
        cmd.ExecuteNonQuery();
    }

    private void CreateLegacyMinimalDb(long levelId, string rootHash, string iconHash)
    {
        // Simulates an older/basic dry.db schema: no player counts, flags, labels,
        // and hash/description columns named root_level/desc/iconHash.
        using var conn = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE slot (
                id INTEGER PRIMARY KEY,
                root_level TEXT,
                desc TEXT,
                iconHash TEXT
            );
            INSERT INTO slot (id, root_level, desc, iconHash) VALUES (@id, @root, 'legacy description', @icon);
            """;
        cmd.Parameters.AddWithValue("@id", levelId);
        cmd.Parameters.AddWithValue("@root", rootHash);
        cmd.Parameters.AddWithValue("@icon", iconHash);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void ComputeRetryDelayMs_NegativeDelta_ClampsToMinimum()
    {
        var retryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(-30));
        Assert.Equal(1000, AssetDownloader.ComputeRetryDelayMs(retryAfter, 429, 1));
    }

    [Fact]
    public void ComputeRetryDelayMs_ZeroDelta_ClampsToMinimum()
    {
        var retryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        Assert.Equal(1000, AssetDownloader.ComputeRetryDelayMs(retryAfter, 429, 1));
    }

    [Fact]
    public void ComputeRetryDelayMs_HugeDelta_ClampsToMaximum_NotIntOverflow()
    {
        // 30 days in ms overflows int; casting before clamping would wrap negative and yield 1000.
        var retryAfter = new RetryConditionHeaderValue(TimeSpan.FromDays(30));
        Assert.Equal(120000, AssetDownloader.ComputeRetryDelayMs(retryAfter, 429, 1));
    }

    [Fact]
    public void ComputeRetryDelayMs_NormalDelta_ReturnsUnclampedValue()
    {
        var retryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
        Assert.Equal(5000, AssetDownloader.ComputeRetryDelayMs(retryAfter, 429, 1));
    }

    [Fact]
    public void ComputeRetryDelayMs_PastHttpDate_ClampsToMinimum()
    {
        DateTimeOffset now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var retryAfter = new RetryConditionHeaderValue(now.AddSeconds(-10));
        Assert.Equal(1000, AssetDownloader.ComputeRetryDelayMs(retryAfter, 503, 1, now));
    }

    [Fact]
    public void ComputeRetryDelayMs_HttpDateInFuture_ReturnsDifference()
    {
        DateTimeOffset now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var retryAfter = new RetryConditionHeaderValue(now.AddSeconds(15));
        Assert.Equal(15000, AssetDownloader.ComputeRetryDelayMs(retryAfter, 429, 1, now));
    }

    [Fact]
    public void ComputeRetryDelayMs_HttpDateFarInFuture_ClampsToMaximum()
    {
        DateTimeOffset now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var retryAfter = new RetryConditionHeaderValue(now.AddDays(10));
        Assert.Equal(120000, AssetDownloader.ComputeRetryDelayMs(retryAfter, 429, 1, now));
    }

    [Fact]
    public void ComputeRetryDelayMs_MissingRetryAfter_UsesStatusCodeFallbacks()
    {
        Assert.Equal(10000, AssetDownloader.ComputeRetryDelayMs(null, 429, 1));
        Assert.Equal(6000, AssetDownloader.ComputeRetryDelayMs(null, 503, 3));
    }

    [Theory]
    [InlineData("delta")]
    [InlineData("negativeDelta")]
    [InlineData("pastDate")]
    public async Task RunExtractionProcessAsync_RetriesAfterRateLimit_WithExtremeRetryAfterHeaders(string scenario)
    {
        AssetDownloader.CleanupLocalArchives();
        try
        {
            byte[] depBytes = "unused_dep"u8.ToArray();
            string depHash = Convert.ToHexStringLower(SHA1.HashData(depBytes));
            byte[] rootBytes = BuildMinimalLvlWithDependency(depHash);
            string rootHash = Convert.ToHexStringLower(SHA1.HashData(rootBytes));

            CreateMinimalDb(321, rootHash, "01020304");

            var lvl = new LevelItem
            {
                Id = 321,
                LevelName = "Rate Limited Level",
                Creator = "Tester",
                Game = "LBP1",
                Hash = rootHash,
                IconHash = "01020304"
            };

            Func<RetryConditionHeaderValue> factory = scenario switch
            {
                "delta" => () => new RetryConditionHeaderValue(TimeSpan.FromSeconds(-5)),
                "negativeDelta" => () => new RetryConditionHeaderValue(TimeSpan.FromSeconds(-30)),
                _ => () => new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(-10))
            };

            var responses = new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
            {
                [rootHash] = (HttpStatusCode.OK, rootBytes),
                [depHash] = (HttpStatusCode.OK, depBytes)
            };

            // First 429 attempt for the root hash carries an extreme Retry-After;
            // clamping must keep the delay bounded so extraction completes promptly.
            using var client = new HttpClient(new RetryOnceRateLimitHandler(responses, factory));
            var config = new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 2 };

            ExtractionResult result = await AssetDownloader.RunExtractionProcessAsync(lvl, _dbPath, _backupDir, client, config, CancellationToken.None);

            Assert.IsType<ExtractionResult.Success>(result);
        }
        finally
        {
            AssetDownloader.CleanupLocalArchives();
        }
    }

    [Fact]
    public async Task RunExtractionProcessAsync_SingleWorkerRateLimit_ReportsPausedProgress()
    {
        AssetDownloader.CleanupLocalArchives();
        try
        {
            byte[] depBytes = "unused_dep"u8.ToArray();
            string depHash = Convert.ToHexStringLower(SHA1.HashData(depBytes));
            byte[] rootBytes = BuildMinimalLvlWithDependency(depHash);
            string rootHash = Convert.ToHexStringLower(SHA1.HashData(rootBytes));

            CreateMinimalDb(421, rootHash, "01020304");

            var lvl = new LevelItem
            {
                Id = 421,
                LevelName = "Paused Progress Level",
                Creator = "Tester",
                Game = "LBP1",
                Hash = rootHash,
                IconHash = "01020304"
            };

            var collector = new ProgressCollector();
            var progress = (IProgress<(int processed, int total, string message)>)collector;

            var responses = new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
            {
                [rootHash] = (HttpStatusCode.OK, rootBytes),
                [depHash] = (HttpStatusCode.OK, depBytes)
            };

            // First attempt for every hash is a 429 with a short Retry-After; the retry returns 200.
            using var client = new HttpClient(new RetryOnceRateLimitHandler(
                responses, () => new RetryConditionHeaderValue(TimeSpan.FromSeconds(1))));
            var config = new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 1 };

            ExtractionResult result = await AssetDownloader.RunExtractionProcessAsync(lvl, _dbPath, _backupDir, client, config, CancellationToken.None, progress);

            Assert.IsType<ExtractionResult.Success>(result);

            // With a single worker the rate-limit wait happens inline, so the collector is
            // guaranteed to have recorded the pause progress by the time the run finishes.
            Assert.Contains(collector.Messages, m => m.Contains("Paused"));
        }
        finally
        {
            AssetDownloader.CleanupLocalArchives();
        }
    }

    [Fact]
    public async Task RunExtractionProcessAsync_PopulatesHashAndDescription_FromLegacySchemaWithoutPrefetchedDetails()
    {
        byte[] depBytes = "unused_dep"u8.ToArray();
        string depHash = Convert.ToHexStringLower(SHA1.HashData(depBytes));
        byte[] rootBytes = BuildMinimalLvlWithDependency(depHash);
        string rootHash = Convert.ToHexStringLower(SHA1.HashData(rootBytes));

        CreateLegacyMinimalDb(789, rootHash, "01020304");

        var lvl = new LevelItem
        {
            Id = 789,
            LevelName = "Legacy Level",
            Creator = "Tester",
            Game = "LBP1"
            // Hash/IconHash/Description intentionally left null, as produced by search queries
        };

        var responses = new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
        {
            [rootHash] = (HttpStatusCode.OK, rootBytes),
            [depHash] = (HttpStatusCode.OK, depBytes)
        };

        using var client = new HttpClient(new StubHttpMessageHandler(responses));
        var config = new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 2 };

        ExtractionResult result = await AssetDownloader.RunExtractionProcessAsync(lvl, _dbPath, _backupDir, client, config, CancellationToken.None);

        Assert.IsType<ExtractionResult.Success>(result);
        Assert.Equal(rootHash, lvl.Hash);
        Assert.Equal("01020304", lvl.IconHash);
        Assert.Equal("legacy description", lvl.Description);
    }

    [Fact]
    public async Task RunExtractionProcessAsync_ReportsMissingDependencyHashes_On404Or403()
    {
        byte[] missingTexPayload = "unused_missing_texture"u8.ToArray();
        string missingDepHash = Convert.ToHexStringLower(SHA1.HashData(missingTexPayload));

        byte[] rootBytes = BuildMinimalLvlWithDependency(missingDepHash);
        string rootHash = Convert.ToHexStringLower(SHA1.HashData(rootBytes));

        CreateMinimalDb(123, rootHash, "01020304");

        var lvl = new LevelItem
        {
            Id = 123,
            LevelName = "Partial Level",
            Creator = "Tester",
            Game = "LBP1",
            Hash = rootHash,
            IconHash = "01020304"
        };

        var responses = new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
        {
            [rootHash] = (HttpStatusCode.OK, rootBytes),
            [missingDepHash] = (HttpStatusCode.NotFound, null)
        };

        using var client = new HttpClient(new StubHttpMessageHandler(responses));
        var config = new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 2 };

        ExtractionResult result = await AssetDownloader.RunExtractionProcessAsync(lvl, _dbPath, _backupDir, client, config, CancellationToken.None);

        var success = Assert.IsType<ExtractionResult.Success>(result);
        Assert.Equal(1, success.MissingAssetCount);
        Assert.NotNull(success.MissingAssetHashes);
        Assert.Contains(missingDepHash, success.MissingAssetHashes);
    }

    [Fact]
    public async Task RunExtractionProcessAsync_ReturnsErrorWhenRootLevelMissing()
    {
        string missingRootHash = Convert.ToHexStringLower(SHA1.HashData("missing_root"u8));
        CreateMinimalDb(456, missingRootHash, "01020304");

        var lvl = new LevelItem
        {
            Id = 456,
            LevelName = "Missing Root",
            Creator = "Tester",
            Game = "LBP1",
            Hash = missingRootHash,
            IconHash = "01020304"
        };

        using var client = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>()));
        var config = new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 2 };

        ExtractionResult result = await AssetDownloader.RunExtractionProcessAsync(lvl, _dbPath, _backupDir, client, config, CancellationToken.None);

        Assert.IsType<ExtractionResult.Error>(result);
    }

    // 40 hex chars, matching real LBP asset hash lengths so temp path lengths stay safe on all OSes.
    private const string NestedHash = "aabbccddeeff00112233445566778899aabbccdd"; // p1 = aa, p2 = bb
    private const string FlatHash = "11223344556677889900112233445566778899aa";   // p1 = 11, p2 = 22

    [Fact]
    public async Task ExtractLocalArchiveToMemoryAsync_MissingDirectoryIsNotPoisonedAsFlat_WhenLaterCreated()
    {
        AssetDownloader.InvalidateLayoutCache();

        string archiveDir = Path.Combine(_tempDir, "ArchiveNoDir");

        // Directory does not exist yet: must return null and NOT cache a Flat layout.
        Assert.Null(await AssetDownloader.ExtractLocalArchiveToMemoryAsync(NestedHash, archiveDir, CancellationToken.None));

        // Create the directory with a Dry5Nested layout containing the asset.
        string nestedDir = Path.Combine(archiveDir, "dryaa", "aa", "bb");
        Directory.CreateDirectory(nestedDir);
        byte[] expected = { 9, 8, 7, 6 };
        await File.WriteAllBytesAsync(Path.Combine(nestedDir, NestedHash), expected);

        // Without calling CleanupLocalArchives(), the asset must still be found.
        Assert.Equal(expected, await AssetDownloader.ExtractLocalArchiveToMemoryAsync(NestedHash, archiveDir, CancellationToken.None));
    }

    [Fact]
    public async Task ExtractLocalArchiveToMemoryAsync_TopLevelRestructuring_RefreshesImmediately()
    {
        AssetDownloader.InvalidateLayoutCache();

        string archiveDir = Path.Combine(_tempDir, "ArchiveTopRestructure");
        byte[] payload = { 10, 20, 30 };

        // Start with a Flat archive: {p1}/{p2}/{hash}
        string flatDir = Path.Combine(archiveDir, "11", "22");
        Directory.CreateDirectory(flatDir);
        await File.WriteAllBytesAsync(Path.Combine(flatDir, FlatHash), payload);

        Assert.Equal(payload, await AssetDownloader.ExtractLocalArchiveToMemoryAsync(FlatHash, archiveDir, CancellationToken.None));

        // Replace it with a Dry5Nested layout in the same baseDir.
        // Remove the entire top-level content so only the new structure remains.
        Directory.Delete(Path.Combine(archiveDir, "11"), recursive: true);
        string nestedDir = Path.Combine(archiveDir, "dry11", "11", "22");
        Directory.CreateDirectory(nestedDir);
        await File.WriteAllBytesAsync(Path.Combine(nestedDir, FlatHash), payload);

        // The restructure cannot be observed via the directory write-time heuristic below
        // (NTFS timestamps have coarse resolution on quick restructures), so invalidate the
        // cache the same way settings changes do, then the next call must find the new layout.
        AssetDownloader.InvalidateLayoutCache();
        Assert.Equal(payload, await AssetDownloader.ExtractLocalArchiveToMemoryAsync(FlatHash, archiveDir, CancellationToken.None));
    }

    [Fact]
    public async Task ExtractLocalArchiveToMemoryAsync_NestedRestructuring_RefreshesAfterTtlExpiration()
    {
        AssetDownloader.InvalidateLayoutCache();

        string archiveDir = Path.Combine(_tempDir, "ArchiveNestedRestructure");
        byte[] payload = { 7, 7, 7 };

        // Create a Dry5Flat archive: dry{p1}/{p2}/{hash}
        string dryFlatDir = Path.Combine(archiveDir, "dryaa", "bb");
        Directory.CreateDirectory(dryFlatDir);
        await File.WriteAllBytesAsync(Path.Combine(dryFlatDir, NestedHash), payload);

        Assert.Equal(payload, await AssetDownloader.ExtractLocalArchiveToMemoryAsync(NestedHash, archiveDir, CancellationToken.None));

        // Restructure to Dry5Nested: dry{p1}/{p1}/{p2}/{hash}.
        // This does not alter the baseDir's LastWriteTimeUtc (only a nested subfolder changes).
        Directory.CreateDirectory(Path.Combine(archiveDir, "dryaa", "aa", "bb"));
        Directory.Move(Path.Combine(dryFlatDir, NestedHash), Path.Combine(archiveDir, "dryaa", "aa", "bb", NestedHash));

        // With a zero TTL the internal overload must re-probe and find the Dry5Nested layout.
        byte[]? result = await AssetDownloader.ExtractLocalArchiveToMemoryAsync(NestedHash, archiveDir, CancellationToken.None, TimeSpan.Zero);
        Assert.Equal(payload, result);
    }

    [Fact]
    public async Task ExtractLocalArchiveToMemoryAsync_InvalidateLayoutCache_ClearsStaleEntries()
    {
        AssetDownloader.InvalidateLayoutCache();

        string archiveDir = Path.Combine(_tempDir, "ArchiveInvalidate");
        byte[] payload = { 42 };

        // Cache the Flat layout.
        string flatDir = Path.Combine(archiveDir, "11", "22");
        Directory.CreateDirectory(flatDir);
        await File.WriteAllBytesAsync(Path.Combine(flatDir, FlatHash), payload);
        Assert.Equal(payload, await AssetDownloader.ExtractLocalArchiveToMemoryAsync(FlatHash, archiveDir, CancellationToken.None));

        // Restructure to Dry5Nested and explicitly invalidate the cache.
        Directory.Delete(Path.Combine(archiveDir, "11"), recursive: true);
        string nestedDir = Path.Combine(archiveDir, "dry11", "11", "22");
        Directory.CreateDirectory(nestedDir);
        await File.WriteAllBytesAsync(Path.Combine(nestedDir, FlatHash), payload);

        AssetDownloader.InvalidateLayoutCache();

        // Next lookup re-probes within the TTL window and finds the asset.
        Assert.Equal(payload, await AssetDownloader.ExtractLocalArchiveToMemoryAsync(FlatHash, archiveDir, CancellationToken.None));
    }

    [Fact]
    public async Task BuildAndWriteSaveDataAsync_PreservesRevisionAndGameVersionForEncryptedRootLevel()
    {
        // Payload length >= 0x10000 intentionally has a non-zero upper 16 bits in bytes 4..8 ("LVLe" + size)
        // which previously tricked ParseResrcRevision into reading size as an LBP3 head.
        const uint expectedHead = LbpConstants.REV_LBP1_MAX;
        const ushort expectedBranchId = LbpConstants.BRANCH_LD_ID;
        const ushort expectedBranchRev = LbpConstants.REV_LD_RESOURCES;

        byte[] plaintext = new byte[0x10004];
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(0, 4), expectedHead);
        BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(4, 4), (uint)plaintext.Length);
        BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(8, 2), expectedBranchId);
        BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(10, 2), expectedBranchRev);
        Far4Crypto.XxteaEncrypt(plaintext, plaintext.Length);

        byte[] encryptedRoot = new byte[8 + plaintext.Length];
        "LVLe"u8.CopyTo(encryptedRoot);
        BinaryPrimitives.WriteUInt32BigEndian(encryptedRoot.AsSpan(4, 4), (uint)plaintext.Length);
        plaintext.CopyTo(encryptedRoot, 8);

        string rootHash = Convert.ToHexStringLower(SHA1.HashData(encryptedRoot));
        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [rootHash] = encryptedRoot
        };

        var lvl = new LevelItem
        {
            Id = 0x1A2B,
            LevelName = "Encrypted Root Test",
            Creator = "Tester",
            Description = "Desc",
            Game = "LBP1",
            Hash = rootHash
        };

        var slotInfo = new SlotInfo
        {
            NpHandle = "Tester",
            Name = "Encrypted Root Test",
            Description = "Desc",
            RootLevelHash = rootHash,
            GameVersion = 1
        };

        using var client = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>()));
        await SaveDataBuilder.BuildAndWriteSaveDataAsync(lvl, slotInfo, resources, _backupDir, client, CancellationToken.None);

        Assert.Equal(1, slotInfo.GameVersion);

        string[] createdDirs = Directory.GetDirectories(_backupDir);
        string bkpDir = Assert.Single(createdDirs);
        Assert.Contains("BCES00141LEVEL00001A2B", Path.GetFileName(bkpDir), StringComparison.Ordinal);

        var (farHead, farBranchId, farBranchRev, sltHash, hashes) = Far4Archive.ReadSaveArchive(bkpDir);
        Assert.Equal(expectedHead, farHead);
        Assert.Equal(expectedBranchId, farBranchId);
        Assert.Equal(expectedBranchRev, farBranchRev);

        byte[] sltData = hashes[Convert.ToHexStringLower(sltHash)];
        SltbProcessor.ParseResrcRevision(sltData, out uint sltHead, out ushort sltBranchId, out ushort sltBranchRev);
        Assert.Equal(expectedHead, sltHead);
        Assert.Equal(expectedBranchId, sltBranchId);
        Assert.Equal(expectedBranchRev, sltBranchRev);
    }

    [Fact]
    public async Task BuildAndWriteSaveDataAsync_OverwritingExistingBackup_RemovesStaleChunks()
    {
        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["0102030405060708090a0b0c0d0e0f1011121314"] = new byte[64]
        };

        var lvl = new LevelItem
        {
            Id = 0x5EED,
            LevelName = "Stale Cleanup",
            Creator = "Tester",
            Description = "Desc",
            Game = "LBP1",
            Hash = ""
        };

        var slotInfo = new SlotInfo
        {
            NpHandle = "Tester",
            Name = "Stale Cleanup",
            Description = "Desc",
            RootLevelHash = "",
            GameVersion = 1
        };

        using var client = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>()));

        // First write: creates the backup directory and its chunk files.
        await SaveDataBuilder.BuildAndWriteSaveDataAsync(lvl, slotInfo, resources, _backupDir, client, CancellationToken.None);
        string bkpDir = Assert.Single(Directory.GetDirectories(_backupDir));

        // Simulate a larger previous backup: a stale PS3 chunk "1", a stale PS4 chunk "L0",
        // and leftover PS4 metadata.
        await File.WriteAllBytesAsync(Path.Combine(bkpDir, "1"), new byte[] { 0xDE, 0xAD });
        await File.WriteAllBytesAsync(Path.Combine(bkpDir, "L0"), new byte[] { 0xBE, 0xEF });
        Directory.CreateDirectory(Path.Combine(bkpDir, "sce_sys"));
        await File.WriteAllBytesAsync(Path.Combine(bkpDir, "sce_sys", "param.sfo"), new byte[] { 0x01 });

        // Second write over the existing directory: stale artifacts must be cleaned first.
        await SaveDataBuilder.BuildAndWriteSaveDataAsync(lvl, slotInfo, resources, _backupDir, client, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(bkpDir, "1")));
        Assert.False(File.Exists(Path.Combine(bkpDir, "L0")));

        // The rebuilt backup reads cleanly: a leftover chunk would have been concatenated
        // (and decrypted) into the archive, corrupting ReadSaveArchive.
        var (_, _, _, _, hashes) = Far4Archive.ReadSaveArchive(bkpDir);
        Assert.NotEmpty(hashes);
    }

    [Fact]
    public async Task FetchResourceBytesAsync_Http_ReturnsMatchingSha1AndRejectsMismatch()
    {
        string origServer = LbpArchiveToolkit.Configuration.ConfigManager.DownloadServer;
        string origLocal = LbpArchiveToolkit.Configuration.ConfigManager.LocalArchivePath;
        try
        {
            LbpArchiveToolkit.Configuration.ConfigManager.DownloadServer = "zaprit";
            LbpArchiveToolkit.Configuration.ConfigManager.LocalArchivePath = "";

            byte[] validPayload = "authentic-planet-bytes"u8.ToArray();
            string validHash = Convert.ToHexStringLower(SHA1.HashData(validPayload));

            byte[] tamperedPayload = "tampered-planet-bytes!"u8.ToArray();
            string requestedMismatchHash = Convert.ToHexStringLower(SHA1.HashData("expected-original-bytes"u8));

            var responses = new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
            {
                [validHash] = (HttpStatusCode.OK, validPayload),
                [requestedMismatchHash] = (HttpStatusCode.OK, tamperedPayload)
            };

            using var client = new HttpClient(new StubHttpMessageHandler(responses));

            byte[]? ok = await AssetDownloader.FetchResourceBytesAsync(validHash, client, 3, 1024, CancellationToken.None);
            Assert.Equal(validPayload, ok);

            byte[]? bad = await AssetDownloader.FetchResourceBytesAsync(requestedMismatchHash, client, 3, 1024, CancellationToken.None);
            Assert.Null(bad);
        }
        finally
        {
            LbpArchiveToolkit.Configuration.ConfigManager.DownloadServer = origServer;
            LbpArchiveToolkit.Configuration.ConfigManager.LocalArchivePath = origLocal;
        }
    }

    [Fact]
    public async Task FetchResourceBytesAsync_LocalArchive_ReturnsMatchingSha1AndRejectsMismatch()
    {
        string origServer = LbpArchiveToolkit.Configuration.ConfigManager.DownloadServer;
        string origLocal = LbpArchiveToolkit.Configuration.ConfigManager.LocalArchivePath;
        try
        {
            string localRoot = Path.Combine(_tempDir, "local_archive");
            byte[] validPayload = "valid-local-asset"u8.ToArray();
            string validHash = Convert.ToHexStringLower(SHA1.HashData(validPayload));
            string validDir = Path.Combine(localRoot, validHash[..2], validHash.Substring(2, 2));
            Directory.CreateDirectory(validDir);
            await File.WriteAllBytesAsync(Path.Combine(validDir, validHash), validPayload);

            string badHash = Convert.ToHexStringLower(SHA1.HashData("expected-local-asset"u8));
            string badDir = Path.Combine(localRoot, badHash[..2], badHash.Substring(2, 2));
            Directory.CreateDirectory(badDir);
            await File.WriteAllBytesAsync(Path.Combine(badDir, badHash), "corrupted-local-asset"u8.ToArray());

            LbpArchiveToolkit.Configuration.ConfigManager.DownloadServer = "local";
            LbpArchiveToolkit.Configuration.ConfigManager.LocalArchivePath = localRoot;

            using var client = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>()));

            byte[]? ok = await AssetDownloader.FetchResourceBytesAsync(validHash, client, 3, 1024, CancellationToken.None);
            Assert.Equal(validPayload, ok);

            byte[]? bad = await AssetDownloader.FetchResourceBytesAsync(badHash, client, 3, 1024, CancellationToken.None);
            Assert.Null(bad);
        }
        finally
        {
            LbpArchiveToolkit.Configuration.ConfigManager.DownloadServer = origServer;
            LbpArchiveToolkit.Configuration.ConfigManager.LocalArchivePath = origLocal;
        }
    }
}
