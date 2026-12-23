using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Utils;

namespace LbpArchiveToolkit.Services
{
    public static class SaveDataBuilder
    {
        public static void UpdateLevelInfo(string bkpDir, string newName, string newDesc, string? newIconPath, bool isLocked, bool isSubLevel, bool isShareable, ViewModels.IViewService viewService)
        {
            var (head, branchId, branchRev, sltHash, hashes) = Far4Archive.ReadSaveArchive(bkpDir);

            string oldHashHex = Convert.ToHexStringLower(sltHash);
            if (!hashes.TryGetValue(oldHashHex, out byte[]? sltData)) throw new Exception("Could not find SLTb resource inside the archive.");

            byte[]? newIconHash = null; byte[]? newIconBytes = null;
            if (!string.IsNullOrEmpty(newIconPath))
            {
                newIconBytes = viewService.CreateIconFromImage(newIconPath);
                if (newIconBytes.Length == 0) throw new Exception("Failed to process the new icon image.");
                newIconHash = SHA1.HashData(newIconBytes);
            }

            sltData = SltbProcessor.DecompressSltData(sltData);
            var (newSltData, npHandle, gameVersion) = SltbProcessor.PatchSltb(sltData!, newName, newDesc, newIconHash, isLocked, isSubLevel, isShareable);

            byte[] newSltHash = SHA1.HashData(newSltData);
            string newHashHex = Convert.ToHexStringLower(newSltHash);

            hashes.Remove(oldHashHex);
            hashes[newHashHex] = newSltData;

            bool isPs4 = File.Exists(Path.Combine(bkpDir, "L0")) || File.Exists(Path.Combine(bkpDir, "sce_sys", "param.sfo"));

            if (newIconHash != null && newIconBytes != null)
            {
                hashes[Convert.ToHexStringLower(newIconHash)] = newIconBytes;
            }

            string tempPackDir = Path.Combine(bkpDir, "temp_repack");
            string tempBackupDir = Path.Combine(bkpDir, "temp_backup");
            if (Directory.Exists(tempPackDir)) { try { Directory.Delete(tempPackDir, true); } catch (Exception ex) { LogManager.Log("SaveDataBuilder.UpdateLevelInfo.Cleanup1", ex); } }
            if (Directory.Exists(tempBackupDir)) { try { Directory.Delete(tempBackupDir, true); } catch (Exception ex) { LogManager.Log("SaveDataBuilder.UpdateLevelInfo.CleanupBackup1", ex); } }
            Directory.CreateDirectory(tempPackDir);

            try
            {
                Far4Archive.MakeSaveArchive(head, branchId, branchRev, newSltHash, hashes, tempPackDir, isPs4);

                string bkpDirName = Path.GetFileName(bkpDir);
                var filesToReplace = new List<(string sourceInTemp, string finalDest)>();

                if (isPs4)
                {
                    string sceSysPath = Path.Combine(bkpDir, "sce_sys");
                    Directory.CreateDirectory(sceSysPath);

                    byte[] sfo = Ps4SaveFormatter.MakeSfo(newName, bkpDirName, npHandle, newDesc, GetTitleIdPs4(), Ps4SaveDataBlocks);
                    string stagedSfo = Path.Combine(tempPackDir, "__staged_param.sfo");
                    File.WriteAllBytes(stagedSfo, sfo);
                    filesToReplace.Add((stagedSfo, Path.Combine(sceSysPath, "param.sfo")));

                    if (newIconBytes != null)
                    {
                        string stagedIcon = Path.Combine(tempPackDir, "__staged_icon0.png");
                        File.WriteAllBytes(stagedIcon, newIconBytes);
                        filesToReplace.Add((stagedIcon, Path.Combine(sceSysPath, "icon0.png")));
                    }

                    int tempChunkIndex = 0;
                    while (File.Exists(Path.Combine(tempPackDir, $"L{tempChunkIndex}")))
                    {
                        string chunkName = $"L{tempChunkIndex}";
                        filesToReplace.Add((Path.Combine(tempPackDir, chunkName), Path.Combine(bkpDir, chunkName)));
                        tempChunkIndex++;
                    }
                }
                else
                {
                    byte[] sfo = Ps3SaveFormatter.MakeSfo(newName, bkpDirName, npHandle, newDesc, gameVersion);
                    byte[] pfd = Ps3SaveFormatter.MakePfd((ulong)(gameVersion == 3 ? 4 : 3), sfo, bkpDir);

                    string stagedSfo = Path.Combine(tempPackDir, "__staged_PARAM.SFO");
                    string stagedPfd = Path.Combine(tempPackDir, "__staged_PARAM.PFD");
                    File.WriteAllBytes(stagedSfo, sfo);
                    File.WriteAllBytes(stagedPfd, pfd);
                    filesToReplace.Add((stagedSfo, Path.Combine(bkpDir, "PARAM.SFO")));
                    filesToReplace.Add((stagedPfd, Path.Combine(bkpDir, "PARAM.PFD")));

                    if (newIconBytes != null)
                    {
                        string stagedIcon = Path.Combine(tempPackDir, "__staged_ICON0.PNG");
                        File.WriteAllBytes(stagedIcon, newIconBytes);
                        filesToReplace.Add((stagedIcon, Path.Combine(bkpDir, "ICON0.PNG")));
                    }

                    int tempChunkIndex = 0;
                    while (File.Exists(Path.Combine(tempPackDir, tempChunkIndex.ToString())))
                    {
                        string chunkName = tempChunkIndex.ToString();
                        filesToReplace.Add((Path.Combine(tempPackDir, chunkName), Path.Combine(bkpDir, chunkName)));
                        tempChunkIndex++;
                    }
                }

                SwapStagedFilesAtomically(bkpDir, tempPackDir, tempBackupDir, filesToReplace, includeAllExistingChunks: true);
            }
            finally
            {
                CleanRepackDirs(tempPackDir, tempBackupDir, "SaveDataBuilder.UpdateLevelInfo.Cleanup2");
            }
        }

        // Rollback-safe swap of staged files: every existing destination (plus, when
        // includeAllExistingChunks is set, every existing PS3/PS4 chunk in bkpDir) is
        // moved to tempBackupDir first; if placing any staged file fails, placed files
        // are deleted and all backups are restored before the exception propagates.
        private static void SwapStagedFilesAtomically(string bkpDir, string tempPackDir, string tempBackupDir, List<(string sourceInTemp, string finalDest)> filesToReplace, bool includeAllExistingChunks)
        {
            _ = tempPackDir; // Staged sources live under tempPackDir; callers stage into it.

            var oldPathsToBackup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, finalDest) in filesToReplace)
            {
                if (File.Exists(finalDest)) oldPathsToBackup.Add(finalDest);
            }

            if (includeAllExistingChunks)
            {
                int oldPs3Chunk = 0;
                while (File.Exists(Path.Combine(bkpDir, oldPs3Chunk.ToString())))
                {
                    oldPathsToBackup.Add(Path.Combine(bkpDir, oldPs3Chunk.ToString()));
                    oldPs3Chunk++;
                }

                int oldPs4Chunk = 0;
                while (File.Exists(Path.Combine(bkpDir, $"L{oldPs4Chunk}")))
                {
                    oldPathsToBackup.Add(Path.Combine(bkpDir, $"L{oldPs4Chunk}"));
                    oldPs4Chunk++;
                }
            }

            Directory.CreateDirectory(tempBackupDir);
            var backedUpFiles = new List<(string originalPath, string backupPath)>();
            var placedNewFiles = new List<string>();

            try
            {
                int backupIdx = 0;
                foreach (string oldPath in oldPathsToBackup)
                {
                    string backupPath = Path.Combine(tempBackupDir, $"{backupIdx++}_{Path.GetFileName(oldPath)}");
                    File.Move(oldPath, backupPath, overwrite: true);
                    backedUpFiles.Add((oldPath, backupPath));
                }

                foreach (var (sourceInTemp, finalDest) in filesToReplace)
                {
                    File.Move(sourceInTemp, finalDest, overwrite: true);
                    placedNewFiles.Add(finalDest);
                }
            }
            catch
            {
                foreach (string placed in placedNewFiles)
                {
                    try { if (File.Exists(placed)) File.Delete(placed); } catch { }
                }
                foreach (var (originalPath, backupPath) in backedUpFiles)
                {
                    try { if (File.Exists(backupPath)) File.Move(backupPath, originalPath, overwrite: true); } catch { }
                }
                throw;
            }
        }

        private static void CleanRepackDirs(string tempPackDir, string tempBackupDir, string logContext)
        {
            try { if (Directory.Exists(tempPackDir)) Directory.Delete(tempPackDir, true); } catch (Exception ex) { LogManager.Log(logContext, ex); }
            try { if (Directory.Exists(tempBackupDir)) Directory.Delete(tempBackupDir, true); } catch (Exception ex) { LogManager.Log(logContext + ".Backup", ex); }
        }

        /// <summary>
        /// Repacks only the FAR4 chunk files from <paramref name="hashes"/> with a
        /// rollback-safe staged swap. PARAM.SFO / PARAM.PFD (and the PS4 sce_sys
        /// metadata) are preserved, as is any existing ICON0.PNG / sce_sys/icon0.png
        /// unless the SLTb's icon resource itself was among <paramref name="repairedHashes"/>.
        /// If <paramref name="token"/> is cancelled during staging, the original
        /// backup on disk is left completely untouched.
        /// </summary>
        public static void RepackArchiveResources(
            string bkpDir,
            uint head,
            ushort branchId,
            ushort branchRev,
            byte[] sltHash,
            SortedDictionary<string, byte[]> hashes,
            CancellationToken token = default,
            IReadOnlyCollection<string>? repairedHashes = null)
        {
            bool isPs4 = File.Exists(Path.Combine(bkpDir, "L0")) || File.Exists(Path.Combine(bkpDir, "sce_sys", "param.sfo"));

            string tempPackDir = Path.Combine(bkpDir, "temp_repack");
            string tempBackupDir = Path.Combine(bkpDir, "temp_backup");
            CleanRepackDirs(tempPackDir, tempBackupDir, "SaveDataBuilder.RepackArchiveResources.Cleanup1");
            Directory.CreateDirectory(tempPackDir);

            try
            {
                Far4Archive.MakeSaveArchive(head, branchId, branchRev, sltHash, hashes, tempPackDir, isPs4, token);

                var filesToReplace = new List<(string sourceInTemp, string finalDest)>();
                int tempChunkIndex = 0;
                while (true)
                {
                    string chunkName = isPs4 ? $"L{tempChunkIndex}" : tempChunkIndex.ToString();
                    string staged = Path.Combine(tempPackDir, chunkName);
                    if (!File.Exists(staged)) break;
                    filesToReplace.Add((staged, Path.Combine(bkpDir, chunkName)));
                    tempChunkIndex++;
                }

                // Generate an icon from a SLTb-referenced resource when none exists on
                // disk, or when that resource itself was just repaired (which also
                // replaces a gray placeholder written at extraction time). An existing
                // icon file is otherwise never overwritten.
                string iconDest = isPs4
                    ? Path.Combine(bkpDir, "sce_sys", "icon0.png")
                    : Path.Combine(bkpDir, "ICON0.PNG");
                if (hashes.TryGetValue(Convert.ToHexStringLower(sltHash), out byte[]? sltData))
                {
                    try
                    {
                        byte[]? decompressed = SltbProcessor.DecompressSltData(sltData);
                        if (decompressed != null)
                        {
                            foreach (string dep in SltbProcessor.GetDependenciesFast(decompressed))
                            {
                                bool wasRepaired = repairedHashes?.Contains(dep, StringComparer.OrdinalIgnoreCase) ?? false;
                                if (repairedHashes != null && !wasRepaired) continue;
                                if (File.Exists(iconDest) && !wasRepaired) continue;
                                if (!hashes.TryGetValue(dep, out byte[]? iconResrc)) continue;
                                byte[] png = WpfImageHelper.CreateIconFromBytes(iconResrc);
                                if (png.Length == 0) continue;

                                string stagedIcon = Path.Combine(tempPackDir, "__staged_icon0.png");
                                File.WriteAllBytes(stagedIcon, png);
                                filesToReplace.Add((stagedIcon, iconDest));
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { LogManager.Log("SaveDataBuilder.RepackArchiveResources.Icon", ex); }
                }

                if (filesToReplace.Any(f => f.finalDest.Equals(iconDest, StringComparison.OrdinalIgnoreCase)))
                {
                    string? iconDir = Path.GetDirectoryName(iconDest);
                    if (!string.IsNullOrEmpty(iconDir)) Directory.CreateDirectory(iconDir);
                }

                SwapStagedFilesAtomically(bkpDir, tempPackDir, tempBackupDir, filesToReplace, includeAllExistingChunks: true);
            }
            finally
            {
                CleanRepackDirs(tempPackDir, tempBackupDir, "SaveDataBuilder.RepackArchiveResources.Cleanup2");
            }
        }

        public static async Task BuildAndWriteSaveDataAsync(LevelItem lvl, SlotInfo slotInfo, SortedDictionary<string, byte[]> resources, string backupDir, HttpClient client, CancellationToken token)
        {
            string rootHashStr = lvl.Hash!.ToLowerInvariant();
            bool isRootGuid = rootHashStr.Length <= 8;
            uint head = 0; ushort branchId = 0; ushort branchRev = 0;

            if (!isRootGuid && resources.ContainsKey(rootHashStr))
            {
                SltbProcessor.ParseResrcRevision(resources[rootHashStr], out head, out branchId, out branchRev);
                if (head != 0)
                {
                    // Auto-detect the true game version based on the root level's revision
                    uint version = head & 0xFFFF;
                    uint subversion = (head >> 16) & 0xFFFF;
                    int actualGameVersion = subversion != 0 ? 3 : (version >= LbpConstants.REV_ARCADE ? 2 : 1);
                    
                    // If the file itself says it belongs to a newer game than the DB thought, upgrade the slot version
                    if (actualGameVersion > slotInfo.GameVersion)
                    {
                        slotInfo.GameVersion = actualGameVersion;
                    }
                }
            }

            if (head == 0)
            {
                head = (uint)(slotInfo.GameVersion == 3 ? LbpConstants.HEAD_LBP3_BASE : (slotInfo.GameVersion == 2 ? LbpConstants.HEAD_LBP2_BETA_FALLBACK : LbpConstants.REV_LBP1_MAX));
            }

            if (ConfigManager.ForceLbp3Ps4Backups) { slotInfo.GameVersion = 3; head = LbpConstants.HEAD_LBP3_PS4_BASE; branchId = 0; branchRev = 0; }
            else if (ConfigManager.ForceLbp3Backups) { slotInfo.GameVersion = 3; head = LbpConstants.HEAD_LBP3_BASE; branchId = 0; branchRev = 0; }
            else if (slotInfo.GameVersion == 2 && (head & 0xFFFF) < LbpConstants.HEAD_LBP2_BETA_FALLBACK && ConfigManager.Lbp2BetaToRetail) { head = LbpConstants.HEAD_LBP2_BETA_FALLBACK; branchId = 0; branchRev = 0; }

            byte[] sltBytes = SltbProcessor.MakeSlotList(head, branchId, branchRev, slotInfo);
            byte[] sltHash = SHA1.HashData(sltBytes);

            resources[Convert.ToHexStringLower(sltHash)] = sltBytes;

                        bool ps4 = ConfigManager.ForceLbp3Ps4Backups;
            string bkpDirName = (ps4 ? GetTitleIdPs4() + "x00" : GetTitleId(slotInfo.GameVersion)) + (slotInfo.IsAdventurePlanet ? "ADVLBP3AAZ" : "LEVEL") + lvl.Id.ToString("X8");
            string bkpPath = Path.Combine(backupDir, bkpDirName);
            Directory.CreateDirectory(bkpPath);
            CleanStaleSaveArtifacts(bkpPath, ps4);

            if (ps4)
            {
                // shadPS4 expects metadata under sce_sys/ and doesn't check any save signature,
                // so there's no PARAM.PFD equivalent to write here.
                string sceSysPath = Path.Combine(bkpPath, "sce_sys");
                Directory.CreateDirectory(sceSysPath);

                await IconSaveHelper.SaveLevelIconAsync(lvl.IconHash, resources, sceSysPath, client, token, "icon0.png", slotInfo.GameVersion).ConfigureAwait(false);
                await Task.Run(() => Far4Archive.MakeSaveArchive(head, branchId, branchRev, sltHash, resources, bkpPath, true, token)).ConfigureAwait(false);

                string titleId = GetTitleIdPs4();
                byte[] sfo = Ps4SaveFormatter.MakeSfo(lvl.LevelName ?? "", bkpDirName, lvl.Creator ?? "", lvl.Description ?? "", titleId, Ps4SaveDataBlocks);
                await File.WriteAllBytesAsync(Path.Combine(sceSysPath, "param.sfo"), sfo, token).ConfigureAwait(false);
            }
            else
            {
                await IconSaveHelper.SaveLevelIconAsync(lvl.IconHash, resources, bkpPath, client, token, "ICON0.PNG", slotInfo.GameVersion).ConfigureAwait(false);
                await Task.Run(() => Far4Archive.MakeSaveArchive(head, branchId, branchRev, sltHash, resources, bkpPath, false, token)).ConfigureAwait(false);

                byte[] sfo = Ps3SaveFormatter.MakeSfo(lvl.LevelName ?? "", bkpDirName, lvl.Creator ?? "", lvl.Description ?? "", slotInfo.GameVersion);
                await File.WriteAllBytesAsync(Path.Combine(bkpPath, "PARAM.SFO"), sfo, token).ConfigureAwait(false);

                byte[] pfd = Ps3SaveFormatter.MakePfd((ulong)(slotInfo.GameVersion == 3 ? 4 : 3), sfo, bkpPath);
                await File.WriteAllBytesAsync(Path.Combine(bkpPath, "PARAM.PFD"), pfd, token).ConfigureAwait(false);
            }
        }

        // Removes stale chunk/metadata files left by a previous backup in the same directory so
        // that a shrinking re-download or a switch between the PS3/PS4 formats can't leave extra
        // chunk files behind (which would corrupt Far4Archive.ReadSaveArchive). Only deletes
        // known save artifacts; anything else in the directory is left untouched.
        private static void CleanStaleSaveArtifacts(string bkpPath, bool ps4)
        {
            for (int i = 0; ; i++)
            {
                string ps3Chunk = Path.Combine(bkpPath, i.ToString());
                if (!File.Exists(ps3Chunk)) break;
                try { File.Delete(ps3Chunk); } catch { break; }
            }

            for (int i = 0; ; i++)
            {
                string ps4Chunk = Path.Combine(bkpPath, "L" + i.ToString());
                if (!File.Exists(ps4Chunk)) break;
                try { File.Delete(ps4Chunk); } catch { break; }
            }

            if (ps4)
            {
                // Leftover PS3 metadata at the root confuses emulators reading this directory.
                TryDeleteQuietly(() => File.Delete(Path.Combine(bkpPath, "PARAM.SFO")));
                TryDeleteQuietly(() => File.Delete(Path.Combine(bkpPath, "PARAM.PFD")));
                TryDeleteQuietly(() => File.Delete(Path.Combine(bkpPath, "ICON0.PNG")));
            }
            else
            {
                // Leftover PS4 metadata would make ReadSaveArchive treat the folder as a PS4 save.
                string sceSysDir = Path.Combine(bkpPath, "sce_sys");
                if (Directory.Exists(sceSysDir))
                {
                    TryDeleteQuietly(() => Directory.Delete(sceSysDir, true));
                }
            }
        }

        private static void TryDeleteQuietly(Action delete)
        {
            try { delete(); }
            catch (Exception ex) { LogManager.Log("SaveDataBuilder.CleanStaleSaveArtifacts", ex); }
        }

        // 32768-byte blocks; ~16 MiB comfortably covers the ~15.7 MB level backups LBP3 uses on
        // real PS4 hardware. shadPS4 doesn't appear to enforce this against actual data size.
        private const ulong Ps4SaveDataBlocks = 512;

        private static string GetTitleId(int gameVersion)
        {
            string region = ConfigManager.GameRegion ?? "EU";
            if (region == "US") return gameVersion == 3 ? "BCUS98362" : (gameVersion == 2 ? "BCUS98245" : "BCUS98148");
            if (region == "JP") return gameVersion == 3 ? "BCJS30095" : (gameVersion == 2 ? "BCJS30058" : "BCJS30018");
            return gameVersion == 3 ? "BCES01663" : (gameVersion == 2 ? "BCES00850" : "BCES00141");
        }

        // EU/US confirmed against public PS4 serial databases; JP/Asia (CUSA00693) is an
        // educated guess (listed for LBP3 with no region tag) — verify before trusting it.
        private static string GetTitleIdPs4()
        {
            string region = ConfigManager.GameRegion ?? "EU";
            if (region == "US") return "CUSA00473";
            if (region == "JP") return "CUSA00693";
            return "CUSA00063";
        }
    }
}