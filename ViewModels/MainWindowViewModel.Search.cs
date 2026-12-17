using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public partial class MainWindowViewModel
    {
        private async Task SearchAsync()
        {
            if (IsExtracting) return; // block concurrent searches during the pre-dialog batch-download window
            string keyword = SearchText?.Trim() ?? "";

            if (IsLevelSearch)
            {
                if (SearchTypeIndex == 4)
                {
                    if (string.IsNullOrWhiteSpace(keyword) || !long.TryParse(keyword, out _))
                    {
                        _viewService.Alert("Level ID search requires a numeric Level ID.\n\nEnter a valid numeric Level ID, or switch to a different search mode.", "Invalid Level ID");
                        return;
                    }
                }
                else if (SearchTypeIndex == 5 && string.IsNullOrWhiteSpace(keyword))
                {
                    _viewService.Alert("Level Hash search requires a Level Hash.\n\nEnter a Level Hash, or switch to a different search mode.", "Invalid Level Hash");
                    return;
                }
                else if (SearchTypeIndex == 6 && string.IsNullOrWhiteSpace(keyword))
                {
                    _viewService.Alert("Creator Levels search requires a creator name (PSN ID).\n\nEnter a creator name, or switch to a different search mode.", "Invalid Creator");
                    return;
                }
            }

            bool hasAdvancedFilters = _advancedCriteria.HasActiveFilters;

            if (string.IsNullOrWhiteSpace(keyword) && LimitIndex == 4 && !hasAdvancedFilters)
            {
                _viewService.Alert("Performing a blank search with 'All' results and no advanced filters will load too many results and may crash the application.\n\nPlease add a search keyword, reduce the limit, or apply advanced filters.", "Search Too Broad");
                return;
            }

            IsSearching = true;
            StatusText = "Searching database...";
            IsProgressVisible = true;
            IsProgressIndeterminate = true;

            var current = _currentSearch;
            if (current != null)
            {
                if (current.SearchTypeIndex == 0 || current.SearchTypeIndex == 2 || current.SearchTypeIndex == 3 || current.SearchTypeIndex == 4 || current.SearchTypeIndex == 5 || current.SearchTypeIndex == 6)
                    current.SelectedItem = SelectedLevel;
                else
                    current.SelectedUser = SelectedUser;

                PushToHistory(_searchHistory, current);
            }

            ResultsList.Clear();
            UserResultsList = new List<UserItem>();
            _forwardHistory.Clear();
            InvalidateCommands();

            var searchCts = ReplaceCts(ref _searchCts);
            var searchToken = searchCts.Token;
            var dbService = _dbService;
            var completeTracking = BeginDbTracking();
            long myGeneration = ++_searchGeneration;
            bool IsStillCurrentSearch() => myGeneration == _searchGeneration;

            string? limitFilter = LimitIndex == 4 ? "All" : (LimitIndex == 3 ? "1000" : (LimitIndex == 2 ? "500" : (LimitIndex == 1 ? "200" : "100")));
            string? genreFilter = SelectedGenre;

            try
            {
                if (IsLevelSearch)
                {
                    bool searchContribs = SearchTypeIndex == 2;
                    bool searchObjects = SearchTypeIndex == 3;
                    bool searchById = SearchTypeIndex == 4;
                    bool searchByHash = SearchTypeIndex == 5;
                    bool searchByCreator = SearchTypeIndex == 6;
                    await PerformLevelSearchAsync(dbService, keyword, ExactMatch, SearchDesc, GameIndex, genreFilter, limitFilter, _advancedCriteria, searchToken, "Found", searchContribs, searchObjects, searchById, searchByHash, searchByCreator);

                    if (!IsStillCurrentSearch()) return;
                    SelectedLevel = ResultsList.FirstOrDefault();

                    _currentSearch = new SearchState
                    {
                        SearchText = keyword, SearchTypeIndex = SearchTypeIndex, GameIndex = GameIndex,
                        Genre = genreFilter ?? "All Genres", LimitIndex = LimitIndex, Exact = ExactMatch,
                        SearchDesc = SearchDesc,
                        AdvancedCriteria = new AdvancedSearchCriteria
                        {
                            MinHearts = _advancedCriteria.MinHearts, MinPlays = _advancedCriteria.MinPlays,
                            MinHeartPercentage = _advancedCriteria.MinHeartPercentage,
                            MinYayPercentage = _advancedCriteria.MinYayPercentage,
                            MinClearPercentage = _advancedCriteria.MinClearPercentage,
                            MaxClearPercentage = _advancedCriteria.MaxClearPercentage,
                            IsTeamPick = _advancedCriteria.IsTeamPick,
                            RequireLocked = _advancedCriteria.RequireLocked,
                            RequireSubLevel = _advancedCriteria.RequireSubLevel,
                            RequireShareable = _advancedCriteria.RequireShareable,
                            RequiredLabels = _advancedCriteria.RequiredLabels.Count > 0 ? new List<string>(_advancedCriteria.RequiredLabels) : [],
                            RequiredTags = _advancedCriteria.RequiredTags.Count > 0 ? new List<string>(_advancedCriteria.RequiredTags) : [],
                            LabelMatchMode = _advancedCriteria.LabelMatchMode,
                            ExcludedLabels = _advancedCriteria.ExcludedLabels.Count > 0 ? new List<string>(_advancedCriteria.ExcludedLabels) : [],
                            ExcludedTags = _advancedCriteria.ExcludedTags.Count > 0 ? new List<string>(_advancedCriteria.ExcludedTags) : [],
                            ExcludedCreators = _advancedCriteria.ExcludedCreators,
                            ExcludedContributors = _advancedCriteria.ExcludedContributors,
                            ExcludedObjectContributors = _advancedCriteria.ExcludedObjectContributors,
                            PublishedBefore = _advancedCriteria.PublishedBefore,
                            PublishedAfter = _advancedCriteria.PublishedAfter,
                            ExcludeTeamPick = _advancedCriteria.ExcludeTeamPick,
                            ExcludeLocked = _advancedCriteria.ExcludeLocked,
                            ExcludeSubLevels = _advancedCriteria.ExcludeSubLevels,
                            ExcludeShareable = _advancedCriteria.ExcludeShareable,
                            MaxHearts = _advancedCriteria.MaxHearts,
                            MaxPlays = _advancedCriteria.MaxPlays
                            }
                        };
                }
                 else
                {
                    await PerformUserSearchAsync(dbService, keyword, ExactMatch, limitFilter, searchToken, "Found", false);
                    if (!IsStillCurrentSearch()) return;
                    if (UserResultsList.Count > 0) SelectedUser = UserResultsList[0];

                    _currentSearch = new SearchState
                    {
                        SearchText = keyword, SearchTypeIndex = 1, LimitIndex = LimitIndex, Exact = ExactMatch,
                        AdvancedCriteria = new AdvancedSearchCriteria()
                    };
                }
            }
            catch (FileNotFoundException)
            {
                if (HandleMissingDatabase())
                {
                    _ = SearchAsync();
                    return;
                }
                if (!IsStillCurrentSearch()) return;
                StatusText = "Search failed. Database missing.";
            }
            catch (OperationCanceledException)
            {
                // Ignore if a newer search has already taken over the UI state.
                if (IsStillCurrentSearch()) StatusText = "Search cancelled.";
            }
            catch (Exception ex)
            {
                if (!IsStillCurrentSearch()) return;
                _viewService.Alert($"Database Error: {ex.Message}", "Error");
                StatusText = "Search failed.";
            }
            finally
            {
                ReleaseCts(ref _searchCts, searchCts);
                completeTracking();
                if (IsStillCurrentSearch())
                {
                    IsSearching = false;
                    IsProgressVisible = false;
                }
            }
        }

        private async Task SurpriseMeAsync()
        {
            if (IsExtracting) return;
            IsSearching = true;
            StatusText = SearchTypeIndex == 1 ? "Finding a random creator..." : "Finding a random level...";
            IsProgressVisible = true;
            IsProgressIndeterminate = true;

            var current = _currentSearch;
            if (current != null)
            {
                if (current.SearchTypeIndex == 0 || current.SearchTypeIndex == 2 || current.SearchTypeIndex == 3 || current.SearchTypeIndex == 4 || current.SearchTypeIndex == 5 || current.SearchTypeIndex == 6)
                    current.SelectedItem = SelectedLevel;
                else
                    current.SelectedUser = SelectedUser;

                PushToHistory(_searchHistory, current);
            }

            ResultsList.Clear();
            UserResultsList = new List<UserItem>();
            _forwardHistory.Clear();
            InvalidateCommands();

            var searchCts = ReplaceCts(ref _searchCts);
            var searchToken = searchCts.Token;
            var dbService = _dbService;
            var completeTracking = BeginDbTracking();
            long myGeneration = ++_searchGeneration;
            bool IsStillCurrentSearch() => myGeneration == _searchGeneration;

            string keyword = SearchText?.Trim() ?? "";
            string? limitFilter = LimitIndex == 4 ? "All" : (LimitIndex == 3 ? "1000" : (LimitIndex == 2 ? "500" : (LimitIndex == 1 ? "200" : "100")));
            string? genreFilter = SelectedGenre;

            try
            {
                if (IsLevelSearch)
                {
                    // Progress<T> posts callbacks asynchronously; guard against a newer search.
                    var progressReporter = new Progress<string>(status =>
                    {
                        if (!searchToken.IsCancellationRequested) StatusText = status;
                    });
                    var candidates = new List<LevelItem>();

                    // Use a candidate pool limit (minimum 500 for good random variety, or the user's limit if larger)
                    string candidateLimit = (limitFilter == "100" || limitFilter == "200") ? "500" : limitFilter;

                    var (savedIds, heartedIds, playlistLevelIds) = SnapshotLevelIdSets();

                    await Task.Run(async () =>
                    {
                        await foreach (var lvl in dbService.SearchLevelsAsync(keyword, ExactMatch, SearchDesc, GameIndex, genreFilter, candidateLimit, savedIds, heartedIds, playlistLevelIds, _advancedCriteria, progressReporter, SearchTypeIndex == 2, SearchTypeIndex == 3, SearchTypeIndex == 4, SearchTypeIndex == 5, true, searchByCreator: SearchTypeIndex == 6, token: searchToken).ConfigureAwait(false))
                        {
                            candidates.Add(lvl);
                        }
                    });

                    if (!IsStillCurrentSearch()) return;
                    if (candidates.Count > 0)
                    {
                        // Restored to correctly pick a random item if C# receives the 20k pool
                        var randomLevel = candidates[Random.Shared.Next(candidates.Count)];
                        ResultsList.Add(randomLevel);
                        SelectedLevel = randomLevel;
                        StatusText = "Surprise! Found a random level.";
                    }
                    else
                    {
                        StatusText = "No levels matched the random search criteria.";
                    }

                    _currentSearch = new SearchState
                    {
                        SearchText = keyword, SearchTypeIndex = SearchTypeIndex, GameIndex = GameIndex,
                        Genre = genreFilter ?? "All Genres", LimitIndex = LimitIndex, Exact = ExactMatch,
                        SearchDesc = SearchDesc,
                        SelectedItem = SelectedLevel,
                        IsSurpriseMe = true,
                        AdvancedCriteria = new AdvancedSearchCriteria
                        {
                            MinHearts = _advancedCriteria.MinHearts, MinPlays = _advancedCriteria.MinPlays,
                            MinHeartPercentage = _advancedCriteria.MinHeartPercentage,
                            MinYayPercentage = _advancedCriteria.MinYayPercentage,
                            MinClearPercentage = _advancedCriteria.MinClearPercentage,
                            MaxClearPercentage = _advancedCriteria.MaxClearPercentage,
                            IsTeamPick = _advancedCriteria.IsTeamPick,
                            RequireLocked = _advancedCriteria.RequireLocked,
                            RequireSubLevel = _advancedCriteria.RequireSubLevel,
                            RequireShareable = _advancedCriteria.RequireShareable,
                            RequiredLabels = _advancedCriteria.RequiredLabels.Count > 0 ? new List<string>(_advancedCriteria.RequiredLabels) : [],
                            RequiredTags = _advancedCriteria.RequiredTags.Count > 0 ? new List<string>(_advancedCriteria.RequiredTags) : [],
                            LabelMatchMode = _advancedCriteria.LabelMatchMode,
                            ExcludedLabels = _advancedCriteria.ExcludedLabels.Count > 0 ? new List<string>(_advancedCriteria.ExcludedLabels) : [],
                            ExcludedTags = _advancedCriteria.ExcludedTags.Count > 0 ? new List<string>(_advancedCriteria.ExcludedTags) : [],
                            ExcludedCreators = _advancedCriteria.ExcludedCreators,
                            ExcludedContributors = _advancedCriteria.ExcludedContributors,
                            ExcludedObjectContributors = _advancedCriteria.ExcludedObjectContributors,
                            PublishedBefore = _advancedCriteria.PublishedBefore,
                            PublishedAfter = _advancedCriteria.PublishedAfter,
                            ExcludeTeamPick = _advancedCriteria.ExcludeTeamPick,
                            ExcludeLocked = _advancedCriteria.ExcludeLocked,
                            ExcludeSubLevels = _advancedCriteria.ExcludeSubLevels,
                            ExcludeShareable = _advancedCriteria.ExcludeShareable,
                            MaxHearts = _advancedCriteria.MaxHearts,
                            MaxPlays = _advancedCriteria.MaxPlays
                        }
                    };
                }
                else if (SearchTypeIndex == 1)
                {
                    await PerformUserSearchAsync(dbService, keyword, ExactMatch, limitFilter, searchToken, "Found", true);
                    if (!IsStillCurrentSearch()) return;
                    if (UserResultsList.Count > 0) SelectedUser = UserResultsList[0];

                    if (UserResultsList.Count == 0)
                        StatusText = "No creators matched the random search criteria.";
                    else
                        StatusText = "Surprise! Found a random creator.";

                    _currentSearch = new SearchState
                    {
                        SearchText = keyword, SearchTypeIndex = 1, LimitIndex = LimitIndex, Exact = ExactMatch,
                        SelectedUser = SelectedUser,
                        IsSurpriseMe = true,
                        AdvancedCriteria = new AdvancedSearchCriteria()
                    };
                }
            }
            catch (FileNotFoundException)
            {
                if (HandleMissingDatabase())
                {
                    _ = SurpriseMeAsync();
                    return;
                }
                if (!IsStillCurrentSearch()) return;
                StatusText = "Search failed. Database missing.";
            }
            catch (OperationCanceledException)
            {
                // Ignore if a newer search has already taken over the UI state.
                if (IsStillCurrentSearch()) StatusText = "Search cancelled.";
            }
            catch (Exception ex)
            {
                if (!IsStillCurrentSearch()) return;
                _viewService.Alert($"Database Error: {ex.Message}", "Error");
                StatusText = "Search failed.";
            }
            finally
            {
                ReleaseCts(ref _searchCts, searchCts);
                completeTracking();
                if (IsStillCurrentSearch())
                {
                    IsSearching = false;
                    IsProgressVisible = false;
                    IsProgressIndeterminate = false;
                }
            }
        }

        /// <summary>
        /// Shared handling for a search/surprise-me that hit a missing database file:
        /// offers the missing-database dialog, optionally opens settings (refreshing the
        /// database service when its path changes), and reports whether the database file
        /// now exists so the caller can retry or report a failure.
        /// </summary>
        private bool HandleMissingDatabase()
        {
            if (_viewService.ShowMissingDatabaseDialog())
            {
                if (_viewService.ShowSettingsDialog())
                {
                    RefreshDatabaseService();
                }
                if (File.Exists(ConfigManager.DatabasePath))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Snapshots saved/hearted/playlist level IDs. Must be called on the UI thread
        /// before entering Task.Run: the underlying HashSet/List instances are mutated by
        /// UI actions and are not safe to enumerate from a background thread.
        /// </summary>
        private (HashSet<long> Saved, HashSet<long> Hearted, HashSet<long> PlaylistLevels) SnapshotLevelIdSets()
        {
            return (_savedLevels.ToHashSet(),
                    HeartedLevelsManager.HeartedLevels.Select(x => x.Id).ToHashSet(),
                    PlaylistsManager.Playlists.SelectMany(p => p.Levels).Select(x => x.Id).ToHashSet());
        }

        private async Task PerformLevelSearchAsync(DatabaseService dbService, string keyword, bool exact, bool searchDesc, int gameFilter, string? genreFilter, string? limitFilter, AdvancedSearchCriteria criteria, CancellationToken token, string statusPrefix, bool searchContributions, bool searchObjects, bool searchById, bool searchByHash, bool searchByCreator = false)
        {
            int count = 0;
            var sw = Stopwatch.StartNew();
            // Progress<T> posts callbacks asynchronously, so a superseded search could
            // still write StatusText after a newer search started. Guard on cancellation.
            var progressReporter = new Progress<string>(status =>
            {
                if (!token.IsCancellationRequested) StatusText = status;
            });

            var (savedIds, heartedIds, playlistLevelIds) = SnapshotLevelIdSets();

            await Task.Run(async () =>
            {
                var buffer = new List<LevelItem>();
                bool isAllLimit = limitFilter == "All";
                var allResults = isAllLimit ? new List<LevelItem>() : null;

                await foreach (var lvl in dbService.SearchLevelsAsync(keyword, exact, searchDesc, gameFilter, genreFilter, limitFilter, savedIds, heartedIds, playlistLevelIds, criteria, progressReporter, searchContributions, searchObjects, searchById, searchByHash, false, searchByCreator: searchByCreator, token: token).ConfigureAwait(false))
                {
                    if (isAllLimit)
                    {
                        allResults!.Add(lvl);
                        count++;
                        if (sw.ElapsedMilliseconds > 500)
                        {
                            await _viewService.InvokeOnUIThreadAsync(() =>
                            {
                                if (token.IsCancellationRequested) return;
                                StatusText = $"Gathering {count} levels...";
                            });
                            sw.Restart();
                        }
                    }
                    else
                    {
                        buffer.Add(lvl);
                        count++;

                        if (sw.ElapsedMilliseconds > 500)
                        {
                            var chunk = buffer.ToList();
                            buffer.Clear();
                            await _viewService.InvokeOnUIThreadAsync(() =>
                            {
                                // Dispatcher may run this after a newer search cleared the list.
                                if (token.IsCancellationRequested) return;
                                ResultsList.AddRange(chunk);
                                StatusText = string.IsNullOrEmpty(keyword) ? $"{statusPrefix} {count} levels..." : $"{statusPrefix} {count} levels for '{keyword}'...";
                            });
                            sw.Restart();
                        }
                    }
                }

                if (isAllLimit)
                {
                    // A cancelled search should bail out immediately instead of posting more
                    // work to the UI dispatcher (which shutdown code may be waiting on).
                    if (token.IsCancellationRequested) return;

                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        StatusText = $"Sorting {count} levels...";
                    });

                    if (token.IsCancellationRequested) return;

                    // MVVM-friendly: Lightning fast in-place C# background sort
                    allResults!.Sort((a, b) => b.Hearts.CompareTo(a.Hearts));

                    // Push all at once (BulkObservableCollection suppresses UI updates until done)
                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        ResultsList.AddRange(allResults);
                    });
                }
                else if (buffer.Count > 0 && !token.IsCancellationRequested)
                {
                    var chunk = buffer.ToList();
                    await _viewService.InvokeOnUIThreadAsync(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        ResultsList.AddRange(chunk);
                    });
                }
            });

            // A newer search may have taken over the UI while we were streaming results.
            if (token.IsCancellationRequested) return;
            IsProgressIndeterminate = false;
            ProgressMaximum = count;
            ProgressValue = count;
            StatusText = string.IsNullOrEmpty(keyword) ? $"{statusPrefix} {count} levels." : $"{statusPrefix} {count} levels for '{keyword}'.";
        }

        private async Task PerformUserSearchAsync(DatabaseService dbService, string keyword, bool exact, string? limitFilter, CancellationToken token, string statusPrefix, bool randomSingle = false)
        {
            var results = await dbService.SearchUsersAsync(keyword, exact, limitFilter, randomSingle, token);
            // A newer search may have taken over the UI while we were waiting for results.
            if (token.IsCancellationRequested) return;
            IsProgressIndeterminate = false;
            ProgressMaximum = results.Count;
            ProgressValue = results.Count;

            UserResultsList = results;
            StatusText = string.IsNullOrEmpty(keyword) ? $"{statusPrefix} {results.Count} creators." : $"{statusPrefix} {results.Count} creators matching '{keyword}'.";
        }

        public void InitiateCreatorSearch(string npHandle)
        {
            if (IsExtracting) return;
            _isApplyingState = true;
            try
            {
                SearchText = npHandle;
                ExactMatch = true;
                SearchDesc = false;
                GameIndex = 0;
                SelectedGenre = "All Genres";
                _advancedCriteria = new AdvancedSearchCriteria();
                SearchTypeIndex = 6;
            }
            finally
            {
                _isApplyingState = false;
            }
            SearchCommand.Execute(null);
        }

        public void InitiateUserSearch(string npHandle)
        {
            if (IsExtracting) return;
            _isApplyingState = true;
            try
            {
                SearchText = npHandle;
                ExactMatch = true;
                SearchDesc = false;
                GameIndex = 0;
                SelectedGenre = "All Genres";
                _advancedCriteria = new AdvancedSearchCriteria();
                SearchTypeIndex = 1;
            }
            finally
            {
                _isApplyingState = false;
            }
            SearchCommand.Execute(null);
        }

        public void InitiateContributionsSearch(string npHandle)
        {
            if (IsExtracting) return;
            _isApplyingState = true;
            try
            {
                SearchText = npHandle;
                ExactMatch = true;
                SearchDesc = false;
                GameIndex = 0;
                SelectedGenre = "All Genres";
                _advancedCriteria = new AdvancedSearchCriteria();
                SearchTypeIndex = 2;
            }
            finally
            {
                _isApplyingState = false;
            }
            SearchCommand.Execute(null);
        }

        public void InitiateObjectsSearch(string npHandle)
        {
            if (IsExtracting) return;
            _isApplyingState = true;
            try
            {
                SearchText = npHandle;
                ExactMatch = true;
                SearchDesc = false;
                GameIndex = 0;
                SelectedGenre = "All Genres";
                _advancedCriteria = new AdvancedSearchCriteria();
                SearchTypeIndex = 3;
            }
            finally
            {
                _isApplyingState = false;
            }
            SearchCommand.Execute(null);
        }

        public void InitiateLevelSearch(long levelId)
        {
            if (IsExtracting) return;
            _isApplyingState = true;
            try
            {
                SearchText = levelId.ToString();
                ExactMatch = false;
                SearchDesc = false;
                GameIndex = 0;
                SelectedGenre = "All Genres";
                _advancedCriteria = new AdvancedSearchCriteria();
                SearchTypeIndex = 4;
            }
            finally
            {
                _isApplyingState = false;
            }
            SearchCommand.Execute(null);
        }

        private void NavigateBack()
        {
            if (_searchHistory.Count > 0 && _currentSearch != null)
            {
                if (_currentSearch.SearchTypeIndex != 1) _currentSearch.SelectedItem = SelectedLevel; else _currentSearch.SelectedUser = SelectedUser;
                PushToHistory(_forwardHistory, _currentSearch);
                
                var previousState = _searchHistory[^1];
                _searchHistory.RemoveAt(_searchHistory.Count - 1);
                
                _ = RunSafeAsync(() => ApplySearchStateAsync(previousState), "MainWindowViewModel.NavigateBack");
                InvalidateCommands();
            }
        }

        private void NavigateForward()
        {
            if (_forwardHistory.Count > 0 && _currentSearch != null)
            {
                if (_currentSearch.SearchTypeIndex != 1) _currentSearch.SelectedItem = SelectedLevel; else _currentSearch.SelectedUser = SelectedUser;
                PushToHistory(_searchHistory, _currentSearch);
                
                var nextState = _forwardHistory[^1];
                _forwardHistory.RemoveAt(_forwardHistory.Count - 1);
                
                _ = RunSafeAsync(() => ApplySearchStateAsync(nextState), "MainWindowViewModel.NavigateForward");
                InvalidateCommands();
            }
        }

        private static void PushToHistory(List<SearchState> history, SearchState state)
        {
            // If a search was superseded before completing, _currentSearch still points at the
            // same object that was already pushed. Don't add a consecutive duplicate, which would
            // make Back/Forward traverse the same state twice.
            if (history.Count > 0 && ReferenceEquals(history[^1], state))
                return;

            // Free unused heavy blobs from memory
            if (state.SelectedItem != null)
            {
                state.SelectedItem.LabelsBlob = null;
                state.SelectedItem.TagsBlob = null;
                state.SelectedItem.CommunityLabelsBlob = null;
                // Force the lazy-loader to re-fetch the blobs from SQLite if the user navigates back to this item
                state.SelectedItem.Description = null; 
            }

            history.Add(state);
            if (history.Count > 10)
            {
                history.RemoveAt(0); // Drops the oldest item. Zero new allocations.
            }
        }

        internal async Task ApplySearchStateAsync(SearchState state)
        {
            // Normalize potentially null fields from a deserialized SearchState so
            // HasActiveFilters / PerformLevelSearchAsync cannot throw NREs.
            state.SearchText ??= "";
            state.Genre ??= "All Genres";
            state.AdvancedCriteria ??= new AdvancedSearchCriteria();
            state.AdvancedCriteria.RequiredLabels ??= new List<string>();
            state.AdvancedCriteria.RequiredTags ??= new List<string>();
            state.AdvancedCriteria.ExcludedLabels ??= new List<string>();
            state.AdvancedCriteria.ExcludedTags ??= new List<string>();

            _isApplyingState = true;
            try
            {
                _currentSearch = state;
                SearchTypeIndex = state.SearchTypeIndex;
                SearchText = state.SearchText;
                _advancedCriteria = state.AdvancedCriteria;
                GameIndex = state.GameIndex;
                SelectedGenre = state.Genre;
                LimitIndex = state.LimitIndex;
                ExactMatch = state.Exact;
                SearchDesc = state.SearchDesc;
            }
            finally { _isApplyingState = false; }

            bool hasAdv = state.AdvancedCriteria.HasActiveFilters;
            if (string.IsNullOrWhiteSpace(state.SearchText) && state.LimitIndex == 4 && !hasAdv && !state.IsSurpriseMe)
            {
                StatusText = "Previous search was too broad and will not be restored.";
                _currentSearch = null;
                ConfigManager.LastSearch = null;
                return;
            }

            IsSearching = true;
            StatusText = "Restoring search...";
            IsProgressVisible = true;
            IsProgressIndeterminate = true;

            ResultsList.Clear();
            UserResultsList = new List<UserItem>();

            var searchCts = ReplaceCts(ref _searchCts);
            var restoreToken = searchCts.Token;
            var dbService = _dbService;
            var completeTracking = BeginDbTracking();
            long myGeneration = ++_searchGeneration;
            bool IsStillCurrentSearch() => myGeneration == _searchGeneration;

            try
            {
                string? limitFilter = LimitIndex == 4 ? "All" : (LimitIndex == 3 ? "1000" : (LimitIndex == 2 ? "500" : (LimitIndex == 1 ? "200" : "100")));
                
                if (state.IsSurpriseMe && state.SelectedItem != null && (state.SearchTypeIndex == 0 || state.SearchTypeIndex == 2 || state.SearchTypeIndex == 3 || state.SearchTypeIndex == 4 || state.SearchTypeIndex == 5 || state.SearchTypeIndex == 6))
                {
                    ResultsList.Add(state.SelectedItem);
                    UpdateLevelSavedString(state.SelectedItem);
                    SelectedLevel = state.SelectedItem;
                    StatusText = "Restored random level.";
                }
                else if (state.IsSurpriseMe && state.SelectedUser != null && state.SearchTypeIndex == 1)
                {
                    UserResultsList = new List<UserItem> { state.SelectedUser };
                    SelectedUser = state.SelectedUser;
                    StatusText = "Restored random creator.";
                }
                else if (IsLevelSearch)
                {
                    await PerformLevelSearchAsync(dbService, state.SearchText, state.Exact, state.SearchDesc, state.GameIndex, state.Genre, limitFilter, state.AdvancedCriteria, restoreToken, "Restored", state.SearchTypeIndex == 2, state.SearchTypeIndex == 3, state.SearchTypeIndex == 4, state.SearchTypeIndex == 5, searchByCreator: state.SearchTypeIndex == 6);
                    if (!IsStillCurrentSearch()) return;
                    var viewFirst = ResultsList.FirstOrDefault();
                    SelectedLevel = state.SelectedItem != null ? ResultsList.FirstOrDefault(x => x.Id == state.SelectedItem.Id) ?? viewFirst : viewFirst;
                }
                else
                {
                    await PerformUserSearchAsync(dbService, state.SearchText, state.Exact, limitFilter, restoreToken, "Restored", false);
                    if (!IsStillCurrentSearch()) return;
                    var viewFirst = UserResultsList.FirstOrDefault();
                    SelectedUser = state.SelectedUser != null ? UserResultsList.FirstOrDefault(x => x.NpHandle == state.SelectedUser.NpHandle) ?? viewFirst : viewFirst;
                }
            }
            catch (OperationCanceledException)
            {
                // Ignore if a newer search has already taken over the UI state.
                if (IsStillCurrentSearch()) StatusText = "Search cancelled.";
            }
            catch (Exception)
            {
                if (IsStillCurrentSearch()) StatusText = "Failed to restore search.";
            }
            finally
            {
                ReleaseCts(ref _searchCts, searchCts);
                completeTracking();
                if (IsStillCurrentSearch())
                {
                    IsSearching = false;
                    IsProgressVisible = false;
                }
            }
        }

        private async Task ExtractLevelsCoreAsync(IList<LevelItem> levels)
        {
            await LevelExtractionService.ExtractLevelsAsync(levels.ToList(), _viewService, lvl =>
            {
                _savedLevels.Add(lvl.Id);
                var existingItem = ResultsList.FirstOrDefault(x => x.Id == lvl.Id);
                if (existingItem != null) UpdateLevelSavedString(existingItem);
                UpdateLevelSavedString(lvl);
            });
            StatusText = "Batch extraction finished.";
        }

        private async Task ExtractLevelsAsync(IList<LevelItem> levels)
        {
            if (IsExtracting) return;
            IsExtracting = true;
            try
            {
                await ExtractLevelsCoreAsync(levels);
            }
            finally
            {
                IsExtracting = false;
            }
        }

        public async Task BatchDownloadAsync(UserItem selectedUser)
        {
            if (IsExtracting) return;
            if (_viewService.Confirm($"Are you sure you want to download all {selectedUser.TotalLevels} levels by {selectedUser.NpHandle}?\nThis may take a while.", "Confirm Batch Download"))
            {
                IsExtracting = true;

                // Track a cancellable token alongside the search CTS so the query can be aborted
                // by SaveState/RefreshDatabaseService instead of running untracked against
                // CancellationToken.None.
                var batchCts = ReplaceCts(ref _batchDownloadCts);
                var completeTracking = BeginDbTracking();
                var dbService = _dbService;
                try
                {
                    StatusText = $"Fetching levels for {selectedUser.NpHandle}...";
                    var creatorLevels = new List<LevelItem>();
                    var (savedIds, heartedIds, playlistLevelIds) = SnapshotLevelIdSets();
                    var token = batchCts.Token;
                    var progressReporter = new Progress<string>(status =>
                    {
                        if (!token.IsCancellationRequested) StatusText = status;
                    });

                    await Task.Run(async () =>
                    {
                        await foreach (var lvl in dbService.SearchLevelsAsync(selectedUser.NpHandle, true, false, 0, "All Genres", "All", savedIds, heartedIds, playlistLevelIds, new AdvancedSearchCriteria(), progressReporter, searchByCreator: true, token: token).ConfigureAwait(false))
                            creatorLevels.Add(lvl);
                    });

                    if (token.IsCancellationRequested) return;

                    var strictlyCreatorLevels = creatorLevels.Where(l => l.Creator != null && l.Creator.Equals(selectedUser.NpHandle, StringComparison.OrdinalIgnoreCase)).ToList();

                    if (!strictlyCreatorLevels.Any())
                    {
                        _viewService.Alert("Could not find any levels for this creator.", "Notice");
                        StatusText = "No levels found.";
                        return;
                    }

                    await ExtractLevelsCoreAsync(strictlyCreatorLevels);
                }
                catch (OperationCanceledException)
                {
                    // Aborted by SaveState/RefreshDatabaseService; exit silently.
                }
                finally
                {
                    ReleaseCts(ref _batchDownloadCts, batchCts);
                    completeTracking();
                    IsExtracting = false;
                }
            }
        }
    }
}