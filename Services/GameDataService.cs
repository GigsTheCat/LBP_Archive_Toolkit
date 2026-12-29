using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Utils;

namespace LbpArchiveToolkit.Services
{
    public sealed record Rpcs3GameDetectionResult(
        string? Rpcs3Root,
        string? Lbp1Path,
        string? Lbp2Path,
        string? Lbp3Path);

    /// <summary>
    /// Resolves in-game GUID references (e.g. level icons stored as 32-bit GUIDs in dry.db)
    /// directly from user-provided, unencrypted LBP1/2/3 .map and .farc files (such as RPCS3
    /// game dumps and installed patches). Never downloads, decrypts, or bundles game assets.
    /// </summary>
    public static class GameDataService
    {
        private static readonly SearchValues<char> HexChars =
            SearchValues.Create("0123456789abcdefABCDEF");

        // Common PS3 title IDs across regions (disc + PSN digital editions).
        private static readonly string[] Lbp1TitleIds =
        [
            "BCUS98148", "BCUS98208", // US retail / GOTY
            "BCES00141", "BCES00611", // EU retail / GOTY
            "BCJS30018", "BCJS30037", // JP
            "BCAS20058", "BCKS10055", // Asia / Korea
            "NPUA80472", "NPEA00241", "NPJA00050", "NPHA80054" // Digital
        ];

        private static readonly string[] Lbp2TitleIds =
        [
            "BCUS98245", "BCUS98366", // US retail / Special Ed
            "BCES00850", "BCES01693", // EU retail / Extras Ed
            "BCJS30058", "BCJS30080", // JP
            "BCAS20137", "BCKS10128", // Asia / Korea
            "NPUA80662", "NPEA00324", "NPJA00072", "NPHA80168" // Digital
        ];

        private static readonly string[] Lbp3TitleIds =
        [
            "BCUS98362", // US
            "BCES01663", // EU
            "BCJS30095", // JP
            "BCAS20322", // Asia
            "NPUA81116", "NPEA00515", "NPJA00109", "NPHA80286" // Digital
        ];

        private sealed class GameIndex : IDisposable
        {
            public int GameVersion { get; init; }
            public Dictionary<uint, Sha1Digest> GuidToSha1 { get; } = new();
            public Dictionary<Sha1Digest, (GameFarcArchive Archive, GameFarcArchive.FatLocation Location)> Assets { get; } = new();
            public List<GameFarcArchive> OpenedArchives { get; } = new();
            public int MapCount { get; set; }
            public int ArchiveCount { get; set; }

            public void Dispose()
            {
                foreach (var archive in OpenedArchives)
                    archive.Dispose();
                OpenedArchives.Clear();
            }
        }

        private sealed class LoadedIndexes : IDisposable
        {
            public string Signature { get; init; } = string.Empty;
            public Dictionary<int, GameIndex> ByGame { get; } = new();
            public bool HasAnyData => ByGame.Values.Any(g => g.GuidToSha1.Count > 0 && g.Assets.Count > 0);

            public void Dispose()
            {
                foreach (var idx in ByGame.Values)
                    idx.Dispose();
            }
        }

        private static readonly System.Threading.Lock _indexLock = new();
        private static LoadedIndexes? _cached;

        /// <summary>
        /// True when the user has configured at least one local RPCS3 / LBP game data directory.
        /// </summary>
        public static bool IsConfigured =>
            !string.IsNullOrWhiteSpace(ConfigManager.Rpcs3GameDataPath) ||
            !string.IsNullOrWhiteSpace(ConfigManager.Lbp1GamePath) ||
            !string.IsNullOrWhiteSpace(ConfigManager.Lbp2GamePath) ||
            !string.IsNullOrWhiteSpace(ConfigManager.Lbp3GamePath);

        /// <summary>
        /// Clears the cached .map / .farc index so updated settings take effect immediately.
        /// </summary>
        public static void InvalidateCache()
        {
            LoadedIndexes? old;
            lock (_indexLock)
            {
                old = _cached;
                _cached = null;
            }
            old?.Dispose();
        }

        /// <summary>
        /// Parses a dry.db resource reference hex string as a non-zero 32-bit big-endian GUID.
        /// </summary>
        public static bool TryParseGuid(string? hash, out uint guid)
        {
            guid = 0;
            if (string.IsNullOrWhiteSpace(hash) || hash.Length > 8)
                return false;

            if (hash.AsSpan().ContainsAnyExcept(HexChars))
                return false;

            return uint.TryParse(hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out guid) && guid != 0;
        }

        /// <summary>
        /// Converts a LevelItem.Game label ("LBP1", "LBP2", "LBP3") into its numeric version (1, 2, 3) or 0.
        /// </summary>
        public static int ParseGameVersion(string? gameLabel)
        {
            if (string.IsNullOrWhiteSpace(gameLabel))
                return 0;

            if (gameLabel.Contains('3')) return 3;
            if (gameLabel.Contains('2')) return 2;
            if (gameLabel.Contains('1')) return 1;
            return 0;
        }

        /// <summary>
        /// Attempts to extract raw serialized bytes for a GUID reference from the user's configured
        /// local game archives. Searches <paramref name="preferredGame"/> (1/2/3) first, then falls
        /// back to the other configured games (newest first).
        /// </summary>
        public static Task<byte[]?> TryExtractGuidAssetAsync(string? guidHex, int preferredGame = 0, CancellationToken token = default)
        {
            if (!IsConfigured || !TryParseGuid(guidHex, out uint guid))
                return Task.FromResult<byte[]?>(null);

            return Task.Run(() =>
            {
                if (token.IsCancellationRequested)
                    return null;

                LoadedIndexes indexes = GetOrBuildIndexes();
                if (!indexes.HasAnyData)
                    return null;

                foreach (int gameVer in GetSearchOrder(preferredGame))
                {
                    if (token.IsCancellationRequested)
                        return null;

                    if (!indexes.ByGame.TryGetValue(gameVer, out var index))
                        continue;

                    if (!index.GuidToSha1.TryGetValue(guid, out var sha1))
                        continue;

                    if (!index.Assets.TryGetValue(sha1, out var entry))
                        continue;

                    byte[]? data = entry.Archive.TryExtract(entry.Location);
                    if (data != null && data.Length > 0)
                        return data;
                }

                return null;
            }, token);
        }

        /// <summary>
        /// Returns a concise per-game lookup diagnostic explaining why a GUID asset failed to extract.
        /// </summary>
        internal static string DiagnoseGuidLookup(string? guidHex, int preferredGame = 0)
        {
            if (!IsConfigured)
                return "GameDataService is not configured.";
            if (!TryParseGuid(guidHex, out uint guid))
                return $"Invalid GUID '{guidHex}'.";

            LoadedIndexes indexes = GetOrBuildIndexes();
            if (!indexes.HasAnyData)
                return "No indexed game archives loaded.";

            var parts = new List<string>(3);
            foreach (int gameVer in GetSearchOrder(preferredGame))
            {
                if (!indexes.ByGame.TryGetValue(gameVer, out var index))
                {
                    parts.Add($"LBP{gameVer}=not-indexed");
                    continue;
                }

                if (!index.GuidToSha1.TryGetValue(guid, out var sha1))
                {
                    parts.Add($"LBP{gameVer}=not-in-map");
                    continue;
                }

                if (!index.Assets.TryGetValue(sha1, out var entry))
                {
                    parts.Add($"LBP{gameVer}=in-map(sha1={sha1},missing-from-farc)");
                    continue;
                }

                string farcName = Path.GetFileName(entry.Archive.ArchivePath);
                byte[]? data = entry.Archive.TryExtract(entry.Location);
                parts.Add(data == null || data.Length == 0
                    ? $"LBP{gameVer}=in-farc({farcName},sha1={sha1},extract-failed)"
                    : $"LBP{gameVer}=extracted({farcName},sha1={sha1},{data.Length}B)");
            }

            return string.Join(" | ", parts);
        }

        /// <summary>
        /// Returns a short human-readable summary of how many GUIDs/archives are currently indexed.
        /// </summary>
        public static string GetStatusSummary(bool forceReload = false)
        {
            if (!IsConfigured)
                return "No game data folders configured.";

            if (forceReload)
                InvalidateCache();

            LoadedIndexes indexes = GetOrBuildIndexes();
            if (!indexes.HasAnyData)
                return "No readable .map / .farc pairs found in the configured folders.";

            var parts = new List<string>();
            foreach (int game in new[] { 1, 2, 3 })
            {
                if (indexes.ByGame.TryGetValue(game, out var idx) && idx.GuidToSha1.Count > 0 && idx.Assets.Count > 0)
                {
                    parts.Add($"LBP{game}: {idx.GuidToSha1.Count:N0} GUIDs ({idx.ArchiveCount} archives)");
                }
            }

            return parts.Count > 0
                ? string.Join("  |  ", parts)
                : "No readable .map / .farc pairs found in the configured folders.";
        }

        /// <summary>
        /// Scans an RPCS3 root directory (or dev_hdd0/game folder) for installed LBP1/2/3 game/patch folders.
        /// </summary>
        public static Rpcs3GameDetectionResult DetectLbpFoldersInRpcs3(string rpcs3OrGameDir)
        {
            string? devHdd0Game = ResolveDevHdd0GameDir(rpcs3OrGameDir);
            string? rpcs3Root = ResolveRpcs3Root(rpcs3OrGameDir);
            if (devHdd0Game == null && rpcs3Root == null)
                return new Rpcs3GameDetectionResult(null, null, null, null);

            if (rpcs3Root == null && devHdd0Game != null &&
                Path.GetFileName(devHdd0Game).Equals("game", StringComparison.OrdinalIgnoreCase))
            {
                rpcs3Root = Directory.GetParent(Directory.GetParent(devHdd0Game)?.FullName ?? devHdd0Game)?.FullName;
            }

            string? lbp1 = (devHdd0Game != null ? FindBestTitleDir(devHdd0Game, Lbp1TitleIds) : null)
                        ?? (rpcs3Root != null ? FindDiscUsrDirs(rpcs3Root, Lbp1TitleIds, 1, null).FirstOrDefault() : null);
            string? lbp2 = (devHdd0Game != null ? FindBestTitleDir(devHdd0Game, Lbp2TitleIds) : null)
                        ?? (rpcs3Root != null ? FindDiscUsrDirs(rpcs3Root, Lbp2TitleIds, 2, null).FirstOrDefault() : null);
            string? lbp3 = (devHdd0Game != null ? FindBestTitleDir(devHdd0Game, Lbp3TitleIds) : null)
                        ?? (rpcs3Root != null ? FindDiscUsrDirs(rpcs3Root, Lbp3TitleIds, 3, null).FirstOrDefault() : null);

            return new Rpcs3GameDetectionResult(rpcs3Root, lbp1, lbp2, lbp3);
        }

        private static IEnumerable<int> GetSearchOrder(int preferredGame)
        {
            if (preferredGame is >= 1 and <= 3)
                yield return preferredGame;

            // Fall back newest-first: LBP3 carries a large subset of LBP1/2 assets.
            foreach (int fallback in new[] { 3, 2, 1 })
            {
                if (fallback != preferredGame)
                    yield return fallback;
            }
        }

        private static string GetCurrentConfigSignature() =>
            string.Join('|',
                ConfigManager.Rpcs3GameDataPath ?? "",
                ConfigManager.Lbp1GamePath ?? "",
                ConfigManager.Lbp2GamePath ?? "",
                ConfigManager.Lbp3GamePath ?? "");

        private static LoadedIndexes GetOrBuildIndexes()
        {
            string signature = GetCurrentConfigSignature();
            LoadedIndexes? old = null;
            LoadedIndexes result;
            lock (_indexLock)
            {
                if (_cached != null && string.Equals(_cached.Signature, signature, StringComparison.OrdinalIgnoreCase))
                    return _cached;

                old = _cached;
                result = BuildIndexes(signature);
                _cached = result;
            }
            old?.Dispose();
            return result;
        }

        private static LoadedIndexes BuildIndexes(string signature)
        {
            var result = new LoadedIndexes { Signature = signature };
            string? rpcs3Root = ResolveRpcs3Root(
                ConfigManager.Rpcs3GameDataPath,
                ConfigManager.Lbp1GamePath,
                ConfigManager.Lbp2GamePath,
                ConfigManager.Lbp3GamePath);
            string? devHdd0Game = ResolveDevHdd0GameDir(ConfigManager.Rpcs3GameDataPath)
                               ?? (rpcs3Root != null ? ResolveDevHdd0GameDir(rpcs3Root) : null);

            var gameSpecs = new (int Version, string ConfiguredPath, string[] TitleIds)[]
            {
                (1, ConfigManager.Lbp1GamePath, Lbp1TitleIds),
                (2, ConfigManager.Lbp2GamePath, Lbp2TitleIds),
                (3, ConfigManager.Lbp3GamePath, Lbp3TitleIds)
            };

            foreach (var spec in gameSpecs)
            {
                var usrDirs = new List<string>();
                string? preferredTitleId = ExtractTitleIdFromPath(spec.ConfiguredPath, spec.TitleIds);

                // 1. Auto-detect matching base-disc folder(s) under <RPCS3>/games/ first (lowest override
                //    priority) so blurayguids.map + data.farc load underneath patch dirs like dev_hdd0/game/<ID>.
                if (rpcs3Root != null)
                {
                    foreach (string discUsrDir in FindDiscUsrDirs(rpcs3Root, spec.TitleIds, spec.Version, preferredTitleId))
                    {
                        if (!usrDirs.Contains(discUsrDir, StringComparer.OrdinalIgnoreCase))
                            usrDirs.Add(discUsrDir);
                    }
                }

                // 2. Add the user-configured game folder (deduplicated if already added as a disc folder).
                //    When this points at dev_hdd0/game/<TITLE_ID>, it layers cleanly on top of the base disc.
                string? configuredUsrDir = ResolveUsrDir(spec.ConfiguredPath);
                if (configuredUsrDir != null &&
                    !usrDirs.Contains(configuredUsrDir, StringComparer.OrdinalIgnoreCase))
                {
                    usrDirs.Add(configuredUsrDir);
                }

                // 3. Also add matching title/patch folder(s) under dev_hdd0/game/ (highest priority
                //    so installed updates override base disc assets, e.g. brg_patch.map over blurayguids.map).
                if (devHdd0Game != null && Directory.Exists(devHdd0Game))
                {
                    foreach (string titleId in spec.TitleIds)
                    {
                        string titleUsrDir = Path.Combine(devHdd0Game, titleId, "USRDIR");
                        if (Directory.Exists(titleUsrDir) &&
                            !usrDirs.Contains(titleUsrDir, StringComparer.OrdinalIgnoreCase))
                        {
                            usrDirs.Add(titleUsrDir);
                        }
                    }
                }

                if (usrDirs.Count == 0)
                    continue;

                var index = BuildGameIndex(spec.Version, usrDirs);
                if (index.GuidToSha1.Count > 0 && index.Assets.Count > 0)
                {
                    result.ByGame[spec.Version] = index;
                }
                else
                {
                    index.Dispose();
                }
            }

            return result;
        }

        private static GameIndex BuildGameIndex(int gameVersion, List<string> usrDirs)
        {
            var index = new GameIndex { GameVersion = gameVersion };
            var mapPaths = new List<string>();
            var farcPaths = new List<string>();

            // Iterate base -> patch dirs; collect maps & archives in ascending priority so
            // later (patch) entries override earlier (base) entries.
            foreach (string usrDir in usrDirs)
            {
                CollectMaps(usrDir, mapPaths);
                CollectFarcs(usrDir, farcPaths);
            }

            // Load maps in reverse priority? Actually override explicitly with index assignment
            // so patch maps (added later in sorted order) overwrite base GUIDs.
            foreach (string mapPath in mapPaths)
            {
                var db = FileDbReader.TryLoadFromFile(mapPath);
                if (db == null) continue;

                index.MapCount++;
                foreach (var kvp in db.GuidToSha1)
                {
                    index.GuidToSha1[kvp.Key] = kvp.Value;
                }
            }

            // Only index .farc entries for SHA-1 hashes referenced by the loaded .map files to
            // keep memory usage minimal (typically a few MB even across all 3 games).
            var neededHashes = new HashSet<Sha1Digest>(index.GuidToSha1.Values);

            foreach (string farcPath in farcPaths)
            {
                var archive = GameFarcArchive.TryOpen(farcPath);
                if (archive == null) continue;

                index.ArchiveCount++;
                bool anyUsed = false;
                foreach (var kvp in archive.Entries)
                {
                    if (neededHashes.Contains(kvp.Key))
                    {
                        index.Assets[kvp.Key] = (archive, kvp.Value);
                        anyUsed = true;
                    }
                }
                if (anyUsed)
                    index.OpenedArchives.Add(archive);
                else
                    archive.Dispose();
            }

            return index;
        }

        private static void CollectMaps(string usrDir, List<string> mapPaths)
        {
            var found = new List<string>();
            string outputDir = Path.Combine(usrDir, "output");
            AddFilesSafe(outputDir, "*.map", found);
            AddFilesSafe(usrDir, "*.map", found);

            // Base maps first, patch maps last so patch entries override base GUIDs.
            foreach (string path in found.OrderBy(GetMapPriority).ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!mapPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                    mapPaths.Add(path);
            }
        }

        private static void CollectFarcs(string usrDir, List<string> farcPaths)
        {
            var found = new List<string>();
            AddFilesSafe(usrDir, "*.farc", found);
            AddFilesSafe(Path.Combine(usrDir, "patches"), "*.farc", found);
            AddFilesSafe(Path.Combine(usrDir, "gamedata"), "*.farc", found);

            // Base data.farc first, patch archives last.
            foreach (string path in found.OrderBy(GetFarcPriority).ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!farcPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                    farcPaths.Add(path);
            }
        }

        private static int GetMapPriority(string path)
        {
            string name = Path.GetFileName(path).ToLowerInvariant();
            if (name == "blurayguids.map") return 0;
            if (name == "brg_patch.map") return 30;
            if (name.Contains("patch")) return 20;
            return 10;
        }

        private static int GetFarcPriority(string path)
        {
            string name = Path.GetFileName(path).ToLowerInvariant();
            if (name == "data.farc") return 0;
            if (name.Contains("patch")) return 20;
            return 10;
        }

        private static void AddFilesSafe(string directory, string pattern, List<string> target)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                target.AddRange(Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly));
            }
            catch (Exception ex)
            {
                LogManager.Log($"GameDataService.AddFilesSafe ({directory})", ex);
            }
        }

        private static string? ResolveUsrDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return null;

            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.GetFileName(full).Equals("USRDIR", StringComparison.OrdinalIgnoreCase))
                return full;

            string directUsrDir = Path.Combine(full, "USRDIR");
            if (Directory.Exists(directUsrDir))
                return directUsrDir;

            string ps3GameUsrDir = Path.Combine(full, "PS3_GAME", "USRDIR");
            if (Directory.Exists(ps3GameUsrDir))
                return ps3GameUsrDir;

            // User might have pointed directly to a folder containing output/*.map or data.farc.
            if (Directory.Exists(Path.Combine(full, "output")) || File.Exists(Path.Combine(full, "data.farc")))
                return full;

            return null;
        }

        private static string? ResolveDevHdd0GameDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return null;

            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(full);

            if (name.Equals("game", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(Path.GetDirectoryName(full)), "dev_hdd0", StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }

            if (name.Equals("dev_hdd0", StringComparison.OrdinalIgnoreCase))
            {
                string gameDir = Path.Combine(full, "game");
                return Directory.Exists(gameDir) ? gameDir : null;
            }

            string nested = Path.Combine(full, "dev_hdd0", "game");
            if (Directory.Exists(nested))
                return nested;

            return null;
        }

        internal static string? ResolveRpcs3Root(params string?[] candidatePaths)
        {
            foreach (string? raw in candidatePaths)
            {
                if (string.IsNullOrWhiteSpace(raw) || !Directory.Exists(raw))
                    continue;

                string dir = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(dir); depth++)
                {
                    if (Directory.Exists(Path.Combine(dir, "games")) ||
                        Directory.Exists(Path.Combine(dir, "dev_hdd0", "game")))
                    {
                        return dir;
                    }

                    var parent = Directory.GetParent(dir);
                    if (parent == null) break;
                    dir = parent.FullName;
                }
            }

            return null;
        }

        private static string? ExtractTitleIdFromPath(string? path, string[] knownTitleIds)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            foreach (string titleId in knownTitleIds)
            {
                if (path.Contains(titleId, StringComparison.OrdinalIgnoreCase))
                    return titleId;
            }

            return null;
        }

        internal static List<string> FindDiscUsrDirs(
            string rpcs3Root,
            string[] titleIds,
            int gameVersion,
            string? preferredTitleId)
        {
            var matches = new List<(string UsrDir, int Priority)>();
            string gamesDir = Path.Combine(rpcs3Root, "games");
            if (!Directory.Exists(gamesDir))
                return [];

            var titleSet = new HashSet<string>(titleIds, StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(gamesDir);
            }
            catch (Exception ex)
            {
                LogManager.Log($"GameDataService.FindDiscUsrDirs ({gamesDir})", ex);
                return [];
            }

            foreach (string gameDir in subDirs)
            {
                string? usrDir = ResolveUsrDir(gameDir);
                if (usrDir == null || !HasMapOrFarc(usrDir))
                    continue;

                string paramSfo = Path.Combine(gameDir, "PS3_GAME", "PARAM.SFO");
                if (!File.Exists(paramSfo))
                    paramSfo = Path.Combine(gameDir, "PARAM.SFO");

                string? titleId = File.Exists(paramSfo) ? TryReadParamSfoTitleId(paramSfo) : null;
                if (titleId != null)
                {
                    if (!titleSet.Contains(titleId))
                        continue;

                    int priority = (!string.IsNullOrEmpty(preferredTitleId) &&
                                    string.Equals(titleId, preferredTitleId, StringComparison.OrdinalIgnoreCase))
                        ? 2
                        : 1;
                    matches.Add((usrDir, priority));
                    continue;
                }

                // Fallback when PARAM.SFO is missing/unreadable: match folder name carefully.
                if (FolderNameMatchesGameVersion(Path.GetFileName(gameDir), gameVersion))
                {
                    matches.Add((usrDir, 0));
                }
            }

            // Return lowest priority first, preferred title ID last (or only preferred if present)
            // so a matching-region disc always wins when multiple dumps exist.
            int maxPriority = matches.Count > 0 ? matches.Max(m => m.Priority) : -1;
            return matches
                .Where(m => maxPriority < 2 || m.Priority == 2)
                .OrderBy(m => m.Priority)
                .ThenBy(m => m.UsrDir, StringComparer.OrdinalIgnoreCase)
                .Select(m => m.UsrDir)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static bool FolderNameMatchesGameVersion(string folderName, int gameVersion)
        {
            string lower = folderName.ToLowerInvariant();
            if (lower.Contains("karting") || lower.Contains("vita") || lower.Contains("psp") || lower.Contains("prehistoric"))
                return false;

            bool isLbp = lower.Contains("littlebigplanet") || lower.Contains("little big planet") || lower.Contains("lbp");
            if (!isLbp) return false;

            bool is3 = lower.Contains("planet 3") || lower.Contains("planet3") || lower.Contains("lbp3");
            bool is2 = lower.Contains("planet 2") || lower.Contains("planet2") || lower.Contains("lbp2");

            return gameVersion switch
            {
                3 => is3,
                2 => is2 && !is3,
                1 => !is2 && !is3,
                _ => false
            };
        }

        internal static string? TryReadParamSfoTitleId(string paramSfoPath)
        {
            try
            {
                return TryReadParamSfoTitleId(File.ReadAllBytes(paramSfoPath));
            }
            catch
            {
                return null;
            }
        }

        internal static string? TryReadParamSfoTitleId(ReadOnlySpan<byte> sfo)
        {
            // PARAM.SFO header: magic "\0PSF" (0x46535000 LE), version, keyTableOffset, dataTableOffset, entryCount.
            if (sfo.Length < 20)
                return null;
            if (sfo[0] != 0x00 || sfo[1] != (byte)'P' || sfo[2] != (byte)'S' || sfo[3] != (byte)'F')
                return null;

            uint keyTableOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sfo.Slice(8, 4));
            uint dataTableOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sfo.Slice(12, 4));
            uint entryCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sfo.Slice(16, 4));
            if (entryCount == 0 || entryCount > 512)
                return null;

            for (uint i = 0; i < entryCount; i++)
            {
                int entryPos = 20 + (int)i * 16;
                if (entryPos + 16 > sfo.Length)
                    break;

                ushort keyOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(sfo.Slice(entryPos, 2));
                uint dataLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sfo.Slice(entryPos + 4, 4));
                uint dataOffset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(sfo.Slice(entryPos + 12, 4));

                long keyStart = (long)keyTableOffset + keyOffset;
                if (keyStart < 0 || keyStart >= sfo.Length)
                    continue;

                int keyEnd = (int)keyStart;
                while (keyEnd < sfo.Length && sfo[keyEnd] != 0) keyEnd++;
                string key = System.Text.Encoding.ASCII.GetString(sfo.Slice((int)keyStart, keyEnd - (int)keyStart));
                if (!string.Equals(key, "TITLE_ID", StringComparison.Ordinal))
                    continue;

                long valStart = (long)dataTableOffset + dataOffset;
                long valLen = Math.Min(dataLen, sfo.Length - valStart);
                if (valStart < 0 || valLen <= 0 || valLen > 64)
                    return null;

                return System.Text.Encoding.ASCII.GetString(sfo.Slice((int)valStart, (int)valLen)).TrimEnd('\0', ' ');
            }

            return null;
        }

        private static bool HasMapOrFarc(string usrDir)
        {
            try
            {
                return File.Exists(Path.Combine(usrDir, "data.farc")) ||
                       (Directory.Exists(Path.Combine(usrDir, "output")) &&
                        Directory.EnumerateFiles(Path.Combine(usrDir, "output"), "*.map", SearchOption.TopDirectoryOnly).Any()) ||
                       Directory.EnumerateFiles(usrDir, "*.farc", SearchOption.TopDirectoryOnly).Any();
            }
            catch
            {
                return false;
            }
        }

        private static string? FindBestTitleDir(string devHdd0Game, string[] titleIds)
        {
            foreach (string titleId in titleIds)
            {
                string candidate = Path.Combine(devHdd0Game, titleId);
                string usrDir = Path.Combine(candidate, "USRDIR");
                if (Directory.Exists(usrDir) && HasMapOrFarc(usrDir))
                    return candidate;
            }

            return null;
        }
    }
}
