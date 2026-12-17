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
                    var currentVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
                    if (IsNewerReleaseTag(tag, currentVersion))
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
            catch (OperationCanceledException)
            {
                // Cancellation on window close is expected; don't log it as an error.
            }
            catch (Exception ex)
            {
                LogManager.Log("UpdateService.CheckForUpdatesAsync", ex);
            }
        }

        /// <summary>
        /// Determines whether a GitHub release tag (e.g. "v2.0.1") is newer than the running
        /// version. Tolerates pre-release ("v2.0.1-beta") and build-metadata ("v2.0.1+b123")
        /// suffixes: the numeric core is compared against the normalized current version.
        /// A tag whose core equals the current version but which is a pre-release is NOT an
        /// update (a user on 2.0.0 is not "upgraded" by 2.0.0-beta).
        /// </summary>
        internal static bool IsNewerReleaseTag(string? tag, Version? currentVersion)
        {
            if (string.IsNullOrWhiteSpace(tag) || currentVersion == null) return false;
            if (!TryParseTagVersion(tag, out Version? coreVersion, out bool isPrerelease)) return false;
            if (isPrerelease && CompareNormalized(coreVersion!, currentVersion) == 0) return false;
            return CompareNormalized(coreVersion!, currentVersion) > 0;
        }

        /// <summary>
        /// Parses a release tag into its numeric core version. Strips surrounding whitespace,
        /// an optional leading 'v'/'V', any '+...' build metadata, and any '-...' pre-release
        /// suffix. The core version is normalized so missing components compare as 0.
        /// </summary>
        internal static bool TryParseTagVersion(string? tag, out Version? version, out bool isPrerelease)
        {
            version = null;
            isPrerelease = false;
            if (string.IsNullOrWhiteSpace(tag)) return false;

            string core = tag.Trim();
            if (core.Length > 0 && (core[0] == 'v' || core[0] == 'V'))
                core = core.Substring(1);

            int plusIdx = core.IndexOf('+');
            if (plusIdx >= 0) core = core.Substring(0, plusIdx);

            int dashIdx = core.IndexOf('-');
            if (dashIdx >= 0)
            {
                isPrerelease = true;
                core = core.Substring(0, dashIdx);
            }

            if (!Version.TryParse(core, out Version? parsed)) return false;
            version = NormalizeVersion(parsed);
            return true;
        }

        private static Version NormalizeVersion(Version v) =>
            new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

        private static int CompareNormalized(Version a, Version b)
        {
            a = NormalizeVersion(a);
            b = NormalizeVersion(b);
            return a.CompareTo(b);
        }
    }
}