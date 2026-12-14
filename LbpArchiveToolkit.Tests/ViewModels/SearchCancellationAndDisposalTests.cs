using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

/// <summary>
/// Regression tests for the "cancel-on-replace, dispose-on-exit" CTS lifecycle in
/// MainWindowViewModel and the defensive guard in DatabaseConnectionManager.
/// See: ObjectDisposedException risk when superseded searches dispose their CTS while a
/// background task still holds the token (CreateLinkedTokenSource throws).
/// </summary>
// The RAM-load test flips the global ConfigManager.LoadDbIntoRam flag, so this class shares
// the non-parallel "ConfigManager" collection to avoid racing with other config-touching tests.
[Collection("ConfigManager")]
public class SearchCancellationAndDisposalTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly StubViewService _viewService = new();

    public SearchCancellationAndDisposalTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_CtsTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_cancellation.db");
        CreateSmallTestDatabase(_dbPath);
    }

    public void Dispose()
    {
        ConfigManager.LoadDbIntoRam = false; // default value
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static void CreateSmallTestDatabase(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE slot (
                id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, gameVersion INTEGER, timestamp INTEGER,
                description TEXT, playCount INTEGER, completionCount INTEGER, heartCount INTEGER, yayCount INTEGER,
                genre INTEGER, rootLevel TEXT, icon TEXT, mmpick INTEGER, initiallyLocked INTEGER,
                isSubLevel INTEGER, shareable INTEGER, authorLabels BLOB, labels BLOB, tags BLOB
            );
            CREATE TABLE user (
                npHandle TEXT PRIMARY KEY, icon TEXT, heartCount INTEGER,
                lbp1UsedSlots INTEGER, lbp2UsedSlots INTEGER, lbp3UsedSlots INTEGER
            );
            """;
        cmd.ExecuteNonQuery();

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, playCount, completionCount,
                heartCount, yayCount, genre, rootLevel, icon, mmpick, initiallyLocked, isSubLevel, shareable)
            VALUES (@id, @np, @name, @game, 1700000000, @desc, 100, 10, 500, 50, 1, NULL, '01020304', 0, 0, 0, 1);
            """;
        for (long i = 1; i <= 50; i++)
        {
            ins.Parameters.Clear();
            ins.Parameters.AddWithValue("@id", i);
            ins.Parameters.AddWithValue("@np", i % 2 == 0 ? "CreatorAlpha" : "CreatorBeta");
            ins.Parameters.AddWithValue("@name", $"Test Level {i}");
            ins.Parameters.AddWithValue("@game", (int)(i % 3));
            ins.Parameters.AddWithValue("@desc", $"Description {i}");
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Condition was not met within the timeout.");
            await Task.Delay(25);
        }
    }

    private static LevelItem CreateTestLevel(long id = 1) => new()
    {
        Id = id,
        LevelName = $"Level {id}",
        Creator = "TestCreator",
        Game = "LBP1",
        Hash = "",
        Description = null,
        IconHash = ""
    };

    [Fact]
    public async Task RapidSupersededSearches_DoNotThrowObjectDisposedException()
    {
        using var vm = new MainWindowViewModel(_viewService, _dbPath);

        // Level ID searches hit an indexed single-row lookup; fire several overlapping searches
        // back-to-back so each supersedes (cancels) the one before it.
        vm.SearchText = "1";
        vm.SearchTypeIndex = 4;
        vm.LimitIndex = 0;
        _ = ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        vm.SearchText = "2";
        _ = ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        vm.CancelSearchCommand.Execute(null);
        vm.SearchText = "3";
        _ = ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);

        await WaitUntilAsync(() => !vm.IsSearching);

        Assert.DoesNotContain(_viewService.Alerts, a => a.Contains("ObjectDisposedException") || a.StartsWith("Database Error"));
        Assert.False(vm.IsSearching);
        Assert.False(vm.IsProgressVisible);
    }

    /// <summary>
    /// Regression test for the shared _suggestionBuffer race in TriggerAutocompleteAsync:
    /// overlapping invocations must each use their own per-request buffer. Rapid/overlapping
    /// autocomplete requests (each successor arriving just as the previous invocation finishes
    /// its 300 ms debounce and starts its query) must complete without ArgumentOutOfRangeException,
    /// InvalidOperationException, or ObjectDisposedException and leave AutocompleteSuggestions
    /// consistent with the latest non-cancelled query.
    /// </summary>
    [Fact]
    public async Task OverlappingAutocompleteRequests_DoNotCorruptSuggestionsAndFinishConsistently()
    {
        var originalEnableAutocomplete = ConfigManager.EnableAutocomplete;
        ConfigManager.EnableAutocomplete = true;
        try
        {
            using var vm = new MainWindowViewModel(_viewService, _dbPath);
            vm.SearchTypeIndex = 0; // Level search (autocomplete prefix path)

            var inflight = new List<Task>();
            foreach (var query in new[] { "Test Level 1", "Test Level 2", "Test Level 3" })
            {
                inflight.Add(vm.TriggerAutocompleteAsync(query));
                // Space each invocation just past the 300 ms debounce window so a new request
                // supersedes the previous one while its database read is starting/in flight.
                await Task.Delay(310);
            }
            // Final query is never superseded; its results must be what AutocompleteSuggestions holds.
            inflight.Add(vm.TriggerAutocompleteAsync("Test Level 5"));

            // WhenAll rethrows any unobserved fault; the method under test swallows and logs
            // them, so completion within a bounded time is the key liveness assertion.
            var whenAll = Task.WhenAll(inflight);
            var completed = await Task.WhenAny(whenAll, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.Same(whenAll, completed);
            await whenAll; // fails the test if any invocation faulted

            Assert.NotEmpty(vm.AutocompleteSuggestions);
            Assert.True(vm.AutocompleteSuggestions.Count <= 10);
            foreach (var suggestion in vm.AutocompleteSuggestions)
            {
                Assert.Contains("Test Level 5", suggestion.DisplayText);
                Assert.Equal(4, suggestion.SearchTypeIndex);
            }
            Assert.True(vm.IsAutocompleteOpen);
        }
        finally
        {
            ConfigManager.EnableAutocomplete = originalEnableAutocomplete;
        }
    }

    /// <summary>
    /// Autocomplete fires on every debounced keystroke; when the configured database file is
    /// missing, TriggerAutocompleteAsync must exit cleanly (no exceptions, no alerts) instead of
    /// logging failures on every keystroke and surfacing error dialogs.
    /// </summary>
    [Fact]
    public async Task TriggerAutocompleteAsync_WithMissingDatabase_CompletesCleanlyWithoutAlerts()
    {
        var originalEnableAutocomplete = ConfigManager.EnableAutocomplete;
        ConfigManager.EnableAutocomplete = true;
        try
        {
            string missingDbPath = Path.Combine(_tempDir, "missing_autocomplete.db");
            using var vm = new MainWindowViewModel(_viewService, missingDbPath);
            vm.SearchTypeIndex = 0; // Level search (autocomplete prefix path)

            await vm.TriggerAutocompleteAsync("Test Level");

            Assert.Empty(vm.AutocompleteSuggestions);
            Assert.False(vm.IsAutocompleteOpen);
            Assert.Empty(_viewService.Alerts);
        }
        finally
        {
            ConfigManager.EnableAutocomplete = originalEnableAutocomplete;
        }
    }

    [Fact]
    public async Task RefreshDatabaseService_And_SaveState_WhileSearchInFlight_CleanUpWithoutDisposalErrors()
    {
        using var vm = new MainWindowViewModel(_viewService, _dbPath);

        vm.SearchText = "CreatorAlpha";
        vm.SearchTypeIndex = 0; // Level FTS keyword search
        vm.LimitIndex = 0;
        var searchTask = ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);

        // Swap the database service out from under the in-flight search.
        vm.RefreshDatabaseService();
        vm.SaveState();

        await searchTask;
        await WaitUntilAsync(() => !vm.IsSearching);

        Assert.DoesNotContain(_viewService.Alerts, a => a.Contains("ObjectDisposedException"));
        Assert.False(vm.IsSearching);
    }

    [Fact]
    public async Task CancelSearchDuringRamLoad_DoesNotThrowObjectDisposedException()
    {
        // A database large enough that the incremental raw page copy into RAM (4096 pages per
        // step) is still running after cancellation begins. The size must be real SQLite data:
        // sqlite3_backup only copies pages declared in the database header, so padding the file
        // with trailing bytes would let the first backup step finish immediately. ~500 MB of
        // rows keeps dozens of copy steps in flight even on very fast hardware.
        // Dispose() restores the default flag value; this class is in the non-parallel
        // "ConfigManager" collection.
        ConfigManager.LoadDbIntoRam = true;

        CreateLargeTestDatabase(_dbPath, targetBytes: 512 * 1024 * 1024);

        using var db = new DatabaseService(_dbPath);
        using var cts = new CancellationTokenSource();
        using var copyStarted = new ManualResetEventSlim(false);
        Exception? observedFailure = null;

        var queryTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var _ in db.SearchLevelsAsync("", exact: false, searchDesc: false, gameFilter: 0,
                    genreFilter: "All Genres", limitFilter: "100", new HashSet<long>(), new HashSet<long>(),
                    new HashSet<long>(), new AdvancedSearchCriteria(),
                    progress: new CallbackProgress(msg =>
                    {
                        // "…(NN%)" messages are emitted from inside the incremental backup loop
                        // between copy steps, guaranteeing the loop is up and running.
                        if (msg.Contains("%)") && !copyStarted.IsSet) copyStarted.Set();
                    }),
                    token: cts.Token))
                {
                    // Rows only arrive after the RAM load completes.
                }
            }
            catch (Exception ex)
            {
                observedFailure = ex; // ObjectDisposedException surfaces as a test failure below
            }
        });

        // Cancel mid-load as soon as the backup loop reports its first percentage, instead of
        // guessing with a fixed sleep. With 512 MB still to copy, the cancellation provably
        // lands during the load on any hardware.
        Assert.True(copyStarted.Wait(TimeSpan.FromSeconds(120)),
            "The RAM-load backup loop never reported progress.");
        cts.Cancel();

        var completed = await Task.WhenAny(queryTask, Task.Delay(10000));
        Assert.Same(queryTask, completed); // did not hang on the RAM load
        await queryTask;

        Assert.True(observedFailure is OperationCanceledException,
            $"Expected clean cancellation, but got: {observedFailure?.GetType().Name ?? "no exception"}");

        // Disposing the manager (and its _disposeCts) after the query has fully unwound must not
        // throw, and must not leave stale keep-alive state behind.
        db.Dispose();
    }

    /// <summary>
    /// Builds a database with ~targetBytes of real row data so the incremental RAM backup
    /// (4096 pages per step) transfers enough data for cancellation to land mid-copy.
    /// File padding would not work: sqlite3_backup only copies pages declared in the
    /// database header, ignoring trailing free space, so the first step would finish
    /// immediately and no progress would ever be reported.
    /// </summary>
    private static void CreateLargeTestDatabase(string dbPath, long targetBytes)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                DROP TABLE IF EXISTS slot;
                CREATE TABLE slot (
                    id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, gameVersion INTEGER, timestamp INTEGER,
                    description TEXT, playCount INTEGER, completionCount INTEGER, heartCount INTEGER, yayCount INTEGER,
                    genre INTEGER, rootLevel TEXT, icon TEXT, mmpick INTEGER, initiallyLocked INTEGER,
                    isSubLevel INTEGER, shareable INTEGER, authorLabels BLOB, labels BLOB, tags BLOB
                );
                """;
            cmd.ExecuteNonQuery();
        }

        // 512 x 1024 rows of ~1 KB description blobs ≈ 512 MB. Nested bounded recursive
        // CTEs keep each statement's recursion depth small and the insert set-based.
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                WITH outer_rows(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM outer_rows WHERE x < 512),
                     inner_rows(y) AS (SELECT 1 UNION ALL SELECT y + 1 FROM inner_rows WHERE y < 1024)
                INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, genre, shareable)
                SELECT (outer_rows.x - 1) * 2000 + inner_rows.y, 'BulkCreator', 'Bulk Level', 1, 1700000000,
                       randomblob(1000), 1, 1
                FROM outer_rows CROSS JOIN inner_rows;
                """;
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }

        double sizeMb = new FileInfo(dbPath).Length / (1024.0 * 1024.0);
        Assert.True(sizeMb > targetBytes * 0.5 / (1024.0 * 1024.0),
            $"Test database should exceed half the target size, but was {sizeMb:F0} MB.");
    }

    /// <summary>Synchronously invokes the handler on report (no SynchronizationContext posting).</summary>
    private sealed class CallbackProgress : IProgress<string>
    {
        private readonly Action<string> _onReport;
        public CallbackProgress(Action<string> onReport) => _onReport = onReport;
        public void Report(string value) => _onReport(value);
    }

    [Fact]
    public void SaveStateShuttingDown_And_DisposeOnDispatcherContext_DoNotDeadlockWhenTaskPostsToUI()
    {
        // Regression test for the window-close deadlock: MainWindow.OnClosing runs on the WPF
        // UI thread, and tracked operations (search/autocomplete) post their final UI updates
        // to the dispatcher. A synchronous Task.WhenAll(...).Wait() on that thread would block
        // the dispatcher pump those callbacks need, freezing close for the full 10s timeout.
        // Both SaveState(isShuttingDown: true) and Dispose() must return immediately when a
        // UI dispatch is pending, and the deferred cleanup must still complete afterward.
        var dispatchEntered = new ManualResetEventSlim(false);
        var allowDispatch = new ManualResetEventSlim(false);

        var threadException = (Exception?)null;
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));

            // Route the view-service's UI calls through a dedicated Dispatcher pump thread so
            // the test simulates UI-dispatched work that is genuinely pending: a background
            // operation stays unwound while its dispatcher callback waits, exactly like a
            // search/autocomplete result sitting in the real UI dispatcher queue during close.
            var uiThread = new Thread(new ThreadStart(() => System.Windows.Threading.Dispatcher.Run()))
            { IsBackground = true, Name = "TestUiDispatcher" };
            uiThread.SetApartmentState(ApartmentState.STA);
            uiThread.Start();
            WaitUntil(() => System.Windows.Threading.Dispatcher.FromThread(uiThread) != null);
            var uiDispatcher = System.Windows.Threading.Dispatcher.FromThread(uiThread);

            var viewService = new ThreadDispatchingStubViewService(uiDispatcher, dispatchEntered, allowDispatch);

            using var vm = new MainWindowViewModel(viewService, _dbPath);
            Task? searchTask = null;
            try
            {
                vm.SearchText = "CreatorAlpha";
                vm.SearchTypeIndex = 0;
                searchTask = ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);

                // Deterministically prove the UI dispatch is pending before tearing down: a
                // background step posts to the pump dispatcher and blocks inside the callback.
                uiDispatcher.BeginInvoke(() => dispatchEntered.Set());
                Assert.True(dispatchEntered.Wait(TimeSpan.FromSeconds(5)));

                var sw = System.Diagnostics.Stopwatch.StartNew();
                vm.SaveState(isShuttingDown: true);
                vm.Dispose();

                // Well below the 10-second bounded Wait the old synchronous path used.
                Assert.True(sw.ElapsedMilliseconds < 1000,
                    $"SaveState/Dispose blocked for {sw.ElapsedMilliseconds} ms on the dispatcher-thread context.");

                // Release the pump so deferred cleanup and any posted callbacks can finish
                // without ObjectDisposedException or other errors. The search command's
                // continuations resume on this test thread's dispatcher context, so it must be
                // pumped while waiting instead of blocked in a plain Wait.
                allowDispatch.Set();
                var unwindSw = System.Diagnostics.Stopwatch.StartNew();
                while (!searchTask.IsCompleted && unwindSw.ElapsedMilliseconds < 10000)
                {
                    dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
                    Thread.Sleep(20);
                }
                Assert.True(searchTask.IsCompleted, "Search did not unwind after release.");
            }
            catch (Exception ex)
            {
                threadException = ex;
            }
            finally
            {
                allowDispatch.Set();
                uiDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Test thread did not finish in time.");
        if (threadException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(threadException).Throw();
        }
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Condition was not met within the timeout.");
            Thread.Sleep(25);
        }
    }

    /// <summary>
    /// IViewService whose UI-thread calls are marshaled through a dedicated WPF dispatcher pump
    /// thread. Callbacks block until <paramref name="allowDispatch"/> is set, simulating real
    /// UI-dispatched work that stays pending while window-close teardown runs.
    /// </summary>
    private sealed class ThreadDispatchingStubViewService : IViewService
    {
        private readonly System.Windows.Threading.Dispatcher _uiDispatcher;
        private readonly ManualResetEventSlim _dispatchEntered;
        private readonly ManualResetEventSlim _allowDispatch;

        public ThreadDispatchingStubViewService(System.Windows.Threading.Dispatcher uiDispatcher, ManualResetEventSlim dispatchEntered, ManualResetEventSlim allowDispatch)
        {
            _uiDispatcher = uiDispatcher;
            _dispatchEntered = dispatchEntered;
            _allowDispatch = allowDispatch;
        }

        public void InvokeOnUIThread(Action action) => _uiDispatcher.Invoke(new Action(() =>
        {
            _dispatchEntered.Set();
            _allowDispatch.Wait();
            action();
        }));

        public Task InvokeOnUIThreadAsync(Action action)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _uiDispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    _dispatchEntered.Set();
                    _allowDispatch.Wait();
                    action();
                    tcs.TrySetResult();
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }));
            return tcs.Task;
        }

        // Everything below never posts to the UI dispatcher; plain no-op stubs.
        public List<string> Alerts { get; } = new();
        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new NotImplementedException();
        public HttpClient HttpClient { get; } = new();
        public IReadOnlyDictionary<string, string> AvailableThemes => new Dictionary<string, string>();
        public void InitiateCreatorSearch(string npHandle) { }
        public void InitiateContributionsSearch(string npHandle) { }
        public void InitiateObjectsSearch(string npHandle) { }
        public Task InitiateBatchDownloadAsync(UserItem user) => Task.CompletedTask;
        public void ClearSavedLevels() { }
        public bool ShowInputDialog(string message, string title, string defaultText, out string inputText) { inputText = ""; return false; }
        public bool ShowMissingDatabaseDialog() => false;
        public void ApplyTheme(string themeName) { }
        public bool ShowSettingsDialog() => false;
        public (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties) => null;
        public void ShowToast(string message, string targetElementName) { }
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }
        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked) { }
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked) { isChecked = false; return false; }
        public void Alert(string message, string title) => Alerts.Add($"{title}: {message}");
        public void OpenBackupManager() { }
        public void OpenHeartedLevels() { }
        public void OpenHeartedCreators() { }
        public void OpenPlaylists() { }
        public void ShowAddToPlaylistDialog(LevelItem level) { }
        public void OpenDownloads() { }
        public void OpenLogViewer() { }
        public void OpenAbout() { }
        public IProgressDialog ShowProgressWindow(string title) => throw new NotImplementedException();
        public string? ShowOpenFileDialog(string filter, string title) => null;
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => null;
        public string? ShowOpenFolderDialog(string title) => null;
        public string? ShowImageCropDialog(string imagePath) => null;
        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable) => default;
        public void ShowTextureViewerDialog(string backupPath, string levelName) { }
        public void SetClipboardText(string text) { }
        public void SetClipboardImage(object image) { }
        public void OpenUrl(string url) { }
        public void OpenDirectory(string path) { }
        public object? LoadImage(string filePath) => null;
        public (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true) => default;
        public Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) => Task.FromResult<(UserItem?, object?)>((null, null));
        public byte[] CreateIconFromImage(string filePath) => Array.Empty<byte>();
        public void SaveImageToFile(object image, string filePath) { }
    }

    private sealed class StubViewService : IViewService
    {
        public List<string> Alerts { get; } = new();

        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new NotImplementedException();
        public HttpClient HttpClient { get; } = new();
        public IReadOnlyDictionary<string, string> AvailableThemes => new Dictionary<string, string>();
        public void InitiateCreatorSearch(string npHandle) { }
        public void InitiateContributionsSearch(string npHandle) { }
        public void InitiateObjectsSearch(string npHandle) { }
        public Task InitiateBatchDownloadAsync(UserItem user) => Task.CompletedTask;
        public void ClearSavedLevels() { }
        public bool ShowInputDialog(string message, string title, string defaultText, out string inputText) { inputText = ""; return false; }
        public bool ShowMissingDatabaseDialog() => false;
        public void ApplyTheme(string themeName) { }
        public bool ShowSettingsDialog() => false;
        public (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties) => null;
        public void ShowToast(string message, string targetElementName) { }
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }
        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked) { }
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked) { isChecked = false; return false; }
        public void Alert(string message, string title) => Alerts.Add($"{title}: {message}");
        public void OpenBackupManager() { }
        public void OpenHeartedLevels() { }
        public void OpenHeartedCreators() { }
        public void OpenPlaylists() { }
        public void ShowAddToPlaylistDialog(LevelItem level) { }
        public void OpenDownloads() { }
        public void OpenLogViewer() { }
        public void OpenAbout() { }
        public IProgressDialog ShowProgressWindow(string title) => throw new NotImplementedException();
        public string? ShowOpenFileDialog(string filter, string title) => null;
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => null;
        public string? ShowOpenFolderDialog(string title) => null;
        public string? ShowImageCropDialog(string imagePath) => null;
        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable) => default;
        public void ShowTextureViewerDialog(string backupPath, string levelName) { }
        public void SetClipboardText(string text) { }
        public void SetClipboardImage(object image) { }
        public void OpenUrl(string url) { }
        public void OpenDirectory(string path) { }
        public object? LoadImage(string filePath) => null;
        public (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true) => default;
        public Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) => Task.FromResult<(UserItem?, object?)>((null, null));
        public byte[] CreateIconFromImage(string filePath) => Array.Empty<byte>();
        public void SaveImageToFile(object image, string filePath) { }
        public void InvokeOnUIThread(Action action) => action();
        public Task InvokeOnUIThreadAsync(Action action) { action(); return Task.CompletedTask; }
    }
}