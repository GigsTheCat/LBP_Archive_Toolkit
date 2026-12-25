using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;

namespace LbpArchiveToolkit.Utils
{
    public static partial class RichTextHelper
    {
        [GeneratedRegex(@"(\@[a-zA-Z0-9_-]+)")]
        private static partial Regex MentionRegex();

        public static void SetDescriptionRichText(RichTextBox txtDescription, string? text, Action<string> onMentionClick, IViewService? viewService = null)
        {
            txtDescription.IsDocumentEnabled = true;
            txtDescription.Document.Blocks.Clear();
            if (string.IsNullOrEmpty(text)) return;

            int lastIndex = 0;
            FlowDocument doc = txtDescription.Document;
            Paragraph para = new Paragraph();

            foreach (var match in MentionRegex().EnumerateMatches(text))
            {
                if (match.Index > lastIndex)
                {
                    para.Inlines.Add(new Run(text.Substring(lastIndex, match.Index - lastIndex)));
                }

                string mentionStr = text.Substring(match.Index, match.Length);
                Hyperlink link = new Hyperlink(new Run(mentionStr))
                {
                    Foreground = Brushes.LightBlue,
                    Cursor = Cursors.Hand
                };

                link.Click += (s, e) =>
                {
                    onMentionClick(mentionStr.Substring(1));
                    e.Handled = true;
                };
                CreatorPreviewBehavior.SetCreatorName(link, mentionStr.Substring(1));
                if (viewService != null) CreatorPreviewBehavior.SetViewService(link, viewService);
                para.Inlines.Add(link);
                lastIndex = match.Index + match.Length;
            }

            if (lastIndex < text.Length)
            {
                para.Inlines.Add(new Run(text.Substring(lastIndex)));
            }

            doc.Blocks.Add(para);
        }
    }

    public static class CreatorPreviewBehavior
    {
        public static readonly DependencyProperty CreatorNameProperty =
            DependencyProperty.RegisterAttached("CreatorName", typeof(string), typeof(CreatorPreviewBehavior),
                new PropertyMetadata(null, OnCreatorNameChanged));

        public static readonly DependencyProperty ViewServiceProperty =
            DependencyProperty.RegisterAttached("ViewService", typeof(IViewService), typeof(CreatorPreviewBehavior),
                new PropertyMetadata(null));

        public static IViewService? GetViewService(DependencyObject obj) => (IViewService?)obj.GetValue(ViewServiceProperty);
        public static void SetViewService(DependencyObject obj, IViewService? value) => obj.SetValue(ViewServiceProperty, value);

        public static string GetCreatorName(DependencyObject obj) => (string)obj.GetValue(CreatorNameProperty);
        public static void SetCreatorName(DependencyObject obj, string value) => obj.SetValue(CreatorNameProperty, value);

        internal sealed class PopupRequestState
        {
            public PopupRequestState(string creatorName, DependencyObject owner, Popup popup, Border popupBorder, DispatcherTimer openTimer, DispatcherTimer closeTimer)
            {
                CreatorName = creatorName;
                Owner = owner;
                Popup = popup;
                PopupBorder = popupBorder;
                OpenTimer = openTimer;
                CloseTimer = closeTimer;
            }

            public string CreatorName { get; set; }
            public DependencyObject Owner { get; }
            public CancellationTokenSource? Cts { get; set; }
            public Popup Popup { get; }
            public Border PopupBorder { get; }
            public DispatcherTimer OpenTimer { get; }
            public DispatcherTimer CloseTimer { get; }
            public UserItem? LoadedUser { get; set; }
            public bool HasLoaded { get; set; }
            public Window? HostWindow { get; set; }
            public EventHandler? HostDeactivatedHandler { get; set; }
            public EventHandler? HostLocationChangedHandler { get; set; }
            public EventHandler? HostClosedHandler { get; set; }
        }

        private static readonly DependencyProperty PreviewStateProperty =
            DependencyProperty.RegisterAttached("PreviewState", typeof(PopupRequestState), typeof(CreatorPreviewBehavior), new PropertyMetadata(null));

        internal static PopupRequestState? GetPreviewState(DependencyObject obj) => (PopupRequestState?)obj.GetValue(PreviewStateProperty);
        internal static void SetPreviewState(DependencyObject obj, PopupRequestState? value) => obj.SetValue(PreviewStateProperty, value);

        private static void OnCreatorNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            // Invalidate any in-flight fetch first so a recycled cell / changed creator can
            // never complete into this element's preview. Disposal stays owned by the
            // cancelling HandlePreviewOpeningAsync finally block (cancel-on-replace pattern).
            TeardownPreviewState(d);

            if (d is UIElement element)
            {
                if (e.NewValue is string creatorName && !string.IsNullOrWhiteSpace(creatorName))
                {
                    HookUp(element, true);
                }
                else
                {
                    HookUp(element, false);
                }
            }
            else if (d is FrameworkContentElement fce)
            {
                if (e.NewValue is string creatorName && !string.IsNullOrWhiteSpace(creatorName))
                {
                    HookUp(fce, true);
                }
                else
                {
                    HookUp(fce, false);
                }
            }
        }

        private static void HookUp(UIElement element, bool subscribe)
        {
            element.MouseEnter -= OnTargetMouseEnter;
            element.MouseLeave -= OnTargetMouseLeave;
            if (element is FrameworkElement fe)
                fe.Unloaded -= OnElementUnloaded;

            if (subscribe)
            {
                element.MouseEnter += OnTargetMouseEnter;
                element.MouseLeave += OnTargetMouseLeave;
                if (element is FrameworkElement fe2)
                    fe2.Unloaded += OnElementUnloaded;
            }
        }

        private static void HookUp(FrameworkContentElement fce, bool subscribe)
        {
            fce.MouseEnter -= OnTargetMouseEnter;
            fce.MouseLeave -= OnTargetMouseLeave;
            fce.Unloaded -= OnElementUnloaded;
            if (subscribe)
            {
                fce.MouseEnter += OnTargetMouseEnter;
                fce.MouseLeave += OnTargetMouseLeave;
                fce.Unloaded += OnElementUnloaded;
            }
        }

        private static void OnTargetMouseEnter(object sender, MouseEventArgs e)
        {
            if (sender is not DependencyObject d) return;
            var creatorName = GetCreatorName(d);
            if (string.IsNullOrWhiteSpace(creatorName)) return;

            var state = EnsurePreviewState(d, creatorName);
            if (state == null) return;

            state.CloseTimer.Stop();
            if (state.Popup.IsOpen) return;
            state.OpenTimer.Stop();
            state.OpenTimer.Start();
        }

        private static void OnTargetMouseLeave(object sender, MouseEventArgs e)
        {
            if (sender is not DependencyObject d) return;
            var state = GetPreviewState(d);
            if (state == null) return;

            state.OpenTimer.Stop();
            if (state.Popup.IsOpen)
            {
                state.CloseTimer.Stop();
                state.CloseTimer.Start();
            }
        }

        private static void OnElementUnloaded(object sender, RoutedEventArgs e)
        {
            if (sender is DependencyObject d)
                TeardownPreviewState(d);
        }

        // Cancels the in-flight request (if any) without disposing its CTS;
        // the owning HandlePreviewOpeningAsync call disposes it in finally.
        private static void CancelAndClearPendingRequest(PopupRequestState state)
        {
            if (state.Cts == null) return;
            try { state.Cts.Cancel(); }
            catch (ObjectDisposedException) { }
            state.Cts = null;
        }

        // Full teardown on creator change / unload: stop timers, cancel in-flight work,
        // close the popup, detach host-window hooks, and drop the attached state so a
        // recycled cell starts completely fresh.
        private static void TeardownPreviewState(DependencyObject d)
        {
            var state = GetPreviewState(d);
            if (state == null) return;
            state.OpenTimer.Stop();
            state.CloseTimer.Stop();
            CancelAndClearPendingRequest(state);
            DetachWindowHooks(state);
            state.Popup.IsOpen = false;
            d.ClearValue(PreviewStateProperty);
        }

        private static PopupRequestState? EnsurePreviewState(DependencyObject d, string creatorName)
        {
            if (string.IsNullOrWhiteSpace(creatorName)) return null;

            var existing = GetPreviewState(d);
            if (existing != null)
            {
                if (string.Equals(existing.CreatorName, creatorName, StringComparison.Ordinal))
                    return existing;
                TeardownPreviewState(d);
            }

            var border = new Border
            {
                Background = GetResourceBrush("BgCardDarker", Color.FromRgb(35, 26, 56)),
                BorderBrush = GetResourceBrush("BorderSubtle", Color.FromRgb(70, 70, 80)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 10, 10),
                Effect = new DropShadowEffect
                {
                    BlurRadius = 8,
                    ShadowDepth = 3,
                    Opacity = 0.5,
                    Direction = 270,
                    Color = Colors.Black
                }
            };
            TextBlock.SetTextAlignment(border, TextAlignment.Left);

            var openTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            var closeTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(175)
            };

            var popup = new Popup
            {
                AllowsTransparency = true,
                StaysOpen = true,
                Focusable = false,
                IsOpen = false,
                Child = border
            };

            var state = new PopupRequestState(creatorName, d, popup, border, openTimer, closeTimer);
            SetPreviewState(d, state);

            border.MouseEnter += (s, e) => state.CloseTimer.Stop();
            border.MouseLeave += (s, e) =>
            {
                if (state.Popup.IsOpen)
                {
                    state.CloseTimer.Stop();
                    state.CloseTimer.Start();
                }
            };

            openTimer.Tick += (s, e) =>
            {
                openTimer.Stop();
                _ = HandlePreviewOpeningAsync(d);
            };
            closeTimer.Tick += (s, e) =>
            {
                closeTimer.Stop();
                HandlePreviewClosing(d);
            };

            return state;
        }

        private static void ConfigurePlacement(PopupRequestState state, DependencyObject d)
        {
            var popup = state.Popup;
            if (d is FrameworkElement fe)
            {
                // Keep PlacementTarget set for monitor/DPI context, Window.GetWindow,
                // and ancestor Popup traversal; MousePoint positions the preview
                // next to the cursor even on wide targets.
                popup.PlacementTarget = fe;
                popup.Placement = PlacementMode.MousePoint;
                popup.VerticalOffset = 4;
                popup.HorizontalOffset = 4;
            }
            else if (d is FrameworkContentElement fce)
            {
                // FrameworkContentElement (e.g. Hyperlink) cannot be a PlacementTarget.
                // Inline content may not be reachable via LogicalTreeHelper alone, so
                // fall back to ContentOperations.GetParent for content elements.
                UIElement? ancestor = null;
                DependencyObject? current = LogicalTreeHelper.GetParent(fce)
                                            ?? ContentOperations.GetParent(fce);
                while (current != null && ancestor == null)
                {
                    if (current is UIElement ui) ancestor = ui;
                    current = LogicalTreeHelper.GetParent(current)
                              ?? (current is FrameworkContentElement ce ? ContentOperations.GetParent(ce) : null);
                }
                popup.PlacementTarget = ancestor;
                popup.Placement = PlacementMode.MousePoint;
                popup.VerticalOffset = 8;
                popup.HorizontalOffset = 0;
            }
            else
            {
                popup.PlacementTarget = null;
                popup.Placement = PlacementMode.MousePoint;
                popup.VerticalOffset = 8;
            }
        }

        private static void AttachWindowHooks(DependencyObject d, PopupRequestState state)
        {
            var host = Window.GetWindow(d)
                       ?? (state.Popup.PlacementTarget != null ? Window.GetWindow(state.Popup.PlacementTarget) : null);
            if (host == null || ReferenceEquals(state.HostWindow, host)) return;
            DetachWindowHooks(state);

            state.HostWindow = host;
            state.HostDeactivatedHandler = (s, e) => HandlePreviewClosing(d);
            state.HostLocationChangedHandler = (s, e) => HandlePreviewClosing(d);
            state.HostClosedHandler = (s, e) => HandlePreviewClosing(d);
            host.Deactivated += state.HostDeactivatedHandler;
            host.LocationChanged += state.HostLocationChangedHandler;
            host.Closed += state.HostClosedHandler;
        }

        private static void DetachWindowHooks(PopupRequestState state)
        {
            var host = state.HostWindow;
            if (host != null)
            {
                if (state.HostDeactivatedHandler != null) host.Deactivated -= state.HostDeactivatedHandler;
                if (state.HostLocationChangedHandler != null) host.LocationChanged -= state.HostLocationChangedHandler;
                if (state.HostClosedHandler != null) host.Closed -= state.HostClosedHandler;
            }
            state.HostWindow = null;
            state.HostDeactivatedHandler = null;
            state.HostLocationChangedHandler = null;
            state.HostClosedHandler = null;
        }

        internal static void HandlePreviewClosing(DependencyObject? senderObj)
        {
            if (senderObj == null) return;
            var state = GetPreviewState(senderObj);
            if (state == null) return;

            // Cancelling any in-flight fetch avoids caching a partial result, so a
            // later hover re-fetches instead of sticking on the previous content.
            state.OpenTimer.Stop();
            state.CloseTimer.Stop();
            CancelAndClearPendingRequest(state);
            DetachWindowHooks(state);
            state.Popup.IsOpen = false;
        }

        internal static void HandleCreatorNameClicked(DependencyObject? senderObj, string npHandle)
        {
            if (string.IsNullOrWhiteSpace(npHandle)) return;

            var state = senderObj != null ? GetPreviewState(senderObj) : null;

            // Resolve the hosting window before closing anything, so we still know
            // whether this preview lives in a modal child window.
            Window? hostWindow = null;
            if (state?.Popup.PlacementTarget != null)
                hostWindow = Window.GetWindow(state.Popup.PlacementTarget);
            hostWindow ??= senderObj != null ? Window.GetWindow(senderObj) : null;

            var viewService = ResolveViewService(senderObj);

            if (state != null)
            {
                state.OpenTimer.Stop();
                state.CloseTimer.Stop();
                CancelAndClearPendingRequest(state);
                DetachWindowHooks(state);
                state.Popup.IsOpen = false;
            }

            // Dismiss any ancestor popup (e.g. the StaysOpen="True" autocomplete)
            // so the navigation below starts from a clean state.
            CloseAncestorPopups(senderObj, state);

            // Re-enable MainWindow before navigating when hosted in a modal dialog.
            if (hostWindow != null && !ReferenceEquals(hostWindow, viewService as Window))
                hostWindow.Close();

            viewService?.InitiateUserSearch(npHandle);
        }

        private static void CloseAncestorPopups(DependencyObject? senderObj, PopupRequestState? state)
        {
            var roots = new System.Collections.Generic.List<DependencyObject?>();
            if (senderObj != null) roots.Add(senderObj);
            if (state?.Popup.PlacementTarget != null && !ReferenceEquals(state.Popup.PlacementTarget, senderObj))
                roots.Add(state.Popup.PlacementTarget);

            foreach (var root in roots)
            {
                WalkAncestors(root, popup =>
                {
                    if (!ReferenceEquals(popup, state?.Popup))
                        popup.IsOpen = false;
                });
            }
        }

        private static bool IsInsideNonStayingPopup(DependencyObject? d)
        {
            if (d == null) return false;
            var found = false;
            WalkAncestors(d, popup =>
            {
                if (!popup.StaysOpen) found = true;
            });
            return found;
        }

        private static void WalkAncestors(DependencyObject? current, Action<Popup> visit)
        {
            var visited = new System.Collections.Generic.HashSet<DependencyObject>();
            while (current != null && visited.Add(current))
            {
                if (current is Popup popup)
                    visit(popup);

                DependencyObject? parent = null;
                if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                    parent = VisualTreeHelper.GetParent(current);
                parent ??= LogicalTreeHelper.GetParent(current);

                if (parent != null)
                {
                    current = parent;
                    continue;
                }

                if (Window.GetWindow(current) is Window hostWindow && !visited.Contains(hostWindow))
                {
                    current = hostWindow;
                    continue;
                }

                break;
            }
        }

        internal static async Task HandlePreviewOpeningAsync(DependencyObject? senderObj)
        {
            if (senderObj == null) return;

            var creatorName = GetCreatorName(senderObj);
            if (string.IsNullOrWhiteSpace(creatorName)) return;

            var state = EnsurePreviewState(senderObj, creatorName);
            if (state == null) return;

            // Already loaded and cached for this creator: reopen without a fetch.
            if (state.PopupBorder.Tag as string == creatorName)
            {
                ConfigurePlacement(state, senderObj);
                state.Popup.IsOpen = true;
                AttachWindowHooks(senderObj, state);
                return;
            }

            // Resolve the service before opening so a missing view service never
            // leaves an empty popup visible.
            var viewService = ResolveViewService(senderObj);
            if (viewService == null) return;

            var existingCts = state.Cts;
            if (existingCts != null && !existingCts.IsCancellationRequested
                && string.Equals(state.CreatorName, creatorName, StringComparison.Ordinal))
            {
                // Same creator still loading: keep the popup open on the loading content.
                ConfigurePlacement(state, senderObj);
                state.Popup.IsOpen = true;
                AttachWindowHooks(senderObj, state);
                return;
            }
            CancelAndClearPendingRequest(state);

            // Populate the loading content before opening so the popup never flashes empty.
            state.PopupBorder.Child = new TextBlock
            {
                Text = "Loading...",
                Foreground = GetResourceBrush("FgPrimary", Color.FromRgb(200, 200, 210))
            };
            // Tag intentionally stays null while loading; it is only set once a preview is cached.

            ConfigurePlacement(state, senderObj);
            state.Popup.IsOpen = true;
            AttachWindowHooks(senderObj, state);

            var cts = new CancellationTokenSource();
            state.Cts = cts;

            try
            {
                var (user, iconObj) = await viewService.LoadCreatorPreviewAsync(creatorName, cts.Token);

                // Post-await staleness guard: bail out silently if the popup closed,
                // the cell was recycled/creator changed, or the request was superseded.
                if (!IsRequestCurrent(senderObj, state, cts, creatorName)) return;

                if (user != null)
                {
                    var grid = new Grid { Margin = new Thickness(5) };
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var darkFill = new SolidColorBrush(Color.FromRgb(25, 19, 43));
                    darkFill.Freeze();
                    var iconRect = new Rectangle
                    {
                        Width = 64,
                        Height = 64,
                        RadiusX = 8,
                        RadiusY = 8,
                        Fill = darkFill,
                        Stroke = GetResourceBrush("LbpOrange", Color.FromRgb(230, 126, 34)),
                        StrokeThickness = 2,
                        Margin = new Thickness(0, 0, 15, 0)
                    };

                    grid.Children.Add(iconRect);

                    var stackPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(stackPanel, 1);

                    // Inside a StaysOpen="False" ancestor popup (e.g. search autocomplete)
                    // mouse capture swallows the click before Button.Click fires, so render
                    // a plain, non-clickable name instead of a dead link.
                    UIElement nameElement;
                    if (IsInsideNonStayingPopup(senderObj))
                    {
                        nameElement = new TextBlock
                        {
                            Text = user.NpHandle,
                            Foreground = GetResourceBrush("LbpCyan", Color.FromRgb(100, 210, 255)),
                            FontWeight = FontWeights.Bold,
                            FontSize = 16,
                            Margin = new Thickness(0, 0, 0, 4)
                        };
                    }
                    else
                    {
                        var nameButton = new Button
                        {
                            Content = user.NpHandle,
                            Foreground = GetResourceBrush("LbpCyan", Color.FromRgb(100, 210, 255)),
                            FontWeight = FontWeights.Bold,
                            FontSize = 16,
                            Cursor = Cursors.Hand,
                            Background = Brushes.Transparent,
                            BorderThickness = new Thickness(0),
                            Padding = new Thickness(0),
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Focusable = false,
                            Template = CreateLinkButtonTemplate(),
                            Margin = new Thickness(0, 0, 0, 4)
                        };
                        var capturedUser = user;
                        nameButton.Click += (s, e) => HandleCreatorNameClicked(senderObj, capturedUser.NpHandle);
                        nameElement = nameButton;
                    }

                    var heartsBlock = new TextBlock
                    {
                        Text = $"Hearts: {user.HeartCount:N0}",
                        Foreground = GetResourceBrush("LbpPink", Color.FromRgb(255, 105, 180)),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, 0, 0, 2)
                    };

                    var levelsBlock = new TextBlock
                    {
                        Text = $"Levels: {user.TotalLevels:N0}",
                        Foreground = GetResourceBrush("FgPrimary", Color.FromRgb(200, 200, 210)),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold
                    };

                    stackPanel.Children.Add(nameElement);
                    stackPanel.Children.Add(heartsBlock);
                    stackPanel.Children.Add(levelsBlock);
                    grid.Children.Add(stackPanel);

                    state.PopupBorder.Child = grid;
                    state.PopupBorder.Tag = creatorName;
                    state.LoadedUser = user;
                    state.HasLoaded = true;

                    if (iconObj is ImageSource imgSource)
                    {
                        var brush = new ImageBrush(imgSource) { Stretch = Stretch.UniformToFill };
                        brush.Freeze();
                        iconRect.Fill = brush;
                    }
                }
                else
                {
                    state.PopupBorder.Child = new TextBlock
                    {
                        Text = "Creator not found in database.",
                        Foreground = GetResourceBrush("FgSecondary", Color.FromRgb(160, 160, 170))
                    };
                    state.PopupBorder.Tag = creatorName;
                    state.LoadedUser = null;
                    state.HasLoaded = true;
                }
            }
            catch (OperationCanceledException)
            {
                // Popup closed or the owning element was recycled/creator changed; nothing to report.
            }
            catch (Exception ex)
            {
                if (IsRequestCurrent(senderObj, state, cts, creatorName))
                {
                    LogManager.Log("CreatorPreviewBehavior.HandlePreviewOpeningAsync", ex);
                    state.PopupBorder.Tag = null;
                    state.LoadedUser = null;
                    state.HasLoaded = false;
                    state.PopupBorder.Child = new TextBlock
                    {
                        Text = "Error loading creator info.",
                        Foreground = GetResourceBrush("FgSecondary", Color.FromRgb(160, 160, 170))
                    };
                }
            }
            finally
            {
                if (ReferenceEquals(state.Cts, cts))
                    state.Cts = null;
                cts.Dispose();
            }
        }

        private static ControlTemplate CreateLinkButtonTemplate()
        {
            var txt = new FrameworkElementFactory(typeof(TextBlock), "txt");
            txt.SetBinding(TextBlock.TextProperty, new Binding("Content") { RelativeSource = RelativeSource.TemplatedParent });
            txt.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground") { RelativeSource = RelativeSource.TemplatedParent });
            txt.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
            txt.SetValue(TextBlock.FontSizeProperty, 16.0);
            // Cursor inherits from the Button (Cursors.Hand set on the Button itself).
            txt.SetValue(Control.HorizontalAlignmentProperty, HorizontalAlignment.Left);
            txt.SetValue(Control.VerticalAlignmentProperty, VerticalAlignment.Center);

            var trigger = new Trigger
            {
                Property = Button.IsMouseOverProperty,
                Value = true
            };
            trigger.Setters.Add(new Setter(TextBlock.TextDecorationsProperty, TextDecorations.Underline, "txt"));

            var template = new ControlTemplate(typeof(Button)) { VisualTree = txt };
            template.Triggers.Add(trigger);
            return template;
        }

        private static bool IsRequestCurrent(DependencyObject senderObj, PopupRequestState requestState, CancellationTokenSource cts, string creatorName)
        {
            return !cts.IsCancellationRequested
                && ReferenceEquals(GetPreviewState(senderObj), requestState)
                && string.Equals(GetCreatorName(senderObj), creatorName, StringComparison.Ordinal);
        }

        private static Brush GetResourceBrush(string key, Color fallback)
        {
            var brush = Application.Current?.TryFindResource(key) as Brush;
            return brush ?? new SolidColorBrush(fallback);
        }

        internal static IViewService? ResolveViewService(DependencyObject? d)
        {
            var visited = new System.Collections.Generic.HashSet<DependencyObject>();
            var current = d;

            while (current != null && visited.Add(current))
            {
                if (current is IViewService directService)
                    return directService;

                if (GetViewService(current) is IViewService attachedService)
                    return attachedService;

                if (current is System.Windows.Controls.Primitives.Popup popup)
                {
                    current = popup.PlacementTarget ?? LogicalTreeHelper.GetParent(popup);
                    continue;
                }

                if (current is Window window)
                {
                    current = window.Owner;
                    continue;
                }

                DependencyObject? parent = null;
                if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                {
                    parent = VisualTreeHelper.GetParent(current);
                }
                parent ??= LogicalTreeHelper.GetParent(current);

                if (parent != null)
                {
                    current = parent;
                    continue;
                }

                if (Window.GetWindow(current) is Window hostWindow)
                {
                    current = hostWindow;
                    continue;
                }

                break;
            }

            // Application.Current may belong to a different (test) thread; treat
            // cross-thread access as "no service" rather than throwing.
            try
            {
                return Application.Current?.MainWindow as IViewService;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }
}
