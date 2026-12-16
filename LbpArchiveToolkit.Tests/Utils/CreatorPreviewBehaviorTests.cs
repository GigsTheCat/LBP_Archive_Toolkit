using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Threading;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.Utils;

public class CreatorPreviewBehaviorTests
{
    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    // Runs the async body on an STA thread with a live Dispatcher so that continuations
    // inside HandleToolTipOpeningAsync resume back on the owning UI thread, and pumps
    // messages until the body (including stale-response guards) has finished.
    private static void RunOnStaThreadAsync(Func<Task> asyncBody)
    {
        Exception? captured = null;
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(new Action(() =>
            {
                // Marshal awaits back onto the dispatcher so UI objects stay thread-affine.
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                asyncBody().ContinueWith(
                    t =>
                    {
                        if (t.Exception != null) captured = t.Exception.GetBaseException();
                        frame.Continue = false;
                        done.Set();
                    },
                    TaskScheduler.Default);
            }));
            Dispatcher.PushFrame(frame);
            done.Wait();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private sealed class StubViewServiceWindow : Window, IViewService
    {
        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new NotImplementedException();
        public HttpClient HttpClient => SharedHttpClientProvider.Instance;
        public IReadOnlyDictionary<string, string> AvailableThemes => new Dictionary<string, string>();
        public void InitiateCreatorSearch(string npHandle) { }
        public void InitiateContributionsSearch(string npHandle) { }
        public void InitiateObjectsSearch(string npHandle) { }
        public Task InitiateBatchDownloadAsync(UserItem user) => Task.CompletedTask;
        public void ClearSavedLevels() { }
        public bool ShowInputDialog(string message, string title, string defaultText, out string inputText) { inputText = ""; return false; }
        public bool ShowMissingDatabaseDialog() => false;
        public void ApplyTheme(string themeName) { }
        public bool ShowSettingsDialog() => false;
        public (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties) => null;
        public void ShowToast(string message, string targetElementName) { }
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }
        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked) { }
        public bool Confirm(string message, string title) => false;
        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked) { isChecked = false; return false; }
        public void Alert(string message, string title) { }
        public void OpenBackupManager() { }
        public void OpenHeartedLevels() { }
        public void OpenHeartedCreators() { }
        public void OpenPlaylists() { }
        public void ShowAddToPlaylistDialog(LevelItem level) { }
        public void OpenDownloads() { }
        public void OpenLogViewer() { }
        public void OpenAbout() { }
        public IProgressDialog ShowProgressWindow(string title) => throw new NotImplementedException();
        public string? ShowOpenFileDialog(string filter, string title) => null;
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => null;
        public string? ShowOpenFolderDialog(string title) => null;
        public string? ShowImageCropDialog(string imagePath) => null;
        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable) => default;
        public void ShowTextureViewerDialog(string backupPath, string levelName) { }
        public void SetClipboardText(string text) { }
        public void SetClipboardImage(object image) { }
        public void OpenUrl(string url) { }
        public void OpenDirectory(string path) { }
        public object? LoadImage(string filePath) => null;
        public (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true) => default;
        public Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) =>
            ((IViewService)this).LoadCreatorPreviewAsync(creatorName, CancellationToken.None);

        public sealed class PreviewGate
        {
            private TaskCompletionSource<(UserItem? user, object? icon)> _tcs =
                new TaskCompletionSource<(UserItem?, object?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            private System.Threading.Tasks.Task _started = System.Threading.Tasks.Task.CompletedTask;

            public CancellationToken Token { get; private set; }
            public Task Started => _started;
            public int ArmCount { get; private set; }

            public void Arm(CancellationToken token)
            {
                ArmCount++;
                _tcs = new TaskCompletionSource<(UserItem?, object?)>(TaskCreationOptions.RunContinuationsAsynchronously);
                Token = token;
                var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _started = started.Task;
                started.TrySetResult(true);
            }

            public Task<(UserItem? user, object? icon)> Task => _tcs.Task;

            public void Release((UserItem? user, object? icon) result) => _tcs.TrySetResult(result);
            public void ReleaseException(Exception ex) => _tcs.TrySetException(ex);
        }

        public Dictionary<string, PreviewGate> Gates { get; } = new Dictionary<string, PreviewGate>();

        Task<(UserItem? user, object? icon)> IViewService.LoadCreatorPreviewAsync(string creatorName, CancellationToken token)
        {
            if (Gates.TryGetValue(creatorName, out var gate))
            {
                gate.Arm(token);
                return gate.Task;
            }
            return Task.FromResult<(UserItem?, object?)>((null, null));
        }

        public byte[] CreateIconFromImage(string filePath) => Array.Empty<byte>();
        public void SaveImageToFile(object image, string filePath) { }
        public void InvokeOnUIThread(Action action) => action();
        public Task InvokeOnUIThreadAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private static StubViewServiceWindow CreateShownHostWindow()
    {
        var host = new StubViewServiceWindow
        {
            Width = 0,
            Height = 0,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Opacity = 0,
            Left = -32000,
            Top = -32000
        };
        host.Show();
        return host;
    }

    [Fact]
    public void ResolveViewService_FindsServiceInChildWindowViaOwnerAndAttachedProperty()
    {
        RunOnStaThread(() =>
        {
            var host = CreateShownHostWindow();
            try
            {
                var childWithOwner = new Window { Owner = host };
                var tbInOwnerChild = new TextBlock();
                childWithOwner.Content = tbInOwnerChild;

                Assert.Same(host, CreatorPreviewBehavior.ResolveViewService(tbInOwnerChild));

                var childWithAttached = new Window();
                CreatorPreviewBehavior.SetViewService(childWithAttached, host);
                var tbInAttachedChild = new TextBlock();
                childWithAttached.Content = tbInAttachedChild;

                Assert.Same(host, CreatorPreviewBehavior.ResolveViewService(tbInAttachedChild));
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void ResolveViewService_FindsServiceForHyperlinkInContributorsDialog()
    {
        RunOnStaThread(() =>
        {
            var host = CreateShownHostWindow();
            try
            {
                var dialog = new Window { Owner = host };
                var textBlock = new TextBlock();
                var link = new Hyperlink(new Run("Creator"));
                textBlock.Inlines.Add(link);
                dialog.Content = textBlock;

                Assert.Same(host, CreatorPreviewBehavior.ResolveViewService(link));
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void ResolveViewService_FindsServiceInsidePopupViaPlacementTarget()
    {
        RunOnStaThread(() =>
        {
            var host = CreateShownHostWindow();
            try
            {
                var targetBorder = new Border();
                var rootGrid = new Grid();
                rootGrid.Children.Add(targetBorder);

                var buttonInPopup = new Button();
                var popupBorder = new Border { Child = buttonInPopup };
                var popup = new Popup
                {
                    PlacementTarget = targetBorder,
                    Child = popupBorder
                };
                rootGrid.Children.Add(popup);
                host.Content = rootGrid;
                popup.IsOpen = true;

                Assert.Same(host, CreatorPreviewBehavior.ResolveViewService(buttonInPopup));
                popup.IsOpen = false;
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandleToolTipOpeningAsync_CreatorChangedMidFlight_CancelsOldRequestAndDoesNotOverwriteTooltip(bool aliceThrows)
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                host.Gates["Alice"] = new StubViewServiceWindow.PreviewGate();

                var tb = new TextBlock();
                host.Content = tb;

                CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

                var openTask = CreatorPreviewBehavior.HandleToolTipOpeningAsync(tb);
                await host.Gates["Alice"].Started;

                // Simulate a DataGrid recycling the cell to another row while "Alice" is in flight.
                CreatorPreviewBehavior.SetCreatorName(tb, "Bob");
                Assert.True(host.Gates["Alice"].Token.IsCancellationRequested);

                if (aliceThrows)
                {
                    host.Gates["Alice"].ReleaseException(new InvalidOperationException("stale fetch"));
                }
                else
                {
                    host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                }

                await openTask;

                var toolTip = tb.ToolTip as ToolTip;
                Assert.NotNull(toolTip);
                Assert.Null(toolTip!.Tag);
                Assert.True(IsLoadingText(toolTip));
            }
            finally
            {
                host.Close();
            }
        });
    }

    private static bool IsLoadingText(ToolTip toolTip) =>
        (toolTip.Content as TextBlock)?.Text == "Loading..." || (toolTip.Content as string) == "Loading...";

    [Fact]
    public void HandleToolTipOpeningAsync_ToolTipClosedMidFlight_CancelsAndAllowsRetry()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                host.Gates["Alice"] = new StubViewServiceWindow.PreviewGate();

                var tb = new TextBlock();
                host.Content = tb;

                CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

                var openTask = CreatorPreviewBehavior.HandleToolTipOpeningAsync(tb);
                await host.Gates["Alice"].Started;

                CreatorPreviewBehavior.HandleToolTipClosing(tb);
                Assert.True(host.Gates["Alice"].Token.IsCancellationRequested);

                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));

                await openTask;

                var toolTip = tb.ToolTip as ToolTip;
                Assert.NotNull(toolTip);
                // Tag stays null so the next hover re-fetches instead of sticking on "Loading...".
                Assert.Null(toolTip!.Tag);
                Assert.True(IsLoadingText(toolTip));
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void HandleToolTipOpeningAsync_ValidCreator_PopulatesPreviewAndCachesTag()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                host.Gates["Alice"] = new StubViewServiceWindow.PreviewGate();

                var tb = new TextBlock();
                host.Content = tb;

                CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

                var openTask = CreatorPreviewBehavior.HandleToolTipOpeningAsync(tb);
                await host.Gates["Alice"].Started;

                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                var toolTip = tb.ToolTip as ToolTip;
                Assert.NotNull(toolTip);
                Assert.Equal("Alice", toolTip!.Tag);
                Assert.IsType<Grid>(toolTip.Content);

                // Second hover hits the cached tag and returns without another fetch.
                await CreatorPreviewBehavior.HandleToolTipOpeningAsync(tb);
                Assert.Equal(1, host.Gates["Alice"].ArmCount);
                Assert.IsType<Grid>(toolTip.Content);
            }
            finally
            {
                host.Close();
            }
        });
    }
}
