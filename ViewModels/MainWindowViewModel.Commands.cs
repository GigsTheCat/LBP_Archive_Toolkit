using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public partial class MainWindowViewModel
    {
        #region Commands
        public ICommand SearchCommand { get; private set; } = null!;
        public ICommand CancelSearchCommand { get; private set; } = null!;
        public ICommand AutocompleteSelectedCommand { get; private set; } = null!;
        public ICommand SurpriseMeCommand { get; private set; } = null!;
        public ICommand BackCommand { get; private set; } = null!;
        public ICommand ForwardCommand { get; private set; } = null!;
        public ICommand OpenAdvancedSearchCommand { get; private set; } = null!;
        
        public ICommand ExtractSelectedCommand { get; private set; } = null!;
        public ICommand BatchDownloadCommand { get; private set; } = null!;
        public ICommand ToggleTagsCommand { get; private set; } = null!;
        public ICommand HeartLevelCommand { get; private set; } = null!;
        public ICommand CopyHashCommand { get; private set; } = null!;
        public ICommand CopyLevelIdCommand { get; private set; } = null!;
        public ICommand CopyLevelNameCommand { get; private set; } = null!;
        public ICommand ShowContributorsCommand { get; private set; } = null!;
        public ICommand ShowObjectUsagesCommand { get; private set; } = null!;
        
        public ICommand SearchCreatorCommand { get; private set; } = null!;
        public ICommand OpenCreatorEarthCommand { get; private set; } = null!;
        public ICommand HeartUserCommand { get; private set; } = null!;
        public ICommand ViewUserLevelsCommand { get; private set; } = null!;
        public ICommand ViewUserContributionsCommand { get; private set; } = null!;
        public ICommand ViewUserObjectsCommand { get; private set; } = null!;
        
        public ICommand OpenSettingsCommand { get; private set; } = null!;
        public ICommand OpenBackupManagerCommand { get; private set; } = null!;
        public ICommand OpenHeartedLevelsCommand { get; private set; } = null!;
        public ICommand OpenHeartedCreatorsCommand { get; private set; } = null!;
        public ICommand OpenPlaylistsCommand { get; private set; } = null!;
        public ICommand AddToPlaylistCommand { get; private set; } = null!;
        public ICommand OpenDownloadsCommand { get; private set; } = null!;
        public ICommand OpenLogViewerCommand { get; private set; } = null!;
        public ICommand OpenAboutCommand { get; private set; } = null!;
        #endregion

        public void InvalidateCommands()
        {
            (BackCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ForwardCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ExtractSelectedCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (BatchDownloadCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (HeartLevelCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (CopyHashCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (CopyLevelIdCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ShowContributorsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ShowObjectUsagesCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (SearchCreatorCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (OpenCreatorEarthCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (HeartUserCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewUserLevelsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewUserContributionsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewUserObjectsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (AddToPlaylistCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (SearchCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (SurpriseMeCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (AutocompleteSelectedCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (OpenAdvancedSearchCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (OpenSettingsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (OpenBackupManagerCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (OpenHeartedLevelsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (OpenHeartedCreatorsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (OpenPlaylistsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
        }

        private async Task AddToPlaylistAsync()
        {
            // Snapshot before any await: FetchLevelDetailsAsync can take a while, and the
            // selection can change (or be cleared) in the meantime. Opening the dialog with the
            // snapshot level (or bailing out if it is no longer selected) avoids a crash on a
            // null level or a dialog for the wrong level whose details were never fetched.
            var level = SelectedLevel;
            if (level == null || _isShuttingDown) return; // teardown: do not open dialogs against a closing window

            if (level.Hash == null || level.Description == null)
            {
                var dbService = _dbService;
                var completeTracking = BeginDbTracking();
                try
                {
                    await dbService.FetchLevelDetailsAsync(level, _shutdownCts.Token);
                }
                finally
                {
                    completeTracking();
                }

                if (_isShuttingDown || SelectedLevel != level) return;
            }

            _viewService.ShowAddToPlaylistDialog(level);
            RefreshHeartStates();
        }

        private void InitializeCommands()
        {
            AutocompleteSelectedCommand = new RelayCommand(param => 
            {
                if (IsExtracting) return;
                if (param is AutocompleteSuggestion suggestion)
                {
                    // Suppress automatic UI search triggers to prevent double-searching
                    // and corrupting the back-arrow history stack
                    _isApplyingState = true;
                    try
                    {
                        SearchTypeIndex = suggestion.SearchTypeIndex; 
                        SearchText = suggestion.QueryText;

                        if (suggestion.SearchTypeIndex == 6)
                        {
                            // Creator Levels (6) searches respect the level filters, so
                            // preserve GameIndex, SelectedGenre, LimitIndex, _advancedCriteria,
                            // and ExactMatch (hidden in this mode) instead of resetting them.
                            SearchDesc = false;
                        }
                        else
                        {
                            // Clear UI filters for exact entity searches to guarantee the match isn't hidden by them
                            GameIndex = 0;
                            SelectedGenre = "All Genres";
                            SearchDesc = false;
                            _advancedCriteria = new AdvancedSearchCriteria();

                            // Enforce Exact Match for creator searches so we don't pull up similar names
                            ExactMatch = suggestion.SearchTypeIndex == 1;
                        }
                    }
                    finally
                    {
                        _isApplyingState = false;
                    }
                    
                    IsAutocompleteOpen = false;
                    SearchCommand.Execute(null);
                }
            }, _ => !IsExtracting);

            SearchCommand = new AsyncRelayCommand(_ =>
            {
                IsAutocompleteOpen = false;
                return SearchAsync();
            }, _ => !IsExtracting, allowReentrancy: true, onError: ex => _viewService.Alert($"Search failed: {ex.Message}", "Error"));
            CancelSearchCommand = new RelayCommand(_ => { CancelCts(ref _searchCts); StatusText = "Cancelling search..."; });
            SurpriseMeCommand = new AsyncRelayCommand(_ => SurpriseMeAsync(), _ => !IsExtracting, allowReentrancy: true, onError: ex => _viewService.Alert($"Random search failed: {ex.Message}", "Error"));
            BackCommand = new RelayCommand(_ => NavigateBack(), _ => !IsExtracting && !IsSearching && _searchHistory.Count > 0);
            ForwardCommand = new RelayCommand(_ => NavigateForward(), _ => !IsExtracting && !IsSearching && _forwardHistory.Count > 0);
            
            OpenAdvancedSearchCommand = new RelayCommand(_ =>
            {
                var result = _viewService.ShowAdvancedSearchDialog(_advancedCriteria, HasCommunityLabels, HasExtendedSlotProperties);
                if (result != null)
                {
                    _advancedCriteria = result.Value.Criteria;
                    if (result.Value.ShouldSearch) SearchCommand.Execute(null);
                }
            }, _ => !IsExtracting);

            ExtractSelectedCommand = new AsyncRelayCommand(async param =>
            {
                if (param is System.Collections.IList items)
                {
                    var list = items.Cast<LevelItem>().ToList();
                    if (list.Any()) await ExtractLevelsAsync(list);
                }
            }, _ => !IsExtracting && SelectedLevel != null, ex => _viewService.Alert($"Extraction failed: {ex.Message}", "Error"));

            BatchDownloadCommand = new AsyncRelayCommand(_ => BatchDownloadAsync(SelectedUser!), _ => !IsExtracting && SelectedUser != null, ex => _viewService.Alert($"Batch download failed: {ex.Message}", "Error"));
            ToggleTagsCommand = new RelayCommand(_ => ToggleTags());
            HeartLevelCommand = new AsyncRelayCommand(_ => ToggleLevelHeartAsync(), _ => !IsExtracting && SelectedLevel != null, ex => _viewService.Alert($"Failed to update level heart: {ex.Message}", "Error"));
            
            CopyHashCommand = new RelayCommand(_ => 
            {
                if (!string.IsNullOrEmpty(SelectedLevel?.Hash))
                {
                    _viewService.SetClipboardText(SelectedLevel.Hash);
                    _viewService.ShowToast("Hash Copied!", "btnCopyHash");
                }
            }, _ => SelectedLevel != null && !string.IsNullOrEmpty(SelectedLevel.Hash));

            CopyLevelIdCommand = new RelayCommand(_ =>
            {
                if (SelectedLevel != null)
                {
                    _viewService.SetClipboardText(SelectedLevel.Id.ToString());
                    _viewService.ShowToast("Level ID Copied!", "btnCopyLevelId");
                }
            }, _ => SelectedLevel != null);

            CopyLevelNameCommand = new RelayCommand(param =>
            {
                if (param is LevelItem level && !string.IsNullOrEmpty(level.LevelName))
                {
                    _viewService.SetClipboardText(level.LevelName);
                    _viewService.ShowToast("Level Name Copied!", "ContextElement");
                }
            });

            ShowContributorsCommand = new AsyncRelayCommand(_ => ShowContributorsAsync(), _ => !IsExtracting && SelectedLevel != null, ex => _viewService.Alert($"Error fetching contributors: {ex.Message}", "Error"));
            ShowObjectUsagesCommand = new AsyncRelayCommand(_ => ShowObjectUsagesAsync(), _ => !IsExtracting && SelectedLevel != null && IsObjectOriginVisible, ex => _viewService.Alert($"Error fetching object usages: {ex.Message}", "Error"));
            
            SearchCreatorCommand = new RelayCommand(param => 
            {
                if (param is LevelItem level)
                {
                    InitiateUserSearch(level.Creator ?? "");
                }
            }, param => !IsExtracting && param is LevelItem l && !string.IsNullOrEmpty(l.Creator));

            OpenCreatorEarthCommand = new RelayCommand(param =>
            {
                string? handle = param switch
                {
                    LevelItem l => l.Creator,
                    UserItem u => u.NpHandle,
                    string s => s,
                    _ => SelectedUser?.NpHandle
                };
                if (!string.IsNullOrWhiteSpace(handle))
                {
                    _viewService.OpenCreatorEarth(handle);
                    RefreshHeartStates();
                }
            }, param => !IsExtracting && param switch
            {
                LevelItem l => !string.IsNullOrEmpty(l.Creator),
                UserItem u => !string.IsNullOrEmpty(u.NpHandle),
                string s => !string.IsNullOrWhiteSpace(s),
                _ => SelectedUser != null
            });

            HeartUserCommand = new AsyncRelayCommand(param =>
            {
                if (param is LevelItem level) return ToggleUserHeartAsync(level.Creator, true);
                return ToggleUserHeartAsync(SelectedUser?.NpHandle, false);
            }, param => !IsExtracting && (param is LevelItem l ? !string.IsNullOrEmpty(l.Creator) : SelectedUser != null), ex => _viewService.Alert($"Failed to update creator heart: {ex.Message}", "Error"));

            ViewUserLevelsCommand = new RelayCommand(
                param => InitiateCreatorSearch(param is LevelItem l ? l.Creator! : SelectedUser!.NpHandle),
                param => !IsExtracting && (param is LevelItem l ? !string.IsNullOrEmpty(l.Creator) : SelectedUser != null));

            ViewUserContributionsCommand = new RelayCommand(
                param => InitiateContributionsSearch(param is LevelItem l ? l.Creator! : SelectedUser!.NpHandle),
                param => !IsExtracting && (param is LevelItem l ? !string.IsNullOrEmpty(l.Creator) : SelectedUser != null));

            ViewUserObjectsCommand = new RelayCommand(
                param => InitiateObjectsSearch(param is LevelItem l ? l.Creator! : SelectedUser!.NpHandle),
                param => !IsExtracting && (param is LevelItem l ? !string.IsNullOrEmpty(l.Creator) : SelectedUser != null));

            OpenSettingsCommand = new RelayCommand(_ => 
            {
                string oldDbPath = ConfigManager.DatabasePath;
                bool oldLoadRam = ConfigManager.LoadDbIntoRam;
                bool oldMmap = ConfigManager.UseMemoryMappedIO;
                string oldBackupDir = ConfigManager.BackupDirectory;

                if (_viewService.ShowSettingsDialog())
                {
                    if (oldDbPath != ConfigManager.DatabasePath ||
                        oldLoadRam != ConfigManager.LoadDbIntoRam ||
                        oldMmap != ConfigManager.UseMemoryMappedIO)
                    {
                        RefreshDatabaseService();
                    }
                    else if (oldBackupDir != ConfigManager.BackupDirectory)
                    {
                        _ = RunSafeAsync(() => LoadDataAsync(), "MainWindowViewModel.LoadDataAsync");
                    }
                }
            }, _ => !IsExtracting);
            
            OpenBackupManagerCommand = new RelayCommand(_ =>
            {
                string oldBackupDir = ConfigManager.BackupDirectory;
                _viewService.OpenBackupManager();
                SyncSavedLevels();
                if (oldBackupDir != ConfigManager.BackupDirectory)
                {
                    _ = RunSafeAsync(() => LoadDataAsync(), "MainWindowViewModel.LoadDataAsync");
                }
            }, _ => !IsExtracting);
            OpenHeartedLevelsCommand = new RelayCommand(_ => 
            {
                _viewService.OpenHeartedLevels();
                SyncSavedLevels();
                RefreshHeartStates();
            }, _ => !IsExtracting);
             OpenHeartedCreatorsCommand = new RelayCommand(_ => 
            {
                _viewService.OpenHeartedCreators();
                RefreshHeartStates();
            }, _ => !IsExtracting);
            OpenPlaylistsCommand = new RelayCommand(_ => 
            {
                _viewService.OpenPlaylists();
                SyncSavedLevels();
                RefreshHeartStates();
            }, _ => !IsExtracting);
            AddToPlaylistCommand = new AsyncRelayCommand(_ => AddToPlaylistAsync(), _ => !IsExtracting && SelectedLevel != null, ex => _viewService.Alert($"Failed to load level details: {ex.Message}", "Error"));
            OpenDownloadsCommand = new RelayCommand(_ => _viewService.OpenDownloads());
            OpenLogViewerCommand = new RelayCommand(_ => _viewService.OpenLogViewer());
            OpenAboutCommand = new RelayCommand(_ => _viewService.OpenAbout());
        }
    }
}