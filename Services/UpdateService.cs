using System;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.ViewModels;

namespace LbpArchiveToolkit.Services
{
    public static class UpdateService
    {
        public static async Task CheckForUpdatesAsync(IViewService viewService, HttpClient httpClient, CancellationToken token = default)
        {
            if ((DateTime.Now - ConfigManager.LastUpdateCheck).TotalHours < 12) return;

            try
            {
                string url = "https://api.github.com/repos/GigsTheCat/LBP_Archive_Toolkit/releases/latest";

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("LbpArchiveToolkit/1.0");

                using var responseMessage = await httpClient.SendAsync(request, token);
                responseMessage.EnsureSuccessStatusCode();

                string response = await responseMessage.Content.ReadAsStringAsync(token);
                var json = JsonNode.Parse(response);

                // Only mark the check as done once the response was received and parsed,
                // so a failed/offline check can be retried on the next launch.
                ConfigManager.LastUpdateCheck = DateTime.Now;
                ConfigManager.SaveConfig();

                string? tag = json?["tag_name"]?.ToString();
                string? body = json?["body"]?.ToString(); // Extract the release notes

                if (!string.IsNullOrEmpty(tag))
                {
                    string versionStr = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag;
                    if (Version.TryParse(versionStr, out Version? latestVersion))
                    {
                        var currentVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                        if (currentVersion != null && latestVersion > currentVersion)
                        {
                            // Format the update message to include the patch notes
                            string message = $"A new version ({tag}) of LBP Archive Toolkit is available.\n\n";
                            
                            if (!string.IsNullOrWhiteSpace(body))
                            {
                                // Strip \r\n to standard \n for consistency, and append the notes
                                string patchNotes = body.Replace("\r\n", "\n").Trim();
                                message += $"Patch Notes:\n{patchNotes}\n\n";
                            }
                            
                            message += "Would you like to download it now?";

                            if (token.IsCancellationRequested) return;

                            // Use the injected viewService to show the prompt
                            bool update = viewService.Confirm(message, "Update Available");
                            if (update)
                            {
                                viewService.OpenUrl("https://github.com/GigsTheCat/LBP_Archive_Toolkit/releases");
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Cancellation on window close is expected; don't log it as an error.
            }
            catch (Exception ex)
            {
                LogManager.Log("UpdateService.CheckForUpdatesAsync", ex);
            }
        }
    }
}