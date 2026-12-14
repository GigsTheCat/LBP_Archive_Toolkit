using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class LogViewerWindowViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private readonly string _logFolder;
        private readonly Func<Task>? _clearDebugLogAsync;

        private readonly object _loadSync = new();
        private CancellationTokenSource? _loadCts;
        private long _loadGeneration;
        private bool _isCleanedUp;

        public int SelectedLogIndex
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    StartLoadSelectedLogAsync();
                }
            }
        } = 0;

        public string LogText { get; set => SetProperty(ref field, value); } = "Reading log file...";

        public bool HasLogContent
        {
            get;
            private set
            {
                if (SetProperty(ref field, value))
                {
                    (CopyCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// The active (or most recent) background load so callers and tests can await it.
        /// </summary>
        internal Task CurrentLoadTask { get; private set; } = Task.CompletedTask;

        public ICommand OpenFolderCommand { get; }
        public ICommand CopyCommand { get; }
        public ICommand EraseCommand { get; }

        public LogViewerWindowViewModel(IViewService viewService)
            : this(viewService, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LbpArchiveToolkit"), () => LogManager.ClearDebugLogAsync())
        {
        }

        internal LogViewerWindowViewModel(IViewService viewService, string logFolder, Func<Task>? clearDebugLogAsync = null) : base(viewService)
        {
            _viewService = viewService;
            _logFolder = logFolder;
            _clearDebugLogAsync = clearDebugLogAsync;

            OpenFolderCommand = new RelayCommand(ExecuteOpenFolder);
            CopyCommand = new RelayCommand(ExecuteCopy, _ => HasLogContent);
            EraseCommand = new AsyncRelayCommand(ExecuteEraseAsync, onError: ex => _viewService.Alert($"Failed to erase file:\n{ex.Message}", "Error"));

            StartLoadSelectedLogAsync();
        }

        /// <summary>
        /// Cancels any in-flight load and blocks superseded loads from updating LogText.
        /// </summary>
        public void Cleanup()
        {
            _isCleanedUp = true;
            lock (_loadSync)
            {
                try { _loadCts?.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        private Task StartLoadSelectedLogAsync()
        {
            var task = RunSafeAsync(LoadSelectedLogAsync, "LogViewerWindowViewModel.LoadSelectedLogAsync");
            CurrentLoadTask = task;
            return task;
        }

        private async Task LoadSelectedLogAsync()
        {
            if (_isCleanedUp)
            {
                return;
            }

            int targetIndex = SelectedLogIndex;
            long generation = Interlocked.Increment(ref _loadGeneration);

            CancellationTokenSource cts;
            lock (_loadSync)
            {
                var prev = _loadCts;
                cts = new CancellationTokenSource();
                _loadCts = cts;
                prev?.Cancel();
            }

            string fileName = targetIndex == 0 ? "debug_log.txt" : "crash_log.txt";
            string filePath = Path.Combine(_logFolder, fileName);

            (bool hasContent, string text) result;
            try
            {
                HasLogContent = false;
                (CopyCommand as IRaiseCanExecuteCommand)?.RaiseCanExecuteChanged();
                LogText = "Reading log file...";

                result = await Task.Run(() =>
                {
                    cts.Token.ThrowIfCancellationRequested();

                    if (!File.Exists(filePath))
                    {
                        return (false, "No entries have been recorded yet.");
                    }

                    try
                    {
                        // Opens the stream safely allowing other active threads to write without triggering crash errors
                        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var sr = new StreamReader(fs, Encoding.UTF8);
                        return (true, sr.ReadToEnd());
                    }
                    catch (Exception ex)
                    {
                        return (false, $"Failed to read file:\n{ex.Message}");
                    }
                }, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer load or shut down; do not overwrite LogText.
                return;
            }
            finally
            {
                lock (_loadSync)
                {
                    if (ReferenceEquals(_loadCts, cts))
                    {
                        _loadCts = null;
                    }
                }
                cts.Dispose();
            }

            if (_isCleanedUp || generation != Volatile.Read(ref _loadGeneration) || SelectedLogIndex != targetIndex)
            {
                return;
            }

            HasLogContent = result.hasContent && !string.IsNullOrWhiteSpace(result.text);
            LogText = result.hasContent && string.IsNullOrWhiteSpace(result.text) ? "File is currently empty." : result.text;
        }

        private void ExecuteOpenFolder(object? parameter)
        {
            try
            {
                if (Directory.Exists(_logFolder))
                {
                    _viewService.OpenDirectory(_logFolder);
                }
                else
                {
                    _viewService.Alert("Log directory does not exist yet.", "Notice");
                }
            }
            catch (Exception ex)
            {
                _viewService.Alert($"Failed to open directory:\n{ex.Message}", "Error");
            }
        }

        private void ExecuteCopy(object? parameter)
        {
            if (!HasLogContent || string.IsNullOrEmpty(LogText))
            {
                return;
            }

            try
            {
                _viewService.SetClipboardText(LogText);
                _viewService.Alert("Log contents copied to clipboard.", "Success");
            }
            catch (Exception ex)
            {
                _viewService.Alert($"Failed to copy text:\n{ex.Message}", "Error");
            }
        }

        private async Task ExecuteEraseAsync(object? parameter)
        {
            int targetIndex = SelectedLogIndex;
            string logName = targetIndex == 0 ? "Debug Log" : "Crash Log";
            string fileName = targetIndex == 0 ? "debug_log.txt" : "crash_log.txt";
            string filePath = Path.Combine(_logFolder, fileName);

            bool confirm = _viewService.Confirm($"Are you sure you want to erase the {logName}? This action cannot be undone.", "Erase Log File");
            if (confirm)
            {
                try
                {
                    if (targetIndex == 0 && _clearDebugLogAsync != null)
                    {
                        if (File.Exists(filePath))
                        {
                            await _clearDebugLogAsync();
                        }
                    }
                    else
                    {
                        await Task.Run(() =>
                        {
                            if (File.Exists(filePath))
                            {
                                // Truncates the file to 0 bytes safely instead of deleting to bypass occasional thread handles locks
                                using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                            }
                        });
                    }

                    if (_isCleanedUp)
                    {
                        return;
                    }

                    // Cancels/supersedes any load still in flight so it cannot restore pre-erase contents.
                    await StartLoadSelectedLogAsync();
                }
                catch (Exception ex)
                {
                    _viewService.Alert($"Failed to erase file:\n{ex.Message}", "Error");
                }
            }
        }
    }
}