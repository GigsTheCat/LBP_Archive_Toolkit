using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

/// <summary>
/// Regression tests for the cross-level mix-up / NullReferenceException that occurred when
/// SelectedLevel changed between the pre- and post-await reads in ShowContributorsAsync,
/// ShowObjectUsagesAsync, and AddToPlaylistCommand. Each command must snapshot the selected
/// LevelItem (and the DatabaseService) before awaiting, and must not open a dialog for a
/// selection that was cleared or replaced while the async DB work was in flight.
///
/// Determinism: a GatedDatabaseService (a DatabaseService subclass swapped into the view model)
/// holds each query on a TaskCompletionSource until the test releases it, so the "mid-flight"
/// moment is controlled by the test rather than by sleeps or scheduling luck.
/// </summary>
public class SelectedLevelSnapshotRegressionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public SelectedLevelSnapshotRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_SnapshotTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_snapshot.db");
        CreateTestDatabase(_dbPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static void CreateTestDatabase(string dbPath)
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
            CREATE TABLE level_contributors (slot_id INTEGER, npHandle TEXT);
            CREATE TABLE object_contributors (slot_id INTEGER, npHandle TEXT);
            CREATE TABLE object_origins (slot_id INTEGER, origin_slot_id INTEGER, object_count INTEGER);
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, genre, shareable)
            VALUES (1, 'CreatorAlpha', 'Origin Level', 0, 1700000000, 'The origin description', 1, 1);
            INSERT INTO object_origins (slot_id, origin_slot_id, object_count) VALUES (2, 1, 5);
            """;
        cmd.ExecuteNonQuery();
    }

    private static async Task AwaitCompletion(Task task, int timeoutMs = 5000)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        Assert.Same(task, completed); // the command must not hang waiting on the test's gate
        await task;
    }

    private static LevelItem CreateLevel(long id, bool objectOrigin = false) => new()
    {
        Id = id,
        LevelName = $"Level {id}",
        Creator = $"Creator{id}",
        Game = "LBP1",
        Hash = null,
        Description = null,
        IconHash = "",
        IsObjectOrigin = objectOrigin
    };

    private static void SwapDatabaseService(MainWindowViewModel vm, DatabaseService replacement)
    {
        var field = typeof(MainWindowViewModel).GetField("_dbService", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(field);
        // Dispose the initially-created service so the test does not leak its connection manager.
        if (field!.GetValue(vm) is IDisposable original) original.Dispose();
        field.SetValue(vm, replacement);
    }

    [Fact]
    public async Task ShowContributorsAsync_SelectionClearedMidFlight_DoesNotThrowOrOpenDialog()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var level = CreateLevel(1);
        vm.SelectedLevel = level;
        var commandTask = ((AsyncRelayCommand)vm.ShowContributorsCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "GetContributorsAsync was never reached.");
        vm.SelectedLevel = null; // clear the selection while the fetch is in flight
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.Null(view.ContributorsDialogCalls);
    }

    [Fact]
    public async Task ShowContributorsAsync_SelectionSwitchedMidFlight_UsesSnapshotAndSuppressesDialog()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var original = CreateLevel(1);
        var other = CreateLevel(2);
        vm.SelectedLevel = original;
        var commandTask = ((AsyncRelayCommand)vm.ShowContributorsCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "GetContributorsAsync was never reached.");
        vm.SelectedLevel = other; // switch to a different level while the fetch is in flight
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        // Every DB call must use the snapshotted level's Id, never the switched-to level's.
        Assert.Equal(new[] { 1L, 1L, 1L }, gated.QueriedSlotIds);
        // The selection is no longer the snapshotted level, so no stale dialog may be shown.
        Assert.Null(view.ContributorsDialogCalls);
    }

    [Fact]
    public async Task ShowContributorsAsync_SameLevelSelectedThroughout_OpensDialogWithSnapshotData()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var level = CreateLevel(1);
        vm.SelectedLevel = level;
        var commandTask = ((AsyncRelayCommand)vm.ShowContributorsCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "GetContributorsAsync was never reached.");
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.NotNull(view.ContributorsDialogCalls);
        Assert.Equal("Creator1", view.ContributorsDialogCalls!.Value.creator);
    }

    [Fact]
    public async Task ShowObjectUsagesAsync_SelectionClearedMidFlight_DoesNotThrowOrOpenDialog()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var level = CreateLevel(1, objectOrigin: true);
        vm.SelectedLevel = level;
        var commandTask = ((AsyncRelayCommand)vm.ShowObjectUsagesCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "GetLevelsUsingObjectsFromAsync was never reached.");
        vm.SelectedLevel = null;
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.Null(view.ObjectUsagesDialogCalls);
    }

    [Fact]
    public async Task ShowObjectUsagesAsync_SelectionSwitchedMidFlight_UsesSnapshotAndSuppressesDialog()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var original = CreateLevel(1, objectOrigin: true);
        var other = CreateLevel(2, objectOrigin: true);
        vm.SelectedLevel = original;
        var commandTask = ((AsyncRelayCommand)vm.ShowObjectUsagesCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "GetLevelsUsingObjectsFromAsync was never reached.");
        vm.SelectedLevel = other;
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.Equal(new[] { 1L }, gated.QueriedSlotIds);
        Assert.Null(view.ObjectUsagesDialogCalls);
    }

    [Fact]
    public async Task ShowObjectUsagesAsync_SameLevelSelectedThroughout_OpensDialogWithSnapshotName()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var level = CreateLevel(7, objectOrigin: true);
        vm.SelectedLevel = level;
        var commandTask = ((AsyncRelayCommand)vm.ShowObjectUsagesCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "GetLevelsUsingObjectsFromAsync was never reached.");
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.NotNull(view.ObjectUsagesDialogCalls);
        Assert.Equal("Level 7", view.ObjectUsagesDialogCalls!.Value.originLevelName);
    }

    [Fact]
    public async Task AddToPlaylistCommand_SelectionClearedMidFetch_DoesNotOpenDialogOrAlert()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var level = CreateLevel(1); // Hash == null / Description == null forces the fetch path
        vm.SelectedLevel = level;
        var commandTask = ((AsyncRelayCommand)vm.AddToPlaylistCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "FetchLevelDetailsAsync was never reached.");
        vm.SelectedLevel = null;
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.Null(view.PlaylistDialogLevel);
    }

    [Fact]
    public async Task AddToPlaylistCommand_SelectionSwitchedMidFetch_UsesSnapshotAndSuppressesDialog()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var original = CreateLevel(1);
        // Fully-cached level (Hash/Description/IsObjectOrigin all set) so selecting it does not
        // kick off UpdateLevelDetailsAsync's own background FetchLevelDetailsAsync, which on a
        // loaded CI runner could otherwise land in FetchedDetailLevelIds after the 50 ms delay.
        var other = CreateLevel(2, objectOrigin: false);
        other.Hash = "";
        other.Description = "";
        vm.SelectedLevel = original;
        var commandTask = ((AsyncRelayCommand)vm.AddToPlaylistCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "FetchLevelDetailsAsync was never reached.");
        vm.SelectedLevel = other;
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.Equal(new[] { 1L }, gated.FetchedDetailLevelIds);
        Assert.Null(view.PlaylistDialogLevel);
    }

    [Fact]
    public async Task AddToPlaylistCommand_SameLevelSelectedThroughout_OpensDialogWithSnapshotLevel()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var level = CreateLevel(3);
        vm.SelectedLevel = level;
        var commandTask = ((AsyncRelayCommand)vm.AddToPlaylistCommand).ExecuteAsync(null);

        Assert.True(await gated.WaitStageReached(1), "FetchLevelDetailsAsync was never reached.");
        gated.ReleaseGate();

        await AwaitCompletion(commandTask);

        Assert.Empty(view.Alerts);
        Assert.Same(level, view.PlaylistDialogLevel);
    }

    [Theory]
    [InlineData(5, "🎁 OBJECT USAGES (5)")]
    [InlineData(501, "🎁 OBJECT USAGES (500+)")]
    [InlineData(0, "🎁 OBJECT USAGES")]
    public async Task ObjectUsagesButtonText_CachedLevel_ReflectsObjectUsageCount(int usageCount, string expected)
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);

        var level = CreateLevel(10, objectOrigin: usageCount > 0);
        level.Hash = "";
        level.Description = "";
        level.ObjectUsageCount = usageCount;
        vm.SelectedLevel = level;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (vm.ObjectUsagesButtonText != expected && sw.ElapsedMilliseconds < 3000)
            await Task.Delay(10);
        Assert.Equal(expected, vm.ObjectUsagesButtonText);

        vm.SelectedLevel = null;
        sw = System.Diagnostics.Stopwatch.StartNew();
        while (vm.ObjectUsagesButtonText != "🎁 OBJECT USAGES" && sw.ElapsedMilliseconds < 3000)
            await Task.Delay(10);
        Assert.Equal("🎁 OBJECT USAGES", vm.ObjectUsagesButtonText);
    }

    [Fact]
    public async Task UpdateLevelDetailsAsync_SelectionSwitchedMidFetch_DoesNotOverwriteButtonTextWithStaleCount()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var original = CreateLevel(1); // Hash/Description/IsObjectOrigin null: forces the fetch path
        original.ObjectUsageCount = 5; // stale value the in-flight fetch would have produced
        vm.SelectedLevel = original;
        Assert.True(await gated.WaitStageReached(1), "FetchLevelDetailsAsync was never reached.");

        var other = CreateLevel(2, objectOrigin: false);
        other.Hash = "";
        other.Description = "";
        other.ObjectUsageCount = 0;
        vm.SelectedLevel = other;
        Assert.Equal("🎁 OBJECT USAGES", vm.ObjectUsagesButtonText);

        gated.ReleaseGate();
        Assert.True(await gated.WaitFetchCompleted(), "Gated FetchLevelDetailsAsync never completed.");

        // The stale fetch must bail at the SelectedLevel guard instead of overwriting the
        // badge with the previous level's count.
        Assert.Equal("🎁 OBJECT USAGES", vm.ObjectUsagesButtonText);
    }

    [Fact]
    public async Task ShowObjectUsagesAsync_PassesCreatorAndLevelCallbacksToViewService()
    {
        var view = new RecordingViewService();
        using var vm = new MainWindowViewModel(view, _dbPath);
        var gated = new GatedDatabaseService(_dbPath);
        SwapDatabaseService(vm, gated);

        var level = CreateLevel(1, objectOrigin: true);
        vm.SelectedLevel = level;
        var commandTask = ((AsyncRelayCommand)vm.ShowObjectUsagesCommand).ExecuteAsync(null);
        Assert.True(await gated.WaitStageReached(1), "GetLevelsUsingObjectsLineageAsync was never reached.");
        gated.ReleaseGate();
        await AwaitCompletion(commandTask);

        Assert.NotNull(view.ObjectUsagesDialogCalls);
        var call = view.ObjectUsagesDialogCalls!.Value;
        Assert.False(call.hasMore);

        call.onCreatorClicked("CreatorAlpha");
        Assert.Equal("CreatorAlpha", vm.SearchText);

        call.onLevelClicked(42);
        Assert.Equal("42", vm.SearchText);
    }

    /// <summary>
    /// DatabaseService whose contributors/usages/details queries block on a gate the test
    /// controls, recording every queried slot id so cross-level mix-ups are observable.
    /// </summary>
    private sealed class GatedDatabaseService : DatabaseService
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<long> _queriedSlotIds = new();
        private readonly List<long> _fetchedDetailLevelIds = new();
        private int _stage;
        private int _fetchCompletions;

        public GatedDatabaseService(string dbPath) : base(dbPath) { }

        public IReadOnlyList<long> QueriedSlotIds { get { lock (_queriedSlotIds) return _queriedSlotIds.ToArray(); } }
        public IReadOnlyList<long> FetchedDetailLevelIds { get { lock (_fetchedDetailLevelIds) return _fetchedDetailLevelIds.ToArray(); } }

        public void ReleaseGate() => _gate.TrySetResult();

        public async Task<bool> WaitStageReached(int stage, int timeoutMs = 5000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref _stage) < stage)
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                await Task.Delay(10);
            }
            return true;
        }

        private async Task TrackQueryAsync(long slotId)
        {
            lock (_queriedSlotIds) _queriedSlotIds.Add(slotId);
            System.Threading.Interlocked.Increment(ref _stage);
            await _gate.Task;
        }

        private async Task TrackFetchAsync(long levelId)
        {
            lock (_fetchedDetailLevelIds) _fetchedDetailLevelIds.Add(levelId);
            System.Threading.Interlocked.Increment(ref _stage);
            await _gate.Task;
            System.Threading.Interlocked.Increment(ref _fetchCompletions);
        }

        public async Task<bool> WaitFetchCompleted(int expected = 1, int timeoutMs = 5000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref _fetchCompletions) < expected)
            {
                if (sw.ElapsedMilliseconds >= timeoutMs) return false;
                await Task.Delay(10);
            }
            return true;
        }

        public override async Task<List<string>> GetContributorsAsync(long slotId, System.Threading.CancellationToken token = default)
        {
            await TrackQueryAsync(slotId);
            return new List<string>();
        }

        public override async Task<List<string>> GetObjectContributorsAsync(long slotId, System.Threading.CancellationToken token = default)
        {
            await TrackQueryAsync(slotId);
            return new List<string>();
        }

        public override async Task<List<(long id, string name)>> GetObjectOriginsAsync(long slotId, System.Threading.CancellationToken token = default)
        {
            await TrackQueryAsync(slotId);
            return new List<(long, string)>();
        }

        public override async Task<List<(long id, string name)>> GetLevelsUsingObjectsFromAsync(long originSlotId, System.Threading.CancellationToken token = default)
        {
            await TrackQueryAsync(originSlotId);
            return new List<(long, string)>();
        }

        public override async Task<List<ObjectLineageItem>> GetObjectOriginLineageAsync(long slotId, System.Threading.CancellationToken token = default)
        {
            await TrackQueryAsync(slotId);
            return new List<ObjectLineageItem>();
        }

        public override async Task<(List<ObjectLineageItem> Items, bool HasMore)> GetLevelsUsingObjectsLineageAsync(long originSlotId, System.Threading.CancellationToken token = default)
        {
            await TrackQueryAsync(originSlotId);
            return (new List<ObjectLineageItem>(), false);
        }

        public override Task FetchLevelDetailsAsync(LevelItem level, System.Threading.CancellationToken token = default, bool includeObjectOrigin = false)
            => TrackFetchAsync(level.Id);
    }

    private readonly struct ContributorsCall
    {
        public readonly string creator;
        public readonly Action<string> onCreatorClicked;
        public readonly Action<long> onLevelClicked;
        public ContributorsCall(string creator, Action<string> onCreatorClicked, Action<long> onLevelClicked)
        {
            this.creator = creator;
            this.onCreatorClicked = onCreatorClicked;
            this.onLevelClicked = onLevelClicked;
        }
    }

    private readonly struct ObjectUsagesCall
    {
        public readonly string originLevelName;
        public readonly bool hasMore;
        public readonly Action<string> onCreatorClicked;
        public readonly Action<long> onLevelClicked;
        public ObjectUsagesCall(string originLevelName, bool hasMore, Action<string> onCreatorClicked, Action<long> onLevelClicked)
        {
            this.originLevelName = originLevelName;
            this.hasMore = hasMore;
            this.onCreatorClicked = onCreatorClicked;
            this.onLevelClicked = onLevelClicked;
        }
    }

    /// <summary>Minimal IViewService stub that records dialog invocations and alerts.</summary>
    private sealed class RecordingViewService : IViewService
    {
        public List<string> Alerts { get; } = new();
        public ContributorsCall? ContributorsDialogCalls { get; private set; }
        public ObjectUsagesCall? ObjectUsagesDialogCalls { get; private set; }
        public LevelItem? PlaylistDialogLevel { get; private set; }

        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new NotImplementedException();
        public System.Net.Http.HttpClient HttpClient { get; } = new();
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
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked)
            => ContributorsDialogCalls = new ContributorsCall(levelCreator, onCreatorClicked, onLevelClicked);
        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked)
            => ObjectUsagesDialogCalls = new ObjectUsagesCall(originLevelName, false, _ => { }, onLevelClicked);
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<ObjectLineageItem> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked)
            => ContributorsDialogCalls = new ContributorsCall(levelCreator, onCreatorClicked, onLevelClicked);
        public void ShowObjectUsagesDialog(List<ObjectLineageItem> levels, bool hasMoreThanLimit, string originLevelName, Action<string> onCreatorClicked, Action<long> onLevelClicked)
            => ObjectUsagesDialogCalls = new ObjectUsagesCall(originLevelName, hasMoreThanLimit, onCreatorClicked, onLevelClicked);
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked) { isChecked = false; return false; }
        public void Alert(string message, string title) => Alerts.Add($"{title}: {message}");
        public void OpenBackupManager() { }
        public void OpenHeartedLevels() { }
        public void OpenHeartedCreators() { }
        public void OpenPlaylists() { }
        public void ShowAddToPlaylistDialog(LevelItem level) => PlaylistDialogLevel = level;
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