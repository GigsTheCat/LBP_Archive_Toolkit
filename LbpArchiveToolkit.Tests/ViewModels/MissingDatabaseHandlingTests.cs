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
/// Regression test for the missing-database (dry.db) handling in SurpriseMeAsync: it must
/// share SearchAsync's behavior — invoke the missing-database dialog and report
/// "Search failed. Database missing." instead of falling into the generic
/// catch (Exception) and alerting "Database Error: Could not find 'dry.db'".
/// </summary>
// The tests mutate the global ConfigManager.DatabasePath, so join the non-parallel
// "ConfigManager" collection to avoid racing with other config-touching tests.
[Collection("ConfigManager")]
public class MissingDatabaseHandlingTests : IDisposable
{
    private readonly string _originalDatabasePath = ConfigManager.DatabasePath;
    private readonly List<UserItem> _originalHeartedCreators;
    private string _missingDbPath;

    public MissingDatabaseHandlingTests()
    {
        _originalHeartedCreators = new List<UserItem>(HeartedCreatorsManager.HeartedCreators);
        HeartedCreatorsManager.HeartedCreators.Clear();

        // A path guaranteed not to exist: no dry.db is ever created at this location.
        _missingDbPath = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_MissingDb_" + Guid.NewGuid().ToString("N") + ".db");
        ConfigManager.DatabasePath = _missingDbPath;
    }

    public void Dispose()
    {
        ConfigManager.DatabasePath = _originalDatabasePath;
        HeartedCreatorsManager.HeartedCreators.Clear();
        HeartedCreatorsManager.HeartedCreators.AddRange(_originalHeartedCreators);
        SqliteConnection.ClearAllPools();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Condition was not met within the timeout.");
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task SurpriseMe_WithMissingDatabase_ShowsDialogAndStatusInsteadOfErrorAlert()
    {
        var viewService = new StubViewService();
        using var vm = new MainWindowViewModel(viewService, _missingDbPath);

        vm.SearchText = "";
        vm.SearchTypeIndex = 0;

        await ((AsyncRelayCommand)vm.SurpriseMeCommand).ExecuteAsync(null);
        await WaitUntilAsync(() => !vm.IsSearching);

        Assert.Equal(1, viewService.MissingDatabaseDialogCalls);
        Assert.Equal("Search failed. Database missing.", vm.StatusText);
        Assert.DoesNotContain(viewService.Alerts, a => a.StartsWith("Error: Database Error"));
    }

    [Fact]
    public async Task Search_WithMissingDatabase_ShowsDialogAndStatusInsteadOfErrorAlert()
    {
        // Mirrors the SurpriseMe behavior so both entry points stay consistent.
        var viewService = new StubViewService();
        using var vm = new MainWindowViewModel(viewService, _missingDbPath);

        vm.SearchText = "Test";
        vm.SearchTypeIndex = 0;
        vm.LimitIndex = 0;

        await ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        await WaitUntilAsync(() => !vm.IsSearching);

        Assert.Equal(1, viewService.MissingDatabaseDialogCalls);
        Assert.Equal("Search failed. Database missing.", vm.StatusText);
        Assert.DoesNotContain(viewService.Alerts, a => a.StartsWith("Error: Database Error"));
    }

    private sealed class StubViewService : IViewService
    {
        public List<string> Alerts { get; } = new();
        public int MissingDatabaseDialogCalls { get; private set; }
        public int SettingsDialogCalls { get; private set; }

        public bool MissingDatabaseDialogResult { get; set; } = false;
        public bool SettingsDialogResult { get; set; } = false;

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
        public bool ShowMissingDatabaseDialog() { MissingDatabaseDialogCalls++; return MissingDatabaseDialogResult; }
        public void ApplyTheme(string themeName) { }
        public bool ShowSettingsDialog() { SettingsDialogCalls++; return SettingsDialogResult; }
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