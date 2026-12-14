using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class HeartedCreatorsWindowViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private CancellationTokenSource? _iconCts;
        private long _currentIconRequestId = -1;
        private bool _isCleanedUp;

        public BulkObservableCollection<UserItem> HeartedList { get; } = new();

        public UserItem? SelectedUser
        {
            get;
            set { if (SetProperty(ref field, value)) { _ = RunSafeAsync(UpdateSelectionDetailsAsync, "HeartedCreatorsWindowViewModel.UpdateSelectionDetailsAsync"); InvalidateCommands(); } }
        }

        private void InvalidateCommands()
        {
            (RemoveCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewUserLevelsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewUserContributionsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (ViewUserObjectsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
            (DownloadAllLevelsCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
        }

        public string StatusText { get; set => SetProperty(ref field, value); } = "Ready.";
        public string UserNpHandle { get; set => SetProperty(ref field, value); } = "";
        public string UserStats { get; set => SetProperty(ref field, value); } = "";
        public string UserSummary { get; set => SetProperty(ref field, value); } = "";
        public bool IsHeartOverlayVisible { get; set => SetProperty(ref field, value); }
        public object? IconSource { get; set => SetProperty(ref field, value); }
        public string IconStatusText { get; set => SetProperty(ref field, value); } = "Select a creator\nto view details";
        public bool IsViewContributionsVisible { get; set => SetProperty(ref field, value); }
        public bool IsViewObjectsVisible { get; set => SetProperty(ref field, value); }

        public ICommand RemoveCommand { get; }
        public ICommand ViewUserLevelsCommand { get; }
        public ICommand ViewUserContributionsCommand { get; }
        public ICommand ViewUserObjectsCommand { get; }
        public ICommand DownloadAllLevelsCommand { get; }

        public Action? RequestClose;

        public HeartedCreatorsWindowViewModel(IViewService viewService) : base(viewService)
        {
            _viewService = viewService;

            RemoveCommand = new RelayCommand(ExecuteRemove, CanExecuteAction);
            ViewUserLevelsCommand = new RelayCommand(ExecuteViewUserLevels, CanExecuteAction);
            ViewUserContributionsCommand = new RelayCommand(ExecuteViewUserContributions, CanExecuteAction);
            ViewUserObjectsCommand = new RelayCommand(ExecuteViewUserObjects, CanExecuteAction);
            DownloadAllLevelsCommand = new AsyncRelayCommand(ExecuteDownloadAllLevelsAsync, CanExecuteAction, ex => _viewService.Alert($"Batch download failed:\n{ex.Message}", "Error"));

            IsViewContributionsVisible = _viewService.HasContributorsTable;
            IsViewObjectsVisible = _viewService.HasObjectContributorsTable;

            LoadHeartedCreators();
        }

        private bool CanExecuteAction(object? parameter)
        {
            return parameter is IList items && items.Count > 0;
        }

        private void LoadHeartedCreators()
        {
            HeartedList.Clear();
            HeartedList.AddRange(HeartedCreatorsManager.HeartedCreators);
            
            StatusText = $"You have {HeartedList.Count} hearted creator(s).";
            IsHeartOverlayVisible = false;

            if (HeartedList.Any())
            {
                SelectedUser = HeartedList[0];
            }
        }

        private async Task UpdateSelectionDetailsAsync()
        {
            if (_isCleanedUp) return;
            var selected = SelectedUser;
            if (selected != null)
            {
                UserNpHandle = selected.NpHandle;
                UserStats = $"Hearts: {selected.HeartCount}  |  Total Levels: {selected.TotalLevels}";
                UserSummary = $"Published Level slots summary:\n" +
                              $"• LBP1 Slots: {selected.Lbp1UsedSlots}\n" +
                              $"• LBP2 Slots: {selected.Lbp2UsedSlots}\n" +
                              $"• LBP3 Slots: {selected.Lbp3UsedSlots}";
                IsHeartOverlayVisible = true;

                long expectedRequestId = Interlocked.Increment(ref _currentIconRequestId);

                await LoadUserIconAsync(selected.IconHash, expectedRequestId);
            }
            else
            {
                // Cancel any in-flight icon fetch without disposing it; the owning call disposes its own CTS.
                CancelCts(ref _iconCts);
                UserNpHandle = "";
                UserStats = "";
                UserSummary = "";
                IsHeartOverlayVisible = false;
                IconSource = null;
                IconStatusText = "Select a creator\nto view details";
            }
        }

        private async Task LoadUserIconAsync(string? hash, long expectedRequestId)
        {
            IconSource = null;

            if (string.IsNullOrEmpty(hash) || hash.Length <= 8)
            {
                // No icon for this selection; stop any in-flight fetch from a previously selected user.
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
                var selectedItems = items.Cast<UserItem>().ToList();
                bool isConfirmed = _viewService.Confirm(
                    $"Are you sure you want to remove {selectedItems.Count} creator(s) from your hearted list?",
                    "Confirm Removal");

                if (isConfirmed)
                {
                    // Unselect cleanly before mutating the collection
                    SelectedUser = null;

                    foreach (var item in selectedItems)
                    {
                        HeartedCreatorsManager.Remove(item.NpHandle);
                        HeartedList.Remove(item);
                    }
                    
                    StatusText = $"Removed {selectedItems.Count} creator(s).";

                    if (HeartedList.Any())
                    {
                        SelectedUser = HeartedList[0];
                    }
                }
            }
        }

        private void ExecuteViewUserLevels(object? parameter)
        {
            if (SelectedUser != null)
            {
                RequestClose?.Invoke();
                _viewService.InitiateCreatorSearch(SelectedUser.NpHandle);
            }
        }

        private void ExecuteViewUserContributions(object? parameter)
        {
            if (SelectedUser != null)
            {
                RequestClose?.Invoke();
                _viewService.InitiateContributionsSearch(SelectedUser.NpHandle);
            }
        }

        private void ExecuteViewUserObjects(object? parameter)
        {
            if (SelectedUser != null)
            {
                RequestClose?.Invoke();
                _viewService.InitiateObjectsSearch(SelectedUser.NpHandle);
            }
        }

        private async Task ExecuteDownloadAllLevelsAsync(object? parameter)
        {
            if (SelectedUser != null)
            {
                RequestClose?.Invoke();
                await _viewService.InitiateBatchDownloadAsync(SelectedUser);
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