using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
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
/// Regression tests for search-history corruption when navigating Back/Forward during (or right
/// after cancelling) a slow search. The fix makes SearchAsync/SurpriseMeAsync assign
/// _currentSearch to the new search UP FRONT (at the moment the outgoing search is pushed to
/// _searchHistory), and disables Back/Forward while a search is in flight.
/// </summary>
// Shares the non-parallel "ConfigManager" collection: tests touch ConfigManager/JsonFileHelper
// static state (SaveState writes to the temp folder override) and the global heart managers.
[Collection("ConfigManager")]
public class SearchHistoryNavigationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly StubViewService _viewService = new();
    private readonly List<LevelItem> _originalHeartedLevels;
    private readonly List<UserItem> _originalHeartedCreators;

    public SearchHistoryNavigationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_HistNavTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_history_nav.db");
        _originalHeartedLevels = new List<LevelItem>(HeartedLevelsManager.HeartedLevels);
        _originalHeartedCreators = new List<UserItem>(HeartedCreatorsManager.HeartedCreators);
        HeartedLevelsManager.HeartedLevels.Clear();
        HeartedCreatorsManager.HeartedCreators.Clear();
        JsonFileHelper.BaseFolderOverride = _tempDir;
        CreateSmallTestDatabase(_dbPath);
    }

    public void Dispose()
    {
        HeartedLevelsManager.HeartedLevels.Clear();
        HeartedLevelsManager.HeartedLevels.AddRange(_originalHeartedLevels);
        HeartedCreatorsManager.HeartedCreators.Clear();
        HeartedCreatorsManager.HeartedCreators.AddRange(_originalHeartedCreators);
        JsonFileHelper.BaseFolderOverride = null;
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

    private static List<SearchState> GetHistory(MainWindowViewModel vm, string fieldName)
    {
        var field = typeof(MainWindowViewModel).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        return (List<SearchState>)field!.GetValue(vm)!;
    }

    private static void SwapDatabaseService(MainWindowViewModel vm, DatabaseService replacement)
    {
        var field = typeof(MainWindowViewModel).GetField("_dbService", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        // Dispose the initially-created service so the test does not leak its connection manager.
        if (field!.GetValue(vm) is IDisposable original) original.Dispose();
        field.SetValue(vm, replacement);
    }

    /// <summary>
    /// DatabaseService whose SearchUsersAsync blocks on a test-controlled gate (releasing it lets
    /// the query observe whatever cancellation state the token is in, mirroring how a real slow
    /// query unwinds after CancelSearchCommand) and counts creator searches it served.
    /// </summary>
    private sealed class GatedUserSearchDatabaseService : DatabaseService
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedUserSearchDatabaseService(string dbPath) : base(dbPath) { }

        public string? LastUserSearchKeyword { get; private set; }
        public CancellationToken LastSearchToken { get; private set; }
        public int UserQueryCount { get; private set; }
        public bool QueryStarted => LastUserSearchKeyword != null;

        public void ReleaseGate() => _gate.TrySetResult();

        public async Task<bool> WaitQueryStarted(int timeoutMs = 5000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (LastUserSearchKeyword == null)
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                await Task.Delay(10);
            }
            return true;
        }

        public override async Task<List<UserItem>> SearchUsersAsync(string keyword, bool exact, string? limitFilter, bool randomSingle = false, CancellationToken token = default)
        {
            LastUserSearchKeyword = keyword;
            LastSearchToken = token;
            UserQueryCount++;
            await _gate.Task;
            token.ThrowIfCancellationRequested();
            return new List<UserItem>();
        }
    }

    /// <summary>
    /// Runs Search A (an indexed Level ID lookup on the real temp database) so the test starts
    /// with _currentSearch == Search A, SearchTypeIndex == 4, and an empty history.
    /// </summary>
    private static MainWindowViewModel RunSearchA(MainWindowViewModel vm)
    {
        vm.SearchText = "1";
        vm.SearchTypeIndex = 4;
        vm.LimitIndex = 0;
        vm.SearchCommand.Execute(null);
        return vm;
    }

    [Fact]
    public async Task MidSearch_BackAndForward_AreDisabled_AndDirectExecutionDoesNotDisturbSearchB()
    {
        using var vm = new MainWindowViewModel(_viewService, _dbPath);

        RunSearchA(vm);
        await WaitUntilAsync(() => !vm.IsSearching);
        Assert.NotNull(vm.SelectedLevel);

        // Search A is the first search: nothing to go back to, nothing forwarded yet.
        Assert.Empty(GetHistory(vm, "_searchHistory"));
        Assert.Empty(GetHistory(vm, "_forwardHistory"));
        Assert.False(vm.BackCommand.CanExecute(null));
        Assert.False(vm.ForwardCommand.CanExecute(null));

        // Swap in the gated service and start Search B (a creator search that blocks).
        var gateDb = new GatedUserSearchDatabaseService(_dbPath);
        SwapDatabaseService(vm, gateDb);

        vm.SearchTypeIndex = 1;
        vm.SearchText = "CreatorAlpha";
        Task searchB = ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        Assert.True(await gateDb.WaitQueryStarted());

        // Search B is in flight: Search A was already pushed and _currentSearch points at B,
        // so Back/Forward are disabled and the forward stack is empty.
        Assert.True(vm.IsSearching);
        Assert.False(vm.BackCommand.CanExecute(null));
        Assert.False(vm.ForwardCommand.CanExecute(null));
        Assert.Single(GetHistory(vm, "_searchHistory"));
        Assert.Empty(GetHistory(vm, "_forwardHistory"));

        // Direct invocation while B is in flight must be ignored (guard in NavigateBack /
        // NavigateForward) and must not interrupt or mark Search B.
        vm.BackCommand.Execute(null);
        vm.ForwardCommand.Execute(null);
        Assert.True(vm.IsSearching);
        Assert.False(gateDb.LastSearchToken.IsCancellationRequested);
        Assert.Single(GetHistory(vm, "_searchHistory"));
        Assert.Empty(GetHistory(vm, "_forwardHistory"));

        // Release the gate and let Search B complete normally.
        gateDb.ReleaseGate();
        await searchB;
        await WaitUntilAsync(() => !vm.IsSearching);

        // Navigation is available again and the single history entry is Search A.
        Assert.True(vm.BackCommand.CanExecute(null));
        Assert.False(vm.ForwardCommand.CanExecute(null));
    }

    [Fact]
    public async Task CancelSearchB_ThenBackAndForward_DoNotDuplicateActiveState()
    {
        using var vm = new MainWindowViewModel(_viewService, _dbPath);

        RunSearchA(vm);
        await WaitUntilAsync(() => !vm.IsSearching);
        Assert.NotNull(vm.SelectedLevel);

        var gateDb = new GatedUserSearchDatabaseService(_dbPath);
        SwapDatabaseService(vm, gateDb);

        vm.SearchTypeIndex = 1;
        vm.SearchText = "CreatorAlpha";
        Task searchB = ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        Assert.True(await gateDb.WaitQueryStarted());

        // Cancel Search B: the gate release wakes the query, which unwinds via
        // OperationCanceledException, and IsSearching returns to false.
        vm.CancelSearchCommand.Execute(null);
        gateDb.ReleaseGate();
        await searchB;
        await WaitUntilAsync(() => !vm.IsSearching);

        // The old bug: Back pushed the still-active Search B onto the forward stack while also
        // (attempting to) restore Search A, leaving B both active and forward-reachable. With
        // the upfront _currentSearch assignment, Back simply pushes B once.
        Assert.True(vm.BackCommand.CanExecute(null));
        vm.BackCommand.Execute(null);
        await WaitUntilAsync(() => !vm.IsSearching && vm.SearchText == "1");

        // Search A is restored as the active search.
        Assert.Equal("1", vm.SearchText);
        Assert.Equal(4, vm.SearchTypeIndex);
        Assert.NotNull(vm.SelectedLevel);
        // History emptied and forward stack holds exactly the cancelled Search B.
        Assert.Empty(GetHistory(vm, "_searchHistory"));
        var forward = GetHistory(vm, "_forwardHistory");
        Assert.Single(forward);
        Assert.Equal("CreatorAlpha", forward[0].SearchText);
        Assert.False(vm.BackCommand.CanExecute(null));
        Assert.True(vm.ForwardCommand.CanExecute(null));

        // Forward must restore Search B itself (not a duplicate of Search A). Capture the
        // query count first — the restore fires the creator query asynchronously.
        var queriesBefore = gateDb.UserQueryCount;
        vm.ForwardCommand.Execute(null);
        await WaitUntilAsync(() => !vm.IsSearching && gateDb.UserQueryCount > queriesBefore);

        Assert.Equal("CreatorAlpha", vm.SearchText);
        Assert.Equal(1, vm.SearchTypeIndex);
        Assert.False(vm.ForwardCommand.CanExecute(null));
        Assert.True(vm.BackCommand.CanExecute(null));
    }

    private sealed class StubViewService : IViewService
    {
        public List<string> Alerts { get; } = new();

        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new NotImplementedException();
        public HttpClient HttpClient => _defaultHttpClient;
        private readonly HttpClient _defaultHttpClient = new();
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