using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LbpArchiveToolkit.ViewModels
{
    public partial class MainWindowViewModel
    {
        private async Task UpdateLevelDetailsAsync()
        {
            CancellationTokenSource? detailsCts = null;
            Action? completeDetailsTracking = null;

            // Ensures a finally-block early return still releases the CTS/tracking slot exactly once.
            void ReleaseDetailsResources()
            {
                if (detailsCts != null) { ReleaseCts(ref _detailsCts, detailsCts); detailsCts = null; }
                if (completeDetailsTracking != null) { completeDetailsTracking(); completeDetailsTracking = null; }
            }

            if (SelectedLevel == null)
            {
                // Cancel any in-flight fetch without disposing it; the owning call disposes it.
                CancelCts(ref _detailsCts);
                _iconLoader.CancelPending();
                IsMmPickVisible = false;
                IsLevelHeartOverlayVisible = false;
                IsIconLockVisible = false;
                IconScale = 1.0;
                LevelTags.Clear();
                IsToggleTagsButtonVisible = false;
                IsObjectOriginVisible = false;
                ObjectUsagesButtonText = "🎁 OBJECT USAGES";
                LevelIconSource = null;
                IconStatusText = "Select a level\nto view details";
                InvalidateCommands();
                return;
            }

            var currentLevel = SelectedLevel;

            IsMmPickVisible = currentLevel.IsMmPick;
            IsLevelHeartOverlayVisible = HeartedLevelsManager.IsHearted(currentLevel.Id);
            IsIconLockVisible = currentLevel.IsLocked;
            IconScale = currentLevel.IsSubLevel ? 0.85 : 1.0;
            HeartLevelButtonText = HeartedLevelsManager.IsHearted(currentLevel.Id) ? "♡ UNHEART LEVEL" : "♥ HEART LEVEL";
            if (currentLevel.IsObjectOrigin.HasValue)
            {
                IsObjectOriginVisible = currentLevel.IsObjectOrigin.Value;
            }

            if (currentLevel.Hash == null || currentLevel.Description == null || !currentLevel.IsObjectOrigin.HasValue)
            {
                if (_isShuttingDown) return; // teardown: do not start new DB work

                detailsCts = ReplaceCts(ref _detailsCts);
                var detailsDbService = _dbService;
                completeDetailsTracking = BeginDbTracking();
                var detailsToken = detailsCts.Token;

                try
                {
                    await Task.Delay(50, detailsToken);
                    await detailsDbService.FetchLevelDetailsAsync(currentLevel, detailsToken, includeObjectOrigin: true);
                }
                catch (OperationCanceledException)
                {
                    ReleaseDetailsResources();
                    return;
                }
                catch (Exception ex)
                {
                    LogManager.Log("MainWindowViewModel.UpdateLevelDetails", ex);
                    currentLevel.Description ??= "Failed to load level details.";
                }
                finally
                {
                    ReleaseDetailsResources();
                }
            }
            else
            {
                // Details are already cached for this level; stop any in-flight fetch from a
                // previously selected level early instead of letting it run to completion.
                // Cancel-only: the owning call disposes its own CTS as it unwinds.
                CancelCts(ref _detailsCts);
            }

            if (SelectedLevel != currentLevel) return;
            ReleaseDetailsResources();

            OnPropertyChanged(nameof(SelectedLevelDescription));
            OnPropertyChanged(nameof(SelectedLevel));
            InvalidateCommands();

            var labels = currentLevel.LabelsBlob != null ? LbpArchiveToolkit.Utils.LabelParser.ParseLabelNames(currentLevel.LabelsBlob) : new List<string>();
            var commLabels = currentLevel.CommunityLabelsBlob != null ? LbpArchiveToolkit.Utils.LabelParser.ParseLabelNames(currentLevel.CommunityLabelsBlob) : new List<string>();
            var tags = currentLevel.TagsBlob != null ? LbpArchiveToolkit.Utils.TagParser.ParseTagNames(currentLevel.TagsBlob) : new List<string>();

            bool hasAuthorLabels = labels.Count > 0;
            bool hasCommLabels = commLabels.Count > 0 && HasCommunityLabels;
            bool hasTags = tags.Count > 0;

            if (hasAuthorLabels || hasCommLabels || hasTags)
            {
                var addedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool showAsterisk = HasCommunityLabels;

                int tagIndex = 0;
                void AddOrUpdateTag(string text, string? toolTip, bool isVisible, bool isLbp1)
                {
                    if (tagIndex < LevelTags.Count)
                    {
                        var t = LevelTags[tagIndex];
                        t.Text = text;
                        t.ToolTip = toolTip;
                        t.TiltAngle = GetDeterministicTilt(text);
                        t.IsVisible = isVisible;
                        t.IsLbp1Tag = isLbp1;
                    }
                    else
                    {
                        LevelTags.Add(new TagItem { Text = text, ToolTip = toolTip, TiltAngle = GetDeterministicTilt(text), IsVisible = isVisible, IsLbp1Tag = isLbp1 });
                    }
                    tagIndex++;
                }

                if (hasAuthorLabels)
                {
                    foreach (var label in labels.OrderBy(l => l))
                    {
                        addedLabels.Add(label);
                        string displayName = showAsterisk ? label + "*" : label;
                        string? tooltip = showAsterisk ? "*Labels chosen by the author" : null;
                        AddOrUpdateTag(displayName, tooltip, true, false);
                    }
                }

                if (hasCommLabels)
                {
                    foreach (var label in commLabels.OrderBy(l => l))
                    {
                        if (addedLabels.Add(label))
                        {
                            AddOrUpdateTag(label, "Labels chosen by the community", true, false);
                        }
                    }
                }

                if (hasTags)
                {
                    foreach (var tag in tags.OrderBy(t => t))
                        AddOrUpdateTag(tag, null, false, true);

                    IsToggleTagsButtonVisible = true;
                    ToggleTagsButtonText = "SHOW TAGS";
                    _showingLbp1Tags = false;
                }
                else IsToggleTagsButtonVisible = false;

                while (LevelTags.Count > tagIndex)
                {
                    LevelTags.RemoveAt(LevelTags.Count - 1);
                }
            }
            else
            {
                LevelTags.Clear();
                IsToggleTagsButtonVisible = false;
            }
            
            IsObjectOriginVisible = currentLevel.IsObjectOrigin ?? false;
            // Covers both the cached-hit path and the path where FetchLevelDetailsAsync just
            // populated ObjectUsageCount. Placed after the stale-selection guard above so a
            // mid-flight selection change/clear cannot overwrite the badge with stale data.
            ObjectUsagesButtonText = FormatObjectUsagesButtonText(currentLevel.ObjectUsageCount);
            _ = LoadLevelIconAsync(currentLevel);
            
            OnPropertyChanged(nameof(LevelCreatorText));
            OnPropertyChanged(nameof(LevelStatsText));
        }

        public async Task<(UserItem? user, object? icon)> GetCreatorPreviewAsync(string creatorName, CancellationToken token = default)
        {
            if (_isShuttingDown || token.IsCancellationRequested) return (null, null);

            UserItem? user = null;
            object? icon = null;
            try
            {
                List<UserItem> users;
                var dbService = _dbService;
                var completeTracking = BeginDbTracking();
                try
                {
                    users = await dbService.SearchUsersAsync(creatorName, true, "1", token: token);
                }
                finally
                {
                    completeTracking();
                }

                if (users.Count > 0 && !_isShuttingDown && !token.IsCancellationRequested)
                {
                    user = users[0];
                    icon = await IconLoaderService.LoadIconSourceAsync(user.IconHash, _viewService.HttpClient, _viewService, token);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected if the DB connection manager was disposed while shutting down.
            }
            catch (Exception ex)
            {
                LogManager.Log("MainWindowViewModel.GetCreatorPreviewAsync", ex);
            }
            return (user, icon);
        }

        private void UpdateUserDetails()
        {
            if (SelectedUser == null)
            {
                // Stop any in-flight icon fetch from the previously selected user so a slow
                // response cannot repopulate UserIconSource after the selection was cleared.
                _iconLoader.CancelPending();
                UserIconSource = null;
                UserIconStatusText = "Select a creator\nto view details";
                IsUserHeartOverlayVisible = false;
                OnPropertyChanged(nameof(UserStatsText));
                OnPropertyChanged(nameof(UserSummaryText));
                InvalidateCommands();
                return;
            }

            IsUserHeartOverlayVisible = HeartedCreatorsManager.IsHearted(SelectedUser.NpHandle);
            UserHeartButtonText = HeartedCreatorsManager.IsHearted(SelectedUser.NpHandle) ? "♡ UNHEART CREATOR" : "♥ HEART CREATOR";
            OnPropertyChanged(nameof(UserStatsText));
            OnPropertyChanged(nameof(UserSummaryText));
            
            InvalidateCommands();
            
            _ = RunSafeAsync(() => LoadUserIconAsync(SelectedUser.IconHash, SelectedUser.NpHandle), "MainWindowViewModel.LoadUserIconAsync");
        }

        private void ToggleTags()
        {
            _showingLbp1Tags = !_showingLbp1Tags;
            ToggleTagsButtonText = _showingLbp1Tags ? "HIDE TAGS" : "SHOW TAGS";
            foreach (var tag in LevelTags)
            {
                if (tag.IsLbp1Tag) tag.IsVisible = _showingLbp1Tags;
            }
        }

        private async Task ToggleLevelHeartAsync()
        {
            var level = SelectedLevel;
            if (level == null || _isShuttingDown) return;

            if (level.Hash == null || level.Description == null)
            {
                var dbService = _dbService;
                var completeTracking = BeginDbTracking();
                try
                {
                    await dbService.FetchLevelDetailsAsync(level, _shutdownCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    LogManager.Log("MainWindowViewModel.ToggleLevelHeart", ex);
                }
                finally
                {
                    completeTracking();
                }

                if (_isShuttingDown) return;
            }

            if (HeartedLevelsManager.IsHearted(level.Id)) HeartedLevelsManager.Remove(level.Id);
            else HeartedLevelsManager.Add(level);

            UpdateLevelSavedString(level);
            RefreshHeartStates();
        }

        private async Task ToggleUserHeartAsync(string? creator, bool fromContextMenu = false)
        {
            if (string.IsNullOrEmpty(creator) || _isShuttingDown) return;

            string targetElement = fromContextMenu ? "ContextElement" : "Mouse";

            if (HeartedCreatorsManager.IsHearted(creator))
            {
                HeartedCreatorsManager.Remove(creator);
                _viewService.ShowToast("Unhearted", targetElement);
            }
            else
            {
                var user = UserResultsList.FirstOrDefault(u => u.NpHandle.Equals(creator, StringComparison.OrdinalIgnoreCase));

                if (user == null)
                {
                    var dbService = _dbService;
                    var completeTracking = BeginDbTracking();
                    try
                    {
                        var results = await dbService.SearchUsersAsync(creator, true, "1", false, _shutdownCts.Token);
                        user = results.FirstOrDefault(u => u.NpHandle.Equals(creator, StringComparison.OrdinalIgnoreCase));
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log("MainWindowViewModel.ToggleUserHeartAsync", ex);
                    }
                    finally
                    {
                        completeTracking();
                    }

                    if (_isShuttingDown) return;

                    user ??= new UserItem { NpHandle = creator };
                }

                HeartedCreatorsManager.Add(user);
                _viewService.ShowToast("Hearted!", targetElement);
            }
            RefreshHeartStates();
        }

        private void UpdateLevelSavedString(LevelItem lvl)
        {
            bool isSaved = _savedLevels.Contains(lvl.Id);
            bool isHearted = HeartedLevelsManager.IsHearted(lvl.Id);
            bool isPlaylisted = PlaylistsManager.Playlists.Any(p => p.Levels.Any(l => l.Id == lvl.Id));

            string str = "";
            if (isSaved) str += "✓";
            if (isHearted) str += (str.Length > 0 ? " ♥" : "♥");
            if (isPlaylisted) str += (str.Length > 0 ? " ▶" : "▶");
            lvl.Saved = str;
        }

        // Icon fetches only use HttpClient / local archive files and never touch _dbService, so
        // neither icon path participates in DB tracking (matching the child window ViewModels).
        private Task LoadLevelIconAsync(LevelItem level) =>
            _iconLoader.LoadAsync(
                level.IconHash,
                _viewService,
                bmp => LevelIconSource = bmp,
                status => IconStatusText = status,
                canApply: () => !_isShuttingDown && SelectedLevel == level,
                preferredGame: GameDataService.ParseGameVersion(level.Game));

        private Task LoadUserIconAsync(string? hash, string npHandle) =>
            _iconLoader.LoadAsync(
                hash,
                _viewService,
                bmp => UserIconSource = bmp,
                status => UserIconStatusText = status,
                canApply: () => !_isShuttingDown && SelectedUser?.NpHandle == npHandle && SelectedUser.IconHash == hash);

        private static string FormatObjectUsagesButtonText(int? usageCount) => usageCount switch
        {
            > 500 => "🎁 OBJECT USAGES (500+)",
            > 0 and int c => $"🎁 OBJECT USAGES ({c:N0})",
            _ => "🎁 OBJECT USAGES"
        };

        private async Task ShowContributorsAsync()
        {
            // Snapshot before any await: the selected level can change (or be cleared) while the
            // queries run, which must not redirect the fetches or null out the dialog data.
            var level = SelectedLevel;
            if (level == null) return;

            var dbService = _dbService;
            var completeTracking = BeginDbTracking();
            try
            {
                var contributors = await dbService.GetContributorsAsync(level.Id, _shutdownCts.Token);
                var objectContributors = await dbService.GetObjectContributorsAsync(level.Id, _shutdownCts.Token);
                var objectOrigins = await dbService.GetObjectOriginLineageAsync(level.Id, _shutdownCts.Token);

                // Avoid popping a stale modal dialog if the user switched/cleared levels or the
                // window is closing while the queries were in flight.
                if (_isShuttingDown || SelectedLevel != level) return;

                _viewService.ShowContributorsDialog(contributors, objectContributors, objectOrigins, level.Creator ?? "Unknown", InitiateUserSearch, InitiateLevelSearch);
            }
            catch (OperationCanceledException)
            {
                // Window closing while the query was in flight: nothing to report.
            }
            catch (Exception ex)
            {
                _viewService.Alert($"Error fetching contributors: {ex.Message}", "Error");
            }
            finally
            {
                completeTracking();
            }
        }

        private async Task ShowObjectUsagesAsync()
        {
            // Snapshot before the await so a mid-flight selection change cannot null out or
            // redirect the query/dialog data.
            var level = SelectedLevel;
            if (level == null || level.IsObjectOrigin != true) return;

            var dbService = _dbService;
            var completeTracking = BeginDbTracking();
            try
            {
                var (levels, hasMore) = await dbService.GetLevelsUsingObjectsLineageAsync(level.Id, _shutdownCts.Token);

                // Avoid popping a stale modal dialog if the user switched/cleared levels or the
                // window is closing while the query was in flight.
                if (_isShuttingDown || SelectedLevel != level) return;

                _viewService.ShowObjectUsagesDialog(levels, hasMore, level.LevelName ?? "Unknown", InitiateUserSearch, InitiateLevelSearch);
            }
            catch (OperationCanceledException)
            {
                // Window closing while the query was in flight: nothing to report.
            }
            catch (Exception ex)
            {
                _viewService.Alert($"Error fetching object usages: {ex.Message}", "Error");
            }
            finally
            {
                completeTracking();
            }
        }

        private double GetDeterministicTilt(string str)
        {
            unchecked
            {
                uint hash = 2166136261;
                foreach (char c in str) hash = (hash ^ c) * 16777619;
                return ((hash % 10000) / 10000.0) * 6.0 - 3.0;
            }
        }
    }
}