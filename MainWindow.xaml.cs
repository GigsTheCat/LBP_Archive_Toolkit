using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.ViewModels;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace LbpArchiveToolkit
{
    public partial class MainWindow : Window, IViewService
    {
        private MainWindowViewModel _viewModel;
        private CancellationTokenSource? _toastCts;
        private CancellationTokenSource? _updateCheckCts;

        // --- IViewService & Passthroughs ---
        public HttpClient HttpClient => Services.SharedHttpClientProvider.Instance;
        public bool HasContributorsTable => _viewModel.IsContributorsVisible;
        public bool HasObjectContributorsTable => _viewModel.IsObjectContributorsVisible;
        public Services.DatabaseService DatabaseService => _viewModel.DatabaseService;
        public IReadOnlyDictionary<string, string> AvailableThemes => LbpArchiveToolkit.Themes.ThemeManager.AvailableThemes;
        
        public void InitiateCreatorSearch(string npHandle) => _viewModel.InitiateCreatorSearch(npHandle);
        public void InitiateContributionsSearch(string npHandle) => _viewModel.InitiateContributionsSearch(npHandle);
        public void InitiateObjectsSearch(string npHandle) => _viewModel.InitiateObjectsSearch(npHandle);
        public Task InitiateBatchDownloadAsync(UserItem user) => _viewModel.BatchDownloadAsync(user);
        public void ClearSavedLevels() => _viewModel.ClearSavedLevels();
        // --------------------------------------------------------------

        public MainWindow()
        {
            InitializeComponent();

            ConfigManager.LoadConfig();
            SavedLevelsManager.Load(ConfigManager.LegacySavedLevels);
            HeartedLevelsManager.Load();
            HeartedCreatorsManager.Load();
            PlaylistsManager.Load();

            LbpArchiveToolkit.Themes.ThemeManager.ApplyTheme(ConfigManager.Theme);

            _viewModel = new MainWindowViewModel(this);
            DataContext = _viewModel;
            _viewModel.PropertyChanged += Vm_PropertyChanged;

            LbpArchiveToolkit.Utils.WindowPositionManager.RestorePosition(this);
            LbpArchiveToolkit.Utils.BorderlessWindowFix.Apply(this);

            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(ContextMenu_Opened));

            this.SourceInitialized += (s, e) =>
            {
                if (ConfigManager.IsMaximized) this.WindowState = WindowState.Maximized;
            };

            Loaded += MainWindow_Loaded;
        }

        private void TxtDescription_Copy_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = _viewModel.SelectedLevel != null && !string.IsNullOrEmpty(_viewModel.SelectedLevel.Description);
            e.Handled = true;
        }

        private void TxtDescription_Copy_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            try
            {
                string textToCopy = string.Empty;
                
                if (!txtDescription.Selection.IsEmpty)
                {
                    textToCopy = txtDescription.Selection.Text;
                }
                else if (_viewModel.SelectedLevel != null)
                {
                    textToCopy = _viewModel.SelectedLevel.Description ?? string.Empty;
                }

                if (!string.IsNullOrEmpty(textToCopy))
                {
                    Clipboard.SetText(textToCopy);
                    ShowToast("Copied!", "Mouse");
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("TxtDescription_Copy", ex);
            }
            e.Handled = true;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                await _viewModel.LoadDataAsync(true);

                // If the window is already closing/unloaded, don't touch UI or dialogs post-teardown.
                if (!IsLoaded) return;

                try
                {
                    colClears.Visibility = _viewModel.HasCompletionData ? Visibility.Visible : Visibility.Collapsed;
                }
                catch (Exception ex)
                {
                    // HasCompletionData can throw (e.g. SqliteException on a corrupt/locked DB);
                    // keep the column collapsed rather than crashing the app.
                    LogManager.Log("MainWindow.MainWindow_Loaded.HasCompletionData", ex);
                }

                _updateCheckCts = new CancellationTokenSource();
                _ = Services.UpdateService.CheckForUpdatesAsync(this, HttpClient, _updateCheckCts.Token);
            }
            catch (Exception ex)
            {
                LogManager.Log("MainWindow.MainWindow_Loaded", ex);
                if (IsLoaded)
                {
                    Alert($"Failed to complete startup initialization:\n{ex.Message}", "Startup Warning");
                }
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_toastCts != null)
            {
                _toastCts.Cancel();
                _toastCts.Dispose();
                _toastCts = null;
            }

            if (_updateCheckCts != null)
            {
                _updateCheckCts.Cancel();
                _updateCheckCts.Dispose();
                _updateCheckCts = null;
            }
            notificationToastPopup.PlacementTarget = null;
            _lastContextElement = null;

            LbpArchiveToolkit.Utils.WindowPositionManager.SavePosition(this);
            // Teardown mode: SaveState(isShuttingDown: true) cancels work and defers the
            // DatabaseService disposal until in-flight operations unwind. Deliberately not
            // calling _viewModel.Dispose() here — a synchronous dispose on the UI thread could
            // block in Task.WhenAll(...).Wait(...) while pending UI-dispatched callbacks are
            // starved, freezing window close.
            _viewModel.SaveState(isShuttingDown: true);
            base.OnClosing(e);
        }

        private WeakReference<FrameworkElement>? _lastContextElement;
        private Point _lastRightClickPoint;

        private async void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainWindowViewModel.SelectedLevel) || e.PropertyName == nameof(MainWindowViewModel.SelectedLevelDescription))
            {
                if (_viewModel.SelectedLevel != null)
                {
                    var selected = _viewModel.SelectedLevel;

                    if (selected.Description == null)
                    {
                        txtDescription.Document.Blocks.Clear();
                        txtDescription.Document.Blocks.Add(new Paragraph(new Run("Loading description...")));
                    }
                    else
                    {
                        LbpArchiveToolkit.Utils.RichTextHelper.SetDescriptionRichText(txtDescription, selected.Description, name =>
                        {
                            _viewModel.InitiateUserSearch(name);
                        }, this);
                    }

                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_viewModel.SelectedLevel != null)
                        {
                            dgResults.ScrollIntoView(_viewModel.SelectedLevel);
                        }
                    }), System.Windows.Threading.DispatcherPriority.Background);
                }
                else
                {
                    txtDescription.Document.Blocks.Clear();
                }
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.SelectedUser))
            {
                if (_viewModel.SelectedUser != null)
                {
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_viewModel.SelectedUser != null)
                        {
                            dgUsers.ScrollIntoView(_viewModel.SelectedUser);
                        }
                    }), System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            else if (e.PropertyName == nameof(MainWindowViewModel.HasCompletionData))
            {
                colClears.Visibility = _viewModel.HasCompletionData ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            var menu = e.Source as ContextMenu ?? sender as ContextMenu;
            if (menu != null)
            {
                if (menu.PlacementTarget is FrameworkElement feContext)
                {
                    _lastContextElement = new WeakReference<FrameworkElement>(feContext);
                }

                string? creatorName = null;
                if (menu.PlacementTarget is FrameworkElement fe)
                {
                    if (fe.DataContext is LevelItem level)
                        creatorName = level.Creator;
                    else if (fe.DataContext is MainWindowViewModel vm && vm.SelectedLevel != null)
                        creatorName = vm.SelectedLevel.Creator;
                }

                if (!string.IsNullOrEmpty(creatorName))
                {
                    bool isHearted = HeartedCreatorsManager.IsHearted(creatorName);
                    foreach (var item in menu.Items)
                    {
                        if (item is MenuItem menuItem)
                        {
                            if (menuItem.Name == "MenuHeartCreator")
                                menuItem.Header = isHearted ? "Unheart Creator" : "Heart Creator";
                            else if (menuItem.Name == "MenuSearchContributions")
                                menuItem.Visibility = _viewModel.IsContributorsVisible ? Visibility.Visible : Visibility.Collapsed;
                            else if (menuItem.Name == "MenuSearchObjects")
                                menuItem.Visibility = _viewModel.IsObjectContributorsVisible ? Visibility.Visible : Visibility.Collapsed;
                        }
                    }
                }
            }

            _lastRightClickPoint = Mouse.GetPosition(this);
        }

        #region Title Bar Handlers
        private void TitleBar_Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void TitleBar_Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        private void TitleBar_Close_Click(object sender, RoutedEventArgs e) => Close();
        #endregion

        #region IViewService Implementation
        internal static Window ResolveOwnerWindow(Window fallbackOwner, IEnumerable<Window>? openWindows = null)
        {
            var windows = (openWindows ?? Application.Current?.Windows.OfType<Window>())
                ?.Where(w => w != null && w.IsVisible && w is not ProgressWindow)
                .ToList();

            if (windows != null && windows.Count > 0)
            {
                var active = windows.LastOrDefault(w => w.IsActive);
                if (active != null)
                {
                    return active;
                }
            }

            var current = fallbackOwner;
            while (current.OwnedWindows.Count > 0)
            {
                var owned = current.OwnedWindows
                    .OfType<Window>()
                    .LastOrDefault(w => w.IsVisible && w is not ProgressWindow);
                if (owned == null) break;
                current = owned;
            }

            if (current.IsVisible)
            {
                return current;
            }

            return windows?.LastOrDefault() ?? fallbackOwner;
        }

        internal sealed class OwnerModalityScope : IDisposable
        {
            private readonly Window? _owner;
            private readonly bool _restoreOwnerEnabled;
            private bool _disposed;

            public OwnerModalityScope(Window? owner)
            {
                _owner = owner;
                _restoreOwnerEnabled = owner?.IsEnabled ?? false;
                if (_owner != null)
                {
                    _owner.IsEnabled = false;
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                if (_owner != null && _restoreOwnerEnabled)
                {
                    _owner.IsEnabled = true;
                }
            }
        }

        public bool ShowInputDialog(string message, string title, string defaultText, out string inputText)
        {
            return CustomDialog.ShowInput(ResolveOwnerWindow(this), message, title, defaultText, out inputText);
        }

        public bool ShowMissingDatabaseDialog()
        {
            var dlg = new MissingDatabaseDialog(this) { Owner = ResolveOwnerWindow(this) };
            return dlg.ShowDialog() == true;
        }

        public void ApplyTheme(string themeName) => LbpArchiveToolkit.Themes.ThemeManager.ApplyTheme(themeName);

        public bool ShowSettingsDialog()
        {
            return new SettingsWindow(this) { Owner = ResolveOwnerWindow(this) }.ShowDialog() == true;
        }

        public (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties)
        {
            var dlg = new AdvancedSearchWindow(current, hasCommunityLabels, hasExtendedSlotProperties, this) { Owner = this };
            return dlg.ShowDialog() == true ? (dlg.Criteria, dlg.ShouldSearch) : null;
        }

        public void OpenBackupManager() => new BackupManagerWindow(this) { Owner = this }.ShowDialog();
        public void OpenHeartedLevels() => new HeartedLevelsWindow(this) { Owner = this }.ShowDialog();
        public void OpenHeartedCreators() => new HeartedCreatorsWindow(this) { Owner = this }.ShowDialog();
        public void OpenPlaylists() => new PlaylistsWindow(this) { Owner = this }.ShowDialog();
        public void ShowAddToPlaylistDialog(LevelItem level) => new AddToPlaylistDialog(level, this) { Owner = this }.ShowDialog();
        public void OpenDownloads() => new DownloadsWindow(this) { Owner = ResolveOwnerWindow(this) }.ShowDialog();
        public void OpenLogViewer() => new LogViewerWindow(this) { Owner = this }.ShowDialog();
        public void OpenAbout() => new AboutWindow() { Owner = this }.ShowDialog();

        private sealed class ProgressDialogAdapter : IProgressDialog
        {
            private readonly ProgressWindow _window;
            private readonly OwnerModalityScope _ownerScope;
            private bool _disposed;
            public System.Threading.CancellationToken Token => _window.CancellationTokenSource.Token;

            public ProgressDialogAdapter(Window? owner, string title)
            {
                _window = new ProgressWindow { Owner = owner, Title = title };
                _window.Show();
                _ownerScope = new OwnerModalityScope(owner);
            }

            public void UpdateProgress(int current, int max, string mainMessage, string subMessage)
            {
                _window.UpdateProgress(current, max, mainMessage, subMessage);
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                _ownerScope.Dispose();
                _window.Close();
            }
        }

        public IProgressDialog ShowProgressWindow(string title) => new ProgressDialogAdapter(ResolveOwnerWindow(this), title);

        public bool Confirm(string message, string title) => CustomDialog.Show(ResolveOwnerWindow(this), message, title, true);

        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked)
        {
            return CustomDialog.ShowWithCheckbox(ResolveOwnerWindow(this), message, title, checkboxText, out isChecked, true);
        }

        public void Alert(string message, string title) => CustomDialog.Show(ResolveOwnerWindow(this), message, title, false);

        public async void ShowToast(string message, string targetElementName)
        {
            txtNotification.Text = message;

            if (targetElementName == "Mouse")
            {
                notificationToastPopup.PlacementTarget = null;
                notificationToastPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                notificationToastPopup.HorizontalOffset = 15;
                notificationToastPopup.VerticalOffset = 15;
            }
            else if (targetElementName == "ContextElement")
            {
                if (_lastContextElement != null && _lastContextElement.TryGetTarget(out var lastContextElement) && lastContextElement.IsVisible)
                {
                    notificationToastPopup.PlacementTarget = lastContextElement;
                    notificationToastPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
                    notificationToastPopup.HorizontalOffset = 0;
                    notificationToastPopup.VerticalOffset = -8;
                }
                else
                {
                    notificationToastPopup.PlacementTarget = this;
                    notificationToastPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
                    notificationToastPopup.HorizontalOffset = _lastRightClickPoint.X + 15;
                    notificationToastPopup.VerticalOffset = _lastRightClickPoint.Y + 15;
                }
            }
            else
            {
                var target = this.FindName(targetElementName) as UIElement;
                if (target != null && !target.IsVisible && targetElementName == "btnExtract")
                {
                    target = this.FindName("btnBatchDownload") as UIElement;
                }

                notificationToastPopup.PlacementTarget = target ?? this;
                notificationToastPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
                notificationToastPopup.HorizontalOffset = 0;
                notificationToastPopup.VerticalOffset = -8;
            }

            notificationToastPopup.IsOpen = true;

            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(200));
            notificationToastBorder.BeginAnimation(UIElement.OpacityProperty, fadeIn);

            if (_toastCts != null)
            {
                _toastCts.Cancel();
                _toastCts.Dispose();
            }
            _toastCts = new CancellationTokenSource();
            var token = _toastCts.Token;

            try { await Task.Delay(2000, token); } catch (TaskCanceledException) { return; }

            var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(300));
            notificationToastBorder.BeginAnimation(UIElement.OpacityProperty, fadeOut);

            try
            {
                await Task.Delay(300, token);
                notificationToastPopup.IsOpen = false;
                notificationToastPopup.PlacementTarget = null;
            }
            catch (TaskCanceledException) { }
        }

        private void AppendObjectLineageEntry(InlineCollection inlines, ObjectLineageItem entry, Window dialog, Action<string> onCreatorClicked, Action<long> onLevelClicked)
        {
            var levelLink = new Hyperlink(new Run("• " + entry.LevelName)) { Foreground = (Brush)FindResource("LbpEmerald"), Cursor = Cursors.Hand, TextDecorations = null };
            levelLink.MouseEnter += (s, ev) => levelLink.TextDecorations = TextDecorations.Underline;
            levelLink.MouseLeave += (s, ev) => levelLink.TextDecorations = null;
            long id = entry.LevelId;
            levelLink.Click += (s, ev) => { dialog.Close(); onLevelClicked(id); };
            inlines.Add(levelLink);

            if (!string.IsNullOrWhiteSpace(entry.Creator) && !string.Equals(entry.Creator, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                inlines.Add(new Run(" by ") { Foreground = (Brush)FindResource("FgSecondary") });
                var creatorLink = new Hyperlink(new Run(entry.Creator)) { Foreground = (Brush)FindResource("LbpCyan"), Cursor = Cursors.Hand, TextDecorations = null };
                creatorLink.MouseEnter += (s, ev) => creatorLink.TextDecorations = TextDecorations.Underline;
                creatorLink.MouseLeave += (s, ev) => creatorLink.TextDecorations = null;
                string creator = entry.Creator;
                creatorLink.Click += (s, ev) => { dialog.Close(); onCreatorClicked(creator); };
                LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetCreatorName(creatorLink, creator);
                LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(creatorLink, this);
                inlines.Add(creatorLink);
            }

            if (entry.ObjectCount > 0)
            {
                inlines.Add(new Run($" ({entry.ObjectCount:N0} {(entry.ObjectCount == 1 ? "object" : "objects")})") { Foreground = (Brush)FindResource("FgSecondary") });
            }
            inlines.Add(new Run("\n"));
        }

        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked)
            => ShowContributorsDialog(
                contributors,
                objectContributors,
                objectOrigins.ConvertAll(o => new ObjectLineageItem(o.id, o.name, "", 0)),
                levelCreator,
                onCreatorClicked,
                onLevelClicked);

        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<ObjectLineageItem> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked)
        {
            if (contributors.Count == 0 && objectContributors.Count == 0 && objectOrigins.Count == 0)
            {
                Alert("No contributors or object origins were found for this level.", "Contributors");
                return;
            }

            var dialog = new CustomDialog("", "Contributors", false, viewService: this) { Owner = this };
            
            // Expand the generic dialog for the contributors view
            dialog.Width = 650;
            dialog.scrollMessage.MaxHeight = 600;

            dialog.txtMessage.Inlines.Clear();
            dialog.txtMessage.Inlines.Add(new Run("Note: May include creators who have changed their names or have no levels in the archive.\n\n") { FontSize = 12, Foreground = (Brush)FindResource("FgSecondary") });

            void PopulateLinks(string header, List<string> names)
            {
                dialog.txtMessage.Inlines.Add(new Run(header + "\n") { FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("LbpOrange") });
                foreach (var c in names)
                {
                    var link = new Hyperlink(new Run("• " + c)) { Foreground = (Brush)FindResource("LbpCyan"), Cursor = Cursors.Hand, TextDecorations = null };
                    link.MouseEnter += (s, ev) => link.TextDecorations = TextDecorations.Underline;
                    link.MouseLeave += (s, ev) => link.TextDecorations = null;
                    string name = c;
                    link.Click += (s, ev) => { dialog.Close(); onCreatorClicked(name); };
                    LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetCreatorName(link, name);
                    LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(link, this);
                    dialog.txtMessage.Inlines.Add(link);
                    dialog.txtMessage.Inlines.Add(new Run("\n"));
                }
            }

            void PopulateLevelLinks(string header, List<ObjectLineageItem> levels)
            {
                dialog.txtMessage.Inlines.Add(new Run(header + "\n") { FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("LbpOrange") });
                foreach (var entry in levels)
                    AppendObjectLineageEntry(dialog.txtMessage.Inlines, entry, dialog, onCreatorClicked, onLevelClicked);
            }

            if (contributors.Count > 0)
            {
                PopulateLinks("Level Contributors:", contributors);
                if (objectContributors.Count > 0 || objectOrigins.Count > 0) dialog.txtMessage.Inlines.Add(new Run("\n"));
            }
            if (objectContributors.Count > 0)
            {
                PopulateLinks("Object Contributors:", objectContributors);
                if (objectOrigins.Count > 0) dialog.txtMessage.Inlines.Add(new Run("\n"));
            }
            if (objectOrigins.Count > 0)
            {
                string header = objectOrigins.Any(o => o.ObjectCount > 0)
                    ? $"Uses {objectOrigins.Sum(o => o.ObjectCount):N0} object(s) from these levels:"
                    : "Uses objects from these levels:";
                PopulateLevelLinks(header, objectOrigins);
            }

            dialog.ShowDialog();
        }

        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked)
            => ShowObjectUsagesDialog(
                levels.ConvertAll(l => new ObjectLineageItem(l.id, l.name, "", 0)),
                false,
                originLevelName,
                _ => { },
                onLevelClicked);

        public void ShowObjectUsagesDialog(List<ObjectLineageItem> levels, bool hasMoreThanLimit, string originLevelName, Action<string> onCreatorClicked, Action<long> onLevelClicked)
        {
            var dialog = new CustomDialog("", "Object Usages", false, viewService: this) { Owner = this };

            // Expand the generic dialog for the usages view
            dialog.Width = 650;
            dialog.scrollMessage.MaxHeight = 600;

            dialog.txtMessage.Inlines.Clear();
            if (levels.Count == 0)
            {
                dialog.txtMessage.Inlines.Add(new Run("No levels were found using objects from this level.") { FontSize = 14, Foreground = (Brush)FindResource("FgPrimary") });
            }
            else
            {
                string header = hasMoreThanLimit
                    ? "Showing the top 500 levels using objects from this level (sorted by object count):"
                    : $"Found {levels.Count:N0} {(levels.Count == 1 ? "level" : "levels")} using objects from this level (sorted by object count):";
                dialog.txtMessage.Inlines.Add(new Run(header + "\n\n") { FontSize = 14, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("LbpOrange") });

                foreach (var entry in levels)
                    AppendObjectLineageEntry(dialog.txtMessage.Inlines, entry, dialog, onCreatorClicked, onLevelClicked);
            }

            dialog.ShowDialog();
        }

        public string? ShowOpenFileDialog(string filter, string title)
        {
            return ShowOpenFileDialog(filter, title, null);
        }

        public string? ShowOpenFileDialog(string filter, string title, string? initialDirectory)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = filter, Title = title };
            if (!string.IsNullOrEmpty(initialDirectory)) dlg.InitialDirectory = initialDirectory;
            return dlg.ShowDialog(ResolveOwnerWindow(this)) == true ? dlg.FileName : null;
        }

        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName)
        {
            return ShowSaveFileDialog(filter, title, defaultFileName, null);
        }

        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName, string? initialDirectory)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog { Filter = filter, Title = title, FileName = defaultFileName };
            if (!string.IsNullOrEmpty(initialDirectory)) dlg.InitialDirectory = initialDirectory;
            return dlg.ShowDialog(ResolveOwnerWindow(this)) == true ? dlg.FileName : null;
        }

        public string? ShowOpenFolderDialog(string title)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = title };
            return dlg.ShowDialog(ResolveOwnerWindow(this)) == true ? dlg.FolderName : null;
        }

        public string? ShowImageCropDialog(string imagePath)
        {
            return ShowImageCropDialog(ResolveOwnerWindow(this), imagePath);
        }

        internal static string? ShowImageCropDialog(
            Window owner,
            string imagePath,
            Action<Window, string, string>? showError = null)
        {
            System.Windows.Media.Imaging.BitmapImage bmp;
            try
            {
                bmp = LbpArchiveToolkit.Utils.WpfImageHelper.LoadBitmapImage(imagePath);
            }
            catch (Exception ex)
            {
                LogManager.Log("MainWindow.ShowImageCropDialog", ex);
                (showError ?? ((errorOwner, message, title) => CustomDialog.Show(errorOwner, message, title)))
                    (owner, $"Failed to load image for cropping:\n{ex.Message}", "Error");
                return null;
            }

            var dlg = new ImageCropDialog(bmp) { Owner = owner };
            return dlg.ShowDialog() == true ? dlg.CroppedImagePath : null;
        }

        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable)
        {
            var dlg = new EditInfoDialog(currentName, currentDesc, currentIconPath, isLocked, isSubLevel, isShareable, this) { Owner = ResolveOwnerWindow(this) };
            bool success = dlg.ShowDialog() == true;
            return (success, dlg.LevelName, dlg.Description, dlg.NewIconPath, dlg.IsLocked, dlg.IsSubLevel, dlg.IsShareable);
        }

        public void ShowTextureViewerDialog(string backupPath, string levelName)
        {
            var dlg = new TextureViewerDialog(backupPath, levelName, this) { Owner = ResolveOwnerWindow(this) };
            dlg.ShowDialog();
        }

        public void SetClipboardText(string text)
        {
            try { Clipboard.SetText(text); }
            catch (Exception ex) { LogManager.Log("MainWindow.SetClipboardText", ex); }
        }

        public void SetClipboardImage(object image)
        {
            try
            {
                if (image is System.Windows.Media.Imaging.BitmapSource bmp) Clipboard.SetImage(bmp);
            }
            catch (Exception ex) { LogManager.Log("MainWindow.SetClipboardImage", ex); }
        }

        public void OpenUrl(string url)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { LogManager.Log("MainWindow.OpenUrl", ex); }
        }

        public void OpenDirectory(string path)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = path, UseShellExecute = true, Verb = "open" }); }
            catch (Exception ex) { LogManager.Log("MainWindow.OpenDirectory", ex); }
        }

        public object? LoadImage(string filePath)
        {
            try { return LbpArchiveToolkit.Utils.WpfImageHelper.LoadBitmapImage(filePath); }
            catch (Exception ex) { LogManager.Log("MainWindow.LoadImage", ex); return null; }
        }

        public (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true)
        {
            return LbpArchiveToolkit.Utils.WpfImageHelper.DecodeToBitmapSourceCentered(data, length, scaleAndCenter);
        }

        public Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) =>
            LoadCreatorPreviewAsync(creatorName, CancellationToken.None);

        public Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName, CancellationToken token)
        {
            return _viewModel.GetCreatorPreviewAsync(creatorName, token);
        }

        public byte[] CreateIconFromImage(string filePath)
        {
            return LbpArchiveToolkit.Utils.WpfImageHelper.CreateIconFromImage(filePath);
        }

        public void SaveImageToFile(object image, string filePath)
        {
            if (image is System.Windows.Media.Imaging.BitmapSource bmp)
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var fs = System.IO.File.Create(filePath);
                encoder.Save(fs);
            }
        }

        public void InvokeOnUIThread(Action action)
        {
            // Application.Current can be null during shutdown; nothing left to marshal to.
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return;
            dispatcher.Invoke(action);
        }

        public Task InvokeOnUIThreadAsync(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null) return Task.CompletedTask;
            return dispatcher.InvokeAsync(action, System.Windows.Threading.DispatcherPriority.Background).Task;
        }
        #endregion
    }
}