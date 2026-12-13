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

            var eraseCmd = (AsyncRelayCommand)vm.EraseCommand;
            await eraseCmd.ExecuteAsync(null);

            Assert.Empty(viewService.Alerts);
            Assert.Equal("File is currently empty.", vm.LogText);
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
            await eraseCmd.ExecuteAsync(null);
            Assert.Equal(0, new FileInfo(crashLogPath).Length);
            Assert.Equal("File is currently empty.", vm.LogText);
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
