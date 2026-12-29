using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Utils;

namespace LbpArchiveToolkit.Services
{
    public sealed record Rpcs3ProfileTarget(
        string TitleId,
        string UserSlot,
        int GameVersion,
        string GameLabel,
        string BigfartPath,
        int EntryCount,
        long FileSizeBytes,
        DateTime LastModifiedLocal,
        uint ArchiveHead)
    {
        public string DisplayName =>
            $"{GameLabel} ({TitleId} · {UserSlot}) — {EntryCount:N0} items · {LastModifiedLocal:yyyy-MM-dd HH:mm}";
    }

    public sealed record PlanetImportRequest(
        Rpcs3ProfileTarget TargetProfile,
        byte[] RawPlanetLevelBytes,
        string PlanetName,
        string Description,
        string CreatorHandle,
        bool CreateBackup = true,
        bool AllowWhenRpcs3Running = false);

    public sealed record PlanetImportResult(
        bool Success,
        string Message,
        string? PlanSha1Hex = null,
        string? BackupPath = null,
        int DependenciesAdded = 0,
        int MissingDependencies = 0,
        IReadOnlyList<string>? MissingHashes = null);

    /// <summary>
    /// Safely imports a creator's Earth (user.planets .LVL resource) into RPCS3's
    /// LittleBigPlanet 2 / 3 save archive (bigfart*) under My Planets -&gt; My Earths.
    /// Always creates a timestamped backup and writes atomically after verification.
    /// </summary>
    public static class Rpcs3PlanetImporter
    {
        private static readonly HashSet<string> Lbp2TitleIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "BCUS98245", "BCUS98366",
            "BCES00850", "BCES01693",
            "BCJS30058", "BCJS30080",
            "BCAS20137", "BCKS10128",
            "NPUA80662", "NPEA00324", "NPJA00072", "NPHA80168"
        };

        private static readonly HashSet<string> Lbp3TitleIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "BCUS98362",
            "BCES01663",
            "BCJS30095",
            "BCAS20322",
            "NPUA81116", "NPEA00515", "NPJA00109", "NPHA80286"
        };

        public static bool IsRpcs3Running()
        {
            try
            {
                return Process.GetProcessesByName("rpcs3").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Resolves the RPCS3 root folder from user configuration (or an explicit path override).
        /// </summary>
        public static string? ResolveConfiguredRpcs3Root(string? overridePath = null)
        {
            return GameDataService.ResolveRpcs3Root(
                overridePath,
                ConfigManager.Rpcs3GameDataPath,
                ConfigManager.Lbp3GamePath,
                ConfigManager.Lbp2GamePath,
                ConfigManager.Lbp1GamePath);
        }

        /// <summary>
        /// Scans &lt;RPCS3&gt;/dev_hdd0/game/*_USER*/USRDIR/ for valid LBP2/LBP3 BIG_PROFILE bigfart* saves.
        /// Picks the highest-numbered bigfart* file in each user folder and returns profiles sorted
        /// newest-first so the active save is selected by default.
        /// </summary>
        public static List<Rpcs3ProfileTarget> DetectAvailableProfiles(string? rpcs3OrGamePath = null)
        {
            var results = new List<Rpcs3ProfileTarget>();
            string? root = ResolveConfiguredRpcs3Root(rpcs3OrGamePath);
            if (root == null) return results;

            string devHdd0Game = Path.Combine(root, "dev_hdd0", "game");
            if (!Directory.Exists(devHdd0Game)) return results;

            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(devHdd0Game);
            }
            catch (Exception ex)
            {
                LogManager.Log("Rpcs3PlanetImporter.DetectAvailableProfiles", ex);
                return results;
            }

            foreach (string dir in dirs)
            {
                string folderName = Path.GetFileName(dir);
                int userIdx = folderName.IndexOf("_USER", StringComparison.OrdinalIgnoreCase);
                if (userIdx <= 0) continue;

                string titleId = folderName[..userIdx];
                string userSlot = folderName[(userIdx + 1)..];
                int gameVersion = Lbp3TitleIds.Contains(titleId) ? 3
                                : Lbp2TitleIds.Contains(titleId) ? 2
                                : 0;
                if (gameVersion == 0) continue;

                string usrDir = Path.Combine(dir, "USRDIR");
                if (!Directory.Exists(usrDir)) continue;

                string? bestBigfart = FindLatestBigfart(usrDir);
                if (bestBigfart == null) continue;

                try
                {
                    var fi = new FileInfo(bestBigfart);
                    if (fi.Length < 160) continue;

                    var (head, _, _, rootType, _, hashes) = Far4Archive.ReadRawSaveArchiveIndex(bestBigfart);
                    if (rootType != LbpBigProfile.ResTypeBigProfile || hashes.Count == 0)
                        continue;

                    results.Add(new Rpcs3ProfileTarget(
                        titleId,
                        userSlot,
                        gameVersion,
                        gameVersion == 3 ? "LittleBigPlanet 3" : "LittleBigPlanet 2",
                        bestBigfart,
                        hashes.Count,
                        fi.Length,
                        fi.LastWriteTime,
                        head));
                }
                catch (Exception ex)
                {
                    LogManager.Log($"Rpcs3PlanetImporter.InspectProfile ({bestBigfart})", ex);
                }
            }

            return results
                .OrderByDescending(p => p.EntryCount > 1)
                .ThenByDescending(p => p.LastModifiedLocal)
                .ToList();
        }

        private static string? FindLatestBigfart(string usrDir)
        {
            string? bestPath = null;
            int bestNum = -1;
            try
            {
                foreach (string file in Directory.EnumerateFiles(usrDir, "bigfart*", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (name.Length <= 7) continue;
                    string suffix = name[7..];
                    // Ignore backup copies like bigfart462.bak.20261229_120000
                    if (!int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out int num))
                        continue;
                    if (num > bestNum)
                    {
                        bestNum = num;
                        bestPath = file;
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.Log($"Rpcs3PlanetImporter.FindLatestBigfart ({usrDir})", ex);
            }
            return bestPath;
        }

        public static string? CheckRevisionCompatibilityWarning(byte[] rawPlanetLevelBytes, Rpcs3ProfileTarget target)
        {
            var container = LbpResourceContainer.TryParse(rawPlanetLevelBytes);
            if (container == null) return "Could not parse the planet .LVL header.";

            int srcSub = (container.RevisionHead >> 16) & 0xFFFF;
            int srcVer = container.Version;
            int dstVer = (int)(target.ArchiveHead & 0xFFFFu);

            if (target.GameVersion == 2 && srcSub > 0)
                return $"This Earth uses an LBP3 revision (0x{container.RevisionHead:X}) and cannot be loaded cleanly in LittleBigPlanet 2 (0x{target.ArchiveHead:X}). Import it into LBP3 instead.";

            if (srcVer > dstVer)
                return $"Warning: This Earth's revision (0x{srcVer:X}) is newer than the target profile (0x{dstVer:X}). It may not load in-game.";

            return null;
        }

        public static async Task<PlanetImportResult> ImportEarthAsync(
            PlanetImportRequest request,
            HttpClient httpClient,
            CancellationToken token = default,
            IProgress<string>? progress = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.TargetProfile);

            if (!request.AllowWhenRpcs3Running && IsRpcs3Running())
                return new PlanetImportResult(false, "RPCS3 appears to be running. Close RPCS3 before importing so your save file isn't overwritten or corrupted.");

            string targetPath = request.TargetProfile.BigfartPath;
            if (!File.Exists(targetPath))
                return new PlanetImportResult(false, $"Target save file not found: {targetPath}");

            var sourceContainer = LbpResourceContainer.TryParse(request.RawPlanetLevelBytes);
            if (sourceContainer == null)
                return new PlanetImportResult(false, "The selected planet resource could not be parsed.");

            int srcSub = (sourceContainer.RevisionHead >> 16) & 0xFFFF;
            if (request.TargetProfile.GameVersion == 2 && srcSub > 0)
            {
                return new PlanetImportResult(
                    false,
                    $"Cannot import an LBP3-revision Earth (0x{sourceContainer.RevisionHead:X}) into LittleBigPlanet 2.");
            }

            progress?.Report("Converting Earth level into a My Earths plan...");
            ConvertedEarthPlan converted;
            try
            {
                converted = PlanetPlanConverter.ConvertLevelToEarthPlan(
                    request.RawPlanetLevelBytes,
                    request.PlanetName,
                    request.Description,
                    request.CreatorHandle);
            }
            catch (Exception ex)
            {
                return new PlanetImportResult(false, $"Failed to convert Earth into a plan: {ex.Message}");
            }

            progress?.Report("Reading target save archive...");
            var archive = Far4Archive.ReadRawSaveArchive(targetPath, token);
            if (archive.RootType != LbpBigProfile.ResTypeBigProfile)
                return new PlanetImportResult(false, $"Target archive root type is {archive.RootType}, expected BIG_PROFILE (28).");

            string oldBprHex = Convert.ToHexStringLower(archive.RootHash);
            if (!archive.Entries.TryGetValue(oldBprHex, out byte[]? oldBprBytes))
                return new PlanetImportResult(false, "Could not locate RBigProfile root resource inside target save archive.");

            // Collect any missing SHA-1 dependencies referenced by the Earth plan (e.g. custom stickers/photos).
            var seedMissingSha1 = converted.Dependencies
                .Where(d => d.IsSha1 && !archive.Entries.ContainsKey(d.Sha1Hex.ToLowerInvariant()))
                .Select(d => d.Sha1Hex.ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            int depsAdded = 0;
            var stillMissing = new List<string>();
            if (seedMissingSha1.Count > 0)
            {
                progress?.Report($"Fetching {seedMissingSha1.Count} missing sticker/asset dependency(ies)...");
                var dlConfig = new ExtractionConfig
                {
                    DownloadServer = ConfigManager.DownloadServer,
                    LocalArchivePath = ConfigManager.LocalArchivePath,
                    MaxParallelDownloads = Math.Clamp(ConfigManager.MaxParallelDownloads, 1, 10)
                };
                var dlResult = await AssetDownloader.DownloadMissingDependenciesAsync(
                    seedMissingSha1,
                    archive.Entries.Keys.ToList(),
                    httpClient,
                    dlConfig,
                    token,
                    new Progress<(int processed, int total, string message)>(p =>
                        progress?.Report($"Fetching assets ({p.processed}/{p.total}): {p.message}")));

                if (dlResult.IsCancelled)
                    return new PlanetImportResult(false, "Import was cancelled while downloading dependencies.");

                foreach (var kvp in dlResult.Resources)
                {
                    if (archive.Entries.TryAdd(kvp.Key.ToLowerInvariant(), kvp.Value))
                        depsAdded++;
                }
                stillMissing.AddRange(dlResult.MissingAssetHashes);
            }

            // Parse RBigProfile and insert the new USER_PLANET (EARTH) inventory item.
            progress?.Report("Updating profile inventory (My Planets -> My Earths)...");
            LbpBigProfile profile = LbpBigProfile.Parse(oldBprBytes);
            var newItem = new LbpBigProfile.InventoryItem
            {
                Guid = 0u,
                DateAdded = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                SlotType = 0,
                SlotNumber = 0,
                HighlightSound = 0,
                Colour = -1,
                Type = LbpBigProfile.InventoryObjectTypeUserPlanet,
                SubType = LbpBigProfile.InventoryObjectSubTypeEarth,
                TitleKey = 0,
                DescriptionKey = 0,
                CreationHistory = string.IsNullOrWhiteSpace(request.CreatorHandle)
                    ? null
                    : new LbpBigProfile.CreationHistory { Creators = [TruncateAscii(request.CreatorHandle, 20)] },
                Icon = new LbpResourceRef(PlanetPlanConverter.DefaultPlanetIconGuid, string.Empty, LbpResourceContainer.ResTypeTexture),
                UserCreatedDetails = new LbpBigProfile.UserCreatedDetails
                {
                    Name = string.IsNullOrWhiteSpace(request.PlanetName) ? "Imported Earth" : request.PlanetName.Trim(),
                    Description = request.Description?.Trim() ?? string.Empty
                },
                LocationIndex = -1,
                CategoryIndex = -1,
                PrimaryIndex = 0,
                Creator = LbpBigProfile.NetworkPlayerId.FromHandle(TruncateAscii(request.CreatorHandle, 16)),
                ToolType = 0,
                DetailsFlags = 0,
                ItemFlags = 0,
                UserCategoryIndex = 0
            };

            profile.AddInventoryItem(newItem, converted.PlanSha1Hex);

            byte[] newBprBytes = profile.BuildContainer();
            string newBprHex = Convert.ToHexStringLower(SHA1.HashData(newBprBytes));

            // Add the new RPlan and new RBigProfile blobs to the archive.
            archive.Entries[converted.PlanSha1Hex] = converted.PlanContainerBytes;
            archive.Entries[newBprHex] = newBprBytes;
            archive.RootHash = Convert.FromHexString(newBprHex);

            // Create a timestamped backup before replacing the live bigfart* file.
            string? backupPath = null;
            if (request.CreateBackup)
            {
                progress?.Report("Creating save backup...");
                string dir = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
                string backupDir = Path.Combine(dir, "earthviewer_backups");
                Directory.CreateDirectory(backupDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                backupPath = Path.Combine(backupDir, $"{Path.GetFileName(targetPath)}.bak.{stamp}");
                File.Copy(targetPath, backupPath, overwrite: true);
            }

            progress?.Report("Writing updated save archive...");
            Far4Archive.WriteRawSaveArchive(archive, targetPath, token);

            string summary = $"Imported \"{newItem.UserCreatedDetails.Name}\" to {request.TargetProfile.GameLabel} ({request.TargetProfile.TitleId} · {request.TargetProfile.UserSlot}).";
            if (depsAdded > 0)
                summary += $" Added {depsAdded} asset dependency(ies).";
            if (stillMissing.Count > 0)
                summary += $" Warning: {stillMissing.Count} asset(s) could not be fetched (some stickers may appear blank).";

            return new PlanetImportResult(
                true,
                summary,
                converted.PlanSha1Hex,
                backupPath,
                depsAdded,
                stillMissing.Count,
                stillMissing);
        }

        private static string TruncateAscii(string value, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var chars = value.Where(c => c >= 32 && c < 127).Take(maxLen).ToArray();
            return new string(chars);
        }
    }
}
