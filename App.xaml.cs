using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace LbpArchiveToolkit;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static Mutex? _instanceMutex;
    private static bool _ownsMutex;

    internal static bool TryAcquireSingleInstanceMutex(string mutexName, out Mutex? mutex)
    {
        mutex = new Mutex(true, mutexName, out bool createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            mutex = null;
            return false;
        }
        return true;
    }

    internal static void ReleaseSingleInstanceMutex(ref Mutex? mutex, ref bool ownsMutex)
    {
        if (mutex != null)
        {
            if (ownsMutex)
            {
                try { mutex.ReleaseMutex(); }
                catch (ApplicationException) { }
                ownsMutex = false;
            }
            mutex.Dispose();
            mutex = null;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        const string mutexName = @"Local\LbpArchiveToolkit_SingleInstanceMutex";

        _ownsMutex = TryAcquireSingleInstanceMutex(mutexName, out _instanceMutex);

        if (!_ownsMutex)
        {
            MessageBox.Show("Another instance of LBP Archive Toolkit is already running.", "App Already Running", MessageBoxButton.OK, MessageBoxImage.Information);
            Current.Shutdown();
            return;
        }

        base.OnStartup(e);
        this.DispatcherUnhandledException += App_DispatcherUnhandledException;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ReleaseSingleInstanceMutex(ref _instanceMutex, ref _ownsMutex);

        LogManager.Shutdown();

        base.OnExit(e);
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            string appDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LbpArchiveToolkit");
            Directory.CreateDirectory(appDataFolder);

            string crashLogPath = Path.Combine(appDataFolder, "crash_log.txt");
            string errorMsg = $"[{DateTime.Now}] Unhandled Exception:\n{e.Exception.GetType().Name}: {e.Exception.Message}\n\nStack Trace:\n{e.Exception.StackTrace}\n\n";

            File.AppendAllText(crashLogPath, errorMsg);

            var result = MessageBox.Show($"A fatal error occurred and the application must close.\n\nError: {e.Exception.Message}\n\nA crash log has been saved to:\n{crashLogPath}\n\nWould you like to open the folder containing the crash log now?",
                            "Fatal Error", MessageBoxButton.YesNo, MessageBoxImage.Error);

            if (result == MessageBoxResult.Yes)
            {
                string folderPath = Path.GetDirectoryName(crashLogPath) ?? crashLogPath;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = folderPath, UseShellExecute = true, Verb = "open" });
            }
        }
        catch
        {
            // If the IO/Logging subsystem fails, exit safely to prevent infinite loops
        }

        e.Handled = true;
        Current.Shutdown(1);
    }
}

public static class LogManager
{
    private static readonly string AppDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LbpArchiveToolkit");
    private static readonly string LogPath = Path.Combine(AppDataFolder, "debug_log.txt");
    // Lazily created so shutting down without logging anything never touches the log file or a processor task.
    private static readonly Lazy<LogQueueProcessor> _processor = new(() => new LogQueueProcessor(LogPath));

    public static void Log(string context, Exception ex)
    {
        try
        {
            string logMessage = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ERROR in {context}: {ex.GetType().Name} - {ex.Message}{Environment.NewLine}{ex.StackTrace}{Environment.NewLine}{Environment.NewLine}";
            _processor.Value.Enqueue(logMessage);
        }
        catch { }
    }

    public static void LogInfo(string context, string message)
    {
        try
        {
            string logMessage = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] INFO in {context}: {message}{Environment.NewLine}{Environment.NewLine}";
            _processor.Value.Enqueue(logMessage);
        }
        catch { }
    }

    /// <summary>
    /// Flushes and disposes the log processor so entries enqueued just before exit are not lost.
    /// </summary>
    internal static void Shutdown()
    {
        if (!_processor.IsValueCreated)
        {
            return;
        }

        try
        {
            _processor.Value.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch { }
    }

    internal static Task ClearDebugLogAsync() => _processor.Value.ClearAsync();

    internal sealed class LogQueueProcessor : IAsyncDisposable
    {
        private readonly record struct LogWorkItem(string? Message, TaskCompletionSource? Completion, bool Truncate = false);

        private readonly string _logPath;
        private readonly long _maxLogBytes;
        private readonly Channel<LogWorkItem> _channel = Channel.CreateUnbounded<LogWorkItem>(new UnboundedChannelOptions { SingleReader = true });
        private readonly Task _processorTask;

        public LogQueueProcessor(string logPath, long maxLogBytes = 5 * 1024 * 1024)
        {
            _logPath = logPath;
            _maxLogBytes = maxLogBytes;
            _processorTask = Task.Run(ProcessLogQueueAsync);
        }

        public void Enqueue(string message)
        {
            _channel.Writer.TryWrite(new LogWorkItem(message, null));
        }

        public Task FlushAsync() => SendControlAsync(truncate: false);

        public async Task ClearAsync()
        {
            if (await SendControlAsync(truncate: true))
            {
                return;
            }

            if (File.Exists(_logPath))
            {
                using var fs = new FileStream(_logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            }
        }

        private async Task<bool> SendControlAsync(bool truncate)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_channel.Writer.TryWrite(new LogWorkItem(null, tcs, truncate)))
            {
                await Task.WhenAny(tcs.Task, _processorTask);
                if (tcs.Task.IsCompleted)
                {
                    await tcs.Task;
                    return true;
                }
            }

            return false;
        }

        private async Task ProcessLogQueueAsync()
        {
            try
            {
                string? directory = Path.GetDirectoryName(_logPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                // Opened read/write with an explicit seek to the end: FileMode.Append pairs only with
                // write-only access and forbids truncation, which SetLength requires for rotation.
                using var fs = new FileStream(_logPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, 4096, useAsync: true);
                fs.Seek(0, SeekOrigin.End);
                using var writer = new StreamWriter(fs, System.Text.Encoding.UTF8, 4096, leaveOpen: true) { AutoFlush = true };

                await foreach (var item in _channel.Reader.ReadAllAsync())
                {
                    if (item.Completion is { } controlTcs)
                    {
                        try
                        {
                            await writer.FlushAsync();
                            fs.Flush(flushToDisk: true);
                            if (item.Truncate)
                            {
                                fs.SetLength(0);
                                fs.Seek(0, SeekOrigin.Begin);
                            }
                            controlTcs.TrySetResult();
                        }
                        catch (Exception ex)
                        {
                            controlTcs.TrySetException(ex);
                        }
                        continue;
                    }

                    if (item.Message is null)
                    {
                        continue;
                    }

                    try
                    {
                        // Re-sync position if the file was truncated or modified externally (e.g. FileMode.Create)
                        // so the next write does not leave leading NUL bytes at the old offset.
                        long currentLength = fs.Length;
                        if (fs.Position != currentLength)
                        {
                            fs.Seek(0, SeekOrigin.End);
                        }

                        if (currentLength > _maxLogBytes)
                        {
                            // Flush buffered data before truncating, then rewind so subsequent writes start at 0.
                            await writer.FlushAsync();
                            fs.Flush(flushToDisk: true);
                            fs.SetLength(0);
                            fs.Seek(0, SeekOrigin.Begin);
                            await writer.WriteAsync($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] --- log rotated (size limit reached) ---{Environment.NewLine}");
                        }
                        await writer.WriteAsync(item.Message);
                    }
                    catch { }
                }
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            _channel.Writer.TryComplete();
            await _processorTask;
        }
    }
}