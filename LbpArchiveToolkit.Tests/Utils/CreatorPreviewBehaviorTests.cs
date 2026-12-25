using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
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
    // inside HandlePreviewOpeningAsync resume back on the owning UI thread, and pumps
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
        public List<string> InitiateUserSearchCalls { get; } = new();
        public void InitiateUserSearch(string npHandle) => InitiateUserSearchCalls.Add(npHandle);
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
    public void HandlePreviewOpeningAsync_CreatorChangedMidFlight_CancelsOldRequestAndDoesNotOverwritePopup(bool aliceThrows)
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

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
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

                // The recycled element's stale state was torn down; the late "Alice"
                // response must not recreate a popup for it.
                Assert.Null(CreatorPreviewBehavior.GetPreviewState(tb));

                // A subsequent hover for the new creator fetches fresh data.
                await CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                var bobState = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(bobState);
                Assert.Equal("Bob", (bobState!.Popup.Child as Border)!.Tag);
                Assert.Equal("Creator not found in database.", ((bobState.Popup.Child as Border)!.Child as TextBlock)?.Text);
            }
            finally
            {
                host.Close();
            }
        });
    }

    private static bool IsLoadingText(Popup popup) =>
        (popup.Child as Border)?.Child is TextBlock tb && tb.Text == "Loading...";

    private static Button? FindCreatorNameButton(DependencyObject root)
    {
        if (root is Button button) return button;
        if (root is Visual visual)
        {
            int count = VisualTreeHelper.GetChildrenCount(visual);
            for (int i = 0; i < count; i++)
            {
                if (FindCreatorNameButton(VisualTreeHelper.GetChild(visual, i)) is { } found)
                    return found;
            }
        }
        return null;
    }

    private static MouseEventArgs NewMouseEventArgs(RoutedEvent routedEvent)
    {
        var args = new MouseEventArgs(Mouse.PrimaryDevice, 0)
        {
            RoutedEvent = routedEvent
        };
        return args;
    }

    private static TextBlock? FindTextBlock(DependencyObject root, string text)
    {
        if (root is TextBlock tb && tb.Text == text) return tb;
        if (root is Visual visual)
        {
            int count = VisualTreeHelper.GetChildrenCount(visual);
            for (int i = 0; i < count; i++)
            {
                if (FindTextBlock(VisualTreeHelper.GetChild(visual, i), text) is { } found)
                    return found;
            }
        }
        return null;
    }

    private static void ClickCreatorNameButton(DependencyObject popupRoot)
    {
        var button = FindCreatorNameButton(popupRoot);
        Assert.NotNull(button);
        button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    [Fact]
    public void HandlePreviewOpeningAsync_PopupClosedMidFlight_CancelsAndAllowsRetry()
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

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                await host.Gates["Alice"].Started;

                CreatorPreviewBehavior.HandlePreviewClosing(tb);
                Assert.True(host.Gates["Alice"].Token.IsCancellationRequested);

                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));

                await openTask;

                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.False(state!.Popup.IsOpen);
                // Tag stays null so the next hover re-fetches instead of sticking on "Loading...".
                Assert.Null((state.Popup.Child as Border)!.Tag);
                Assert.True(IsLoadingText(state.Popup));

                // Retry: a second opening fetches again and populates the preview.
                var retryTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                await host.Gates["Alice"].Started;
                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await retryTask;

                Assert.Equal(2, host.Gates["Alice"].ArmCount);
                Assert.Equal("Alice", (state.Popup.Child as Border)!.Tag);
                Assert.IsType<Grid>((state.Popup.Child as Border)!.Child);
                Assert.Equal("Alice", state.LoadedUser?.NpHandle);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void HandlePreviewOpeningAsync_ValidCreator_PopulatesPreviewAndCachesTag()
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

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                await host.Gates["Alice"].Started;

                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.True(state!.Popup.IsOpen);
                Assert.Equal("Alice", (state.Popup.Child as Border)!.Tag);
                Assert.IsType<Grid>((state.Popup.Child as Border)!.Child);
                Assert.Equal("Alice", state.LoadedUser?.NpHandle);
                Assert.NotNull(FindCreatorNameButton(state.Popup.Child!));

                // Second hover hits the cached tag and returns without another fetch.
                await CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                Assert.Equal(1, host.Gates["Alice"].ArmCount);
                Assert.IsType<Grid>((state.Popup.Child as Border)!.Child);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void HandlePreviewOpeningAsync_UnknownCreator_ShowsNotFoundWithoutClickableName()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                var tb = new TextBlock();
                host.Content = tb;
                CreatorPreviewBehavior.SetCreatorName(tb, "Nobody");

                await CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);

                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.Equal("Nobody", (state!.Popup.Child as Border)!.Tag);
                Assert.Equal("Creator not found in database.", ((state.Popup.Child as Border)!.Child as TextBlock)?.Text);
                Assert.Null(FindCreatorNameButton(state.Popup.Child!));
                Assert.Null(state.LoadedUser);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void ClickingCreatorName_ClosesPopupAndInitiatesUserSearch()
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

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                await host.Gates["Alice"].Started;
                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.True(state!.Popup.IsOpen);

                ClickCreatorNameButton(state.Popup.Child!);

                Assert.False(state.Popup.IsOpen);
                Assert.False(state.OpenTimer.IsEnabled);
                Assert.False(state.CloseTimer.IsEnabled);
                Assert.Equal(new[] { "Alice" }, host.InitiateUserSearchCalls);
                Assert.True(host.IsVisible);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void ClickingCreatorName_FromChildWindow_ClosesChildWindowAndInitiatesUserSearch()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            var child = new Window
            {
                Owner = host,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Opacity = 0,
                Left = -32000,
                Top = -32000
            };
            try
            {
                host.Gates["Alice"] = new StubViewServiceWindow.PreviewGate();

                var tb = new TextBlock();
                child.Content = tb;
                child.Show();
                Assert.True(child.IsVisible);

                CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                await host.Gates["Alice"].Started;
                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.True(state!.Popup.IsOpen);

                ClickCreatorNameButton(state.Popup.Child!);

                Assert.False(state.Popup.IsOpen);
                Assert.False(child.IsVisible);
                Assert.Equal(new[] { "Alice" }, host.InitiateUserSearchCalls);
                Assert.True(host.IsVisible);
            }
            finally
            {
                if (child.IsVisible) child.Close();
                host.Close();
            }
        });
    }

    [Fact]
    public void HandleCreatorNameClicked_EmptyHandle_IsNoOp()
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

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);
                await host.Gates["Alice"].Started;
                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.True(state!.Popup.IsOpen);

                CreatorPreviewBehavior.HandleCreatorNameClicked(tb, "   ");

                Assert.True(state.Popup.IsOpen);
                Assert.Empty(host.InitiateUserSearchCalls);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void MouseEnter_StartsOpenTimerAndOpensPopupAfterDelay()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                var tb = new TextBlock();
                host.Content = tb;
                CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

                tb.RaiseEvent(NewMouseEventArgs(UIElement.MouseEnterEvent));

                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.True(state!.OpenTimer.IsEnabled);
                Assert.False(state.Popup.IsOpen);

                // Pump the dispatcher until the open timer fires and the popup opens.
                for (int i = 0; i < 40 && !state.Popup.IsOpen; i++)
                    await Task.Delay(50);

                Assert.True(state.Popup.IsOpen);
                Assert.False(state.OpenTimer.IsEnabled);
                Assert.Equal("Alice", (state.Popup.Child as Border)!.Tag);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void MouseLeave_BeforeOpenTimerFires_StopsOpenTimerAndPopupStaysClosed()
    {
        RunOnStaThread(() =>
        {
            var host = CreateShownHostWindow();
            try
            {
                var tb = new TextBlock();
                host.Content = tb;
                CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

                tb.RaiseEvent(NewMouseEventArgs(UIElement.MouseEnterEvent));
                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.True(state!.OpenTimer.IsEnabled);

                tb.RaiseEvent(NewMouseEventArgs(UIElement.MouseLeaveEvent));

                Assert.False(state.OpenTimer.IsEnabled);
                Assert.False(state.Popup.IsOpen);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void HandlePreviewClosing_StopsTimersAndClosesPopup()
    {
        RunOnStaThread(() =>
        {
            var host = CreateShownHostWindow();
            try
            {
                var tb = new TextBlock();
                host.Content = tb;
                CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

                tb.RaiseEvent(NewMouseEventArgs(UIElement.MouseEnterEvent));
                var state = CreatorPreviewBehavior.GetPreviewState(tb);
                Assert.NotNull(state);
                Assert.True(state!.OpenTimer.IsEnabled);

                CreatorPreviewBehavior.HandlePreviewClosing(tb);

                Assert.False(state.OpenTimer.IsEnabled);
                Assert.False(state.CloseTimer.IsEnabled);
                Assert.False(state.Popup.IsOpen);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void Hyperlink_Hover_StartsOpenTimerAndOpeningPopulatesClickablePreview()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                host.Gates["Alice"] = new StubViewServiceWindow.PreviewGate();

                var textBlock = new TextBlock();
                var link = new Hyperlink(new Run("Alice"));
                textBlock.Inlines.Add(link);
                host.Content = textBlock;

                CreatorPreviewBehavior.SetCreatorName(link, "Alice");

                link.RaiseEvent(NewMouseEventArgs(ContentElement.MouseEnterEvent));

                var state = CreatorPreviewBehavior.GetPreviewState(link);
                Assert.NotNull(state);
                Assert.True(state!.OpenTimer.IsEnabled);
                Assert.False(state.Popup.IsOpen);

                link.RaiseEvent(NewMouseEventArgs(ContentElement.MouseLeaveEvent));
                Assert.False(state.OpenTimer.IsEnabled);

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(link);
                await host.Gates["Alice"].Started;
                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                Assert.True(state.Popup.IsOpen);
                Assert.Equal("Alice", (state.Popup.Child as Border)!.Tag);
                Assert.Equal("Alice", state.LoadedUser?.NpHandle);
                Assert.NotNull(FindCreatorNameButton(state.Popup.Child!));
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void HandlePreviewOpeningAsync_WithoutViewService_DoesNotOpenPopup()
    {
        RunOnStaThreadAsync(async () =>
        {
            // Unparented element: ResolveViewService has no window/service to find.
            var tb = new TextBlock();
            CreatorPreviewBehavior.SetCreatorName(tb, "Alice");

            await CreatorPreviewBehavior.HandlePreviewOpeningAsync(tb);

            var state = CreatorPreviewBehavior.GetPreviewState(tb);
            Assert.NotNull(state);
            Assert.False(state!.Popup.IsOpen);
            Assert.False(state.HasLoaded);
            Assert.Null(state.LoadedUser);
            Assert.Null((state.Popup.Child as Border)!.Child);
        });
    }

    [Fact]
    public void HandlePreviewOpeningAsync_InsideStaysOpenFalsePopup_RendersPlainNameWithoutClickableButton()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                host.Gates["Alice"] = new StubViewServiceWindow.PreviewGate();

                var targetBorder = new Border();
                var rootGrid = new Grid();
                rootGrid.Children.Add(targetBorder);

                var btn = new Button();
                var popupBorder = new Border { Child = btn };
                var autocompletePopup = new Popup
                {
                    PlacementTarget = targetBorder,
                    Child = popupBorder,
                    StaysOpen = false,
                    IsOpen = true
                };
                rootGrid.Children.Add(autocompletePopup);
                host.Content = rootGrid;

                CreatorPreviewBehavior.SetCreatorName(btn, "Alice");

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(btn);
                await host.Gates["Alice"].Started;
                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                var state = CreatorPreviewBehavior.GetPreviewState(btn);
                Assert.NotNull(state);
                Assert.True(state!.Popup.IsOpen);
                Assert.Equal("Alice", (state.Popup.Child as Border)!.Tag);
                Assert.Equal("Alice", state.LoadedUser?.NpHandle);
                Assert.Null(FindCreatorNameButton(state.Popup.Child!));
                Assert.NotNull(FindTextBlock(state.Popup.Child!, "Alice"));
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Fact]
    public void ClickingCreatorName_InsideStaysOpenTruePopup_ClosesBothPopupsAndInitiatesUserSearch()
    {
        RunOnStaThreadAsync(async () =>
        {
            var host = CreateShownHostWindow();
            try
            {
                host.Gates["Alice"] = new StubViewServiceWindow.PreviewGate();

                var targetBorder = new Border();
                var rootGrid = new Grid();
                rootGrid.Children.Add(targetBorder);

                var btn = new Button();
                var popupBorder = new Border { Child = btn };
                var autocompletePopup = new Popup
                {
                    PlacementTarget = targetBorder,
                    Child = popupBorder,
                    StaysOpen = true,
                    IsOpen = true
                };
                rootGrid.Children.Add(autocompletePopup);
                host.Content = rootGrid;

                CreatorPreviewBehavior.SetCreatorName(btn, "Alice");

                var openTask = CreatorPreviewBehavior.HandlePreviewOpeningAsync(btn);
                await host.Gates["Alice"].Started;
                host.Gates["Alice"].Release((new UserItem { NpHandle = "Alice", HeartCount = 10, Lbp1UsedSlots = 2 }, null));
                await openTask;

                var state = CreatorPreviewBehavior.GetPreviewState(btn);
                Assert.NotNull(state);
                Assert.Equal(PlacementMode.MousePoint, state!.Popup.Placement);
                Assert.True(state.Popup.IsOpen);
                Assert.NotNull(FindCreatorNameButton(state.Popup.Child!));

                ClickCreatorNameButton(state.Popup.Child!);

                Assert.False(state.Popup.IsOpen);
                Assert.False(autocompletePopup.IsOpen);
                Assert.Equal(new[] { "Alice" }, host.InitiateUserSearchCalls);
            }
            finally
            {
                host.Close();
            }
        });
    }
}
