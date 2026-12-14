using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace LbpArchiveToolkit.ViewModels
{
    public class BulkObservableCollection<T> : System.Collections.ObjectModel.ObservableCollection<T>
    {
        private bool _suppressNotification;

        protected override void OnCollectionChanged(System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (!_suppressNotification)
                base.OnCollectionChanged(e);
        }

        public void AddRange(IEnumerable<T> items)
        {
            if (items == null) return;
            
            _suppressNotification = true;
            foreach (var item in items) Add(item);
            _suppressNotification = false;
            
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    public class TagItem : ViewModelBase
    {
        public string Text { get; set => SetProperty(ref field, value); } = "";
        public string? ToolTip { get; set => SetProperty(ref field, value); }
        public double TiltAngle { get; set => SetProperty(ref field, value); }
        public bool IsLbp1Tag { get; set => SetProperty(ref field, value); }
        public bool IsVisible { get; set => SetProperty(ref field, value); } = true;
    }

    public class AutocompleteSuggestion : ViewModelBase
    {
        public string DisplayText { get => field; set => SetProperty(ref field, value); } = "";
        public string QueryText { get => field; set => SetProperty(ref field, value); } = "";
        public int SearchTypeIndex { get => field; set => SetProperty(ref field, value); }
        
        public string? CreatorTooltipName => SearchTypeIndex == 1 ? QueryText : null;

        protected override void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            base.OnPropertyChanged(propertyName);
            if (propertyName is nameof(QueryText) or nameof(SearchTypeIndex)) OnPropertyChanged(nameof(CreatorTooltipName));
        }
    }

    public partial class MainWindowViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private DatabaseService _dbService;
        public DatabaseService DatabaseService => _dbService;

        private CancellationTokenSource? _searchCts;
        // Incremented every time a new search/restore starts; stale searches use it to
        // detect that they've been superseded and skip UI updates (status text, progress bar, button state).
        private long _searchGeneration;
        private CancellationTokenSource? _iconCts;
        private CancellationTokenSource? _detailsCts;
        private long _currentIconRequestId = -1;
        private bool _isExtracting;

        public bool IsExtracting
        {
            get => _isExtracting;
            private set
            {
                if (SetProperty(ref _isExtracting, value))
                {
                    InvalidateCommands();
                }
            }
        }

        private readonly HashSet<long> _savedLevels = new();
        
        private readonly List<SearchState> _searchHistory = new();
        private readonly List<SearchState> _forwardHistory = new();
        private SearchState? _currentSearch = null;

        public BulkObservableCollection<LevelItem> ResultsList { get; } = new();

        public List<UserItem> UserResultsList { get; set => SetProperty(ref field, value); } = new();

        public BulkObservableCollection<string> Genres { get; } = new() { "All Genres" };
        public BulkObservableCollection<TagItem> LevelTags { get; } = new();

        #region UI Properties

        public string SearchText 
        { 
            get => field; 
            set 
            {
                if (SetProperty(ref field, value))
                {
                    _ = TriggerAutocompleteAsync(value);
                }
            }
        } = "";

        public BulkObservableCollection<AutocompleteSuggestion> AutocompleteSuggestions { get; } = new();
        public bool IsAutocompleteOpen { get; set => SetProperty(ref field, value); }

        private CancellationTokenSource? _autocompleteCts;
        private readonly List<DatabaseService.AutoCompleteResult> _suggestionBuffer = new(10);

        private async Task TriggerAutocompleteAsync(string query)
        {
            if (_isApplyingState || !ConfigManager.EnableAutocomplete) return;

            if (_autocompleteCts != null)
            {
                _autocompleteCts.Cancel();
                _autocompleteCts.Dispose();
                _autocompleteCts = null;
            }
            
            IsAutocompleteOpen = false;

            if (string.IsNullOrWhiteSpace(query) || query.Length < 2) return;
            
            // Only trigger autocomplete for standard Level (0) and Creator (1) searches
            if (SearchTypeIndex != 0 && SearchTypeIndex != 1) return;

            _autocompleteCts = new CancellationTokenSource();
            var token = _autocompleteCts.Token;

            try
            {
                await Task.Delay(300, token).ConfigureAwait(false); // Debounce to prevent rapid-fire queries
                
                await _dbService.GetAutocompleteSuggestionsAsync(query, SearchTypeIndex == 1, _suggestionBuffer, token).ConfigureAwait(false);
                
                if (!token.IsCancellationRequested && _suggestionBuffer.Count > 0)
                {
                    _viewService.InvokeOnUIThread(() =>
                    {
                        // Object Pooling: Update existing items instead of clearing/re-adding
                        for (int i = 0; i < _suggestionBuffer.Count; i++)
                        {
                            var result = _suggestionBuffer[i];
                            if (i < AutocompleteSuggestions.Count)
                            {
                                var existingItem = AutocompleteSuggestions[i];
                                existingItem.DisplayText = result.DisplayText;
                                existingItem.QueryText = result.QueryText;
                                existingItem.SearchTypeIndex = result.SearchTypeIndex;
                            }
                            else
                            {
                                AutocompleteSuggestions.Add(new AutocompleteSuggestion 
                                { 
                                    DisplayText = result.DisplayText, 
                                    QueryText = result.QueryText, 
                                    SearchTypeIndex = result.SearchTypeIndex 
                                });
                            }
                        }

                        // Trim excess pooled items if the new result size is smaller
                        while (AutocompleteSuggestions.Count > _suggestionBuffer.Count)
                        {
                            AutocompleteSuggestions.RemoveAt(AutocompleteSuggestions.Count - 1);
                        }

                        IsAutocompleteOpen = true;
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogManager.Log("MainWindowViewModel.TriggerAutocompleteAsync", ex);
            }
        }

        public int SearchTypeIndex
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(IsLevelSearch));
                    OnPropertyChanged(nameof(IsLevelViewVisible));
                    OnPropertyChanged(nameof(IsUserViewVisible));
                    OnPropertyChanged(nameof(IsSearchDescVisible));
                    OnPropertyChanged(nameof(IsAdvancedButtonVisible));
                    OnPropertyChanged(nameof(IsSurpriseButtonVisible));
                    OnPropertyChanged(nameof(IsLevelFiltersVisible));
                    OnPropertyChanged(nameof(IsLimitVisible));
                    OnPropertyChanged(nameof(IsExactMatchVisible));
                }
            }
        } = 0;

        public int GameIndex { get; set => SetProperty(ref field, value); } = 0;
        public string SelectedGenre { get; set => SetProperty(ref field, value); } = "All Genres";
        public int LimitIndex { get; set => SetProperty(ref field, value); } = 2;
        public bool ExactMatch { get; set => SetProperty(ref field, value); }
        public bool SearchDesc { get; set => SetProperty(ref field, value); }
        public string StatusText { get; set => SetProperty(ref field, value); } = "Ready. Enter a keyword or set filters to begin.";

        public bool IsSearching
        {
            get;
            set
            {
                SetProperty(ref field, value);
                OnPropertyChanged(nameof(IsSearchButtonVisible));
                OnPropertyChanged(nameof(IsSurpriseButtonVisible));
                OnPropertyChanged(nameof(IsCancelButtonVisible));
            }
        }
        public bool IsSearchButtonVisible => !IsSearching;
        public bool IsSurpriseButtonVisible => !(IsSearching || SearchTypeIndex == 4 || SearchTypeIndex == 5);
        public bool IsCancelButtonVisible => IsSearching;

        public bool IsProgressVisible { get; set => SetProperty(ref field, value); }
        public bool IsProgressIndeterminate { get; set => SetProperty(ref field, value); }
        public int ProgressMaximum { get; set => SetProperty(ref field, value); } = 100;
        public int ProgressValue { get; set => SetProperty(ref field, value); } = 0;

        public bool IsLevelSearch => SearchTypeIndex == 0 || SearchTypeIndex == 2 || SearchTypeIndex == 3 || SearchTypeIndex == 4 || SearchTypeIndex == 5;
        public bool IsLevelViewVisible => IsLevelSearch;
        public bool IsUserViewVisible => !IsLevelSearch;
        public bool IsSearchDescVisible => (SearchTypeIndex == 0);
        public bool IsAdvancedButtonVisible => (IsLevelSearch && SearchTypeIndex != 4 && SearchTypeIndex != 5);
        public bool IsLevelFiltersVisible => (IsLevelSearch && SearchTypeIndex != 4 && SearchTypeIndex != 5);
        public bool IsLimitVisible => (SearchTypeIndex != 4 && SearchTypeIndex != 5);
        public bool IsExactMatchVisible => (SearchTypeIndex != 4 && SearchTypeIndex != 5);

        // DB Dependent Visibilities
        public bool IsContributorsVisible => _dbService.HasContributorsTable;
        public bool IsObjectContributorsVisible => _dbService.HasObjectContributorsTable;
        public bool HasCompletionData => _dbService.HasCompletionData;
        public bool HasCommunityLabels => _dbService.HasCommunityLabels;
        public bool HasExtendedSlotProperties => _dbService.HasExtendedSlotProperties;

        // Level Details Properties
        public LevelItem? SelectedLevel
        {
            get;
            set { if (SetProperty(ref field, value)) _ = RunSafeAsync(UpdateLevelDetailsAsync, "MainWindowViewModel.UpdateLevelDetailsAsync"); }
        }

        public object? LevelIconSource { get; set => SetProperty(ref field, value); }

        public bool IsIconLockVisible { get; set => SetProperty(ref field, value); }
        public double IconScale { get; set => SetProperty(ref field, value); } = 1.0;
        public bool IsMmPickVisible { get; set => SetProperty(ref field, value); }
        public bool IsLevelHeartOverlayVisible { get; set => SetProperty(ref field, value); }
        public string IconStatusText { get; set => SetProperty(ref field, value); } = "Select a level\nto view details";
        public string HeartLevelButtonText { get; set => SetProperty(ref field, value); } = "♥ HEART LEVEL";
        public bool IsToggleTagsButtonVisible { get; set => SetProperty(ref field, value); }
        public string ToggleTagsButtonText { get; set => SetProperty(ref field, value); } = "SHOW TAGS";
        public bool IsObjectOriginVisible
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                    (ShowObjectUsagesCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            }
        }

        private bool _showingLbp1Tags = false;

        // User Details Properties
        public UserItem? SelectedUser
        {
            get;
            set { if (SetProperty(ref field, value)) UpdateUserDetails(); }
        }

        public object? UserIconSource { get; set => SetProperty(ref field, value); }
        public bool IsUserHeartOverlayVisible { get; set => SetProperty(ref field, value); }
        public string UserIconStatusText { get; set => SetProperty(ref field, value); } = "Select a creator\nto view details";
        public string UserHeartButtonText { get; set => SetProperty(ref field, value); } = "♥ HEART CREATOR";

        public string UserStatsText => SelectedUser != null ? $"Hearts: {SelectedUser.HeartCount}  |  Total Levels: {SelectedUser.TotalLevels}" : "";
        public string UserSummaryText => SelectedUser != null ? 
            $"Published Level slots summary:\n• LBP1 Slots: {SelectedUser.Lbp1UsedSlots}\n• LBP2 Slots: {SelectedUser.Lbp2UsedSlots}\n• LBP3 Slots: {SelectedUser.Lbp3UsedSlots}\n\nClick the button below to view all levels published by {SelectedUser.NpHandle}." : "";

        public string LevelCreatorText => SelectedLevel != null ? $"By {SelectedLevel.Creator}" : "";

        public string LevelStatsText
        {
            get
            {
                if (SelectedLevel == null) return "";
                string clearsText = HasCompletionData ? $"  •  Clears: {SelectedLevel.Clears:N0}" : "";
                return $"Plays: {SelectedLevel.Plays:N0}  •  Yays: {SelectedLevel.Yays:N0}  •  ♥ {SelectedLevel.Hearts:N0}{clearsText}";
            }
        }

        public string? SelectedLevelDescription => SelectedLevel?.Description;

        #endregion

        private AdvancedSearchCriteria _advancedCriteria = new();
        private bool _isApplyingState = false;

        public MainWindowViewModel(IViewService viewService) : base(viewService)
        {
            _viewService = viewService;
            _dbService = new DatabaseService(ConfigManager.DatabasePath);

            InitializeCommands();
        }

        public async Task LoadDataAsync(bool isStartup = false)
        {
            var dbGenres = await _dbService.GetGenresAsync();
            _viewService.InvokeOnUIThread(() =>
            {
                var existing = Genres.ToHashSet();
                var newGenres = dbGenres.OrderBy(x => x).Where(g => !existing.Contains(g)).ToList();
                if (newGenres.Count > 0)
                {
                    Genres.AddRange(newGenres);
                }
            });

            foreach (var levelId in SavedLevelsManager.SavedLevels)
                if (long.TryParse(levelId, out long parsedId)) _savedLevels.Add(parsedId);

            if (Directory.Exists(ConfigManager.BackupDirectory))
            {
                var discoveredIds = await Task.Run(() =>
                {
                    var ids = new List<long>();
                    foreach (var dir in Directory.EnumerateDirectories(ConfigManager.BackupDirectory))
                    {
                        string dirName = Path.GetFileName(dir);
                        if (dirName.Length >= 8 && long.TryParse(dirName.Substring(dirName.Length - 8), System.Globalization.NumberStyles.HexNumber, null, out long id))
                            ids.Add(id);
                    }
                    return ids;
                });

                // Post mutations back to the UI thread: LoadDataAsync's continuation is not
                // marshaled, and _savedLevels/SavedLevelsManager are shared with UI-thread callers.
                await _viewService.InvokeOnUIThreadAsync(() =>
                {
                    bool needsUpdate = false;
                    foreach (var id in discoveredIds)
                    {
                        _savedLevels.Add(id);
                        if (!SavedLevelsManager.Contains(id.ToString()))
                        {
                            SavedLevelsManager.SavedLevels.Add(id.ToString());
                            needsUpdate = true;
                        }
                    }
                    if (needsUpdate) SavedLevelsManager.Save();
                });
            }

            if (isStartup && ConfigManager.LastSearch != null)
                _ = RunSafeAsync(() => ApplySearchStateAsync(ConfigManager.LastSearch), "MainWindowViewModel.ApplySearchStateAsync");
        }

        public void SaveState()
        {
            if (_searchCts != null) { _searchCts.Cancel(); _searchCts.Dispose(); _searchCts = null; }
            if (_iconCts != null) { _iconCts.Cancel(); _iconCts.Dispose(); _iconCts = null; }
            if (_detailsCts != null) { _detailsCts.Cancel(); _detailsCts.Dispose(); _detailsCts = null; }
            if (_autocompleteCts != null) { _autocompleteCts.Cancel(); _autocompleteCts.Dispose(); _autocompleteCts = null; }

            if (_currentSearch != null)
            {
                if (_currentSearch.SearchTypeIndex == 0 || _currentSearch.SearchTypeIndex == 2 || _currentSearch.SearchTypeIndex == 3 || _currentSearch.SearchTypeIndex == 4 || _currentSearch.SearchTypeIndex == 5)
                    _currentSearch.SelectedItem = SelectedLevel;
                else
                    _currentSearch.SelectedUser = SelectedUser;

                ConfigManager.LastSearch = _currentSearch;
            }

            ConfigManager.SaveConfig();
            _dbService.Dispose();
        }

        public void RefreshDatabaseService()
        {
            _dbService.Dispose();
            _dbService = new DatabaseService(ConfigManager.DatabasePath);
            foreach (var item in ResultsList) item.IsObjectOrigin = null;
            if (SelectedLevel != null) _ = RunSafeAsync(UpdateLevelDetailsAsync, "MainWindowViewModel.RefreshDatabaseService.UpdateLevelDetailsAsync");
            OnPropertyChanged(nameof(IsContributorsVisible));
            OnPropertyChanged(nameof(IsObjectContributorsVisible));
            OnPropertyChanged(nameof(HasCompletionData));
            OnPropertyChanged(nameof(LevelCreatorText));
            OnPropertyChanged(nameof(LevelStatsText));
            _ = LoadDataAsync();
        }

        public void RefreshHeartStates()
        {
            if (SelectedLevel != null)
            {
                IsLevelHeartOverlayVisible = HeartedLevelsManager.IsHearted(SelectedLevel.Id);
                HeartLevelButtonText = HeartedLevelsManager.IsHearted(SelectedLevel.Id) ? "♡ UNHEART LEVEL" : "♥ HEART LEVEL";
            }
            if (SelectedUser != null)
            {
                IsUserHeartOverlayVisible = HeartedCreatorsManager.IsHearted(SelectedUser.NpHandle);
                UserHeartButtonText = HeartedCreatorsManager.IsHearted(SelectedUser.NpHandle) ? "♡ UNHEART CREATOR" : "♥ HEART CREATOR";
            }
            foreach (var item in ResultsList) UpdateLevelSavedString(item);
        }

        public void ClearSavedLevels()
        {
            _savedLevels.Clear();
            SavedLevelsManager.Clear();
            foreach (var item in ResultsList) UpdateLevelSavedString(item);
        }

        public void SyncSavedLevels()
        {
            _savedLevels.Clear();
            foreach (var levelId in SavedLevelsManager.SavedLevels)
            {
                if (long.TryParse(levelId, out long parsedId)) _savedLevels.Add(parsedId);
            }
            foreach (var item in ResultsList) UpdateLevelSavedString(item);
        }
    }
}