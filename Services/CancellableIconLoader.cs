using LbpArchiveToolkit.ViewModels;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace LbpArchiveToolkit.Services
{
    /// <summary>
    /// Single-slot icon fetch with request-id staleness checks and a cancel-on-replace /
    /// dispose-in-finally CTS lifecycle, shared by every icon-loading ViewModels so the
    /// cancel/stale-guard logic only exists in one place. Follows the same contract as
    /// ViewModelBase.ReplaceCts/ReleaseCts/CancelCts: a superseded CTS is cancelled but never
    /// disposed by anyone except the fetch that created it (in its finally block), so an
    /// unwinding task that still observes its token can never hit ObjectDisposedException.
    /// </summary>
    internal sealed class CancellableIconLoader
    {
        private readonly System.Threading.Lock _ctsLock = new();
        private CancellationTokenSource? _cts;
        private long _requestId;

        // Cancel the current fetch and invalidate the current request without disposing the CTS;
        // the owning fetch disposes its own CTS as it unwinds.
        public void CancelPending()
        {
            Interlocked.Increment(ref _requestId);
            lock (_ctsLock)
            {
                if (_cts == null) return;
                try { _cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        /// <summary>
        /// Loads the icon for <paramref name="hash"/> and applies the result through the supplied
        /// callbacks, dropping the result if it was superseded, cancelled, or rejected by
        /// <paramref name="canApply"/>. A null/short hash cancels any in-flight fetch and shows the
        /// provided no-icon status. Continues on the caller's synchronization context (no
        /// ConfigureAwait(false)) so the callbacks always run on the UI thread that started the
        /// selection change. Icon fetches never touch the database, so they never participate in
        /// DB tracking.
        /// </summary>
        public async Task LoadAsync(
            string? hash,
            IViewService viewService,
            Action<object?> setIconSource,
            Action<string> setIconStatus,
            Func<bool>? canApply = null,
            int preferredGame = 0)
        {
            long expectedRequestId = Interlocked.Increment(ref _requestId);
            setIconSource(null);

            bool isGuid = !string.IsNullOrEmpty(hash) && hash.Length <= 8;
            if (string.IsNullOrEmpty(hash) || (isGuid && (!GameDataService.IsConfigured || !GameDataService.TryParseGuid(hash, out _))))
            {
                CancelPending();
                setIconStatus("No Icon Available");
                return;
            }

            setIconStatus("Loading Icon...");

            CancellationTokenSource cts;
            lock (_ctsLock)
            {
                var prev = _cts;
                cts = new CancellationTokenSource();
                _cts = cts;
                if (prev != null)
                {
                    try { prev.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }

            bool isCancelled = false;
            object? bmp = null;
            var token = cts.Token;

            try
            {
                // No ConfigureAwait(false): everything after this await (canApply, setIconSource,
                // setIconStatus) must resume on the caller's UI SynchronizationContext.
                bmp = await IconLoaderService.LoadIconSourceAsync(hash, viewService.HttpClient, viewService, token, preferredGame);
                isCancelled = token.IsCancellationRequested;
            }
            catch (OperationCanceledException)
            {
                isCancelled = true;
            }
            finally
            {
                lock (_ctsLock)
                {
                    if (ReferenceEquals(_cts, cts)) _cts = null;
                }
                cts.Dispose();
            }

            if (isCancelled || token.IsCancellationRequested) return;
            if (expectedRequestId != Interlocked.Read(ref _requestId)) return;
            if (canApply != null && !canApply()) return;

            if (bmp != null)
            {
                setIconSource(bmp);
                setIconStatus("");
            }
            else
            {
                setIconStatus(isGuid ? "No Icon Available" : "Icon offline\nor missing.");
            }
        }
    }
}