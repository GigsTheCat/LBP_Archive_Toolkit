using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using System.Collections;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class HeartedLevelsWindowViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private readonly Func<List<LevelItem>, IViewService, Action<LevelItem>?, string?, bool, bool, Task> _extractLevelsAsync;
        private CancellationTokenSource? _iconCts;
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

        public BulkObservableCollection<LevelItem> HeartedList { get; } = new();

        public LevelItem? SelectedLevel
        {
            get;
            set { if (SetProperty(ref field, value)) { _ = RunSafeAsync(UpdateSelectionDetailsAsync, "HeartedLevelsWindowViewModel.UpdateSelectionDetailsAsync"); InvalidateCommands(); } }
        }

        private void InvalidateCommands()
        {
            (RemoveCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ExtractCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
        }

        public string StatusText { get; set => SetProperty(ref field, value); } = "Ready.";
        public string LevelTitle { get; set => SetProperty(ref field, value); } = "";
        public string LevelDescription { get; set => SetProperty(ref field, value); } = "";
        public string LevelCreator { get; set => SetProperty(ref field, value); } = "";
        public bool IsHeartOverlayVisible { get; set => SetProperty(ref field, value); }
        public bool IsMmPickVisible { get; set => SetProperty(ref field, value); }
        public object? IconSource { get; set => SetProperty(ref field, value); }
        public bool IsIconLockVisible { get; set => SetProperty(ref field, value); }
        public double IconScale { get; set => SetProperty(ref field, value); } = 1.0;
        public string IconStatusText { get; set => SetProperty(ref field, value); } = "Select a level\nto view details";

        public ICommand RemoveCommand { get; }
        public ICommand ExtractCommand { get; }

        public HeartedLevelsWindowViewModel(IViewService viewService)
            : this(viewService, null)
        {
        }

        internal HeartedLevelsWindowViewModel(
            IViewService viewService,
            Func<List<LevelItem>, IViewService, Action<LevelItem>?, string?, bool, bool, Task>? extractLevelsAsync)
            : base(viewService)
        {
            _viewService = viewService;
            _extractLevelsAsync = extractLevelsAsync ?? LevelExtractionService.ExtractLevelsAsync;

            RemoveCommand = new RelayCommand(ExecuteRemove, CanExecuteAction);
            ExtractCommand = new AsyncRelayCommand(ExecuteExtractAsync, CanExecuteAction, ex => _viewService.Alert($"Extraction failed:\n{ex.Message}", "Error"));

            LoadHeartedLevels();
        }

        private bool CanExecuteAction(object? parameter)
        {
            return !IsExtracting && parameter is IList items && items.Count > 0;
        }

        private void LoadHeartedLevels()
        {
            HeartedList.Clear();
            HeartedList.AddRange(HeartedLevelsManager.HeartedLevels);
            
            StatusText = $"You have {HeartedList.Count} hearted level(s).";
            IsHeartOverlayVisible = false;

            if (HeartedList.Any())
            {
                SelectedLevel = HeartedList[0];
            }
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
                        HeartedLevelsManager.Save();
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log("HeartedLevelsWindowViewModel.UpdateSelectionDetails", ex);
                    }
                }

                if (_isCleanedUp || SelectedLevel != selected) return;

                LevelTitle = selected.LevelName ?? "";
                LevelDescription = selected.Description ?? "";
                LevelCreator = $"By: {selected.Creator}  |  Game: {selected.Game}";
                IsHeartOverlayVisible = true;

                IsMmPickVisible = selected.IsMmPick;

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
                LevelDescription = "";
                LevelCreator = "";
                IsHeartOverlayVisible = false;
                IsMmPickVisible = false;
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

        private void ExecuteRemove(object? parameter)
        {
            if (parameter is IList items && items.Count > 0)
            {
                var selectedItems = items.Cast<LevelItem>().ToList();
                bool isConfirmed = _viewService.Confirm(
                    $"Are you sure you want to remove {selectedItems.Count} level(s) from your hearted list?",
                    "Confirm Removal");

                if (isConfirmed)
                {
                    // Clean deselect to avoid out-of-bounds errors while modifying the collection
                    SelectedLevel = null;

                    foreach (var item in selectedItems)
                    {
                        HeartedLevelsManager.Remove(item.Id);
                        HeartedList.Remove(item);
                    }
                    
                    StatusText = $"Removed {selectedItems.Count} level(s).";

                    if (HeartedList.Any())
                    {
                        SelectedLevel = HeartedList[0];
                    }
                }
            }
        }

        private async Task ExecuteExtractAsync(object? parameter)
        {
            if (IsExtracting) return;

            if (parameter is IList items && items.Count > 0)
            {
                var selectedItems = items.Cast<LevelItem>().ToList();
                IsExtracting = true;
                try
                {
                    await _extractLevelsAsync(selectedItems, _viewService, lvl =>
                    {
                        lvl.Saved = "✓";
                    }, null, true, false);

                    if (!_isCleanedUp)
                    {
                        StatusText = "Extraction finished.";
                    }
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
            // Cancel-only: the owning operation disposes its own CTS as it unwinds.
            CancelCts(ref _iconCts);
        }
    }
}