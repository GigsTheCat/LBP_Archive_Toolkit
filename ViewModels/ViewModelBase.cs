using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class ViewModelBase : INotifyPropertyChanged
    {
        public ICommand CopyImageCommand { get; }
        public ICommand SaveImageCommand { get; }

        protected readonly IViewService? BaseViewService;

        // CTS lifecycle helpers (shared with the child windows): callers cancel the previous CTS when
        // replacing it, but never dispose it. The owning operation disposes its own CTS in its finally
        // block, only after every await that observes its token has finished. Disposing a CTS while an
        // unwinding background task still touches its token throws ObjectDisposedException.
        protected readonly System.Threading.Lock CtsLock = new();

        protected CancellationTokenSource ReplaceCts(ref CancellationTokenSource? slot)
        {
            var newCts = new CancellationTokenSource();
            CancellationTokenSource? prev;
            lock (CtsLock) { prev = slot; slot = newCts; }
            if (prev != null)
            {
                try { prev.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            return newCts;
        }

        protected void ReleaseCts(ref CancellationTokenSource? slot, CancellationTokenSource cts)
        {
            lock (CtsLock)
            {
                if (ReferenceEquals(slot, cts)) slot = null;
            }
            cts.Dispose();
        }

        // Cancel without disposing; the owning operation disposes its own CTS.
        protected void CancelCts(ref CancellationTokenSource? slot)
        {
            lock (CtsLock)
            {
                if (slot == null) return;
                try { slot.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        public ViewModelBase(IViewService? viewService = null)
        {
            BaseViewService = viewService;
            CopyImageCommand = new RelayCommand(ExecuteCopyImage);
            SaveImageCommand = new RelayCommand(ExecuteSaveImage);
        }

        private void ExecuteCopyImage(object? parameter)
        {
            if (parameter != null && BaseViewService != null)
            {
                try
                {
                    BaseViewService.SetClipboardImage(parameter);
                    BaseViewService.ShowToast("Image Copied!", "Mouse");
                }
                catch (Exception ex)
                {
                    LogManager.Log("ViewModelBase.ExecuteCopyImage", ex);
                    BaseViewService.Alert($"Failed to copy image:\n{ex.Message}", "Error");
                }
            }
        }

        private void ExecuteSaveImage(object? parameter)
        {
            if (parameter != null && BaseViewService != null)
            {
                string? fileName = BaseViewService.ShowSaveFileDialog("PNG Image|*.png", "Save Image", "icon.png");

                if (fileName != null)
                {
                    try
                    {
                        BaseViewService.SaveImageToFile(parameter, fileName);
                        BaseViewService.ShowToast("Image Saved!", "ContextElement");
                    }
                    catch (Exception ex)
                    {
                        LogManager.Log("ViewModelBase.ExecuteSaveImage", ex);
                        BaseViewService.Alert($"Failed to save image:\n{ex.Message}", "Error");
                    }
                }
            }
        }

        protected async Task RunSafeAsync(Func<Task> action, string context, bool showErrorAlert = false)
        {
            try
            {
                await action();
            }
            catch (OperationCanceledException)
            {
                // Expected when superseded or cancelled
            }
            catch (Exception ex)
            {
                LogManager.Log(context, ex);
                if (showErrorAlert)
                {
                    BaseViewService?.Alert($"An unexpected error occurred:\n{ex.Message}", "Error");
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }
}
