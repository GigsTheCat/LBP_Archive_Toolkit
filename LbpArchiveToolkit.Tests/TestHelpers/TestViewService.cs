using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;

namespace LbpArchiveToolkit.Tests.TestHelpers;

internal class TestViewService : IViewService
{
    private readonly object _alertLock = new();

    public List<string> Alerts { get; } = new();

    public virtual void Alert(string message, string title)
    {
        lock (_alertLock) Alerts.Add($"{title}: {message}");
    }

    public virtual bool ConfirmResult { get; set; } = true;

    public virtual bool Confirm(string message, string title) => ConfirmResult;

    public virtual HttpClient HttpClient { get; set; } = SharedHttpClientProvider.Instance;

    public virtual DatabaseService DatabaseService => throw new NotImplementedException();

    public virtual IReadOnlyDictionary<string, string> AvailableThemes { get; set; } = new Dictionary<string, string>();

    public virtual bool HasContributorsTable => false;

    public virtual bool HasObjectContributorsTable => false;

    public virtual void InvokeOnUIThread(Action action) => action();

    public virtual Task InvokeOnUIThreadAsync(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    public List<string> InitiateUserSearchCalls { get; } = new();

    public virtual void InitiateUserSearch(string npHandle) => InitiateUserSearchCalls.Add(npHandle);

    public virtual void InitiateCreatorSearch(string npHandle) { }

    public virtual void InitiateContributionsSearch(string npHandle) { }

    public virtual void InitiateObjectsSearch(string npHandle) { }

    public virtual Task InitiateBatchDownloadAsync(UserItem user) => Task.CompletedTask;

    public virtual void ClearSavedLevels() { }

    public virtual bool ShowInputDialog(string message, string title, string defaultText, out string inputText)
    {
        inputText = "";
        return false;
    }

    public virtual bool ShowMissingDatabaseDialog() => false;

    public virtual void ApplyTheme(string themeName) { }

    public virtual bool ShowSettingsDialog() => false;

    public virtual (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties) => null;

    public virtual void ShowToast(string message, string targetElementName) { }

    public virtual void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }

    public virtual void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<ObjectLineageItem> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }

    public virtual void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked) { }

    public virtual void ShowObjectUsagesDialog(List<ObjectLineageItem> levels, bool hasMoreThanLimit, string originLevelName, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }

    public virtual bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked)
    {
        isChecked = false;
        return false;
    }

    public virtual void OpenBackupManager() { }

    public virtual void OpenHeartedLevels() { }

    public virtual void OpenHeartedCreators() { }

    public virtual void OpenPlaylists() { }

    public virtual void ShowAddToPlaylistDialog(LevelItem level) { }

    public virtual void OpenDownloads() { }

    public virtual void OpenLogViewer() { }

    public virtual void OpenAbout() { }

    public virtual IProgressDialog ShowProgressWindow(string title) => throw new NotImplementedException();

    public virtual string? ShowOpenFileDialog(string filter, string title) => null;

    public virtual string? ShowOpenFileDialog(string filter, string title, string? initialDirectory) => ShowOpenFileDialog(filter, title);

    public virtual string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => null;

    public virtual string? ShowSaveFileDialog(string filter, string title, string defaultFileName, string? initialDirectory) => ShowSaveFileDialog(filter, title, defaultFileName);

    public virtual string? ShowOpenFolderDialog(string title) => null;

    public virtual string? ShowImageCropDialog(string imagePath) => null;

    public virtual (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable) => default;

    public virtual void ShowTextureViewerDialog(string backupPath, string levelName) { }

    public virtual void SetClipboardText(string text) { }

    public virtual void SetClipboardImage(object image) { }

    public virtual void OpenUrl(string url) { }

    public virtual void OpenDirectory(string path) { }

    public virtual object? LoadImage(string filePath) => null;

    public virtual (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true) => default;

    public virtual Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) => Task.FromResult<(UserItem?, object?)>((null, null));

    public virtual Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName, CancellationToken token) => LoadCreatorPreviewAsync(creatorName);

    public virtual byte[] CreateIconFromImage(string filePath) => Array.Empty<byte>();

    public virtual void SaveImageToFile(object image, string filePath) { }
}
