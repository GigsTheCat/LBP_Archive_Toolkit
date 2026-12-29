using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Utils;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Threading.RateLimiting;

namespace LbpArchiveToolkit.Services
{
    public closed record ExtractionResult
    {
        public sealed record Success(IReadOnlyList<string>? MissingAssetHashes = null) : ExtractionResult
        {
            public int MissingAssetCount => MissingAssetHashes?.Count ?? 0;
        }
        public sealed record Error(string Message) : ExtractionResult;
    }

    public class ExtractionConfig
    {
        public string DownloadServer { get; set; } = "zaprit";
        public string LocalArchivePath { get; set; } = "";
        public int MaxParallelDownloads { get; set; } = 10;
    }

    /// <summary>
    /// Result of a repair download: only the newly fetched resources, the hashes that
    /// still could not be fetched, and whether the run was cancelled.
    /// </summary>
    public sealed record MissingAssetsDownloadResult(
        IReadOnlyDictionary<string, byte[]> Resources,
        IReadOnlyList<string> MissingAssetHashes,
        bool IsCancelled);

    /// <summary>
    /// Orchestrates the fetching of LBP level assets via HTTP or Local Archives. 
    /// Manages concurrency, rate-limiting, and flat dependency queue processing.
    /// </summary>
    public static class AssetDownloader
    {
        private sealed record AssetDownloaded(byte[] Data);
        private sealed record AssetMissing(string Reason);
        private sealed record AssetCancelled;
        private union FetchAssetOutcome(AssetDownloaded, AssetMissing, AssetCancelled);

        private static volatile Task _globalRateLimitTask = Task.CompletedTask;
        private static CancellationTokenSource? _globalRateLimitCts;
        private static readonly System.Threading.Lock _rateLimitLock = new();

        private static TokenBucketRateLimiter? _rateLimiter;
        private static string _lastConfiguredServer = string.Empty;
        private static readonly System.Threading.Lock _limiterLock = new();

        private enum ArchiveLayout { Flat, Dry23r, Dry5Nested, Dry5Flat }

        private readonly record struct CachedLayout(ArchiveLayout Layout, DateTime RootLastWriteUtc, long CachedAtTick64);

        private static readonly TimeSpan DefaultLayoutCacheTtl = TimeSpan.FromSeconds(5);
        private static readonly ConcurrentDictionary<string, CachedLayout> _layoutCache = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Clears the cached local-archive layout probes. Kept separate from CleanupLocalArchives()
        /// so callers (e.g. settings changes) can clear the layout cache without cancelling
        /// _globalRateLimitCts or disposing _rateLimiter during active HTTP downloads.
        /// </summary>
        public static void InvalidateLayoutCache()
        {
            _layoutCache.Clear();
        }

        public static void CleanupLocalArchives()
        {
            InvalidateLayoutCache();

            lock (_rateLimitLock)
            {
                _globalRateLimitCts?.Cancel();
                _globalRateLimitCts?.Dispose();
                _globalRateLimitCts = null;
                _globalRateLimitTask = Task.CompletedTask;
            }

            lock (_limiterLock)
            {
                _rateLimiter?.Dispose();
                _rateLimiter = null;
                _lastConfiguredServer = string.Empty;
            }
        }

        private static readonly System.Buffers.SearchValues<char> HexChars =
            System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");

        private static bool IsValidHash(string hash)
        {
            if (string.IsNullOrWhiteSpace(hash) || hash.Length > 40) return false;
            return !hash.AsSpan().ContainsAnyExcept(HexChars);
        }

        private static string NormalizeArchiveBaseDir(string baseDir)
        {
            try
            {
                return Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return baseDir;
            }
        }

        private static ArchiveLayout? DetermineLayoutRobust(string baseDir)
        {
            // Never cache a layout probe for a temporarily missing/unmounted directory.
            if (!Directory.Exists(baseDir)) return null;

            try
            {
                foreach (string dir in Directory.EnumerateDirectories(baseDir))
                {
                    string name = Path.GetFileName(dir).ToLowerInvariant();

                    if (name.StartsWith("dry23r"))
                        return ArchiveLayout.Dry23r;

                    if (name.StartsWith("dry") && name.Length == 5)
                    {
                        string p1 = name.Substring(3, 2);
                        // Guard against invalid path characters in odd directory names so the
                        // probe fails closed (Dry5Flat) instead of throwing out of the enumeration.
                        bool p1IsSafe = !p1.AsSpan().ContainsAnyExcept(HexChars);
                        if (p1IsSafe && Directory.Exists(Path.Combine(dir, p1)))
                            return ArchiveLayout.Dry5Nested;
                        else
                            return ArchiveLayout.Dry5Flat;
                    }

                    if (name.Length == 2 && char.IsAsciiHexDigit(name[0]) && char.IsAsciiHexDigit(name[1]))
                        return ArchiveLayout.Flat;
                }
            }
            catch (Exception ex)
            {
                LbpArchiveToolkit.LogManager.Log("AssetDownloader.DetermineLayoutRobust", ex);
                return null;
            }

            return ArchiveLayout.Flat;
        }

        private static ArchiveLayout? GetOrRefreshLayout(string normalizedBaseDir, TimeSpan ttl)
        {
            if (!Directory.Exists(normalizedBaseDir))
            {
                _layoutCache.TryRemove(normalizedBaseDir, out _);
                return null;
            }

            DateTime rootLastWriteUtc = Directory.GetLastWriteTimeUtc(normalizedBaseDir);
            long now = Environment.TickCount64;

            if (_layoutCache.TryGetValue(normalizedBaseDir, out var cached) &&
                (now - cached.CachedAtTick64) < (long)ttl.TotalMilliseconds &&
                cached.RootLastWriteUtc == rootLastWriteUtc)
            {
                return cached.Layout;
            }

            ArchiveLayout? detected = DetermineLayoutRobust(normalizedBaseDir);
            if (detected == null)
            {
                _layoutCache.TryRemove(normalizedBaseDir, out _);
                return null;
            }

            _layoutCache[normalizedBaseDir] = new CachedLayout(detected.Value, rootLastWriteUtc, now);
            return detected.Value;
        }

        private static string BuildLocalAssetPath(string baseDir, ArchiveLayout layout, string hash)
        {
            string part1 = hash.Substring(0, 2);
            string part2 = hash.Substring(2, 2);

            return layout switch
            {
                ArchiveLayout.Dry23r => Path.Combine(baseDir, $"dry23r{part1[0]}", $"dry{part1}", part1, part2, hash),
                ArchiveLayout.Dry5Nested => Path.Combine(baseDir, $"dry{part1}", part1, part2, hash),
                ArchiveLayout.Dry5Flat => Path.Combine(baseDir, $"dry{part1}", part2, hash),
                _ => Path.Combine(baseDir, part1, part2, hash)
            };
        }

        public static ValueTask<byte[]?> ExtractLocalArchiveToMemoryAsync(string hash, string baseDir, CancellationToken token) =>
            ExtractLocalArchiveToMemoryAsync(hash, baseDir, token, DefaultLayoutCacheTtl);

        internal static async ValueTask<byte[]?> ExtractLocalArchiveToMemoryAsync(string hash, string baseDir, CancellationToken token, TimeSpan layoutCacheTtl)
        {
            if (string.IsNullOrWhiteSpace(baseDir) || !IsValidHash(hash) || hash.Length < 4) return null;

            string normalizedDir = NormalizeArchiveBaseDir(baseDir);
            ArchiveLayout? layout = GetOrRefreshLayout(normalizedDir, layoutCacheTtl);
            if (layout == null) return null;

            string exactPath = BuildLocalAssetPath(normalizedDir, layout.Value, hash);

            try
            {
                if (File.Exists(exactPath)) return await File.ReadAllBytesAsync(exactPath, token).ConfigureAwait(false);

                // Fallback direct check if the layout was incorrectly mapped for this specific asset
                string flatPath = Path.Combine(normalizedDir, hash.Substring(0, 2), hash.Substring(2, 2), hash);
                if (exactPath != flatPath && File.Exists(flatPath)) return await File.ReadAllBytesAsync(flatPath, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LbpArchiveToolkit.LogManager.Log("AssetDownloader.ExtractLocalArchiveToMemoryAsync", ex);
            }

            return null;
        }

        public static async Task<ExtractionResult> RunExtractionProcessAsync(LevelItem lvl, string dbPath, string backupDir, HttpClient client, ExtractionConfig config, CancellationToken externalToken, IProgress<(int processed, int total, string message)>? progress = null)
        {
            var slotInfo = CreateSlotInfo(lvl);
            PopulateSlotInfoFromDatabase(lvl.Id, dbPath, slotInfo, lvl);

            if (string.IsNullOrEmpty(lvl.Hash)) return new ExtractionResult.Error("Level hash is missing or empty.");
            if (!IsValidHash(lvl.Hash)) return new ExtractionResult.Error("Level hash contains invalid path characters.");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            var token = cts.Token;

            int maxConcurrent = config.MaxParallelDownloads > 0 ? config.MaxParallelDownloads : 10;

            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = false,
                SingleWriter = false
            });

            var ctx = new DownloadContext(client, token, progress, channel.Writer, config);

            try
            {
                string rootHash = lvl.Hash.ToLowerInvariant();
                bool isRootGuid = rootHash.Length <= 8;

                if (!isRootGuid)
                {
                    ctx.AddDiscoveredHash(rootHash);
                    ctx.IncrementPending();
                    channel.Writer.TryWrite(rootHash);
                }

                string iconHashStr = "";
                if (!string.IsNullOrEmpty(lvl.IconHash))
                {
                    iconHashStr = lvl.IconHash.ToLowerInvariant();
                    if (!IsValidHash(iconHashStr)) return new ExtractionResult.Error("Level icon hash contains invalid path characters.");
                    if (iconHashStr.Length > 8)
                    {
                        ctx.AddDiscoveredHash(iconHashStr);
                        ctx.IncrementPending();
                        channel.Writer.TryWrite(iconHashStr);
                    }
                }

                ctx.ReportProgress("Starting extraction...");

                await RunDownloadQueueAsync(channel, ctx, maxConcurrent).ConfigureAwait(false);

                if (token.IsCancellationRequested) return new ExtractionResult.Error("Extraction was cancelled.");

                if (!isRootGuid && !ctx.Resources.ContainsKey(rootHash))
                {
                    return new ExtractionResult.Error("The root level file could not be fetched (Likely missing from server).");
                }

                ctx.ReportProgress("Encrypting and building save archive...");

                var sortedResources = new SortedDictionary<string, byte[]>(ctx.Resources, StringComparer.Ordinal);
                await SaveDataBuilder.BuildAndWriteSaveDataAsync(lvl, slotInfo, sortedResources, backupDir, client, token).ConfigureAwait(false);

                ctx.ReportProgress("Finished successfully!");
                var missingHashes = ctx.GetMissingAssetHashes();
                return new ExtractionResult.Success(missingHashes.Count > 0 ? missingHashes : null);
            }
            catch (OperationCanceledException) { return new ExtractionResult.Error("Extraction was cancelled."); }
            catch (Exception ex)
            {
                cts.Cancel();
                return new ExtractionResult.Error($"File saving or network error: {ex.Message}");
            }
        }

        /// <summary>
        /// Downloads only <paramref name="seedMissingHashes"/> (plus any transitive
        /// dependencies discovered in the newly fetched resources that are not already
        /// present in <paramref name="existingHashes"/>), reusing the same worker pool,
        /// rate limiting and retry logic as full extractions. Returns only the newly
        /// fetched resources; cancellation is reported via
        /// <see cref="MissingAssetsDownloadResult.IsCancelled"/> instead of throwing.
        /// </summary>
        public static async Task<MissingAssetsDownloadResult> DownloadMissingDependenciesAsync(
            IEnumerable<string> seedMissingHashes,
            IReadOnlyCollection<string> existingHashes,
            HttpClient client,
            ExtractionConfig config,
            CancellationToken externalToken,
            IProgress<(int processed, int total, string message)>? progress = null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            CancellationToken token = cts.Token;

            int maxConcurrent = config.MaxParallelDownloads > 0 ? config.MaxParallelDownloads : 10;

            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = false,
                SingleWriter = false
            });

            var ctx = new DownloadContext(client, token, progress, channel.Writer, config);
            ctx.SeedExistingHashes(existingHashes);

            var seeded = new HashSet<string>(StringComparer.Ordinal);
            foreach (string seed in seedMissingHashes)
            {
                if (string.IsNullOrWhiteSpace(seed)) continue;
                string hash = seed.ToLowerInvariant();
                if (!IsValidHash(hash) || hash.Length <= 8 || !seeded.Add(hash)) continue;
                if (ctx.AddDiscoveredHash(hash))
                {
                    ctx.IncrementPending();
                    channel.Writer.TryWrite(hash);
                }
            }

            try
            {
                ctx.ReportProgress("Repairing missing assets...");
                await RunDownloadQueueAsync(channel, ctx, maxConcurrent).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Fall through: report what was fetched before cancellation.
            }
            catch (Exception ex)
            {
                LbpArchiveToolkit.LogManager.Log("AssetDownloader.DownloadMissingDependenciesAsync", ex);
            }

            return new MissingAssetsDownloadResult(
                new Dictionary<string, byte[]>(ctx.Resources, StringComparer.Ordinal),
                ctx.GetMissingAssetHashes(),
                token.IsCancellationRequested);
        }

        private static async Task RunDownloadQueueAsync(Channel<string> channel, DownloadContext ctx, int maxConcurrent)
        {
            // If no remote assets are queued (e.g. built-in level with a GUID), complete immediately.
            if (ctx.PendingItems == 0)
            {
                channel.Writer.TryComplete();
            }

            await Task.Run(async () =>
            {
                Task[] workers = new Task[maxConcurrent];
                for (int i = 0; i < maxConcurrent; i++)
                {
                    workers[i] = ProcessQueueAsync(channel.Reader, ctx);
                }
                await Task.WhenAll(workers).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        private static async Task ProcessQueueAsync(ChannelReader<string> reader, DownloadContext ctx)
        {
            try
            {
                await foreach (var currentHash in reader.ReadAllAsync(ctx.Token).ConfigureAwait(false))
                {
                    if (ctx.Token.IsCancellationRequested) break;
                    if (!IsValidHash(currentHash)) continue;

                    try
                    {
                        bool isLocal = ctx.Config.DownloadServer.ToLowerInvariant() == "local";
                        FetchAssetOutcome fetchResult;

                        if (isLocal)
                        {
                            try
                            {
                                byte[]? localData = await ExtractLocalArchiveToMemoryAsync(currentHash, ctx.Config.LocalArchivePath, ctx.Token).ConfigureAwait(false);
                                fetchResult = localData != null ? new AssetDownloaded(localData) : new AssetMissing("Missing from local archive");
                            }
                            catch (OperationCanceledException) { break; }
                        }
                        else
                        {
                            fetchResult = await FetchFileWithRetriesAsync(currentHash, ctx).ConfigureAwait(false);
                        }

                        if (ctx.Token.IsCancellationRequested) break;

                        bool shouldBreak = fetchResult switch
                        {
                            AssetDownloaded downloaded => HandleDownloaded(currentHash, ctx, downloaded.Data),
                            AssetMissing missing => HandleMissing(currentHash, ctx, missing.Reason),
                            AssetCancelled => true,
                        };

                        if (shouldBreak) break;
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        LbpArchiveToolkit.LogManager.Log($"AssetDownloader.ProcessQueueAsync (Item: {currentHash})", ex);
                    }
                    finally
                    {
                        ctx.IncrementProcessed();
                        ctx.DecrementPending();
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LbpArchiveToolkit.LogManager.Log("AssetDownloader.ProcessQueueAsync (Fatal)", ex);
                ctx.QueueWriter.TryComplete(ex);
            }
        }

        private static void PopulateSlotInfoFromDatabase(long levelId, string dbPath, SlotInfo slotInfo, LevelItem? lvl = null)
        {
            try
            {
                // Guard against a missing path: ReadOnly mode would fail the open, but an
                // explicit check also avoids the error and any chance of creating an empty db file.
                if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath))
                {
                    LbpArchiveToolkit.LogManager.Log("AssetDownloader.PopulateSlotInfoFromDatabase", new FileNotFoundException("Database file not found.", dbPath));
                    return;
                }

                // ReadOnly prevents SQLite from creating an empty 0-byte database if dbPath
                // doesn't exist, and allows reading databases on read-only media.
                var connStringBuilder = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false, Mode = SqliteOpenMode.ReadOnly };
                using var conn = new SqliteConnection(connStringBuilder.ConnectionString);
                conn.Open();

                // Older/alternate dry.db schemas may lack some of these columns, so resolve
                // the actual schema and only select the columns that exist (missing ones
                // become NULL literals, which the read guards below skip).
                var schema = new DatabaseSchemaInfo();
                schema.Resolve(conn);

                string SafeCol(string col) => col == "NULL" ? "NULL" : col;
                string q = "SELECT "
                    + SafeCol(schema.ColMinPlayers) + ", "
                    + SafeCol(schema.ColMaxPlayers) + ", "
                    + SafeCol(schema.ColLevelType) + ", "
                    + SafeCol(schema.ColShareable) + ", "
                    + SafeCol(schema.ColInitiallyLocked) + ", "
                    + SafeCol(schema.ColBackground) + ", "
                    + SafeCol(schema.ColIsSubLevel) + ", "
                    + SafeCol(schema.ColIsAdventurePlanet) + ", "
                    + SafeCol(schema.ColLabels) + ", "
                    + SafeCol(schema.ColDesc) + ", "
                    + SafeCol(schema.ColHash) + ", "
                    + SafeCol(schema.ColIcon)
                    + " FROM slot WHERE id = @id";
                using var cmd = new SqliteCommand(q, conn);
                cmd.Parameters.AddWithValue("@id", levelId);

                using var r = cmd.ExecuteReader();
                string? ReadHashValue(int i)
                {
                    try
                    {
                        if (r.IsDBNull(i)) return null;
                        return r.GetFieldType(i) == typeof(byte[]) ? Convert.ToHexStringLower(r.GetFieldValue<byte[]>(i)) : r.GetString(i);
                    }
                    catch { return null; }
                }

                if (r.Read())
                {
                    try { if (!r.IsDBNull(0)) slotInfo.MinPlayers = Convert.ToInt32(r.GetValue(0)); } catch { }
                    try { if (!r.IsDBNull(1)) slotInfo.MaxPlayers = Convert.ToInt32(r.GetValue(1)); } catch { }
                    try
                    {
                        if (!r.IsDBNull(2))
                        {
                            if (int.TryParse(r.GetValue(2).ToString(), out int parsedType))
                            {
                                slotInfo.LevelType = parsedType;
                            }
                        }
                    }
                    catch { }
                    try { if (!r.IsDBNull(3)) slotInfo.Shareable = Convert.ToBoolean(r.GetValue(3)); } catch { }
                    try { if (!r.IsDBNull(4)) slotInfo.InitiallyLocked = Convert.ToBoolean(r.GetValue(4)); } catch { }
                    try { if (!r.IsDBNull(5)) slotInfo.BackgroundGuid = Convert.ToUInt32(r.GetValue(5)); } catch { }
                    try { if (!r.IsDBNull(6)) slotInfo.IsSubLevel = Convert.ToBoolean(r.GetValue(6)); } catch { }
                    try { if (!r.IsDBNull(7)) slotInfo.IsAdventurePlanet = Convert.ToBoolean(r.GetValue(7)); } catch { }
                    try { if (!r.IsDBNull(8)) slotInfo.Labels = LabelParser.ParseLabelHashes(r.GetFieldValue<byte[]>(8)); } catch { }
                    try 
                    { 
                        if (!r.IsDBNull(9)) 
                        { 
                            slotInfo.Description = r.GetString(9); 
                            if (lvl != null && string.IsNullOrEmpty(lvl.Description)) lvl.Description = slotInfo.Description;
                        } 
                    } catch { }

                    string? rootHash = ReadHashValue(10);
                    if (rootHash != null)
                    {
                        slotInfo.RootLevelHash = rootHash;
                        if (lvl != null) lvl.Hash = rootHash;
                    }

                    string? iconHash = ReadHashValue(11);
                    if (iconHash != null)
                    {
                        slotInfo.IconHash = iconHash;
                        if (lvl != null) lvl.IconHash = iconHash;
                    }
                }
            }
            catch (Exception ex)
            {
                LbpArchiveToolkit.LogManager.Log("AssetDownloader.PopulateSlotInfoFromDatabase", ex);
            }
        }

        private static SlotInfo CreateSlotInfo(LevelItem lvl)
        {
            return new SlotInfo
            {
                NpHandle = lvl.Creator ?? "Unknown",
                Name = lvl.LevelName ?? "Unnamed Level",
                Description = lvl.Description ?? "",
                RootLevelHash = lvl.Hash ?? "",
                IconHash = lvl.IconHash ?? "",
                GameVersion = lvl.Game == "LBP1" ? 1 : (lvl.Game == "LBP3" ? 3 : 2)
            };
        }

        private const double MinRetryDelayMs = 1000.0;
        private const double MaxRetryDelayMs = 120000.0;

        internal static int ComputeRetryDelayMs(
            System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter,
            int statusCode,
            int currentTry,
            DateTimeOffset? utcNow = null)
        {
            int fallback = statusCode == 429 ? 10000 : 2000 * currentTry;

            // Clamp in double space: casting a huge Delta (e.g. > ~24.8 days) to int first
            // would overflow to a negative value and wrongly clamp to the minimum.
            if (retryAfter?.Delta is TimeSpan delta)
                return (int)Math.Clamp(delta.TotalMilliseconds, MinRetryDelayMs, MaxRetryDelayMs);

            if (retryAfter?.Date is DateTimeOffset retryDate)
            {
                double rawMs = (retryDate - (utcNow ?? DateTimeOffset.UtcNow)).TotalMilliseconds;
                return (int)Math.Clamp(rawMs, MinRetryDelayMs, MaxRetryDelayMs);
            }

            return (int)Math.Clamp(fallback, MinRetryDelayMs, MaxRetryDelayMs);
        }

        private static bool HandleDownloaded(string currentHash, DownloadContext ctx, byte[] fileData)
        {
            ctx.AddResource(currentHash, fileData);

            var deps = LbpArchiveToolkit.Utils.SltbProcessor.GetDependenciesFast(fileData);
            foreach (var dep in deps)
            {
                if (IsValidHash(dep) && ctx.AddDiscoveredHash(dep))
                {
                    ctx.IncrementPending();
                    ctx.QueueWriter.TryWrite(dep);
                }
            }
            return false;
        }

        private static bool HandleMissing(string currentHash, DownloadContext ctx, string reason)
        {
            ctx.AddMissingAsset(currentHash, reason);
            return false;
        }

        private static async ValueTask<FetchAssetOutcome> FetchFileWithRetriesAsync(string currentHash, DownloadContext ctx)
        {
            int maxRetries = 5;
            int currentTry = 0;
            bool success = false;
            byte[]? fileData = null;
            string? terminalReason = null;
            string url = GetDownloadUrl(currentHash, ctx.Config.DownloadServer);
            if (string.IsNullOrEmpty(url)) return new AssetMissing("Invalid URL");

            while (!success && currentTry < maxRetries)
            {
                if (ctx.Token.IsCancellationRequested) break;

                Task activeDelayTask = _globalRateLimitTask;
                if (!activeDelayTask.IsCompleted)
                {
                    ctx.IncrementRetryingThreads();
                    try
                    {
                        ctx.ReportProgress("Server Paused: Global rate limit active...");

                        // Wait for the shared pause or this context's cancellation, whichever
                        // comes first: the pause CTS has its own lifetime, so a cancelled thread
                        // must not be left hanging until the pause window expires. WaitAsync
                        // throws when ctx.Token fires, so no infinite delay task is left
                        // registered on the context's CTS.
                        await activeDelayTask.WaitAsync(ctx.Token).ConfigureAwait(false);
                        if (ctx.Token.IsCancellationRequested) break;

                        // Short stagger so released threads don't all hit the server at once.
                        await Task.Delay(Random.Shared.Next(50, 250), ctx.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }
                    finally { ctx.DecrementRetryingThreads(); }

                    if (ctx.Token.IsCancellationRequested) break;
                }

                currentTry++;
                int delayMs = 2000 * currentTry;
                string failReason = "Network Timeout";
                bool hitRateLimit = false;

                int requiredPacingMs = GetServerPacingDelay(ctx.Config.DownloadServer);

                if (requiredPacingMs > 0)
                {
                    TokenBucketRateLimiter currentLimiter;
                    lock (_limiterLock)
                    {
                        if (_rateLimiter == null || _lastConfiguredServer != ctx.Config.DownloadServer)
                        {
                            _rateLimiter?.Dispose();
                            _rateLimiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
                            {
                                TokenLimit = 1, // Enforces strict pacing (1 request at a time)
                                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                                QueueLimit = 10000,
                                ReplenishmentPeriod = TimeSpan.FromMilliseconds(requiredPacingMs),
                                TokensPerPeriod = 1,
                                AutoReplenishment = true
                            });
                            _lastConfiguredServer = ctx.Config.DownloadServer;
                        }
                        currentLimiter = _rateLimiter;
                    }

                    using var lease = await currentLimiter.AcquireAsync(1, ctx.Token).ConfigureAwait(false);
                    if (!lease.IsAcquired) break; // Exits safely if cancellation triggered during queue
                }

                if (ctx.Token.IsCancellationRequested) break;

                try
                {
                    using var response = await ctx.Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ctx.Token).ConfigureAwait(false);

                    if (response.IsSuccessStatusCode)
                    {
                        long? contentLength = response.Content.Headers.ContentLength;
                        if (contentLength.HasValue && contentLength.Value > 104857600)
                        {
                            throw new InvalidOperationException("File exceeds maximum allowed size.");
                        }

                        using (var stream = await response.Content.ReadAsStreamAsync(ctx.Token).ConfigureAwait(false))
                        using (var ms = new MemoryStream(contentLength.HasValue ? (int)contentLength.Value : 81920))
                        {
                            byte[] chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(81920);
                            try
                            {
                                int bytesRead;
                                while ((bytesRead = await stream.ReadAsync(chunk, ctx.Token).ConfigureAwait(false)) > 0)
                                {
                                    ms.Write(chunk, 0, bytesRead);
                                    if (ms.Length > 104857600) throw new InvalidOperationException("File exceeds maximum allowed size.");
                                }
                                fileData = ms.ToArray();
                            }
                            finally
                            {
                                System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
                            }
                        }

                        if (fileData != null)
                        {
                            string computedHash = Convert.ToHexStringLower(SHA1.HashData(fileData));
                            if (computedHash == currentHash) success = true;
                            else { success = false; fileData = null; failReason = "Hash Mismatch"; }
                        }
                        else
                        {
                            success = false;
                            failReason = "Failed to read data";
                        }
                    }
                    else if ((int)response.StatusCode == 429 || (int)response.StatusCode >= 500)
                    {
                        failReason = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";

                        // Always within [1000, 120000], safe for Task.Delay below.
                        delayMs = ComputeRetryDelayMs(response.Headers.RetryAfter, (int)response.StatusCode, currentTry);

                        hitRateLimit = true;

                        Task pauseTask;
                        lock (_rateLimitLock)
                        {
                            if (_globalRateLimitTask.IsCompleted)
                            {
                                // The pause is global state shared across all concurrent extractions,
                                // so it owns its own CTS; binding it to one run's token would let that
                                // run's cancellation abort the pause for everyone else. It stays alive
                                // until cleanup, so it is never disposed while others await it.
                                _globalRateLimitCts?.Cancel();
                                _globalRateLimitCts?.Dispose();
                                _globalRateLimitCts = new CancellationTokenSource();
                                _globalRateLimitTask = Task.Delay(delayMs, _globalRateLimitCts.Token);
                            }
                            pauseTask = _globalRateLimitTask;
                        }

                        // We just armed the pause, or another request re-armed it while this
                        // thread was waiting/downloading; either way, wait out the new window
                        // so the pause is honored (the generic per-request retry delay below is
                        // skipped for rate-limit hits). Cleanup cancels a pending pause under
                        // this lock.
                        if (pauseTask != activeDelayTask && !pauseTask.IsCompleted && !ctx.Token.IsCancellationRequested)
                        {
                            ctx.IncrementRetryingThreads();
                            try
                            {
                                ctx.ReportProgress("Server Paused: Global rate limit active...");
                                await pauseTask.WaitAsync(ctx.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) { }
                            finally { ctx.DecrementRetryingThreads(); }
                        }
                    }
                    else if (response.StatusCode == System.Net.HttpStatusCode.NotFound || response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        success = true;
                        terminalReason = $"HTTP {(int)response.StatusCode}";
                    }
                    else
                    {
                        failReason = $"HTTP {(int)response.StatusCode}";
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { failReason = ex.InnerException?.Message ?? ex.Message; }

                if (!success)
                {
                    terminalReason = failReason;
                }

                if (!success && currentTry < maxRetries && !ctx.Token.IsCancellationRequested && !hitRateLimit)
                {
                    ctx.IncrementRetryingThreads();
                    ctx.ReportProgress($"Retrying ({currentTry}/{maxRetries}): {failReason}. Waiting {delayMs / 1000}s...");

                    try { await Task.Delay(delayMs, ctx.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    finally { ctx.DecrementRetryingThreads(); }
                }
            }

            if (ctx.Token.IsCancellationRequested) return new AssetCancelled();
            if (success && fileData != null) return new AssetDownloaded(fileData);
            return new AssetMissing(terminalReason ?? "Unavailable");
        }

        private static int GetServerPacingDelay(string server)
        {
            string srv = server.ToLowerInvariant();
            if (srv == "local") return 0;
            if (srv == "bonsai" || srv == "refresh") return 120;
            if (srv == "archive") return 100;
            return 70;
        }

        public static string GetDownloadUrl(string hash, string server)
        {
            string h = hash.ToLowerInvariant();
            if (h.Length < 4) return string.Empty;
            string srv = server.ToLowerInvariant();
            if (srv == "bonsai" || srv == "refresh") return $"https://lbp.lbpbonsai.com/api/v3/assets/{h}/download";
            if (srv == "archive") return $"https://archive.org/download/dry23r{h[0]}/dry{h.Substring(0, 2)}.zip/{h.Substring(0, 2)}%2F{h.Substring(2, 2)}%2F{h}";
            return $"https://lbparchive.zaprit.fish/{h.Substring(0, 2)}/{h.Substring(2, 2)}/{h}";
        }

        /// <summary>
        /// Fetches raw serialized bytes for a single resource reference (GUID via GameDataService,
        /// or SHA-1 via configured local archive / HTTP server) with a strict size cap.
        /// </summary>
        public static async Task<byte[]?> FetchResourceBytesAsync(
            string? resourceRef,
            HttpClient client,
            int preferredGame,
            int maxBytes,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(resourceRef) || !IsValidHash(resourceRef) || maxBytes <= 0)
                return null;

            string normalized = resourceRef.Trim().ToLowerInvariant();
            if (normalized.Length <= 8)
            {
                if (!GameDataService.IsConfigured || !GameDataService.TryParseGuid(normalized, out _))
                    return null;

                byte[]? guidBytes = await GameDataService.TryExtractGuidAssetAsync(normalized, preferredGame, token).ConfigureAwait(false);
                if (guidBytes == null || guidBytes.Length == 0 || guidBytes.Length > maxBytes)
                    return null;
                return guidBytes;
            }

            if (normalized.Length != 40)
                return null;

            bool useLocal = string.Equals(ConfigManager.DownloadServer, "local", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(ConfigManager.LocalArchivePath);
            if (useLocal)
            {
                byte[]? localBytes = await ExtractLocalArchiveToMemoryAsync(normalized, ConfigManager.LocalArchivePath, token).ConfigureAwait(false);
                if (localBytes != null && localBytes.Length > 0 && localBytes.Length <= maxBytes)
                {
                    if (MatchesSha1(localBytes, normalized))
                        return localBytes;

                    LogManager.Log("AssetDownloader.FetchResourceBytesAsync", new InvalidDataException($"SHA-1 mismatch for local asset {normalized}."));
                    return null;
                }
            }

            string url = GetDownloadUrl(normalized, ConfigManager.DownloadServer);
            if (string.IsNullOrEmpty(url))
                return null;

            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;

                long? contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value > maxBytes)
                    return null;

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var ms = new MemoryStream(contentLength.HasValue ? (int)Math.Min(contentLength.Value, maxBytes) : 4096);
                byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16384);
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                    {
                        if (ms.Length + read > maxBytes)
                            return null;
                        ms.Write(buffer, 0, read);
                    }
                    if (ms.Length == 0)
                        return null;

                    byte[] data = ms.ToArray();
                    if (!MatchesSha1(data, normalized))
                    {
                        LogManager.Log("AssetDownloader.FetchResourceBytesAsync", new InvalidDataException($"SHA-1 mismatch for downloaded asset {normalized}."));
                        return null;
                    }
                    return data;
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogManager.Log("AssetDownloader.FetchResourceBytesAsync", ex);
                return null;
            }
        }

        private static bool MatchesSha1(byte[] data, string expectedLowerHex) =>
            string.Equals(Convert.ToHexStringLower(SHA1.HashData(data)), expectedLowerHex, StringComparison.Ordinal);

        private class DownloadContext
        {
            public readonly HttpClient Client;
            public readonly CancellationToken Token;
            public readonly ChannelWriter<string> QueueWriter;
            public readonly ConcurrentDictionary<string, byte[]> Resources = new(StringComparer.Ordinal);
            public readonly ExtractionConfig Config;

            private readonly IProgress<(int processed, int total, string message)>? _progress;
            private readonly ConcurrentDictionary<string, byte> _downloadedHashes = new(StringComparer.Ordinal);
            private readonly ConcurrentDictionary<string, string> _missingAssets = new(StringComparer.Ordinal);

            private int _totalDiscovered;
            private int _totalProcessed;
            private int _retryingThreads;
            private int _pendingItems;

            private long _lastReportTime = 0;
            private readonly object _reportLock = new();

            public int PendingItems => Volatile.Read(ref _pendingItems);

            public DownloadContext(HttpClient client, CancellationToken token, IProgress<(int, int, string)>? progress, ChannelWriter<string> queueWriter, ExtractionConfig config)
            {
                Client = client;
                Token = token;
                _progress = progress;
                QueueWriter = queueWriter;
                Config = config;
            }

            public bool AddDiscoveredHash(string hash)
            {
                if (_downloadedHashes.TryAdd(hash, 0))
                {
                    Interlocked.Increment(ref _totalDiscovered);
                    return true;
                }
                return false;
            }

            // Registers hashes already present in a backup so discovered transitive
            // dependencies that are already on disk are skipped, without inflating
            // _totalDiscovered (progress) or _pendingItems.
            public void SeedExistingHashes(IEnumerable<string> existingHashes)
            {
                foreach (string hash in existingHashes)
                {
                    if (string.IsNullOrWhiteSpace(hash) || !IsValidHash(hash)) continue;
                    _downloadedHashes.TryAdd(hash.ToLowerInvariant(), 0);
                }
            }

            public void AddResource(string hashStr, byte[] data)
            {
                Resources[hashStr] = data;
            }

            public void AddMissingAsset(string hashStr, string reason)
            {
                _missingAssets.TryAdd(hashStr, reason);
            }

            public IReadOnlyList<string> GetMissingAssetHashes()
            {
                if (_missingAssets.IsEmpty) return Array.Empty<string>();
                var list = new List<string>(_missingAssets.Keys);
                list.Sort(StringComparer.Ordinal);
                return list;
            }

            public void IncrementPending()
            {
                Interlocked.Increment(ref _pendingItems);
            }

            public void DecrementPending()
            {
                if (Interlocked.Decrement(ref _pendingItems) == 0)
                {
                    QueueWriter.TryComplete();
                }
            }

            public void IncrementProcessed()
            {
                Interlocked.Increment(ref _totalProcessed);
                ReportProgress();
            }

            public void IncrementRetryingThreads() => Interlocked.Increment(ref _retryingThreads);
            public void DecrementRetryingThreads() => Interlocked.Decrement(ref _retryingThreads);

            public void ReportProgress(string? overrideMessage = null)
            {
                if (_progress == null) return;

                if (overrideMessage == null)
                {
                    lock (_reportLock)
                    {
                        long now = Environment.TickCount64;
                        if (now - _lastReportTime < 33)
                            return;

                        _lastReportTime = now;
                    }
                }

                int paused = Volatile.Read(ref _retryingThreads);
                int processed = Volatile.Read(ref _totalProcessed);
                int discovered = Volatile.Read(ref _totalDiscovered);

                bool isLocal = Config.DownloadServer.ToLowerInvariant() == "local";

                string status = overrideMessage ?? (paused > 0
                    ? $"Server Paused ({paused} thread(s) waiting)..."
                    : (isLocal ? "Extracting local assets..." : "Downloading assets..."));

                _progress.Report((processed, discovered, status));
            }
        }
    }
}
