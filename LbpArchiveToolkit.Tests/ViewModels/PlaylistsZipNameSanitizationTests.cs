using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

/// <summary>
/// Regression tests for the ZIP default file name in ExecuteZipAllAsync: the playlist name
/// must be sanitized so characters invalid in Windows file names (':', '/', '\\', '*', '?',
/// '"', '&lt;', '&gt;', '|') cannot break the save dialog.
/// </summary>
public class PlaylistsZipNameSanitizationTests
{
    [Theory]
    [InlineData("Best: LBP/Levels*", "Best_ LBP_Levels_")]
    [InlineData("   ", "Playlist")]
    [InlineData("..", "Playlist")]
    [InlineData(".", "Playlist")]
    [InlineData("", "Playlist")]
    [InlineData(null, "Playlist")]
    [InlineData("My Playlist", "My Playlist")]
    [InlineData("Trailing dots...", "Trailing dots")]
    [InlineData("foo . .", "foo")]
    public void SanitizeFileName_ReplacesInvalidCharsAndFallsBack(string? input, string expected)
    {
        Assert.Equal(expected, PlaylistsWindowViewModel.SanitizeFileName(input));
    }

    [Fact]
    public async Task ExecuteZipAllAsync_WithInvalidCharsInName_PassesSanitizedDefaultFileName()
    {
        var viewService = new StubViewService { SaveFileDialogResult = null };
        var level = new LevelItem
        {
            Id = 1, LevelName = "Level 1", Creator = "TestCreator", Game = "LBP1", Hash = "", Description = null, IconHash = ""
        };
        var playlist = new Playlist { Id = "p1", Name = "Best: LBP/Levels*" };
        playlist.Levels.Add(level);

        var vm = new PlaylistsWindowViewModel(viewService, (levels, vs, onSaved, customDir, track, suppress) => Task.CompletedTask);
        vm.Playlists.Add(playlist);
        vm.SelectedPlaylist = playlist;

        await ((AsyncRelayCommand)vm.ZipAllCommand).ExecuteAsync(null);

        Assert.NotNull(viewService.LastSaveFileDialogDefaultFileName);
        Assert.Equal("Best_ LBP_Levels_.zip", viewService.LastSaveFileDialogDefaultFileName);
    }

    private sealed class StubViewService : IViewService
    {
        public List<string> Alerts { get; } = new();
        public string? SaveFileDialogResult { get; set; }
        public string? LastSaveFileDialogDefaultFileName { get; private set; }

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
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName)
        {
            LastSaveFileDialogDefaultFileName = defaultFileName;
            return SaveFileDialogResult;
        }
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