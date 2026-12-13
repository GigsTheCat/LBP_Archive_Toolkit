using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

public class ChildDialogModalityAndExtractionTests
{
    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private static Window CreateHiddenShownWindow(Window? owner = null)
    {
        var window = new Window
        {
            Owner = owner,
            Width = 0,
            Height = 0,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Opacity = 0,
            Left = -32000,
            Top = -32000
        };
        window.Show();
        return window;
    }

    private sealed class StubViewService : IViewService
    {
        public bool ConfirmResult { get; set; } = true;
        public string? SaveFileDialogResult { get; set; }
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
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => SaveFileDialogResult;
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

    private static LevelItem CreateTestLevel(long id = 1) => new()
    {
        Id = id,
        LevelName = $"Level {id}",
        Creator = "TestCreator",
        Game = "LBP1",
        Hash = "0123456789abcdef0123456789abcdef01234567",
        Description = "Test description",
        IconHash = ""
    };

    [Fact]
    public void ResolveOwnerWindow_ReturnsDeepestVisibleOwnedChild_WhenNoWindowIsActive()
    {
        RunOnStaThread(() =>
        {
            var main = CreateHiddenShownWindow();
            try
            {
                var child = CreateHiddenShownWindow(owner: main);
                var grandchild = CreateHiddenShownWindow(owner: child);

                var resolved = MainWindow.ResolveOwnerWindow(main, new[] { main, child, grandchild });
                Assert.Same(grandchild, resolved);

                grandchild.Close();
                resolved = MainWindow.ResolveOwnerWindow(main, new[] { main, child, grandchild });
                Assert.Same(child, resolved);

                child.Close();
                resolved = MainWindow.ResolveOwnerWindow(main, new[] { main, child, grandchild });
                Assert.Same(main, resolved);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [Fact]
    public void OwnerModalityScope_DisablesOnlyTargetChildOwner_AndRestoresPreviousState()
    {
        RunOnStaThread(() =>
        {
            var main = CreateHiddenShownWindow();
            try
            {
                main.IsEnabled = false; // simulates MainWindow disabled while modal child is open
                var child = CreateHiddenShownWindow(owner: main);
                Assert.True(child.IsEnabled);

                using (var scope = new MainWindow.OwnerModalityScope(child))
                {
                    Assert.False(child.IsEnabled);
                    Assert.False(main.IsEnabled);
                }

                Assert.True(child.IsEnabled);
                Assert.False(main.IsEnabled);

                // If owner was already disabled, Dispose should not re-enable it
                child.IsEnabled = false;
                using (var disabledScope = new MainWindow.OwnerModalityScope(child))
                {
                    Assert.False(child.IsEnabled);
                }
                Assert.False(child.IsEnabled);
            }
            finally
            {
                main.Close();
            }
        });
    }

    [Fact]
    public async Task HeartedLevelsViewModel_PreventsConcurrentExtractionAndRemoval()
    {
        var gate = new TaskCompletionSource();
        int extractCalls = 0;
        var viewService = new StubViewService();
        var level = CreateTestLevel();
        var selectedItems = new List<LevelItem> { level };

        var vm = new HeartedLevelsWindowViewModel(
            viewService,
            async (levels, vs, onSaved, customDir, track, suppress) =>
            {
                Interlocked.Increment(ref extractCalls);
                await gate.Task;
            });

        var extractCmd = (AsyncRelayCommand)vm.ExtractCommand;
        Assert.True(extractCmd.CanExecute(selectedItems));
        Assert.True(vm.RemoveCommand.CanExecute(selectedItems));

        Task first = extractCmd.ExecuteAsync(selectedItems);
        Assert.True(vm.IsExtracting);
        Assert.False(extractCmd.CanExecute(selectedItems));
        Assert.False(vm.RemoveCommand.CanExecute(selectedItems));

        await extractCmd.ExecuteAsync(selectedItems);
        Assert.Equal(1, extractCalls);

        gate.SetResult();
        await first;

        Assert.False(vm.IsExtracting);
        Assert.True(extractCmd.CanExecute(selectedItems));
        Assert.True(vm.RemoveCommand.CanExecute(selectedItems));
    }

    [Fact]
    public async Task PlaylistsViewModel_PreventsConcurrentExtractionAcrossAllCommands()
    {
        var gate = new TaskCompletionSource();
        int extractCalls = 0;
        var viewService = new StubViewService { ConfirmResult = true };
        var level = CreateTestLevel();
        var selectedItems = new List<LevelItem> { level };
        var playlist = new Playlist { Id = "p1", Name = "Test Playlist" };
        playlist.Levels.Add(level);

        var vm = new PlaylistsWindowViewModel(
            viewService,
            async (levels, vs, onSaved, customDir, track, suppress) =>
            {
                Interlocked.Increment(ref extractCalls);
                await gate.Task;
            });
        vm.Playlists.Add(playlist);
        vm.SelectedPlaylist = playlist;

        var downloadAllCmd = (AsyncRelayCommand)vm.DownloadAllCommand;
        var zipAllCmd = (AsyncRelayCommand)vm.ZipAllCommand;
        var extractLevelCmd = (AsyncRelayCommand)vm.ExtractLevelCommand;

        Assert.True(downloadAllCmd.CanExecute(null));
        Assert.True(zipAllCmd.CanExecute(null));
        Assert.True(extractLevelCmd.CanExecute(selectedItems));
        Assert.True(vm.RemoveLevelCommand.CanExecute(selectedItems));

        Task first = downloadAllCmd.ExecuteAsync(null);
        Assert.True(vm.IsExtracting);
        Assert.False(downloadAllCmd.CanExecute(null));
        Assert.False(zipAllCmd.CanExecute(null));
        Assert.False(extractLevelCmd.CanExecute(selectedItems));
        Assert.False(vm.RemoveLevelCommand.CanExecute(selectedItems));
        Assert.False(vm.DeleteCommand.CanExecute(null));
        Assert.False(vm.RenameCommand.CanExecute(null));

        // Attempt concurrent ZipAll and ExtractLevel while DownloadAll is active
        await zipAllCmd.ExecuteAsync(null);
        await extractLevelCmd.ExecuteAsync(selectedItems);
        Assert.Equal(1, extractCalls);

        gate.SetResult();
        await first;

        Assert.False(vm.IsExtracting);
        Assert.True(downloadAllCmd.CanExecute(null));
        Assert.True(zipAllCmd.CanExecute(null));
        Assert.True(extractLevelCmd.CanExecute(selectedItems));

        // Now verify ExtractLevel blocks DownloadAll and ZipAll while running
        gate = new TaskCompletionSource();
        Task second = extractLevelCmd.ExecuteAsync(selectedItems);
        Assert.True(vm.IsExtracting);
        Assert.False(downloadAllCmd.CanExecute(null));
        Assert.False(zipAllCmd.CanExecute(null));
        Assert.False(extractLevelCmd.CanExecute(selectedItems));

        await downloadAllCmd.ExecuteAsync(null);
        await zipAllCmd.ExecuteAsync(null);
        Assert.Equal(2, extractCalls);

        gate.SetResult();
        await second;

        Assert.False(vm.IsExtracting);
        Assert.True(downloadAllCmd.CanExecute(null));
        Assert.True(zipAllCmd.CanExecute(null));
        Assert.True(extractLevelCmd.CanExecute(selectedItems));
    }

    [Fact]
    public async Task PlaylistsViewModel_ResetsIsExtracting_WhenZipDialogCancelledOrConfirmDeclined()
    {
        var viewService = new StubViewService
        {
            ConfirmResult = false,
            SaveFileDialogResult = null
        };
        var level = CreateTestLevel();
        var playlist = new Playlist { Id = "p1", Name = "Test Playlist" };
        playlist.Levels.Add(level);

        var vm = new PlaylistsWindowViewModel(
            viewService,
            (levels, vs, onSaved, customDir, track, suppress) => Task.CompletedTask);
        vm.Playlists.Add(playlist);
        vm.SelectedPlaylist = playlist;

        var downloadAllCmd = (AsyncRelayCommand)vm.DownloadAllCommand;
        var zipAllCmd = (AsyncRelayCommand)vm.ZipAllCommand;

        await downloadAllCmd.ExecuteAsync(null);
        Assert.False(vm.IsExtracting);
        Assert.True(downloadAllCmd.CanExecute(null));

        await zipAllCmd.ExecuteAsync(null);
        Assert.False(vm.IsExtracting);
        Assert.True(zipAllCmd.CanExecute(null));
    }

    [Fact]
    public void ShowImageCropDialog_WithInvalidOrMissingImage_ShowsErrorOnOwnerAndReturnsNull()
    {
        RunOnStaThread(() =>
        {
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lbp_crop_test_{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(tempDir);
            string invalidImagePath = System.IO.Path.Combine(tempDir, "not_an_image.png");
            System.IO.File.WriteAllText(invalidImagePath, "not valid image content");
            string missingImagePath = System.IO.Path.Combine(tempDir, "missing.png");

            var owner = CreateHiddenShownWindow();
            try
            {
                foreach (string path in new[] { invalidImagePath, missingImagePath })
                {
                    Window? reportedOwner = null;
                    string? reportedMessage = null;
                    string? reportedTitle = null;

                    string? result = MainWindow.ShowImageCropDialog(
                        owner,
                        path,
                        showError: (errOwner, message, title) =>
                        {
                            reportedOwner = errOwner;
                            reportedMessage = message;
                            reportedTitle = title;
                        });

                    Assert.Null(result);
                    Assert.Same(owner, reportedOwner);
                    Assert.Equal("Error", reportedTitle);
                    Assert.StartsWith("Failed to load image for cropping:", reportedMessage);
                }
            }
            finally
            {
                owner.Close();
                if (System.IO.Directory.Exists(tempDir))
                {
                    System.IO.Directory.Delete(tempDir, true);
                }
            }
        });
    }
}
