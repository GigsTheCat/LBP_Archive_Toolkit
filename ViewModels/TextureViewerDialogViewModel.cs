using LbpArchiveToolkit.Utils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class TextureItem
    {
        public object? ImageSource { get; set; }
        public string Hash { get; set; } = "";
        public string Dimensions { get; set; } = "";
    }

    public class TextureViewerDialogViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private readonly string _backupPath;

        public ObservableCollection<TextureItem> Textures { get; } = new();

        public string Title { get; set => SetProperty(ref field, value); }
        public string StatusText { get; set => SetProperty(ref field, value); } = "Loading archive...";

        public bool IsLoading
        {
            get => field;
            set
            {
                if (SetProperty(ref field, value))
                {
                    ((IRaiseCanExecuteCommand)ExportAllCommand).RaiseCanExecuteChanged();
                }
            }
        } = true;

        public ICommand ExportCommand { get; }
        public ICommand ExportAllCommand { get; }
        public ICommand CloseCommand { get; }

        public Action? RequestClose { get; set; }

        /// <summary>
        /// The active texture-load run so callers and tests can await it.
        /// </summary>
        internal Task LoadTask { get; private set; } = Task.CompletedTask;

        public TextureViewerDialogViewModel(IViewService viewService, string backupPath, string levelName) : base(viewService)
        {
            _viewService = viewService;
            _backupPath = backupPath;
            Title = $"TEXTURES: {levelName.ToUpper()}";

            ExportCommand = new RelayCommand(ExecuteExport);
            ExportAllCommand = new AsyncRelayCommand(ExecuteExportAllAsync, canExecute: _ => !IsLoading, onError: ex => _viewService.Alert($"Export failed:\n{ex.Message}", "Error"));
            CloseCommand = new RelayCommand(_ => RequestClose?.Invoke());

            LoadTask = RunSafeAsync(LoadTexturesAsync, "TextureViewerDialogViewModel.LoadTexturesAsync", showErrorAlert: true);
        }

        private async Task LoadTexturesAsync()
        {
            try
            {
                StatusText = "Reading local archive...";
                var archiveData = await Task.Run(() => Far4Archive.ReadSaveArchive(_backupPath));
                
                // Filter non-textures immediately to free unused archive memory
                var textureCandidates = new List<KeyValuePair<string, byte[]>>();
                foreach (var kvp in archiveData.hashes)
                {
                    if (kvp.Value.Length > 16)
                    {
                        uint magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(kvp.Value.AsSpan(0, 4));
                        string typeStr = System.Text.Encoding.ASCII.GetString(kvp.Value, 0, 3);

                        if (magic == 0x89504E47 || (magic & 0xFFFF0000) == 0xFFD80000 || magic == 0x44445320 || typeStr == "TEX" || typeStr == "GTF")
                        {
                            textureCandidates.Add(kvp);
                        }
                    }
                }

                archiveData.hashes.Clear();

                int loaded = 0;
                foreach (var kvp in textureCandidates)
                {
                    // Per-item isolation: a single corrupt/encrypted texture must not
                    // abort the loop or discard the other valid textures.
                    try
                    {
                        var result = await Task.Run(() => _viewService.DecodeImage(kvp.Value, -1, false));
                        if (result.Image != null)
                        {
                            Textures.Add(new TextureItem 
                            { 
                                ImageSource = result.Image, 
                                Hash = kvp.Key,
                                Dimensions = $"{result.Width}x{result.Height}"
                            });
                            loaded++;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log($"TextureViewerDialogViewModel.LoadTexturesAsync ({kvp.Key})", ex);
                    }
                }
                StatusText = $"Found {loaded} images in archive.";
            }
            catch (Exception ex)
            {
                StatusText = "Failed to load textures.";
                _viewService.Alert(ex.Message, "Error");
            }
            finally
            {
                IsLoading = false;
            }
        }

        private void ExecuteExport(object? parameter)
        {
            if (parameter is TextureItem item)
            {
                string? fileName = _viewService.ShowSaveFileDialog("PNG Image|*.png", "Export Texture", item.Hash + ".png");

                if (fileName != null)
                {
                    try
                    {
                        if (item.ImageSource != null)
                        {
                            _viewService.SaveImageToFile(item.ImageSource, fileName);
                            _viewService.Alert("Texture exported successfully!", "Success");
                        }
                    }
                    catch (Exception ex)
                    {
                        _viewService.Alert($"Failed to export:\n{ex.Message}", "Error");
                    }
                }
            }
        }

        private async Task ExecuteExportAllAsync(object? parameter)
        {
            if (Textures.Count == 0)
            {
                _viewService.Alert("No textures available to export.", "Notice");
                return;
            }

            string? targetDir = _viewService.ShowOpenFolderDialog("Select Folder for Exported Textures");

            if (targetDir != null)
            {
                // Snapshot on the UI thread to avoid racing with LoadTexturesAsync
                // mutating the ObservableCollection while the background loop enumerates it.
                var itemsToExport = Textures.ToList();

                int exportedCount = 0;
                int failedCount = 0;

                StatusText = "Exporting all textures...";

                await Task.Run(() =>
                {
                    foreach (var item in itemsToExport)
                    {
                        try
                        {
                            if (item.ImageSource != null)
                            {
                                string filePath = Path.Combine(targetDir, item.Hash + ".png");
                                _viewService.SaveImageToFile(item.ImageSource, filePath);
                                exportedCount++;
                            }
                        }
                        catch (Exception ex)
                        {
                            LogManager.Log($"TextureViewerDialogViewModel.ExecuteExportAllAsync ({item.Hash})", ex);
                            failedCount++;
                        }
                    }
                });

                StatusText = $"Exported {exportedCount} texture(s) to folder.";
                if (failedCount > 0)
                {
                    _viewService.Alert($"Exported {exportedCount} texture(s) successfully.\nFailed to export {failedCount} texture(s).", "Export Finished");
                }
                else
                {
                    _viewService.Alert($"Successfully exported all {exportedCount} texture(s)!", "Success");
                }
            }
        }
    }
}