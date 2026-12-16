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

public class AdvancedSearchWindowViewModelTests
{
    private sealed class StubViewService : IViewService
    {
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
        public int ConfirmCount { get; private set; }
        public bool Confirm(string message, string title) { ConfirmCount++; return false; }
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
        public IProgressDialog ShowProgressWindow(string title) => throw new NotImplementedException();
        public string? OpenFileDialogResult { get; set; }
        public string? ShowOpenFileDialog(string filter, string title) => OpenFileDialogResult;
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => null;
        public string? ShowOpenFolderDialog(string title) => null;
        public string? ShowImageCropDialog(string imagePath) => null;
        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool currentLocked, bool currentSubLevel, bool currentShareable) => default;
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

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    public void Apply_ClearedOrInvalidMaxClearPercentage_DefaultsTo100WithoutActiveFilters(string input)
    {
        var vm = new AdvancedSearchWindowViewModel(new AdvancedSearchCriteria(), hasCommunityLabels: false, hasExtendedSlotProperties: false, new StubViewService());

        vm.MaxClearPercentage = input;

        AdvancedSearchCriteria? captured = null;
        vm.RequestClose = (criteria, shouldSearch) => captured = criteria;
        vm.ApplyCommand.Execute(null);

        Assert.NotNull(captured);
        // Regression: int.TryParse failed silently, evaluating to 0 and enabling
        // a <= 0% clear filter instead of the non-restrictive default of 100.
        Assert.Equal(100, captured!.MaxClearPercentage);
        Assert.False(captured.HasActiveFilters);
    }

    [Fact]
    public void Apply_ValidMaxClearPercentage_IsPreserved()
    {
        var vm = new AdvancedSearchWindowViewModel(new AdvancedSearchCriteria(), hasCommunityLabels: false, hasExtendedSlotProperties: false, new StubViewService());

        vm.MaxClearPercentage = "80";

        AdvancedSearchCriteria? captured = null;
        vm.RequestClose = (criteria, shouldSearch) => captured = criteria;
        vm.ApplyCommand.Execute(null);

        Assert.NotNull(captured);
        Assert.Equal(80, captured!.MaxClearPercentage);
        Assert.True(captured.HasActiveFilters);
    }

    [Fact]
    public void LoadPreset_ExtendedSlotAndLabelFlags_ClampedWithoutRepeatedPrompts()
    {
        string presetPath = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_PresetClamp_" + Guid.NewGuid().ToString("N") + ".lbppreset");
        try
        {
            var preset = new AdvancedSearchCriteria
            {
                RequireLocked = true,
                RequireSubLevel = true,
                RequireShareable = true,
                ExcludeLocked = true,
                ExcludeSubLevels = true,
                ExcludeShareable = true,
                LabelMatchMode = 0
            };
            var json = System.Text.Json.JsonSerializer.Serialize(preset,
                new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = LbpArchiveToolkit.Configuration.ConfigManager.ConfigJsonContext.Default });
            File.WriteAllText(presetPath, json);

            var stub = new StubViewService { OpenFileDialogResult = presetPath };
            var vm = new AdvancedSearchWindowViewModel(new AdvancedSearchCriteria(), hasCommunityLabels: false, hasExtendedSlotProperties: false, stub);

            vm.LoadPresetCommand.Execute(null);

            // Every unsupported extended-slot flag is clamped off and LabelMatchMode falls
            // back to Author Only without any setter firing the "database outdated" prompt.
            Assert.False(vm.RequireLocked);
            Assert.False(vm.RequireSubLevel);
            Assert.False(vm.RequireShareable);
            Assert.False(vm.ExcludeLocked);
            Assert.False(vm.ExcludeSubLevels);
            Assert.False(vm.ExcludeShareable);
            Assert.Equal(1, vm.LabelMatchMode);
            Assert.Equal(0, stub.ConfirmCount);
        }
        finally
        {
            try { File.Delete(presetPath); } catch { }
        }
    }

    [Fact]
    public void Constructor_ExtendedSlotAndLabelFlags_ClampedWithoutRepeatedPrompts()
    {
        var criteria = new AdvancedSearchCriteria
        {
            RequireLocked = true,
            RequireSubLevel = true,
            RequireShareable = true,
            ExcludeLocked = true,
            ExcludeSubLevels = true,
            ExcludeShareable = true,
            LabelMatchMode = 0
        };

        var stub = new StubViewService();
        var vm = new AdvancedSearchWindowViewModel(criteria, hasCommunityLabels: false, hasExtendedSlotProperties: false, stub);

        Assert.False(vm.RequireLocked);
        Assert.False(vm.RequireSubLevel);
        Assert.False(vm.RequireShareable);
        Assert.False(vm.ExcludeLocked);
        Assert.False(vm.ExcludeSubLevels);
        Assert.False(vm.ExcludeShareable);
        Assert.Equal(1, vm.LabelMatchMode);
        Assert.Equal(0, stub.ConfirmCount);
    }
}