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

        // Every in-flight load task (including superseded ones) so callers can await
        // completion of all background file reads before deleting or recreating the log folder.
        private readonly HashSet<Task> _activeLoadTasks = new();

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

        /// <summary>
        /// Awaits every in-flight (including superseded) background load so no file reads outlive the call.
        /// </summary>
        internal async Task WaitForAllLoadsAsync()
        {
            while (true)
            {
                Task[] pending;
                lock (_loadSync)
                {
                    if (_activeLoadTasks.Count == 0)
                    {
                        return;
                    }
                    pending = new Task[_activeLoadTasks.Count];
                    _activeLoadTasks.CopyTo(pending);
                }
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
        }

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

            // Track all in-flight loads (superseded ones included) so WaitForAllLoadsAsync can
            // guarantee no background read outlives the test/consumer's cleanup.
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_loadSync)
            {
                _activeLoadTasks.Add(tcs.Task);
            }
            void Done()
            {
                lock (_loadSync)
                {
                    _activeLoadTasks.Remove(tcs.Task);
                }
                tcs.TrySetResult();
            }
            _ = task.ContinueWith(_ => Done(), TaskScheduler.Default);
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
                    // Skip disk I/O entirely if the load was cancelled before its work item started.
                    cts.Token.ThrowIfCancellationRequested();

                    if (!File.Exists(filePath))
                    {
                        return (false, "No entries have been recorded yet.");
                    }

                    try
                    {
                        // Allows other threads to write (and delete/truncate) while this read is in flight.
                        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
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
                        // Awaited (rather than fire-and-forget) so any in-flight read finishes
                        // before the file handle is reused. FileShare.Delete keeps the truncate
                        // compatible with concurrent open read handles.
                        await Task.Run(() =>
                        {
                            if (File.Exists(filePath))
                            {
                                using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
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