using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.ViewModels;
using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace LbpArchiveToolkit.Services
{
    public sealed record EarthPatchAssetInfo(
        string DownloadUrl,
        string FileName,
        long SizeBytes,
        string? Sha256DigestHex,
        string ReleaseTag);

    /// <summary>
    /// Detects missing Earth Viewer data, locates earth_viewer_update.earthpatch on
    /// GitHub Releases, downloads and verifies it, prompts before installing, and
    /// applies the patch in-place.
    /// </summary>
    public static class EarthPatchUpdateService
    {
        public const string PatchAssetFileName = "earth_viewer_update.earthpatch";
        public const string ReleasesApiUrl = "https://api.github.com/repos/GigsTheCat/LBP_Archive_Toolkit/releases?per_page=20";

        public static string DefaultCacheDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LbpArchiveToolkit", "patches");

        public static string DefaultCachedPatchPath =>
            Path.Combine(DefaultCacheDirectory, PatchAssetFileName);

        /// <summary>
        /// Parses a GitHub Releases API JSON array response and returns the newest non-draft
        /// release asset matching <see cref="PatchAssetFileName"/>, or null if none is found.
        /// </summary>
        internal static EarthPatchAssetInfo? ParsePatchAssetFromReleasesJson(string jsonText)
        {
            if (string.IsNullOrWhiteSpace(jsonText)) return null;

            var root = JsonNode.Parse(jsonText);
            if (root is not JsonArray releases) return null;

            foreach (var relNode in releases)
            {
                if (relNode is not JsonObject rel) continue;
                if (rel["draft"]?.GetValue<bool>() == true) continue;

                string tag = rel["tag_name"]?.ToString() ?? string.Empty;
                if (rel["assets"] is not JsonArray assets) continue;

                foreach (var assetNode in assets)
                {
                    if (assetNode is not JsonObject asset) continue;
                    string? name = asset["name"]?.ToString();
                    if (!string.Equals(name, PatchAssetFileName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? url = asset["browser_download_url"]?.ToString();
                    if (string.IsNullOrWhiteSpace(url)) continue;

                    long size = asset["size"]?.GetValue<long>() ?? 0;
                    string? digest = asset["digest"]?.ToString();
                    string? sha256Hex = null;
                    if (!string.IsNullOrEmpty(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                    {
                        sha256Hex = digest["sha256:".Length..].Trim();
                    }

                    return new EarthPatchAssetInfo(url, name!, size, sha256Hex, tag);
                }
            }

            return null;
        }

        public static async Task<EarthPatchAssetInfo?> FindPatchAssetAsync(HttpClient httpClient, CancellationToken ct = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            request.Headers.UserAgent.ParseAdd("LbpArchiveToolkit/1.0");

            using var response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParsePatchAssetFromReleasesJson(json);
        }

        public static async Task DownloadPatchAsync(
            HttpClient httpClient,
            EarthPatchAssetInfo asset,
            string destinationPath,
            IProgress<EarthPatchProgress>? progress = null,
            CancellationToken ct = default)
        {
            string? dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = destinationPath + ".part";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
                request.Headers.UserAgent.ParseAdd("LbpArchiveToolkit/1.0");

                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                long totalBytes = response.Content.Headers.ContentLength ?? asset.SizeBytes;
                long downloaded = 0;

                using (var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    byte[] buffer = new byte[81920];
                    int lastPct = -1;
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        sha.AppendData(buffer, 0, read);
                        downloaded += read;

                        if (totalBytes > 0)
                        {
                            int pct = (int)Math.Clamp((downloaded * 100) / totalBytes, 0, 100);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                progress?.Report(new EarthPatchProgress(
                                    pct,
                                    100,
                                    "Downloading Earth Viewer update...",
                                    $"{downloaded / 1_000_000.0:F1} / {totalBytes / 1_000_000.0:F1} MB ({pct}%)"));
                            }
                        }
                        else
                        {
                            progress?.Report(new EarthPatchProgress(
                                0,
                                100,
                                "Downloading Earth Viewer update...",
                                $"{downloaded / 1_000_000.0:F1} MB downloaded"));
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(asset.Sha256DigestHex))
                    {
                        string actualHex = Convert.ToHexStringLower(sha.GetHashAndReset());
                        if (!string.Equals(actualHex, asset.Sha256DigestHex, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Downloaded patch SHA-256 did not match GitHub release digest.");
                    }
                }

                progress?.Report(new EarthPatchProgress(100, 100, "Verifying patch integrity...", "Checking SHA-256 checksum"));
                await EarthDatabasePatcher.VerifyFileSha256Async(tempPath, ct).ConfigureAwait(false);

                File.Move(tempPath, destinationPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }

        /// <summary>
        /// Runs the end-to-end prompt -> download -> confirm install -> patch flow when
        /// opening Earth Viewer on a database that lacks Earth Viewer columns.
        /// Returns true if the caller should proceed to open Earth Viewer.
        /// </summary>
        public static async Task<bool> PromptDownloadAndInstallAsync(
            IViewService viewService,
            string? cachedPatchPathOverride = null)
        {
            var db = viewService.DatabaseService;
            if (!db.CanApplyEarthViewerPatch || ConfigManager.SuppressEarthPatchPrompt)
                return true;

            string patchPath = cachedPatchPathOverride ?? DefaultCachedPatchPath;
            bool hasValidCachedPatch = false;

            if (File.Exists(patchPath))
            {
                try
                {
                    await EarthDatabasePatcher.VerifyFileSha256Async(patchPath).ConfigureAwait(false);
                    hasValidCachedPatch = true;
                }
                catch
                {
                    try { File.Delete(patchPath); } catch { }
                }
            }

            if (!hasValidCachedPatch)
            {
                bool dontAskAgain = false;
                bool wantDownload = false;
                await viewService.InvokeOnUIThreadAsync(() =>
                {
                    wantDownload = viewService.ConfirmWithCheckbox(
                        "Your database is missing Earth Viewer data (planet coordinates and custom planet stickers).\n\n" +
                        "Would you like to download the one-time Earth Viewer update (~50 MB) from GitHub Releases? " +
                        "It updates your database in-place without re-downloading the full archive.",
                        "Earth Viewer Update Available",
                        "Don't ask me again",
                        out dontAskAgain);

                    if (!wantDownload && dontAskAgain)
                    {
                        ConfigManager.SuppressEarthPatchPrompt = true;
                        ConfigManager.SaveConfig();
                    }
                }).ConfigureAwait(false);

                if (!wantDownload)
                    return true;

                // Download from GitHub Releases
                bool downloadedOk = false;
                string? downloadError = null;
                bool downloadCancelled = false;

                IProgressDialog? dlDialog = null;
                int dlClosed = 0;
                CancellationToken ct = default;
                try
                {
                    await viewService.InvokeOnUIThreadAsync(() =>
                    {
                        dlDialog = viewService.ShowProgressWindow("Earth Viewer Update");
                        dlDialog.UpdateProgress(0, 100, "Checking GitHub Releases...", "Looking for earth_viewer_update.earthpatch");
                    }).ConfigureAwait(false);

                    ct = dlDialog!.Token;
                    var asset = await FindPatchAssetAsync(viewService.HttpClient, ct).ConfigureAwait(false);
                    if (asset == null)
                    {
                        downloadError =
                            $"Could not find '{PatchAssetFileName}' on GitHub Releases yet.\n\n" +
                            "Earth Viewer will open in fallback Crater Ring mode for now.";
                    }
                    else
                    {
                        var progress = new Progress<EarthPatchProgress>(p =>
                        {
                            if (Volatile.Read(ref dlClosed) != 0) return;
                            viewService.InvokeOnUIThread(() =>
                            {
                                if (Volatile.Read(ref dlClosed) == 0)
                                    dlDialog?.UpdateProgress(p.Current, p.Total, p.MainMessage, p.SubMessage);
                            });
                        });

                        await DownloadPatchAsync(viewService.HttpClient, asset, patchPath, progress, ct).ConfigureAwait(false);
                        downloadedOk = true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    downloadCancelled = true;
                }
                catch (Exception ex)
                {
                    LogManager.Log("EarthPatchUpdateService.Download", ex);
                    string reason = ex is OperationCanceledException
                        ? "The download timed out. Please check your internet connection and try again."
                        : ex.Message;
                    downloadError =
                        $"Failed to download the Earth Viewer update:\n{reason}\n\n" +
                        "Earth Viewer will open in fallback Crater Ring mode for now.";
                }
                finally
                {
                    Volatile.Write(ref dlClosed, 1);
                    await viewService.InvokeOnUIThreadAsync(() => dlDialog?.Dispose()).ConfigureAwait(false);
                }

                if (downloadCancelled)
                    return false;

                if (!downloadedOk)
                {
                    await viewService.InvokeOnUIThreadAsync(() =>
                        viewService.Alert(downloadError ?? "Download failed.", "Earth Viewer Update")).ConfigureAwait(false);
                    return true;
                }
            }

            // Ask before modifying the user's database in-place
            double patchSizeMb = new FileInfo(patchPath).Length / 1_000_000.0;
            string promptTitle = hasValidCachedPatch ? "Install Earth Viewer Update" : "Update Downloaded";
            string promptBody = hasValidCachedPatch
                ? $"A verified Earth Viewer update ({patchSizeMb:F1} MB) is already downloaded.\n\n"
                : $"Earth Viewer update downloaded ({patchSizeMb:F1} MB) and verified.\n\n";

            promptBody +=
                $"Install it into your database now?\n{db.DbPath}\n\n" +
                "This updates your database in-place and builds lookup indexes. " +
                "It may take a few minutes depending on your drive speed and temporarily needs a few GB of free disk space.\n\n" +
                "Please make sure no searches or extractions are currently running.";

            bool installNow = false;
            await viewService.InvokeOnUIThreadAsync(() =>
            {
                installNow = viewService.Confirm(promptBody, promptTitle);
            }).ConfigureAwait(false);

            if (!installNow)
            {
                await viewService.InvokeOnUIThreadAsync(() =>
                    viewService.Alert(
                        $"The update has been saved to:\n{patchPath}\n\n" +
                        "You'll be asked to install it next time you open Earth Viewer (no re-download needed).",
                        "Install Later")).ConfigureAwait(false);
                return true;
            }

            // Install patch in-place
            bool installedOk = false;
            string? installError = null;
            bool installCancelled = false;

            IProgressDialog? installDialog = null;
            int installClosed = 0;
            CancellationToken installCt = default;
            try
            {
                await viewService.InvokeOnUIThreadAsync(() =>
                {
                    installDialog = viewService.ShowProgressWindow("Installing Earth Viewer Update");
                    installDialog.UpdateProgress(0, 100, "Preparing database...", "Closing active connections");
                }).ConfigureAwait(false);

                installCt = installDialog!.Token;
                db.ReleaseConnectionsForPatch();

                var progress = new Progress<EarthPatchProgress>(p =>
                {
                    if (Volatile.Read(ref installClosed) != 0) return;
                    viewService.InvokeOnUIThread(() =>
                    {
                        if (Volatile.Read(ref installClosed) == 0)
                            installDialog?.UpdateProgress(p.Current, p.Total, p.MainMessage, p.SubMessage);
                    });
                });

                await Task.Run(() => EarthDatabasePatcher.ApplyPatchAsync(patchPath, db.DbPath, progress, cancellationToken: installCt), installCt)
                    .ConfigureAwait(false);

                db.RefreshSchema();
                try { File.Delete(patchPath); } catch { }
                installedOk = true;
            }
            catch (OperationCanceledException) when (installCt.IsCancellationRequested)
            {
                installCancelled = true;
                try { db.RefreshSchema(); } catch { }
            }
            catch (Exception ex)
            {
                LogManager.Log("EarthPatchUpdateService.Install", ex);
                try { db.RefreshSchema(); } catch { }
                installError =
                    $"Failed to install the Earth Viewer update:\n{ex.Message}\n\n" +
                    "The verified patch file is still saved, so you can retry without re-downloading.";
            }
            finally
            {
                Volatile.Write(ref installClosed, 1);
                await viewService.InvokeOnUIThreadAsync(() => installDialog?.Dispose()).ConfigureAwait(false);
            }

            if (installCancelled)
            {
                await viewService.InvokeOnUIThreadAsync(() =>
                    viewService.Alert(
                        "Installation was cancelled. The verified patch file is still saved, and retrying will safely finish updating your database.",
                        "Update Cancelled")).ConfigureAwait(false);
                return false;
            }

            if (!installedOk)
            {
                await viewService.InvokeOnUIThreadAsync(() =>
                    viewService.Alert(installError ?? "Installation failed.", "Install Failed")).ConfigureAwait(false);
                return false;
            }

            await viewService.InvokeOnUIThreadAsync(() =>
                viewService.Alert(
                    "Your database has been updated with Earth Viewer data! Opening Earth Viewer now.",
                    "Update Complete")).ConfigureAwait(false);

            return true;
        }
    }
}
