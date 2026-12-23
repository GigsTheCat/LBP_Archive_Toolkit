using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Utils;

namespace LbpArchiveToolkit.Services
{
    public static class IconSaveHelper
    {
        public static async Task SaveLevelIconAsync(string? iconHash, SortedDictionary<string, byte[]> resources, string bkpPath, HttpClient client, CancellationToken token, string iconFileName = "ICON0.PNG", int preferredGame = 0)
        {
            bool iconSaved = false;
            bool isIconGuid = !string.IsNullOrEmpty(iconHash) && iconHash.Length <= 8;

            if (isIconGuid && GameDataService.IsConfigured && GameDataService.TryParseGuid(iconHash, out _))
            {
                try
                {
                    byte[]? gameAsset = await GameDataService.TryExtractGuidAssetAsync(iconHash, preferredGame, token).ConfigureAwait(false);
                    if (gameAsset != null)
                    {
                        byte[] pngBytes = await Task.Run(() => WpfImageHelper.CreateIconFromBytes(gameAsset), token).ConfigureAwait(false);
                        if (pngBytes.Length > 0)
                        {
                            await File.WriteAllBytesAsync(Path.Combine(bkpPath, iconFileName), pngBytes, token).ConfigureAwait(false);
                            iconSaved = true;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    LbpArchiveToolkit.LogManager.Log("IconSaveHelper.SaveLevelIconAsync (Game Data GUID)", ex);
                }
            }
            else if (!string.IsNullOrEmpty(iconHash) && !isIconGuid)
            {
                string iconHashStr = iconHash.ToLowerInvariant();
                string iconOutputPath = Path.Combine(bkpPath, iconFileName);

                if (resources.TryGetValue(iconHashStr, out byte[]? iconResrc) && iconResrc != null)
                {
                    try
                    {
                        byte[] pngBytes = await Task.Run(() => WpfImageHelper.CreateIconFromBytes(iconResrc), token).ConfigureAwait(false);
                        if (pngBytes.Length > 0)
                        {
                            await File.WriteAllBytesAsync(iconOutputPath, pngBytes, token).ConfigureAwait(false);
                            iconSaved = true;
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        LbpArchiveToolkit.LogManager.Log("IconSaveHelper.SaveLevelIconAsync (Resource)", ex);
                    }
                }

                if (!iconSaved && !ConfigManager.DownloadServer.Equals("local", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string url = AssetDownloader.GetDownloadUrl(iconHash, ConfigManager.DownloadServer);

                        if (!string.IsNullOrEmpty(url))
                        {
                            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                            if (response.IsSuccessStatusCode)
                            {
                                if (response.Content.Headers.ContentLength > 5242880) throw new InvalidOperationException("Icon too large");
                                byte[] rawBytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);

                                byte[] pngData = await Task.Run(() => WpfImageHelper.CreateIconFromBytes(rawBytes), token).ConfigureAwait(false);
                                if (pngData.Length > 0)
                                {
                                    await File.WriteAllBytesAsync(iconOutputPath, pngData, token).ConfigureAwait(false);
                                    iconSaved = true;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        LbpArchiveToolkit.LogManager.Log("IconSaveHelper.SaveLevelIconAsync (HTTP)", ex);
                    }
                }
            }

            if (!iconSaved) CreatePlaceholderIcon(Path.Combine(bkpPath, iconFileName));
        }

        public static void CreatePlaceholderIcon(string path)
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                using Stream? stream = assembly.GetManifestResourceStream("LbpArchiveToolkit.Assets.MissingIcon.png");

                if (stream != null)
                {
                    using var fs = File.Create(path);
                    stream.CopyTo(fs);
                    return;
                }
            }
            catch (Exception ex)
            {
                LbpArchiveToolkit.LogManager.Log("IconSaveHelper.CreatePlaceholderIcon", ex);
            }

            int width = 320; 
            int height = 176;
            byte[] pixels = new byte[width * height * 4];

            for (int i = 0; i < pixels.Length; i += 4) 
            { 
                pixels[i + 0] = 169; // B
                pixels[i + 1] = 169; // G
                pixels[i + 2] = 169; // R
                pixels[i + 3] = 255; // A
            }

            byte[] pngBytes = TextureDecoder.EncodeBgraToPng(pixels, width, height);
            File.WriteAllBytes(path, pngBytes);
        }
    }
}