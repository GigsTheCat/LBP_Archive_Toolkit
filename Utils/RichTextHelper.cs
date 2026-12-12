using System;
using System.Text.RegularExpressions;
using System.Threading;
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

        private static void OnCreatorNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FrameworkElement element)
            {
                ToolTipService.SetShowDuration(element, 30000);
                if (e.NewValue is string creatorName && !string.IsNullOrWhiteSpace(creatorName))
                {
                    element.ToolTipOpening -= OnToolTipOpening;
                    element.ToolTipOpening += OnToolTipOpening;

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
                    element.ToolTipOpening -= OnToolTipOpening;
                    element.ToolTip = null;
                }
            }
            else if (d is FrameworkContentElement fce)
            {
                ToolTipService.SetShowDuration(fce, 30000);
                if (e.NewValue is string creatorName && !string.IsNullOrWhiteSpace(creatorName))
                {
                    fce.ToolTipOpening -= OnToolTipOpening;
                    fce.ToolTipOpening += OnToolTipOpening;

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
                    fce.ToolTipOpening -= OnToolTipOpening;
                    fce.ToolTip = null;
                }
            }
        }

        private static async void OnToolTipOpening(object sender, ToolTipEventArgs e)
        {
            string? creatorName = null;
            ToolTip? toolTip = null;

            if (sender is FrameworkElement element)
            {
                creatorName = GetCreatorName(element);
                toolTip = element.ToolTip as ToolTip;
                if (toolTip == null)
                {
                    toolTip = new ToolTip();
                    element.ToolTip = toolTip;
                }
            }
            else if (sender is FrameworkContentElement fce)
            {
                creatorName = GetCreatorName(fce);
                toolTip = fce.ToolTip as ToolTip;
                if (toolTip == null)
                {
                    toolTip = new ToolTip();
                    fce.ToolTip = toolTip;
                }
            }

            if (string.IsNullOrWhiteSpace(creatorName) || toolTip == null) return;

            if (toolTip.Tag as string == creatorName) return;

            try
            {
                var viewService = ResolveViewService(sender as DependencyObject);
                if (viewService == null) return;

                var loadingText = new TextBlock { Text = "Loading...", Foreground = (Brush)Application.Current.FindResource("FgPrimary") };
                toolTip.Content = loadingText;
                toolTip.Tag = creatorName;

                var (user, iconObj) = await viewService.LoadCreatorPreviewAsync(creatorName);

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
                        Stroke = (Brush)Application.Current.FindResource("LbpOrange"),
                        StrokeThickness = 2,
                        Margin = new Thickness(0, 0, 15, 0)
                    };

                    grid.Children.Add(iconRect);

                    var stackPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    Grid.SetColumn(stackPanel, 1);

                    var nameBlock = new TextBlock
                    {
                        Text = user.NpHandle,
                        Foreground = (Brush)Application.Current.FindResource("LbpCyan"),
                        FontWeight = FontWeights.Bold,
                        FontSize = 16,
                        Margin = new Thickness(0, 0, 0, 4)
                    };

                    var heartsBlock = new TextBlock
                    {
                        Text = $"Hearts: {user.HeartCount:N0}",
                        Foreground = (Brush)Application.Current.FindResource("LbpPink"),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Margin = new Thickness(0, 0, 0, 2)
                    };

                    var levelsBlock = new TextBlock
                    {
                        Text = $"Levels: {user.TotalLevels:N0}",
                        Foreground = (Brush)Application.Current.FindResource("FgPrimary"),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold
                    };

                    stackPanel.Children.Add(nameBlock);
                    stackPanel.Children.Add(heartsBlock);
                    stackPanel.Children.Add(levelsBlock);
                    grid.Children.Add(stackPanel);

                    toolTip.Content = grid;

                    if (iconObj is System.Windows.Media.ImageSource imgSource)
                    {
                        var brush = new ImageBrush(imgSource) { Stretch = Stretch.UniformToFill };
                        brush.Freeze();
                        iconRect.Fill = brush;
                    }
                }
                else
                {
                    toolTip.Content = new TextBlock { Text = "Creator not found in database.", Foreground = (Brush)Application.Current.FindResource("FgSecondary") };
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("CreatorPreviewBehavior.OnToolTipOpening", ex);
                toolTip.Tag = null;
                toolTip.Content = new TextBlock { Text = "Error loading creator info.", Foreground = (Brush)Application.Current.FindResource("FgSecondary") };
            }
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