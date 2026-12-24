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
        
        public string? CreatorTooltipName => SearchTypeIndex is 1 or 6 ? QueryText : null;

        protected override void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            base.OnPropertyChanged(propertyName);
            if (propertyName is nameof(QueryText) or nameof(SearchTypeIndex)) OnPropertyChanged(nameof(CreatorTooltipName));
        }
    }

    public partial class MainWindowViewModel : ViewModelBase, IDisposable
    {
        private readonly IViewService _viewService;
        private DatabaseService _dbService;
        public DatabaseService DatabaseService => _dbService;

        private CancellationTokenSource? _searchCts;
        // Incremented every time a new search/restore starts; stale searches use it to
        // detect that they've been superseded and skip UI updates (status text, progress bar, button state).
        private long _searchGeneration;
        // Single-slot icon fetch state (CTS, request id, cancellation) shared by the level and
        // user detail panes; see CancellableIconLoader for the lifecycle contract.
        private readonly CancellableIconLoader _iconLoader = new();
        private CancellationTokenSource? _detailsCts;
        private bool _isExtracting;

        // Set once teardown begins (SaveState(isShuttingDown: true)) so in-flight/detail operations
        // cannot start new background DB work against the service that is about to be disposed.
        private volatile bool _isShuttingDown = false;

        // Cancelled once teardown is requested (SaveState(isShuttingDown: true)) so background
        // queries started outside the search/detail CTS flow (heart toggles, contributor dialogs,
        // genre load) unwind instead of blocking DatabaseService disposal until they finish.
        // Only ever disposed in Dispose(), after every task holding its token has settled, so
        // CreateLinkedTokenSource inside the DB layer can never observe a disposed CTS.
        private readonly CancellationTokenSource _shutdownCts = new();

        // CTS lifecycle helpers: callers cancel the previous CTS when replacing it, but never
        // dispose it. The owning operation disposes its own CTS in its finally block, only after
        // every await that observes its token has finished. Disposing a CTS while an unwinding
        // background task still touches its token throws ObjectDisposedException inside
        // CancellationTokenSource.CreateLinkedTokenSource (e.g. DatabaseConnectionManager).
        // ReplaceCts/ReleaseCts/CancelCts and the protecting lock are inherited from ViewModelBase
        // and shared with the child window ViewModels.

        private Task[] SnapshotActiveDbTasks()
        {
            lock (CtsLock) return _activeDbTasks.ToArray();
        }

        private void CancelAllCts()
        {
            CancelCts(ref _searchCts);
            _iconLoader.CancelPending();
            CancelCts(ref _detailsCts);
            CancelCts(ref _autocompleteCts);
            CancelCts(ref _batchDownloadCts);
        }

        // Registers an in-flight background DB operation. The returned completion callback must be
        // invoked from the operation's finally block, after its last code that could touch the
        // DatabaseService, so RefreshDatabaseService/SaveState can safely dispose the old service.
        // Every overlapping operation is tracked independently; completion order doesn't matter.
        private Action BeginDbTracking()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (CtsLock) _activeDbTasks.Add(tcs.Task);
            return () =>
            {
                lock (CtsLock) _activeDbTasks.Remove(tcs.Task);
                tcs.TrySetResult();
            };
        }

        private void DisposeDbServiceWhenIdle(DatabaseService oldDb, Task[] pendingTasks)
        {
            _ = DisposeDatabaseWhenIdleAsync(oldDb, pendingTasks);
        }

        private static async Task DisposeDatabaseWhenIdleAsync(DatabaseService db, Task[] pendingTasks)
        {
            try
            {
                if (pendingTasks.Length > 0)
                    await Task.WhenAll(pendingTasks).ConfigureAwait(false);
            }
            catch
            {
                // Superseded/cancelled operations are expected here; dispose regardless.
            }
            db.Dispose();
        }

        public bool IsExtracting
        {
            get => _isExtracting;
            private set
            {
                if (SetProperty(ref _isExtracting, value))
                {
                    InvalidateCommands();
                    OnPropertyChanged(nameof(IsNotExtracting));
                }
            }
        }

        // Inverse helper for XAML IsEnabled bindings (Converters.cs has no inverse bool converter).
        public bool IsNotExtracting => !IsExtracting;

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

        internal async Task TriggerAutocompleteAsync(string query)
        {
            if (_isApplyingState || _isShuttingDown || IsExtracting || !ConfigManager.EnableAutocomplete)
            {
                CancelCts(ref _autocompleteCts);
                return;
            }

            IsAutocompleteOpen = false;

            if (string.IsNullOrWhiteSpace(query) || query.Length < 2)
            {
                CancelCts(ref _autocompleteCts);
                return;
            }
            
            // Only trigger autocomplete for Level (0), Creator (1), and Creator Levels (6) searches
            if (SearchTypeIndex != 0 && SearchTypeIndex != 1 && SearchTypeIndex != 6)
            {
                CancelCts(ref _autocompleteCts);
                return;
            }

            var acCts = ReplaceCts(ref _autocompleteCts);
            var dbService = _dbService;
            // Capture UI state before the debounce so a mid-flight mode switch does not
            // change the kind of suggestions requested or their stored SearchTypeIndex.
            int currentSearchType = SearchTypeIndex;
            bool isUserSearch = currentSearchType is 1 or 6;
            // Track this run so RefreshDatabaseService/SaveState never dispose the DatabaseService
            // while a request is still unwinding.
            var completeAutocompleteTracking = BeginDbTracking();

            try
            {
                var token = acCts.Token; // Debounce to prevent rapid-fire queries
                await Task.Delay(300, token).ConfigureAwait(false);

                // Per-invocation buffer so overlapping invocations can't race on shared state.
                var suggestionBuffer = new List<DatabaseService.AutoCompleteResult>(10);
                await dbService.GetAutocompleteSuggestionsAsync(query, isUserSearch, suggestionBuffer, token, userSearchTypeIndex: currentSearchType).ConfigureAwait(false);
                
                if (!token.IsCancellationRequested && suggestionBuffer.Count > 0)
                {
                    // Async dispatch: a synchronous Dispatcher.Invoke here would stall this
                    // background continuation while the UI thread waits on other shutdown work.
                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (token.IsCancellationRequested || SearchTypeIndex != currentSearchType) return;
                        // Object Pooling: Update existing items instead of clearing/re-adding
                        for (int i = 0; i < suggestionBuffer.Count; i++)
                        {
                            var result = suggestionBuffer[i];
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
                        while (AutocompleteSuggestions.Count > suggestionBuffer.Count)
                        {
                            AutocompleteSuggestions.RemoveAt(AutocompleteSuggestions.Count - 1);
                        }

                        IsAutocompleteOpen = true;
                    });
                }
            }
            catch (OperationCanceledException) { }
            // TOCTOU guard: the DB file may be deleted between GetAutocompleteSuggestionsAsync's
            // File.Exists check and OpenConnectionAsync; exit cleanly without logging noise.
            catch (FileNotFoundException) { }
            catch (Exception ex)
            {
                LogManager.Log("MainWindowViewModel.TriggerAutocompleteAsync", ex);
            }
            finally
            {
                ReleaseCts(ref _autocompleteCts, acCts);
                completeAutocompleteTracking();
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
                if (SetProperty(ref field, value))
                {
                    OnPropertyChanged(nameof(IsSearchButtonVisible));
                    OnPropertyChanged(nameof(IsSurpriseButtonVisible));
                    OnPropertyChanged(nameof(IsCancelButtonVisible));
                    // Back/Forward availability depends on IsSearching; refresh them so the
                    // arrows grey out while a search (or its cancellation) is settling.
                    (BackCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
                    (ForwardCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
                }
            }
        }
        public bool IsSearchButtonVisible => !IsSearching;
        public bool IsSurpriseButtonVisible => !(IsSearching || SearchTypeIndex == 4 || SearchTypeIndex == 5);
        public bool IsCancelButtonVisible => IsSearching;

        public bool IsProgressVisible { get; set => SetProperty(ref field, value); }
        public bool IsProgressIndeterminate { get; set => SetProperty(ref field, value); }
        public int ProgressMaximum { get; set => SetProperty(ref field, value); } = 100;
        public int ProgressValue { get; set => SetProperty(ref field, value); } = 0;

        public bool IsLevelSearch => SearchTypeIndex == 0 || SearchTypeIndex == 2 || SearchTypeIndex == 3 || SearchTypeIndex == 4 || SearchTypeIndex == 5 || SearchTypeIndex == 6;
        public bool IsLevelViewVisible => IsLevelSearch;
        public bool IsUserViewVisible => !IsLevelSearch;
        public bool IsSearchDescVisible => (SearchTypeIndex == 0);
        public bool IsAdvancedButtonVisible => (IsLevelSearch && SearchTypeIndex != 4 && SearchTypeIndex != 5);
        public bool IsLevelFiltersVisible => (IsLevelSearch && SearchTypeIndex != 4 && SearchTypeIndex != 5);
        public bool IsLimitVisible => (SearchTypeIndex != 4 && SearchTypeIndex != 5);
        public bool IsExactMatchVisible => (SearchTypeIndex != 4 && SearchTypeIndex != 5 && SearchTypeIndex != 6);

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

        public string ObjectUsagesButtonText { get; set => SetProperty(ref field, value); } = "🎁 OBJECT USAGES";

        private bool _showingLbp1Tags = false;

        // In-flight background DB operations. Used by RefreshDatabaseService/SaveState to defer
        // disposing the DatabaseService until no query can observe it anymore. A set (not single
        // slots per operation kind) so a superseded operation finishing first cannot clobber the
        // tracking of one that is still running.
        private readonly HashSet<Task> _activeDbTasks = new();

        private CancellationTokenSource? _batchDownloadCts;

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

        public MainWindowViewModel(IViewService viewService) : this(viewService, ConfigManager.DatabasePath)
        {
        }

        // Test seam: allows regression tests to point the view model at a temporary database
        // without mutating the global ConfigManager.DatabasePath.
        internal MainWindowViewModel(IViewService viewService, string dbPath) : base(viewService)
        {
            _viewService = viewService;
            _dbService = new DatabaseService(dbPath);

            InitializeCommands();
        }

        public async Task LoadDataAsync(bool isStartup = false)
        {
            if (_isShuttingDown) return; // teardown: don't start new load work

            List<string>? dbGenres = null;
            try
            {
                dbGenres = (await _dbService.GetGenresAsync()).ToList();
            }
            catch (Exception ex)
            {
                // Genre-load failure must not prevent saved-level loading or startup search restoration.
                LogManager.Log("MainWindowViewModel.LoadDataAsync.Genres", ex);
            }

            if (dbGenres != null)
            {
                _viewService.InvokeOnUIThread(() =>
                {
                    var existing = Genres.ToHashSet();
                    var newGenres = dbGenres.OrderBy(x => x).Where(g => !existing.Contains(g)).ToList();
                    if (newGenres.Count > 0)
                    {
                        Genres.AddRange(newGenres);
                    }
                });
            }

            if (_isShuttingDown) return;

            foreach (var levelId in SavedLevelsManager.SavedLevels)
                if (long.TryParse(levelId, out long parsedId)) _savedLevels.Add(parsedId);

            if (Directory.Exists(ConfigManager.BackupDirectory))
            {
                List<long> discoveredIds;
                try
                {
                    discoveredIds = await Task.Run(() =>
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
                }
                catch (Exception ex)
                {
                    // UnauthorizedAccessException/IOException/DirectoryNotFoundException/PathTooLongException:
                    // skip the SavedLevels merge instead of aborting the rest of LoadDataAsync.
                    LogManager.Log("MainWindowViewModel.LoadDataAsync.ScanBackups", ex);
                    discoveredIds = new List<long>();
                }

                if (_isShuttingDown) return;

                List<long> idsToMerge = discoveredIds;
                // Post mutations back to the UI thread: LoadDataAsync's continuation is not
                // marshaled, and _savedLevels/SavedLevelsManager are shared with UI-thread callers.
                await _viewService.InvokeOnUIThreadAsync(() =>
                {
                    if (_isShuttingDown) return;
                    bool needsUpdate = false;
                    foreach (var id in idsToMerge)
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

            if (_isShuttingDown) return;

            if (isStartup && ConfigManager.LastSearch != null)
                _ = RunSafeAsync(() => ApplySearchStateAsync(ConfigManager.LastSearch), "MainWindowViewModel.ApplySearchStateAsync");
        }

        public void SaveState(bool isShuttingDown = false)
        {
            // Cancel in-flight operations without disposing their CTSs; each owning operation
            // disposes its own CTS as it unwinds.
            CancelAllCts();

            if (_currentSearch != null)
            {
                if (_currentSearch.SearchTypeIndex == 0 || _currentSearch.SearchTypeIndex == 2 || _currentSearch.SearchTypeIndex == 3 || _currentSearch.SearchTypeIndex == 4 || _currentSearch.SearchTypeIndex == 5 || _currentSearch.SearchTypeIndex == 6)
                    _currentSearch.SelectedItem = SelectedLevel;
                else
                    _currentSearch.SelectedUser = SelectedUser;

                ConfigManager.LastSearch = _currentSearch;
            }

            ConfigManager.SaveConfig();

            if (isShuttingDown)
            {
                // Teardown: keep the current service and only defer its disposal. Allocating a
                // replacement connection just to drop it at process exit would be wasted work.
                _isShuttingDown = true;

                // Cancel-only: never disposed here (OnClosing does not call Dispose()), so
                // unwinding tasks observing the token cannot hit ObjectDisposedException.
                try { _shutdownCts.Cancel(); }
                catch (ObjectDisposedException) { }

                DisposeDbServiceWhenIdle(_dbService, SnapshotActiveDbTasks());
                return;
            }

            var dbToDispose = _dbService;
            _dbService = new DatabaseService(ConfigManager.DatabasePath);

            // Defer disposal until a still-unwinding search/detail fetch has stopped using the
            // old DatabaseService, so connections are not torn down under an active query.
            DisposeDbServiceWhenIdle(dbToDispose, SnapshotActiveDbTasks());
        }

        public void RefreshDatabaseService()
        {
            if (_isShuttingDown) return; // no new DB work once teardown has begun

            // Invalidate any in-flight search/detail/autocomplete/batch-download results and stop
            // them touching the database connection.
            CancelCts(ref _searchCts);
            CancelCts(ref _detailsCts);
            CancelCts(ref _autocompleteCts);
            CancelCts(ref _batchDownloadCts);
            _searchGeneration++;
            _iconLoader.CancelPending();
            IsSearching = false;
            IsProgressVisible = false;
            IsProgressIndeterminate = false;

            var oldDb = _dbService;
            var pendingTasks = SnapshotActiveDbTasks();
            _dbService = new DatabaseService(ConfigManager.DatabasePath);
            DisposeDbServiceWhenIdle(oldDb, pendingTasks);

            foreach (var item in ResultsList) { item.IsObjectOrigin = null; item.ObjectUsageCount = null; }
            if (SelectedLevel != null) _ = RunSafeAsync(UpdateLevelDetailsAsync, "MainWindowViewModel.RefreshDatabaseService.UpdateLevelDetailsAsync");
            OnPropertyChanged(nameof(IsContributorsVisible));
            OnPropertyChanged(nameof(IsObjectContributorsVisible));
            OnPropertyChanged(nameof(HasCompletionData));
            OnPropertyChanged(nameof(HasCommunityLabels));
            OnPropertyChanged(nameof(HasExtendedSlotProperties));
            OnPropertyChanged(nameof(LevelCreatorText));
            OnPropertyChanged(nameof(LevelStatsText));
            _ = RunSafeAsync(() => LoadDataAsync(), "MainWindowViewModel.RefreshDatabaseService.LoadDataAsync");
        }

        public void Dispose()
        {
            _isShuttingDown = true;
            CancelAllCts();

            // Cancel-only so far: background tasks may still be unwinding with this token, so the
            // CTS itself is only disposed after those tasks have settled (or in a plain Dispose
            // below, where the wait has finished). No ObjectDisposedException window.
            try { _shutdownCts.Cancel(); }
            catch (ObjectDisposedException) { }

            var pendingTasks = SnapshotActiveDbTasks();
            if (pendingTasks.Length > 0 && IsOnDispatcherThread())
            {
                // Never block the UI thread here: tracked operations may be posted to the UI
                // dispatcher (e.g. search/autocomplete result marshaling), so a synchronous
                // .Wait() would deadlock until the timeout while those callbacks can't run.
                DisposeDbServiceWhenIdle(_dbService, pendingTasks);
                return;
            }

            // Cancelled operations only unwind after their next token checkpoint, so give them a
            // bounded chance to finish before disposing the connection. This keeps a direct
            // Dispose() (without a prior SaveState()/RefreshDatabaseService()) from tearing the
            // database down under a still-unwinding query.
            if (pendingTasks.Length > 0)
            {
                try { Task.WhenAll(pendingTasks).Wait(TimeSpan.FromSeconds(10)); }
                catch { /* cancelled or timed out; dispose anyway */ }
            }

            _shutdownCts.Dispose();
            _dbService.Dispose();
        }

        // True when disposing on a WPF dispatcher thread (where a blocking Wait can deadlock
        // pending dispatcher callbacks). DispatcherSynchronizationContext lives in
        // PresentationFramework, so the type is resolved reflectively to keep this check safe
        // in non-WPF contexts.
        private static bool IsOnDispatcherThread()
        {
            if (System.Threading.SynchronizationContext.Current
                is System.Windows.Threading.DispatcherSynchronizationContext)
                return true;

            var app = System.Windows.Application.Current;
            if (app != null)
            {
                try
                {
                    return System.Windows.Threading.Dispatcher.CurrentDispatcher.CheckAccess();
                }
                catch (Exception) { return false; }
            }

            return false;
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