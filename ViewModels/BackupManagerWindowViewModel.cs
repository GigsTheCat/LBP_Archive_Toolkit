using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class BackupItemViewModel : ViewModelBase
    {
        public string? FolderName { get; set; }
        
        public string? LevelName { get; set => SetProperty(ref field, value); }
        public string? Description { get; set => SetProperty(ref field, value); }
        
        public string? Creator { get; set; }
        public string? Game { get; set; }
        public string? FullPath { get; set; }
        public string? IconPath { get; set; }
        public string? DateSaved { get; set; }

        public bool? IsLocked { get; set => SetProperty(ref field, value); }
        public bool? IsSubLevel { get; set => SetProperty(ref field, value); }
        public bool? IsShareable { get; set => SetProperty(ref field, value); }
    }

    public class BackupManagerWindowViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private string _backupDir;
        private bool _isBusy;

        public BulkObservableCollection<BackupItemViewModel> BackupList { get; } = new();

        public BackupItemViewModel? SelectedBackup
        {
            get;
            set { if (SetProperty(ref field, value)) { _ = RunSafeAsync(UpdateSelectionDetailsAsync, "BackupManagerWindowViewModel.UpdateSelectionDetailsAsync"); InvalidateCommands(); } }
        }

        public void InvalidateCommands()
        {
            (ViewTexturesCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (EditCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (DeleteCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (MoveCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ChangeDirCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
        }

        public string StatusText { get; set => SetProperty(ref field, value); } = "Ready.";
        public string LevelTitle { get; set => SetProperty(ref field, value); } = "";
        public string LevelDescription { get; set => SetProperty(ref field, value); } = "";
        public object? IconSource { get; set => SetProperty(ref field, value); }
        public bool IsIconLockVisible { get; set => SetProperty(ref field, value); }
        public double IconScale { get; set => SetProperty(ref field, value); } = 1.0;
        public string IconStatusText { get; set => SetProperty(ref field, value); } = "Select a backup\nto view details";

        private CancellationTokenSource? _sltCts;
        private bool _isCleanedUp;

        public ICommand ViewTexturesCommand { get; }
        public ICommand EditCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand MoveCommand { get; }
        public ICommand ChangeDirCommand { get; }

        public BackupManagerWindowViewModel(IViewService viewService) : base(viewService)
        {
            _viewService = viewService;
            _backupDir = ConfigManager.BackupDirectory;

            ViewTexturesCommand = new RelayCommand(ExecuteViewTextures, CanExecuteEdit);
            EditCommand = new AsyncRelayCommand(ExecuteEditAsync, CanExecuteEdit, ex => _viewService.Alert($"Failed to update backup:\n{ex.Message}", "Error"));
            DeleteCommand = new AsyncRelayCommand(ExecuteDeleteAsync, CanExecuteMultipleAction, ex => _viewService.Alert($"Failed to delete backup(s):\n{ex.Message}", "Error"));
            MoveCommand = new AsyncRelayCommand(ExecuteMoveAsync, CanExecuteMultipleAction, ex => _viewService.Alert($"Failed to move backup(s):\n{ex.Message}", "Error"));
            ChangeDirCommand = new RelayCommand(ExecuteChangeDir, _ => !_isBusy);

            _ = RunSafeAsync(LoadBackupsAsync, "BackupManagerWindowViewModel.LoadBackupsAsync", showErrorAlert: true);
        }

        private bool CanExecuteEdit(object? parameter) => !_isBusy && parameter is IList items && items.Count == 1;
        private bool CanExecuteMultipleAction(object? parameter) => !_isBusy && parameter is IList items && items.Count > 0;

        private async Task LoadBackupsAsync()
        {
            if (_isBusy) return;

            BackupList.Clear();
            SelectedBackup = null;

            _isBusy = true;
            InvalidateCommands();

            try
            {
                if (!Directory.Exists(_backupDir))
                {
                    StatusText = "Backup directory not found.";
                    return;
                }

                StatusText = "Scanning backups...";

                var backups = await Task.Run(() =>
                {
                    return Directory.EnumerateDirectories(_backupDir)
                        .AsParallel()
                        .Where(folderPath =>
                        {
                            string folderName = Path.GetFileName(folderPath);
                            return folderName.Contains("LEVEL", StringComparison.OrdinalIgnoreCase) ||
                                   folderName.Contains("ADVLBP", StringComparison.OrdinalIgnoreCase);
                        })
                        .Select(folderPath => ParseBackupFolder(folderPath, Path.GetFileName(folderPath)))
                        .OrderByDescending(b => b.DateSaved)
                        .ToList();
                });

                if (_isCleanedUp) return;

                BackupList.AddRange(backups);

                StatusText = $"Found {BackupList.Count} local level backups.";

                if (BackupList.Any()) SelectedBackup = BackupList[0];
            }
            finally
            {
                _isBusy = false;
                InvalidateCommands();
            }
        }

        // Same PS3/PS4 detection used by Far4Archive.ReadSaveArchive and SaveDataBuilder.UpdateLevelInfo,
        // so icon path resolution stays consistent with where edits actually write the icon.
        private static bool IsPs4Backup(string folderPath) =>
            File.Exists(Path.Combine(folderPath, "L0")) ||
            File.Exists(Path.Combine(folderPath, "sce_sys", "param.sfo"));

        // Resolved by platform type rather than file existence: SaveDataBuilder.UpdateLevelInfo always
        // writes the edited icon to this location, even when the file does not exist yet.
        private static string GetBackupIconPath(string folderPath) =>
            IsPs4Backup(folderPath)
                ? Path.Combine(folderPath, "sce_sys", "icon0.png")
                : Path.Combine(folderPath, "ICON0.PNG");

        private BackupItemViewModel ParseBackupFolder(string folderPath, string folderName)
        {
            bool isPs4 = IsPs4Backup(folderPath);

            string sfoPath = isPs4
                ? Path.Combine(folderPath, "sce_sys", "param.sfo")
                : Path.Combine(folderPath, "PARAM.SFO");
            if (!File.Exists(sfoPath))
                sfoPath = isPs4
                    ? Path.Combine(folderPath, "PARAM.SFO")
                    : Path.Combine(folderPath, "sce_sys", "param.sfo");

            string iconPath = GetBackupIconPath(folderPath);

            string levelName = "Unknown Level";
            string creator = "Unknown";
            string description = "No description provided.";
            string game = "Unknown";

            if (folderName.Contains("00141") || folderName.Contains("98148") || folderName.Contains("30018")) game = "LBP1";
            else if (folderName.Contains("00850") || folderName.Contains("98245") || folderName.Contains("30058")) game = "LBP2";
            else if (folderName.Contains("01663") || folderName.Contains("98362") || folderName.Contains("30095") || folderName.Contains("CUSA")) game = "LBP3";

            if (File.Exists(sfoPath))
            {
                var data = SfoReader.GetLevelData(sfoPath);
                levelName = data.Title ?? levelName;

                int byIndex = levelName.LastIndexOf(" by ");
                if (byIndex >= 0)
                {
                    creator = levelName.Substring(byIndex + 4);
                    levelName = levelName.Substring(0, byIndex);
                }

                description = data.Description ?? description;
            }

            return new BackupItemViewModel
            {
                FolderName = folderName,
                LevelName = levelName,
                Creator = creator,
                Game = game,
                Description = description,
                FullPath = folderPath,
                IconPath = iconPath,
                DateSaved = Directory.GetCreationTime(folderPath).ToString("yyyy-MM-dd HH:mm")
            };
        }

        private async Task UpdateSelectionDetailsAsync()
        {
            if (_isCleanedUp) return;
            var selected = SelectedBackup;
            if (selected != null)
            {
                LevelTitle = $"{selected.LevelName} by {selected.Creator}";
                LevelDescription = selected.Description ?? "";
                LoadIconPreview(selected.IconPath);

                IsIconLockVisible = selected.IsLocked == true;
                IconScale = (selected.IsSubLevel == true) ? 0.85 : 1.0;

                if (!selected.IsLocked.HasValue)
                {
                    // Cancel-on-replace; the owning call disposes its own CTS in its finally block.
                    var sltCts = ReplaceCts(ref _sltCts);
                    var token = sltCts.Token;
                    bool isCancelled = false;

                    try
                    {
                        bool isLocked = false;
                        bool isSubLevel = false;
                        bool isShareable = true;

                        await Task.Run(() => {
                            var (_, _, _, sltHash, hashes) = Far4Archive.ReadSaveArchive(selected.FullPath!);
                            string oldHashHex = Convert.ToHexStringLower(sltHash);
                            if (hashes.TryGetValue(oldHashHex, out byte[]? sltData)) {
                                sltData = SltbProcessor.DecompressSltData(sltData);
                                (isLocked, isSubLevel, isShareable) = SltbProcessor.ReadSlotBools(sltData!);
                            }
                        }, token);

                        isCancelled = token.IsCancellationRequested;
                        if (!isCancelled && !_isCleanedUp && SelectedBackup == selected)
                        {
                            selected.IsLocked = isLocked;
                            selected.IsSubLevel = isSubLevel;
                            selected.IsShareable = isShareable;

                            IsIconLockVisible = isLocked;
                            IconScale = isSubLevel ? 0.85 : 1.0;
                            OnPropertyChanged(nameof(SelectedBackup)); // Triggers multi-converter UI refresh
                        }
                    }
                    catch (OperationCanceledException) { isCancelled = true; }
                    catch (Exception ex)
                    {
                        LogManager.Log("BackupManagerWindowViewModel.UpdateSelectionDetailsAsync", ex);
                    }
                    finally
                    {
                        ReleaseCts(ref _sltCts, sltCts);
                    }
                }
            }
            else
            {
                // Cancel any in-flight SLT read without disposing it; the owning call disposes its own CTS.
                CancelCts(ref _sltCts);
                LevelTitle = "";
                LevelDescription = "";
                IconSource = null;
                IsIconLockVisible = false;
                IconScale = 1.0;
                IconStatusText = "Select a backup\nto view details";
            }
        }

        private void LoadIconPreview(string? iconPath)
        {
            if (File.Exists(iconPath))
            {
                try
                {
                    IconSource = _viewService.LoadImage(iconPath!);
                    IconStatusText = "";
                }
                catch
                {
                    IconSource = null;
                    IconStatusText = "Icon error";
                }
            }
            else
            {
                IconSource = null;
                IconStatusText = "No icon";
            }
        }

        private async Task ExecuteEditAsync(object? parameter)
        {
            if (SelectedBackup != null && SelectedBackup.FullPath != null)
            {
                var selected = SelectedBackup; // capture instance for thread

                bool isLocked = selected.IsLocked ?? false;
                bool isSubLevel = selected.IsSubLevel ?? false;
                bool isShareable = selected.IsShareable ?? true;

                if (!selected.IsLocked.HasValue)
                {
                    StatusText = "Reading slot data...";
                    _isBusy = true;
                    InvalidateCommands();

                    try
                    {
                        await Task.Run(() => {
                            var (_, _, _, sltHash, hashes) = Far4Archive.ReadSaveArchive(selected.FullPath);
                            string oldHashHex = Convert.ToHexStringLower(sltHash);
                            if (hashes.TryGetValue(oldHashHex, out byte[]? sltData)) {
                                sltData = SltbProcessor.DecompressSltData(sltData);
                                (isLocked, isSubLevel, isShareable) = SltbProcessor.ReadSlotBools(sltData!);
                            }
                        });
                        
                        selected.IsLocked = isLocked;
                        selected.IsSubLevel = isSubLevel;
                        selected.IsShareable = isShareable;
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log("ExecuteEdit.ReadSlt", ex);
                    }

                    _isBusy = false;
                    InvalidateCommands();
                }

                if (_isCleanedUp) return;

                var editResult = _viewService.ShowEditInfoDialog(selected.LevelName ?? "", selected.Description ?? "", selected.IconPath, isLocked, isSubLevel, isShareable);

                    if (editResult.success)
                    {
                        string newName = editResult.newName;
                        string newDesc = editResult.newDesc;
                        string? newIcon = editResult.newIconPath;
                        bool newLocked = editResult.newLocked;
                        bool newSubLevel = editResult.newSubLevel;
                        bool newShareable = editResult.newShareable;

                        if (newName == selected.LevelName && newDesc == selected.Description && newIcon == null && newLocked == isLocked && newSubLevel == isSubLevel && newShareable == isShareable) return;

                    StatusText = "Updating and re-encrypting backup...";
                    _isBusy = true;
                    InvalidateCommands();

                    try
                    {
                        var backupToUpdate = selected; // capture instance for thread
                        await Task.Run(() => SaveDataBuilder.UpdateLevelInfo(backupToUpdate.FullPath, newName, newDesc, newIcon, newLocked, newSubLevel, newShareable, _viewService));

                        if (_isCleanedUp) return;

                        backupToUpdate.LevelName = newName;
                        backupToUpdate.Description = newDesc;
                        backupToUpdate.IsLocked = newLocked;
                        backupToUpdate.IsSubLevel = newSubLevel;
                        backupToUpdate.IsShareable = newShareable;

                        // An edit can create the icon file (e.g. ICON0.PNG on a PS3 backup that lacked it),
                        // so re-resolve the path before refreshing the preview to avoid showing a stale "No icon".
                        backupToUpdate.IconPath = GetBackupIconPath(backupToUpdate.FullPath!);

                        // Force UI refresh
                        _ = RunSafeAsync(UpdateSelectionDetailsAsync, "BackupManagerWindowViewModel.ExecuteEditAsync.Refresh");
                        if (newIcon != null) LoadIconPreview(backupToUpdate.IconPath);

                        StatusText = "Level info updated successfully!";
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log("BackupManagerWindowViewModel.ExecuteEditAsync", ex);
                        if (!_isCleanedUp)
                        {
                            _viewService.Alert($"Failed to update info:\n{ex.Message}", "Error");
                            StatusText = "Update failed.";
                        }
                    }
                    finally
                    {
                        _isBusy = false;
                        InvalidateCommands();

                        if (!string.IsNullOrEmpty(newIcon) && newIcon.Contains(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(newIcon); }
                            catch (Exception ex) { LogManager.Log("BackupManagerWindowViewModel.CleanupTempIcon", ex); }
                        }
                    }
                }
            }
        }

        private async Task ExecuteDeleteAsync(object? parameter)
        {
            if (_isBusy) return;
            if (parameter is IList items && items.Count > 0)
            {
                var selectedItems = items.Cast<BackupItemViewModel>().ToList();

                bool isConfirmed = _viewService.Confirm(
                    $"Are you sure you want to permanently delete {selectedItems.Count} backup(s)?",
                    "Confirm Deletion");

                if (!isConfirmed) return;

                int fallbackIndex = selectedItems.Select(item => BackupList.IndexOf(item)).DefaultIfEmpty(-1).Min();
                string backupRoot = _backupDir;

                _isBusy = true;
                InvalidateCommands();
                SelectedBackup = null;
                StatusText = $"Deleting {selectedItems.Count} backup(s)...";

                try
                {
                    // File I/O runs off the UI thread so deleting large backups never freezes the window.
                    // Collect outcomes here; only touch the UI/collections after awaiting.
                    var results = await Task.Run(() =>
                    {
                        var itemResults = new List<(BackupItemViewModel Item, bool Success, string? FolderName, string? ErrorMessage)>();

                        string resolvedBackupDir = Path.GetFullPath(backupRoot);
                        string separator = Path.DirectorySeparatorChar.ToString();
                        if (!resolvedBackupDir.EndsWith(separator)) resolvedBackupDir += separator;

                        foreach (var item in selectedItems)
                        {
                            try
                            {
                                if (item.FullPath != null)
                                {
                                    string resolvedPath = Path.GetFullPath(item.FullPath);
                                    if (!resolvedPath.StartsWith(resolvedBackupDir, StringComparison.OrdinalIgnoreCase))
                                        throw new InvalidOperationException("Path traversal detected.");

                                    Directory.Delete(resolvedPath, true);
                                }

                                itemResults.Add((item, true, item.FolderName, null));
                            }
                            catch (Exception ex)
                            {
                                itemResults.Add((item, false, item.FolderName, ex.Message));
                            }
                        }

                        return itemResults;
                    });

                    if (_isCleanedUp) return;

                    int deletedCount = 0;
                    var deletedFolderNames = new List<string>();
                    foreach (var (item, success, folderName, errorMessage) in results)
                    {
                        if (success)
                        {
                            BackupList.Remove(item);
                            if (!string.IsNullOrEmpty(folderName)) deletedFolderNames.Add(folderName);
                            deletedCount++;
                        }
                        else
                        {
                            _viewService.Alert($"Failed to delete {item.FolderName}.\nError: {errorMessage}", "Error");
                        }
                    }

                    RemoveOrphanedSavedLevels(deletedFolderNames);

                    StatusText = $"Deleted {deletedCount} backup(s).";

                    if (BackupList.Any())
                    {
                        if (fallbackIndex < 0) fallbackIndex = 0;
                        if (fallbackIndex >= BackupList.Count) fallbackIndex = BackupList.Count - 1;
                        SelectedBackup = BackupList[fallbackIndex];
                    }
                }
                finally
                {
                    _isBusy = false;
                    InvalidateCommands();
                }
            }
        }

        private async Task ExecuteMoveAsync(object? parameter)
        {
            if (_isBusy) return;
            if (parameter is IList items && items.Count > 0)
            {
                var selectedItems = items.Cast<BackupItemViewModel>().ToList();
                string? destDir = _viewService.ShowOpenFolderDialog("Select Destination Folder");

                if (destDir == null) return;

                _isBusy = true;
                InvalidateCommands();
                SelectedBackup = null;
                StatusText = $"Moving {selectedItems.Count} backup(s)...";

                try
                {
                    // Move/copy I/O runs off the UI thread so moving large backups across drives
                    // never freezes the window. Collect outcomes here; only touch the UI/collections
                    // after awaiting.
                    var results = await Task.Run(() =>
                    {
                        var itemResults = new List<(BackupItemViewModel Item, MoveOutcome Outcome, string? ErrorMessage)>();

                        foreach (var item in selectedItems)
                        {
                            try
                            {
                                if (item.FullPath != null)
                                {
                                    string sourcePath = item.FullPath;
                                    string destPath = Path.Combine(destDir, item.FolderName ?? Path.GetFileName(sourcePath));

                                    if (Directory.Exists(destPath))
                                    {
                                        itemResults.Add((item, MoveOutcome.SkippedExisting, null));
                                        continue;
                                    }

                                    MoveDirectoryRobust(sourcePath, destPath);
                                    itemResults.Add((item, MoveOutcome.Moved, null));
                                }
                            }
                            catch (Exception ex)
                            {
                                itemResults.Add((item, MoveOutcome.Error, ex.Message));
                            }
                        }

                        return itemResults;
                    });

                    if (_isCleanedUp) return;

                    int movedCount = 0;
                    var movedFolderNames = new List<string>();
                    foreach (var (item, outcome, errorMessage) in results)
                    {
                        switch (outcome)
                        {
                            case MoveOutcome.Moved:
                                BackupList.Remove(item);
                                if (!string.IsNullOrEmpty(item.FolderName)) movedFolderNames.Add(item.FolderName);
                                movedCount++;
                                break;
                            case MoveOutcome.SkippedExisting:
                                _viewService.Alert($"Destination already contains a folder named {item.FolderName}.", "Skip");
                                break;
                            default:
                                _viewService.Alert($"Failed to move {item.FolderName}.\nError: {errorMessage}", "Error");
                                break;
                        }
                    }

                    RemoveOrphanedSavedLevels(movedFolderNames);

                    StatusText = $"Moved {movedCount} backup(s).";
                    if (movedCount > 0) _viewService.Alert($"Successfully moved {movedCount} backup(s) to the new location.", "Move Successful");
                    if (BackupList.Any()) SelectedBackup = BackupList[0];
                }
                finally
                {
                    _isBusy = false;
                    InvalidateCommands();
                }
            }
        }

        private enum MoveOutcome { Moved, SkippedExisting, Error }

        private void ExecuteViewTextures(object? parameter)
        {
            if (SelectedBackup != null && SelectedBackup.FullPath != null)
            {
                _viewService.ShowTextureViewerDialog(SelectedBackup.FullPath, SelectedBackup.LevelName ?? "Level");
            }
        }

        private void ExecuteChangeDir(object? parameter)
        {
            if (_isBusy) return;

            string? folder = _viewService.ShowOpenFolderDialog("Select Backup Directory");

            if (folder != null)
            {
                _backupDir = folder;
                ConfigManager.BackupDirectory = _backupDir;
                _ = ConfigManager.SaveConfigAsync();
                _ = RunSafeAsync(LoadBackupsAsync, "BackupManagerWindowViewModel.ExecuteChangeDir", showErrorAlert: true);
            }
        }

        private void MoveDirectoryRobust(string sourceDir, string destDir)
        {
            string fullSource = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullDest = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // Guard against moving a backup into itself or beneath itself, which would
            // recurse infinitely or corrupt the source during the copy/delete phases.
            if (string.Equals(fullDest, fullSource, StringComparison.OrdinalIgnoreCase) ||
                (fullDest.Length > fullSource.Length && fullDest.StartsWith(fullSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("Cannot move a backup folder into itself or one of its subdirectories.");
            }

            string sourceRoot = Path.GetPathRoot(fullSource) ?? "";
            string destRoot = Path.GetPathRoot(fullDest) ?? "";

            if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
            {
                Directory.Move(sourceDir, destDir);
            }
            else
            {
                CopyMoveAcrossVolumes(sourceDir, destDir);
            }
        }

        // Cross-volume copy+rename+delete kept separate from MoveDirectoryRobust so unit tests
        // can exercise the transactional staging path on a single-drive CI machine.
        internal void CopyMoveAcrossVolumes(string sourceDir, string destDir)
        {
            string fullSource = Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullDest = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // Copy to a staging folder on the destination drive first, then atomically rename
            // it into place. A partial copy failure leaves no half-copied folder at destDir
            // and the source untouched.
            string destParent = Path.GetDirectoryName(fullDest)!;
            Directory.CreateDirectory(destParent);

            string stagingDir = Path.Combine(destParent, $".tmp_move_{Guid.NewGuid():N}");
            try
            {
                (copyDirectory ?? CopyDirectoryRecursively)(sourceDir, stagingDir);
                Directory.Move(stagingDir, fullDest);
                Directory.Delete(fullSource, true);
            }
            catch
            {
                try
                {
                    if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
                }
                catch
                {
                    // Best-effort cleanup only; the original error must surface.
                }
                throw;
            }
        }

        // Test seam: allows unit tests to simulate a failure mid-copy on cross-volume moves.
        internal Action<string, string>? copyDirectory;

        private void CopyDirectoryRecursively(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(sourceDir)) File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)));
            foreach (string dir in Directory.GetDirectories(sourceDir)) CopyDirectoryRecursively(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }

        private void RemoveOrphanedSavedLevels(List<string> removedFolderNames)
        {
            if (removedFolderNames.Count == 0) return;

            var candidateIds = new List<string>();
            foreach (string folderName in removedFolderNames)
            {
                if (TryExtractLevelId(folderName, out long id))
                {
                    string idStr = id.ToString();
                    bool stillPresent = BackupList.Any(b => TryExtractLevelId(b.FolderName, out long otherId) && otherId == id);
                    if (!stillPresent)
                    {
                        candidateIds.Add(idStr);
                    }
                }
            }

            if (candidateIds.Count > 0)
            {
                SavedLevelsManager.RemoveIds(candidateIds);
            }
        }

        private static bool TryExtractLevelId(string? folderName, out long levelId)
        {
            levelId = 0;
            if (string.IsNullOrEmpty(folderName) || folderName.Length < 8) return false;
            return long.TryParse(folderName.AsSpan(folderName.Length - 8), System.Globalization.NumberStyles.HexNumber, null, out levelId);
        }

        public void Cleanup()
        {
            _isCleanedUp = true;
            // Cancel-only: the owning operation disposes its own CTS as it unwinds.
            CancelCts(ref _sltCts);
        }

    }
}