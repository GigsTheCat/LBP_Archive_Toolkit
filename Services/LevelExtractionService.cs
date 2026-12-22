using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using System.Diagnostics;
using System.IO;
using LbpArchiveToolkit.ViewModels;

namespace LbpArchiveToolkit.Services
{
    public static class LevelExtractionService
    {
        public static async Task ExtractLevelsAsync(List<LevelItem> levelsToExtract, IViewService viewService, Action<LevelItem>? onLevelSaved = null, string? customBackupDir = null, bool trackAsSaved = true, bool suppressCompletionPrompt = false)
        {
            int successCount = 0;
            int failureCount = 0;
            bool wasCancelled = false;
            var errorMessages = new List<string>();
            var partialWarnings = new List<string>();

            using (var progressDialog = viewService.ShowProgressWindow("Extracting..."))
            {
                try
                {
                    var token = progressDialog.Token;

                    for (int i = 0; i < levelsToExtract.Count; i++)
                    {
                        if (token.IsCancellationRequested)
                        {
                            wasCancelled = true;
                            break;
                        }

                        var lvl = levelsToExtract[i];
                        string baseStatus = $"[{i + 1}/{levelsToExtract.Count}] Extracting: {lvl.LevelName}";

                        progressDialog.UpdateProgress(0, 1, baseStatus, "Initializing download...");

                        var progressIndicator = new Progress<(int processed, int total, string message)>(report =>
                        {
                            progressDialog.UpdateProgress(report.processed, report.total, baseStatus, $"{report.message}\nProgress: {report.processed} / {report.total}");
                        });

                        try
                        {
                            var config = new ExtractionConfig
                            {
                                DownloadServer = ConfigManager.DownloadServer,
                                LocalArchivePath = ConfigManager.LocalArchivePath,
                                MaxParallelDownloads = ConfigManager.MaxParallelDownloads
                            };

                            var result = await AssetDownloader.RunExtractionProcessAsync(lvl, ConfigManager.DatabasePath, customBackupDir ?? ConfigManager.BackupDirectory, viewService.HttpClient, config, token, progressIndicator);

                            bool ApplySuccess(ExtractionResult.Success successResult)
                            {
                                successCount++;

                                if (successResult.MissingAssetCount > 0)
                                {
                                    string sample = string.Join(", ", successResult.MissingAssetHashes!.Take(5));
                                    string suffix = successResult.MissingAssetCount > 5 ? $", ... (+{successResult.MissingAssetCount - 5} more)" : "";
                                    partialWarnings.Add($"'{lvl.LevelName}': Missing {successResult.MissingAssetCount} dependency asset(s) ({sample}{suffix}).");
                                }

                                if (trackAsSaved && !SavedLevelsManager.Contains(lvl.Id.ToString()))
                                {
                                    SavedLevelsManager.SavedLevels.Add(lvl.Id.ToString());
                                }

                                onLevelSaved?.Invoke(lvl);
                                return false;
                            }

                            bool ApplyError(ExtractionResult.Error err)
                            {
                                if (err.Message.Contains("cancelled")) return true;
                                failureCount++;
                                errorMessages.Add($"'{lvl.LevelName}': {err.Message}");
                                return false;
                            }

                            if (result switch
                            {
                                ExtractionResult.Success successResult => ApplySuccess(successResult),
                                ExtractionResult.Error err => ApplyError(err),
                            })
                            {
                                wasCancelled = true;
                            }
                        }
                        finally
                        {
                            AssetDownloader.CleanupLocalArchives();
                        }
                    }

                    if (trackAsSaved && successCount > 0)
                    {
                        SavedLevelsManager.Save();
                    }
                }
                finally
                {
                    AssetDownloader.CleanupLocalArchives();
                }
            }

            if (failureCount > 0)
            {
                string errors = string.Join("\n\n", errorMessages);
                viewService.Alert($"Failed to download/pack {failureCount} level(s).\n\nReasons:\n{errors}", "Extraction Failed");
            }

            if (partialWarnings.Count > 0)
            {
                string warnings = string.Join("\n\n", partialWarnings);
                viewService.Alert($"Some packed level(s) are missing dependency assets (textures/resources may be missing in-game):\n\n{warnings}", "Packed with Missing Assets");
            }

            if (!suppressCompletionPrompt && successCount > 0)
            {
                if (ConfigManager.ShowExtractionSuccessPrompt)
                {
                    string msg = wasCancelled ? $"Cancelled! However, {successCount} level(s) were successfully packed before cancellation.\n\nOpen backup folder?"
                                              : $"Successfully packed {successCount} level(s)!\n\nOpen backup folder?";

                    bool dontShowAgain = false;
                    bool result = viewService.ConfirmWithCheckbox(msg, "Finished", "Don't show again", out dontShowAgain);

                    if (dontShowAgain)
                    {
                        ConfigManager.ShowExtractionSuccessPrompt = false;
                        ConfigManager.SaveConfig();
                    }

                    if (result)
                    {
                        string fullPath = Path.GetFullPath(customBackupDir ?? ConfigManager.BackupDirectory);
                        if (Directory.Exists(fullPath)) viewService.OpenDirectory(fullPath);
                    }
                }
                else
                {
                    string msg = wasCancelled ? $"Packed {successCount} level(s) before cancellation" : $"Successfully packed {successCount} level(s)!";
                    viewService.ShowToast(msg, "btnExtract");
                }
            }
        }
    }
}