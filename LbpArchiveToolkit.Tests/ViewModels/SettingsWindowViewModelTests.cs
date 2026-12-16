using System.Collections.Generic;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

// Reads global ConfigManager settings in its constructor, so it shares the non-parallel
// "ConfigManager" collection with other config-touching tests.
[Collection("ConfigManager")]
public class SettingsWindowViewModelTests
{
    private readonly bool _origForceLbp3;
    private readonly bool _origForceLbp3Ps4;

    public SettingsWindowViewModelTests()
    {
        _origForceLbp3 = ConfigManager.ForceLbp3Backups;
        _origForceLbp3Ps4 = ConfigManager.ForceLbp3Ps4Backups;
    }

    private static SettingsWindowViewModel CreateVm() => new(new StubViewService());

    [Fact]
    public void ForceLbp3Backups_Toggle_ClearsForceLbp3Ps4Backups()
    {
        var vm = CreateVm();

        vm.ForceLbp3Ps4Backups = true;
        Assert.True(vm.ForceLbp3Ps4Backups);

        vm.ForceLbp3Backups = true;
        Assert.True(vm.ForceLbp3Backups);
        Assert.False(vm.ForceLbp3Ps4Backups);
    }

    [Fact]
    public void ForceLbp3Ps4Backups_Toggle_ClearsForceLbp3Backups()
    {
        var vm = CreateVm();

        vm.ForceLbp3Backups = true;
        Assert.True(vm.ForceLbp3Backups);

        vm.ForceLbp3Ps4Backups = true;
        Assert.True(vm.ForceLbp3Ps4Backups);
        Assert.False(vm.ForceLbp3Backups);
    }

    [Fact]
    public void LoadConfigToUI_BothFlagsTrueInConfig_NormalizesToPs4Only()
    {
        // Legacy config with both flags enabled: PS4 wins (matches SaveDataBuilder precedence).
        ConfigManager.ForceLbp3Backups = true;
        ConfigManager.ForceLbp3Ps4Backups = true;
        try
        {
            var vm = CreateVm();
            Assert.True(vm.ForceLbp3Ps4Backups);
            Assert.False(vm.ForceLbp3Backups);
        }
        finally
        {
            ConfigManager.ForceLbp3Backups = _origForceLbp3;
            ConfigManager.ForceLbp3Ps4Backups = _origForceLbp3Ps4;
        }
    }

    private sealed class StubViewService : IViewService
    {
        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new System.NotImplementedException();
        public System.Net.Http.HttpClient HttpClient { get; } = new();
        public IReadOnlyDictionary<string, string> AvailableThemes => new Dictionary<string, string> { ["DefaultTheme"] = "Default Theme" };

        public void InitiateCreatorSearch(string npHandle) { }
        public void InitiateContributionsSearch(string npHandle) { }
        public void InitiateObjectsSearch(string npHandle) { }
        public System.Threading.Tasks.Task InitiateBatchDownloadAsync(UserItem user) => System.Threading.Tasks.Task.CompletedTask;
        public void ClearSavedLevels() { }
        public bool ShowInputDialog(string message, string title, string defaultText, out string inputText) { inputText = ""; return false; }
        public bool ShowMissingDatabaseDialog() => false;
        public void ApplyTheme(string themeName) { }
        public bool ShowSettingsDialog() => false;
        public (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties) => null;
        public void ShowToast(string message, string targetElementName) { }
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, System.Action<string> onCreatorClicked, System.Action<long> onLevelClicked) { }
        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, System.Action<long> onLevelClicked) { }
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked) { isChecked = false; return false; }
        public void Alert(string message, string title) { }
        public void OpenBackupManager() { }
        public void OpenHeartedLevels() { }
        public void OpenHeartedCreators() { }
        public void OpenPlaylists() { }
        public void ShowAddToPlaylistDialog(LevelItem level) { }
        public void OpenDownloads() { }
        public void OpenLogViewer() { }
        public void OpenAbout() { }
        public IProgressDialog ShowProgressWindow(string title) => throw new System.NotImplementedException();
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
        public System.Threading.Tasks.Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) => System.Threading.Tasks.Task.FromResult<(UserItem?, object?)>((null, null));
        public byte[] CreateIconFromImage(string filePath) => System.Array.Empty<byte>();
        public void SaveImageToFile(object image, string filePath) { }
        public void InvokeOnUIThread(System.Action action) => action();
        public System.Threading.Tasks.Task InvokeOnUIThreadAsync(System.Action action) { action(); return System.Threading.Tasks.Task.CompletedTask; }
    }
}