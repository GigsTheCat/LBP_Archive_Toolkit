using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class PlaylistsWindowViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private readonly Func<List<LevelItem>, IViewService, Action<LevelItem>?, string?, bool, bool, Task> _extractLevelsAsync;

        public BulkObservableCollection<Playlist> Playlists { get; } = new();

        public Playlist? SelectedPlaylist
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    RefreshLevelsList();
                    OnPropertyChanged(nameof(PlaylistTitle));
                    InvalidateCommands();
                }
            }
        }

        public string PlaylistTitle => SelectedPlaylist != null ? SelectedPlaylist.Name : "NO PLAYLIST SELECTED";

        public BulkObservableCollection<LevelItem> LevelsInPlaylist { get; } = new();

        public LevelItem? SelectedLevel
        {
            get;
            set { if (SetProperty(ref field, value)) { _ = RunSafeAsync(UpdateSelectionDetailsAsync, "PlaylistsWindowViewModel.UpdateSelectionDetailsAsync"); InvalidateCommands(); } }
        }

        private void InvalidateCommands()
        {
            (CreateCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (RenameCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (DeleteCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ExportCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ImportCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (DownloadAllCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ZipAllCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (RemoveLevelCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ExtractLevelCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
        }

        private CancellationTokenSource? _iconCts;
        private CancellationTokenSource? _importCts;
        private long _currentIconRequestId = -1;
        private bool _isCleanedUp;
        private bool _isExtracting;

        public bool IsExtracting
        {
            get => _isExtracting;
            private set
            {
                if (SetProperty(ref _isExtracting, value))
                {
                    InvalidateCommands();
                }
            }
        }

        public string LevelTitle { get; set => SetProperty(ref field, value); } = "";
        public string LevelCreator { get; set => SetProperty(ref field, value); } = "";
        public string LevelDescription { get; set => SetProperty(ref field, value); } = "";
        public object? IconSource { get; set => SetProperty(ref field, value); }
        public string IconStatusText { get; set => SetProperty(ref field, value); } = "Select a level\nto view details";
        public bool IsIconLockVisible { get; set => SetProperty(ref field, value); }
        public double IconScale { get; set => SetProperty(ref field, value); } = 1.0;

        public ICommand CreateCommand { get; }
        public ICommand RenameCommand { get; }
        public ICommand DeleteCommand { get; }
        public ICommand ExportCommand { get; }
        public ICommand ImportCommand { get; }
        public ICommand DownloadAllCommand { get; }
        public ICommand ZipAllCommand { get; }
        public ICommand RemoveLevelCommand { get; }
        public ICommand ExtractLevelCommand { get; }

        public PlaylistsWindowViewModel(IViewService viewService)
            : this(viewService, null)
        {
        }

        internal PlaylistsWindowViewModel(
            IViewService viewService,
            Func<List<LevelItem>, IViewService, Action<LevelItem>?, string?, bool, bool, Task>? extractLevelsAsync)
            : base(viewService)
        {
            _viewService = viewService;
            _extractLevelsAsync = extractLevelsAsync ?? LevelExtractionService.ExtractLevelsAsync;

            CreateCommand = new RelayCommand(_ => ExecuteCreate(), _ => !IsExtracting);
            RenameCommand = new RelayCommand(_ => ExecuteRename(), _ => !IsExtracting && SelectedPlaylist != null);
            DeleteCommand = new RelayCommand(_ => ExecuteDelete(), _ => !IsExtracting && SelectedPlaylist != null);
            ExportCommand = new RelayCommand(_ => ExecuteExport(), _ => SelectedPlaylist != null);
            ImportCommand = new AsyncRelayCommand(_ => ExecuteImportAsync(), _ => !IsExtracting, onError: ex => _viewService.Alert($"Failed to import playlist:\n{ex.Message}", "Error"));
            DownloadAllCommand = new AsyncRelayCommand(_ => ExecuteDownloadAllAsync(), _ => !IsExtracting && SelectedPlaylist != null && SelectedPlaylist.Levels.Count > 0, ex => _viewService.Alert($"Download failed:\n{ex.Message}", "Error"));
            ZipAllCommand = new AsyncRelayCommand(_ => ExecuteZipAllAsync(), _ => !IsExtracting && SelectedPlaylist != null && SelectedPlaylist.Levels.Count > 0, ex => _viewService.Alert($"Zip failed:\n{ex.Message}", "Error"));
            RemoveLevelCommand = new RelayCommand(ExecuteRemoveLevel, CanExecuteRemoveLevel);
            ExtractLevelCommand = new AsyncRelayCommand(ExecuteExtractLevelAsync, CanExecuteRemoveLevel, ex => _viewService.Alert($"Extraction failed:\n{ex.Message}", "Error"));

            LoadPlaylists();
        }

        private async Task UpdateSelectionDetailsAsync()
        {
            if (_isCleanedUp) return;
            var selected = SelectedLevel;
            if (selected != null)
            {
                if (selected.Hash == null || selected.Description == null)
                {
                    try
                    {
                        await _viewService.DatabaseService.FetchLevelDetailsAsync(selected);
                        PlaylistsManager.Save();
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log("PlaylistsWindowViewModel.UpdateSelectionDetails", ex);
                    }
                }

                if (_isCleanedUp || SelectedLevel != selected) return;

                LevelTitle = selected.LevelName ?? "Unnamed Level";
                LevelCreator = $"By: {selected.Creator ?? "Unknown"}  |  Game: {selected.Game ?? "Unknown"}";
                LevelDescription = selected.Description ?? "No description provided.";
                
                IsIconLockVisible = selected.IsLocked;
                IconScale = selected.IsSubLevel ? 0.85 : 1.0;

                long expectedRequestId = Interlocked.Increment(ref _currentIconRequestId);

                await LoadIconAsync(selected.IconHash, expectedRequestId, selected.IsLocked);
            }
            else
            {
                // Cancel any in-flight icon fetch without disposing it; the owning call disposes its own CTS.
                CancelCts(ref _iconCts);
                LevelTitle = "";
                LevelCreator = "";
                LevelDescription = "";
                IsIconLockVisible = false;
                IconScale = 1.0;
                IconSource = null;
                IconStatusText = "Select a level\nto view details";
            }
        }

        private async Task LoadIconAsync(string? hash, long expectedRequestId, bool isLocked)
        {
            IconSource = null;

            if (string.IsNullOrEmpty(hash) || hash.Length <= 8)
            {
                // No icon for this selection; stop any in-flight fetch from a previously selected level.
                // Cancel-only: the owning call disposes its own CTS as it unwinds.
                CancelCts(ref _iconCts);
                IconStatusText = "No Icon Available";
                return;
            }

            IconStatusText = "Loading Icon...";

            // Cancel-on-replace; the owning call disposes its own CTS in its finally block.
            var iconCts = ReplaceCts(ref _iconCts);
            var token = iconCts.Token;
            bool isCancelled = false;
            object? bmp;

            try
            {
                bmp = await IconLoaderService.LoadIconSourceAsync(hash, _viewService.HttpClient, _viewService, token);
                isCancelled = token.IsCancellationRequested;
            }
            catch (OperationCanceledException)
            {
                isCancelled = true;
                return;
            }
            finally
            {
                ReleaseCts(ref _iconCts, iconCts);
            }

            if (_isCleanedUp || _currentIconRequestId != expectedRequestId || isCancelled) return;

            if (bmp != null)
            {
                IconSource = bmp;
                IconStatusText = "";
            }
            else
            {
                IconStatusText = "Icon offline\nor missing.";
            }
        }

        private void LoadPlaylists()
        {
            Playlists.Clear();
            Playlists.AddRange(PlaylistsManager.Playlists);

            if (Playlists.Any())
                SelectedPlaylist = Playlists[0];
        }

        private void RefreshLevelsList()
        {
            LevelsInPlaylist.Clear();
            if (SelectedPlaylist != null)
            {
                LevelsInPlaylist.AddRange(SelectedPlaylist.Levels);
            }

            if (LevelsInPlaylist.Any())
                SelectedLevel = LevelsInPlaylist[0];
            else
                SelectedLevel = null;
        }

        private void ExecuteCreate()
        {
            if (_viewService.ShowInputDialog("Enter a name for the new playlist:", "New Playlist", "New Playlist", out string newName))
            {
                if (!string.IsNullOrWhiteSpace(newName))
                {
                    var p = new Playlist { Name = newName.Trim() };
                    PlaylistsManager.AddPlaylist(p);
                    Playlists.Add(p);
                    SelectedPlaylist = p;
                }
            }
        }

        private void ExecuteRename()
        {
            if (SelectedPlaylist != null)
            {
                if (_viewService.ShowInputDialog("Enter a new name for the playlist:", "Rename Playlist", SelectedPlaylist.Name, out string newName))
                {
                    if (!string.IsNullOrWhiteSpace(newName))
                    {
                        SelectedPlaylist.Name = newName.Trim();
                        PlaylistsManager.Save();
                        OnPropertyChanged(nameof(PlaylistTitle));
                        
                        int idx = Playlists.IndexOf(SelectedPlaylist);
                        Playlists[idx] = SelectedPlaylist;
                        SelectedPlaylist = Playlists[idx];
                    }
                }
            }
        }

        private void ExecuteDelete()
        {
            if (SelectedPlaylist != null)
            {
                if (_viewService.Confirm($"Are you sure you want to delete the playlist '{SelectedPlaylist.Name}'?", "Delete Playlist"))
                {
                    PlaylistsManager.RemovePlaylist(SelectedPlaylist.Id);
                    Playlists.Remove(SelectedPlaylist);
                    SelectedPlaylist = Playlists.FirstOrDefault();
                }
            }
        }

        private void ExecuteExport()
        {
            if (SelectedPlaylist != null)
            {
                try
                {
                    using var ms = new MemoryStream();
                    using (var brotli = new BrotliStream(ms, CompressionLevel.SmallestSize, true))
                    using (var writer = new BinaryWriter(brotli, System.Text.Encoding.UTF8))
                    {
                        writer.Write((byte)1); // Version Header
                        writer.Write(SelectedPlaylist.Name ?? "My Playlist");
                        writer.Write(SelectedPlaylist.Levels.Count);
                        foreach (var lvl in SelectedPlaylist.Levels)
                        {
                            writer.Write7BitEncodedInt64(lvl.Id);
                        }
                    }
                    
                    string base64 = Convert.ToBase64String(ms.ToArray());
                    string code = "LBP-" + base64.Replace("+", "-").Replace("/", "_").TrimEnd('=');
                    _viewService.SetClipboardText(code);
                    _viewService.Alert("Share Code generated and copied to clipboard!", "Export Complete");
                }
                catch (Exception ex)
                {
                    _viewService.Alert($"Failed to generate share code: {ex.Message}", "Error");
                }
            }
        }

        private async Task ExecuteImportAsync()
        {
            if (_viewService.ShowInputDialog("Paste a Playlist Share Code here:", "Import Playlist", "", out string code))
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(code)) return;
                    if (code.StartsWith("LBP-")) code = code.Substring(4);
                    code = code.Replace("-", "+").Replace("_", "/");
                    switch (code.Length % 4)
                    {
                        case 2: code += "=="; break;
                        case 3: code += "="; break;
                    }

                    byte[] bytes = Convert.FromBase64String(code);
                    
                    using var ms = new MemoryStream(bytes);
                    using var brotli = new BrotliStream(ms, CompressionMode.Decompress);
                    using var reader = new BinaryReader(brotli, System.Text.Encoding.UTF8);

                    byte version = reader.ReadByte();
                    if (version != 1) throw new Exception("Unsupported share code version.");

                    string name = reader.ReadString();
                    int count = reader.ReadInt32();
                    if (count < 0 || count > 100000) throw new InvalidDataException("Invalid playlist item count.");
                    
                    if (_isCleanedUp) return;

                    // Cancel-on-replace; the owning call disposes its own CTS in its finally block.
                    var importCts = ReplaceCts(ref _importCts);
                    var token = importCts.Token;
                    bool isCancelled = false;

                    try
                    {
                        var newPlaylist = new Playlist { Id = Guid.NewGuid().ToString(), Name = name };
                        var dbService = _viewService.DatabaseService;

                        var ids = new List<long>(count);
                        for (int i = 0; i < count; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            ids.Add(reader.Read7BitEncodedInt64());
                        }

                        var levelMap = await dbService.GetLevelsByIdsAsync(ids, token);
                        var fetchedLevels = new List<LevelItem>(ids.Count);
                        foreach (long id in ids)
                        {
                            if (levelMap.TryGetValue(id, out var lvl))
                            {
                                fetchedLevels.Add(lvl);
                            }
                        }

                        isCancelled = token.IsCancellationRequested;
                        if (_isCleanedUp || isCancelled) return;

                        if (fetchedLevels.Count == 0)
                        {
                            _viewService.Alert("No valid levels could be found in the database for this share code.", "Import Failed");
                            return;
                        }

                        newPlaylist.Levels.AddRange(fetchedLevels);
                        PlaylistsManager.AddPlaylist(newPlaylist);
                        Playlists.Add(newPlaylist);
                        SelectedPlaylist = newPlaylist;

                        _viewService.Alert($"Successfully imported playlist '{newPlaylist.Name}' with {fetchedLevels.Count} level(s)!", "Success");
                    }
                    finally
                    {
                        ReleaseCts(ref _importCts, importCts);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!_isCleanedUp)
                    {
                        _viewService.Alert($"Failed to import share code. The code may be invalid or corrupted.\nError: {ex.Message}", "Error");
                    }
                }
            }
        }

        private async Task ExecuteDownloadAllAsync()
        {
            if (IsExtracting) return;
            if (SelectedPlaylist != null && SelectedPlaylist.Levels.Any())
            {
                var playlistName = SelectedPlaylist.Name;
                var levelsToExtract = SelectedPlaylist.Levels.ToList();
                IsExtracting = true;
                try
                {
                    if (_viewService.Confirm($"Download all {levelsToExtract.Count} levels in '{playlistName}' to your backups folder?", "Download All"))
                    {
                        await _extractLevelsAsync(levelsToExtract, _viewService, null, null, true, false);
                    }
                }
                finally
                {
                    IsExtracting = false;
                }
            }
        }

        private async Task ExecuteZipAllAsync()
        {
            if (IsExtracting) return;
            if (SelectedPlaylist != null && SelectedPlaylist.Levels.Any())
            {
                var playlistName = SelectedPlaylist.Name;
                var levelsToExtract = SelectedPlaylist.Levels.ToList();
                IsExtracting = true;
                try
                {
                    string? fileName = _viewService.ShowSaveFileDialog("ZIP Archive (*.zip)|*.zip", "Download and Zip Playlist", playlistName + ".zip");

                    if (fileName != null)
                    {
                        string tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_Zip_" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(tempDir);

                        try
                        {
                            await _extractLevelsAsync(levelsToExtract, _viewService, null, tempDir, false, true);

                            int packedCount = Directory.GetDirectories(tempDir).Length;
                            if (packedCount > 0)
                            {
                                await Task.Run(() =>
                                {
                                    if (File.Exists(fileName)) File.Delete(fileName);
                                    ZipFile.CreateFromDirectory(tempDir, fileName, CompressionLevel.Optimal, false);
                                });
                                _viewService.Alert($"Successfully downloaded and zipped {packedCount} levels.", "Zip Complete");
                            }
                            else
                            {
                                _viewService.Alert("No levels were downloaded successfully.", "Zip Failed");
                            }
                        }
                        catch (Exception ex)
                        {
                            _viewService.Alert($"An error occurred during zipping: {ex.Message}", "Error");
                        }
                        finally
                        {
                            if (Directory.Exists(tempDir))
                            {
                                try { Directory.Delete(tempDir, true); }
                                catch (Exception ex) { LogManager.Log("PlaylistsWindowViewModel.ExecuteZipAllAsync.Cleanup", ex); }
                            }
                        }
                    }
                }
                finally
                {
                    IsExtracting = false;
                }
            }
        }

        private bool CanExecuteRemoveLevel(object? parameter) => !IsExtracting && parameter is IList items && items.Count > 0;

        private void ExecuteRemoveLevel(object? parameter)
        {
            if (IsExtracting) return;
            if (SelectedPlaylist != null && parameter is IList items && items.Count > 0)
            {
                var selectedItems = items.Cast<LevelItem>().ToList();
                if (_viewService.Confirm($"Remove {selectedItems.Count} level(s) from the playlist?", "Remove Levels"))
                {
                    foreach (var item in selectedItems)
                    {
                        SelectedPlaylist.Levels.Remove(item);
                        LevelsInPlaylist.Remove(item);
                    }
                    PlaylistsManager.Save();

                    if (LevelsInPlaylist.Any())
                        SelectedLevel = LevelsInPlaylist[0];
                    else
                        SelectedLevel = null;
                        
                    InvalidateCommands();
                }
            }
        }

        private async Task ExecuteExtractLevelAsync(object? parameter)
        {
            if (IsExtracting) return;
            if (parameter is IList items && items.Count > 0)
            {
                var selectedItems = items.Cast<LevelItem>().ToList();
                IsExtracting = true;
                try
                {
                    await _extractLevelsAsync(selectedItems, _viewService, null, null, true, false);
                }
                finally
                {
                    IsExtracting = false;
                }
            }
        }

        public void Cleanup()
        {
            _isCleanedUp = true;
            // Cancel-only: the owning operations dispose their own CTSs as they unwind.
            CancelCts(ref _iconCts);
            CancelCts(ref _importCts);
        }
    }
}