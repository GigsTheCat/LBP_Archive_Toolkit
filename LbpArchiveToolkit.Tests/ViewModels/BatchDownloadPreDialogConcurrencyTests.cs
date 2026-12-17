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
/// Regression tests for the BatchDownloadAsync pre-dialog concurrency window: while the batch
/// download is in its DB query phase (before ProgressWindow opens and OwnerModalityScope disables
/// the window), search/navigation/settings commands must stay disabled, programmatic search
/// entry points must no-op, and the batch Progress&lt;string&gt; reporter must not overwrite
/// StatusText after cancellation.
/// </summary>
[Collection("ConfigManager")]
public class BatchDownloadPreDialogConcurrencyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly bool _originalEnableAutocomplete;

    public BatchDownloadPreDialogConcurrencyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_BatchPreDialog_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_batch.db");
        JsonFileHelper.BaseFolderOverride = _tempDir;
        CreateSmallTestDatabase(_dbPath);
        // Deterministic: never let the SearchText setter trigger autocomplete work.
        _originalEnableAutocomplete = ConfigManager.EnableAutocomplete;
        ConfigManager.EnableAutocomplete = false;
    }

    public void Dispose()
    {
        ConfigManager.EnableAutocomplete = _originalEnableAutocomplete;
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
        for (long i = 1; i <= 5; i++)
        {
            ins.Parameters.Clear();
            ins.Parameters.AddWithValue("@id", i);
            ins.Parameters.AddWithValue("@np", "CreatorAlpha");
            ins.Parameters.AddWithValue("@name", $"Test Level {i}");
            ins.Parameters.AddWithValue("@game", 1);
            ins.Parameters.AddWithValue("@desc", $"Description {i}");
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private static void SwapDatabaseService(MainWindowViewModel vm, DatabaseService replacement)
    {
        var field = typeof(MainWindowViewModel).GetField("_dbService", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field);
        if (field!.GetValue(vm) is IDisposable original) original.Dispose();
        field.SetValue(vm, replacement);
    }

    /// <summary>
    /// DatabaseService whose SearchLevelsAsync blocks on a test-controlled gate and captures the
    /// IProgress so the test can post progress updates deterministically.
    /// </summary>
    private sealed class GatedLevelSearchDatabaseService : DatabaseService
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedLevelSearchDatabaseService(string dbPath) : base(dbPath) { }

        public ManualResetEventSlim SearchEntered { get; } = new(false);
        public IProgress<string>? CapturedProgress { get; private set; }

        public void ReleaseGate() => _gate.TrySetResult();

        public override async IAsyncEnumerable<LevelItem> SearchLevelsAsync(
            string keyword,
            bool exact,
            bool searchDesc,
            int gameFilter,
            string? genreFilter,
            string? limitFilter,
            HashSet<long> savedLevels,
            HashSet<long> heartedLevels,
            HashSet<long> playlistLevels,
            AdvancedSearchCriteria advanced,
            IProgress<string>? progress = null,
            bool searchContributions = false,
            bool searchObjects = false,
            bool searchById = false,
            bool searchByHash = false,
            bool randomSingle = false,
            bool searchByCreator = false,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
        {
            CapturedProgress = progress;
            SearchEntered.Set();
            await _gate.Task.ConfigureAwait(false);
            // If the batch download was cancelled while gated, produce no results.
            if (!token.IsCancellationRequested)
            {
                yield return new LevelItem { Id = 1, LevelName = "Gated Level", Creator = keyword, Game = "LBP1", Description = null, IconHash = "" };
            }
        }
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

    [Fact]
    public async Task BatchDownloadAsync_PreDialogWindow_DisablesSearchNavigationAndSettingsCommands()
    {
        var viewService = new StubViewService { ConfirmResult = true };
        using var vm = new MainWindowViewModel(viewService, _dbPath);

        // Prime the back-navigation history with two real level-ID searches so BackCommand's
        // CanExecute is driven solely by the IsExtracting gate during the batch window.
        vm.SearchTypeIndex = 4;
        vm.SearchText = "1";
        await ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        vm.SearchText = "2";
        await ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        Assert.True(vm.BackCommand.CanExecute(null));
        Assert.True(vm.SearchCommand.CanExecute(null));

        var gated = new GatedLevelSearchDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var user = new UserItem { NpHandle = "BatchCreator" };
        var batchTask = vm.BatchDownloadAsync(user);

        Assert.True(gated.SearchEntered.Wait(5000), "SearchLevelsAsync was never entered.");
        Assert.True(vm.IsExtracting);
        Assert.False(vm.IsNotExtracting);

        // Commands that start searches, alter search history, open dialogs, or swap the DB
        // service must all be disabled during the pre-dialog window.
        Assert.False(vm.SearchCommand.CanExecute(null));
        Assert.False(vm.SurpriseMeCommand.CanExecute(null));
        Assert.False(vm.AutocompleteSelectedCommand.CanExecute(null));
        Assert.False(vm.BackCommand.CanExecute(null));
        Assert.False(vm.ForwardCommand.CanExecute(null));
        Assert.False(vm.OpenSettingsCommand.CanExecute(null));

        // Executing a disabled command must not start a concurrent search.
        await ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        vm.InitiateUserSearch("SomeoneElse");
        Assert.Equal("2", vm.SearchText);

        // A progress report posted before cancellation updates StatusText.
        Assert.NotNull(gated.CapturedProgress);
        gated.CapturedProgress!.Report("pre-cancel status");
        await WaitUntilAsync(() => vm.StatusText == "pre-cancel status");

        // Cancelling via SaveState must make later progress reports no-ops.
        vm.SaveState();
        gated.CapturedProgress.Report("post-cancel status");
        await Task.Delay(300); // give Progress a window to (not) deliver the cancelled report
        Assert.Equal("pre-cancel status", vm.StatusText);
        Assert.True(vm.IsExtracting); // still true until the batch task unwinds

        gated.ReleaseGate();
        await batchTask;

        Assert.False(vm.IsExtracting);
        Assert.True(vm.IsNotExtracting);
        Assert.True(vm.SearchCommand.CanExecute(null));
        Assert.True(vm.SurpriseMeCommand.CanExecute(null));
        Assert.True(vm.AutocompleteSelectedCommand.CanExecute(null));
        Assert.True(vm.BackCommand.CanExecute(null));
        Assert.True(vm.OpenSettingsCommand.CanExecute(null));
        // The cancelled progress report must not have overwritten StatusText.
        Assert.Equal("pre-cancel status", vm.StatusText);
        Assert.Empty(viewService.Alerts);

        vm.SaveState(isShuttingDown: true);
    }

    private sealed class StubViewService : IViewService
    {
        public bool ConfirmResult { get; set; } = true;
        public List<string> Alerts { get; } = new();

        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new NotImplementedException();
        public HttpClient HttpClient => SharedHttpClientProvider.Instance;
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
        public bool Confirm(string message, string title) => ConfirmResult;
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