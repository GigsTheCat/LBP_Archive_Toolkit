using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

public class LogViewerAndLogManagerTests
{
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

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"lbp_log_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task LogQueueProcessor_AfterExternalTruncation_DoesNotWriteLeadingNulBytes()
    {
        string tempDir = CreateTempDir();
        string logPath = Path.Combine(tempDir, "debug_log.txt");

        try
        {
            await using (var processor = new LogManager.LogQueueProcessor(logPath))
            {
                processor.Enqueue("first log entry\n");
                await processor.FlushAsync();

                // Simulate another handle truncating debug_log.txt with FileMode.Create
                using (var truncateFs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                {
                }

                processor.Enqueue("after external truncate\n");
                await processor.FlushAsync();
            }

            byte[] bytes = await File.ReadAllBytesAsync(logPath);
            Assert.DoesNotContain((byte)0, bytes);
            string content = Encoding.UTF8.GetString(bytes);
            Assert.Equal("after external truncate\n", content.TrimStart('\uFEFF'));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task LogQueueProcessor_ClearAsync_TruncatesAndRewindsWithoutLeadingNulBytes()
    {
        string tempDir = CreateTempDir();
        string logPath = Path.Combine(tempDir, "debug_log.txt");

        try
        {
            await using (var processor = new LogManager.LogQueueProcessor(logPath))
            {
                processor.Enqueue("entry before clear\n");
                await processor.ClearAsync();
                Assert.Equal(0, new FileInfo(logPath).Length);

                processor.Enqueue("entry after clear\n");
                await processor.FlushAsync();
            }

            byte[] bytes = await File.ReadAllBytesAsync(logPath);
            Assert.DoesNotContain((byte)0, bytes);
            string content = Encoding.UTF8.GetString(bytes);
            Assert.Equal("entry after clear\n", content.TrimStart('\uFEFF'));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task LogViewerWindowViewModel_EraseDebugLog_ClearsViaLogManagerAndPreventsNulPadding()
    {
        string tempDir = CreateTempDir();
        string debugLogPath = Path.Combine(tempDir, "debug_log.txt");
        string crashLogPath = Path.Combine(tempDir, "crash_log.txt");

        try
        {
            await using var processor = new LogManager.LogQueueProcessor(debugLogPath);
            processor.Enqueue("initial error message\n");
            await processor.FlushAsync();

            var viewService = new StubViewService { ConfirmResult = true };
            var vm = new LogViewerWindowViewModel(viewService, tempDir, processor.ClearAsync);

            // Wait for the constructor's initial load before erasing so the test is deterministic.
            await vm.CurrentLoadTask;
            Assert.Contains("initial error message", vm.LogText);
            Assert.True(vm.CopyCommand.CanExecute(null));

            var eraseCmd = (AsyncRelayCommand)vm.EraseCommand;
            await eraseCmd.ExecuteAsync(null);

            Assert.Empty(viewService.Alerts);
            Assert.Equal("File is currently empty.", vm.LogText);
            Assert.False(vm.CopyCommand.CanExecute(null));
            Assert.Equal(0, new FileInfo(debugLogPath).Length);

            processor.Enqueue("post-erase error message\n");
            await processor.FlushAsync();

            byte[] bytes;
            using (var readFs = new FileStream(debugLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bytes = new byte[readFs.Length];
                await readFs.ReadExactlyAsync(bytes);
            }
            Assert.DoesNotContain((byte)0, bytes);
            string content = Encoding.UTF8.GetString(bytes);
            Assert.Equal("post-erase error message\n", content.TrimStart('\uFEFF'));

            // Verify crash log erase still truncates crash_log.txt directly
            await File.WriteAllTextAsync(crashLogPath, "fatal crash");
            vm.SelectedLogIndex = 1;
            await vm.CurrentLoadTask;
            Assert.Equal("fatal crash", vm.LogText);
            Assert.True(vm.CopyCommand.CanExecute(null));
            await eraseCmd.ExecuteAsync(null);
            Assert.Equal(0, new FileInfo(crashLogPath).Length);
            Assert.Equal("File is currently empty.", vm.LogText);
            Assert.False(vm.CopyCommand.CanExecute(null));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task LogQueueProcessor_DisposeAsync_FlushesQueuedMessages()
    {
        string tempDir = CreateTempDir();
        string logPath = Path.Combine(tempDir, "debug_log.txt");

        try
        {
            await using (var processor = new LogManager.LogQueueProcessor(logPath))
            {
                processor.Enqueue("queued one\n");
                processor.Enqueue("queued two\n");
                // No FlushAsync: DisposeAsync must still drain the channel.
            }

            string content = await File.ReadAllTextAsync(logPath);
            Assert.Contains("queued one\n", content);
            Assert.Contains("queued two\n", content);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task LogViewerWindowViewModel_EraseWhileInitialLoadPending_DoesNotRestorePreEraseText()
    {
        string tempDir = CreateTempDir();
        string debugLogPath = Path.Combine(tempDir, "debug_log.txt");
        LogViewerWindowViewModel? vm = null;

        try
        {
            await File.WriteAllTextAsync(debugLogPath, "pre-erase contents");

            var viewService = new StubViewService { ConfirmResult = true };
            vm = new LogViewerWindowViewModel(viewService, tempDir);

            var eraseCmd = (AsyncRelayCommand)vm.EraseCommand;
            // Erase immediately; do NOT await the constructor's load first. The superseded
            // load must be cancelled and prevented from overwriting LogText afterwards.
            await eraseCmd.ExecuteAsync(null);

            await vm.CurrentLoadTask;
            // Wait for the superseded constructor load to fully exit before temp dir cleanup.
            await vm.WaitForAllLoadsAsync();

            Assert.Equal("File is currently empty.", vm.LogText);
            Assert.Equal(0, new FileInfo(debugLogPath).Length);
            Assert.False(vm.CopyCommand.CanExecute(null));
        }
        finally
        {
            // Ensure no background file read can still hold handles when the temp dir is deleted.
            if (vm != null)
            {
                await vm.WaitForAllLoadsAsync();
            }
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task LogViewerWindowViewModel_RapidSelectionSwitch_DoesNotDisplayStaleLog()
    {
        string tempDir = CreateTempDir();
        LogViewerWindowViewModel? vm = null;

        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "debug_log.txt"), "debug contents");
            await File.WriteAllTextAsync(Path.Combine(tempDir, "crash_log.txt"), "crash contents");

            var viewService = new StubViewService();
            vm = new LogViewerWindowViewModel(viewService, tempDir);

            // Switch selections rapidly; superseded loads must not overwrite the final result.
            vm.SelectedLogIndex = 1;
            vm.SelectedLogIndex = 0;
            vm.SelectedLogIndex = 1;
            vm.SelectedLogIndex = 0;

            await vm.CurrentLoadTask;
            // Wait for all superseded loads to fully exit instead of an arbitrary delay.
            await vm.WaitForAllLoadsAsync();

            Assert.Equal("debug contents", vm.LogText);
            Assert.True(vm.CopyCommand.CanExecute(null));
        }
        finally
        {
            // Ensure no background file read can still hold handles when the temp dir is deleted.
            if (vm != null)
            {
                await vm.WaitForAllLoadsAsync();
            }
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task LogViewerWindowViewModel_CopyCommand_DisabledForPlaceholderAndErrorStates()
    {
        string tempDir = CreateTempDir();

        try
        {
            // Missing file: placeholder status, Copy disabled.
            var viewService = new StubViewService();
            var vm = new LogViewerWindowViewModel(viewService, tempDir);
            await vm.CurrentLoadTask;

            Assert.Equal("No entries have been recorded yet.", vm.LogText);
            Assert.False(vm.HasLogContent);
            Assert.False(vm.CopyCommand.CanExecute(null));
            vm.Cleanup();

            // Empty file: placeholder status, Copy disabled.
            await File.WriteAllTextAsync(Path.Combine(tempDir, "debug_log.txt"), "");
            var vm2 = new LogViewerWindowViewModel(viewService, tempDir);
            await vm2.CurrentLoadTask;

            Assert.Equal("File is currently empty.", vm2.LogText);
            Assert.False(vm2.CopyCommand.CanExecute(null));

            // With real content, Copy is enabled.
            await File.WriteAllTextAsync(Path.Combine(tempDir, "debug_log.txt"), "real log lines");
            var vm3 = new LogViewerWindowViewModel(viewService, tempDir);
            await vm3.CurrentLoadTask;

            Assert.Equal("real log lines", vm3.LogText);
            Assert.True(vm3.CopyCommand.CanExecute(null));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }
}
