using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using LbpArchiveToolkit.Configuration;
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

        internal sealed class TooltipRequestState
        {
            public TooltipRequestState(string creatorName, CancellationTokenSource cts)
            {
                CreatorName = creatorName;
                Cts = cts;
            }

            public string CreatorName { get; }
            public CancellationTokenSource Cts { get; }
        }

        private static readonly DependencyProperty TooltipStateProperty =
            DependencyProperty.RegisterAttached("TooltipState", typeof(TooltipRequestState), typeof(CreatorPreviewBehavior), new PropertyMetadata(null));

        internal static TooltipRequestState? GetTooltipState(DependencyObject obj) => (TooltipRequestState?)obj.GetValue(TooltipStateProperty);
        internal static void SetTooltipState(DependencyObject obj, TooltipRequestState? value) => obj.SetValue(TooltipStateProperty, value);

        private static void OnCreatorNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            // Invalidate any in-flight fetch first so a recycled cell / changed creator can
            // never complete into this element's tooltip. Disposal stays owned by the
            // cancelling HandleToolTipOpeningAsync finally block (cancel-on-replace pattern).
            if (d != null) CancelAndClearPendingRequest(d);

            if (d is FrameworkElement element)
            {
                ToolTipService.SetShowDuration(element, 30000);
                if (e.NewValue is string creatorName && !string.IsNullOrWhiteSpace(creatorName))
                {
                    HookUp(element, true);

                    if (element.ToolTip is ToolTip existingTip)
                    {
                        existingTip.Content = "Loading...";
                        existingTip.Tag = null;
                    }
                    else
                    {
                        element.ToolTip = new ToolTip { Content = "Loading..." };
                    }
                }
                else
                {
                    HookUp(element, false);
                    element.ToolTip = null;
                }
            }
            else if (d is FrameworkContentElement fce)
            {
                ToolTipService.SetShowDuration(fce, 30000);
                if (e.NewValue is string creatorName && !string.IsNullOrWhiteSpace(creatorName))
                {
                    HookUp(fce, true);

                    if (fce.ToolTip is ToolTip existingTip)
                    {
                        existingTip.Content = "Loading...";
                        existingTip.Tag = null;
                    }
                    else
                    {
                        fce.ToolTip = new ToolTip { Content = "Loading..." };
                    }
                }
                else
                {
                    HookUp(fce, false);
                    fce.ToolTip = null;
                }
            }
        }

        private static void HookUp(FrameworkElement fe, bool subscribe)
        {
            fe.ToolTipOpening -= OnToolTipOpening;
            fe.ToolTipClosing -= OnToolTipClosing;
            fe.Unloaded -= OnElementUnloaded;
            if (subscribe)
            {
                fe.ToolTipOpening += OnToolTipOpening;
                fe.ToolTipClosing += OnToolTipClosing;
                fe.Unloaded += OnElementUnloaded;
            }
        }

        private static void HookUp(FrameworkContentElement fce, bool subscribe)
        {
            // FrameworkContentElement has no Unloaded event; ToolTipClosing is its teardown hook.
            fce.ToolTipOpening -= OnToolTipOpening;
            fce.ToolTipClosing -= OnToolTipClosing;
            if (subscribe)
            {
                fce.ToolTipOpening += OnToolTipOpening;
                fce.ToolTipClosing += OnToolTipClosing;
            }
        }

        private static void OnToolTipClosing(object sender, ToolTipEventArgs e) => HandleToolTipClosing(sender as DependencyObject);

        private static void OnElementUnloaded(object sender, RoutedEventArgs e) => HandleToolTipClosing(sender as DependencyObject);

        // Cancels + detaches the in-flight request state without disposing the CTS;
        // the owning HandleToolTipOpeningAsync call disposes its CTS in finally.
        private static void CancelAndClearPendingRequest(DependencyObject d)
        {
            var state = GetTooltipState(d);
            if (state == null) return;
            d.ClearValue(TooltipStateProperty);
            try { state.Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private static ToolTip? EnsureToolTip(FrameworkElement fe)
        {
            if (fe.ToolTip is ToolTip tip) return tip;
            var created = new ToolTip { Content = "Loading..." };
            fe.ToolTip = created;
            return created;
        }

        private static ToolTip? EnsureToolTip(FrameworkContentElement fce)
        {
            if (fce.ToolTip is ToolTip tip) return tip;
            var created = new ToolTip { Content = "Loading..." };
            fce.ToolTip = created;
            return created;
        }

        private static Brush GetResourceBrush(string key, Color fallback)
        {
            var brush = Application.Current?.TryFindResource(key) as Brush;
            return brush ?? new SolidColorBrush(fallback);
        }

        private static async void OnToolTipOpening(object sender, ToolTipEventArgs e) => await HandleToolTipOpeningAsync(sender as DependencyObject);

        internal static void HandleToolTipClosing(DependencyObject? senderObj)
        {
            if (senderObj == null) return;
            // Cancelling any in-flight fetch (state is still attached while loading)
            // avoids caching "Loading..." so a later hover re-fetches instead.
            CancelAndClearPendingRequest(senderObj);
        }

        internal static async Task HandleToolTipOpeningAsync(DependencyObject? senderObj)
        {
            if (senderObj == null) return;

            var creatorName = GetCreatorName(senderObj);
            var toolTip = senderObj is FrameworkElement element ? EnsureToolTip(element)
                : senderObj is FrameworkContentElement fce ? EnsureToolTip(fce)
                : null;

            if (string.IsNullOrWhiteSpace(creatorName) || toolTip == null) return;

            // Already loaded and cached for this creator.
            if (toolTip.Tag as string == creatorName) return;

            var existingState = GetTooltipState(senderObj);
            if (existingState != null)
            {
                // Same creator still loading: nothing to do. Otherwise replace the stale request.
                if (string.Equals(existingState.CreatorName, creatorName, StringComparison.Ordinal) && !existingState.Cts.IsCancellationRequested)
                    return;
                CancelAndClearPendingRequest(senderObj);
            }

            var viewService = ResolveViewService(senderObj);
            if (viewService == null) return;

            var loadingText = new TextBlock { Text = "Loading...", Foreground = GetResourceBrush("FgPrimary", Color.FromRgb(200, 200, 210)) };
            toolTip.Content = loadingText;
            // Tag intentionally stays null while loading; it is only set once a preview is cached.

            var cts = new CancellationTokenSource();
            var requestState = new TooltipRequestState(creatorName, cts);
            SetTooltipState(senderObj, requestState);

            try
            {
                var (user, iconObj) = await viewService.LoadCreatorPreviewAsync(creatorName, cts.Token);

                // Post-await staleness guard: bail out silently if the tooltip closed,
                // the cell was recycled/creator changed, or the request was superseded.
                if (!IsRequestCurrent(senderObj, requestState, creatorName)) return;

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

                    var nameBlock = new TextBlock
                    {
                        Text = user.NpHandle,
                        Foreground = GetResourceBrush("LbpCyan", Color.FromRgb(100, 210, 255)),
                        FontWeight = FontWeights.Bold,
                        FontSize = 16,
                        Margin = new Thickness(0, 0, 0, 4)
                    };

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

                    stackPanel.Children.Add(nameBlock);
                    stackPanel.Children.Add(heartsBlock);
                    stackPanel.Children.Add(levelsBlock);
                    grid.Children.Add(stackPanel);

                    toolTip.Content = grid;
                    toolTip.Tag = creatorName;

                    if (iconObj is ImageSource imgSource)
                    {
                        var brush = new ImageBrush(imgSource) { Stretch = Stretch.UniformToFill };
                        brush.Freeze();
                        iconRect.Fill = brush;
                    }
                }
                else
                {
                    toolTip.Content = new TextBlock { Text = "Creator not found in database.", Foreground = GetResourceBrush("FgSecondary", Color.FromRgb(160, 160, 170)) };
                    toolTip.Tag = creatorName;
                }
            }
            catch (OperationCanceledException)
            {
                // Tooltip closed or the owning element was recycled/creator changed; nothing to report.
            }
            catch (Exception ex)
            {
                if (IsRequestCurrent(senderObj, requestState, creatorName))
                {
                    LogManager.Log("CreatorPreviewBehavior.OnToolTipOpening", ex);
                    toolTip.Tag = null;
                    toolTip.Content = new TextBlock { Text = "Error loading creator info.", Foreground = GetResourceBrush("FgSecondary", Color.FromRgb(160, 160, 170)) };
                }
            }
            finally
            {
                if (ReferenceEquals(GetTooltipState(senderObj), requestState))
                    senderObj.ClearValue(TooltipStateProperty);
                cts.Dispose();
            }
        }

        private static bool IsRequestCurrent(DependencyObject senderObj, TooltipRequestState requestState, string creatorName)
        {
            return !requestState.Cts.IsCancellationRequested
                && ReferenceEquals(GetTooltipState(senderObj), requestState)
                && string.Equals(GetCreatorName(senderObj), creatorName, StringComparison.Ordinal);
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

            return Application.Current?.MainWindow as IViewService;
        }
    }
}