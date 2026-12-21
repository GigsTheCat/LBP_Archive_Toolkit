using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;

namespace LbpArchiveToolkit.Utils
{
    public static class ChromeWindow
    {
        public static readonly RoutedCommand MinimizeWindowCommand =
            new RoutedCommand(nameof(MinimizeWindowCommand), typeof(ChromeWindow));
        public static readonly RoutedCommand MaximizeWindowCommand =
            new RoutedCommand(nameof(MaximizeWindowCommand), typeof(ChromeWindow));
        public static readonly RoutedCommand CloseWindowCommand =
            new RoutedCommand(nameof(CloseWindowCommand), typeof(ChromeWindow));
        public static readonly DependencyProperty IsEnabledProperty =
            DependencyProperty.RegisterAttached(
                "IsEnabled", typeof(bool), typeof(ChromeWindow),
                new FrameworkPropertyMetadata(false, OnIsEnabledChanged));

        public static bool GetIsEnabled(Window window) => (bool)window.GetValue(IsEnabledProperty);
        public static void SetIsEnabled(Window window, bool value) => window.SetValue(IsEnabledProperty, value);

        public static readonly DependencyProperty CloseCommandProperty =
            DependencyProperty.RegisterAttached(
                "CloseCommand", typeof(ICommand), typeof(ChromeWindow),
                new PropertyMetadata(null));

        public static ICommand? GetCloseCommand(Window window) => (ICommand?)window.GetValue(CloseCommandProperty);
        public static void SetCloseCommand(Window window, ICommand? value) => window.SetValue(CloseCommandProperty, value);

        public static readonly DependencyProperty ShowAnimatedBackgroundProperty =
            DependencyProperty.RegisterAttached(
                "ShowAnimatedBackground", typeof(bool), typeof(ChromeWindow),
                new FrameworkPropertyMetadata(true));

        public static bool GetShowAnimatedBackground(Window window) => (bool)window.GetValue(ShowAnimatedBackgroundProperty);
        public static void SetShowAnimatedBackground(Window window, bool value) => window.SetValue(ShowAnimatedBackgroundProperty, value);

        private static readonly ConditionalWeakTable<Window, object> _applied = new();

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not Window window || e.NewValue is not true)
                return;

            if (_applied.TryGetValue(window, out _))
                return;
            _applied.Add(window, new object());

            window.SourceInitialized += (_, _) => ApplyChrome(window);
            if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
                ApplyChrome(window);
        }

        private static readonly ConditionalWeakTable<Window, object> _chromeApplied = new();

        private static void ApplyChrome(Window window)
        {
            if (_chromeApplied.TryGetValue(window, out _))
                return;
            _chromeApplied.Add(window, new object());

            WindowChrome? chrome = WindowChrome.GetWindowChrome(window);
            if (chrome is null)
            {
                chrome = new WindowChrome
                {
                    CaptionHeight = 32,
                    GlassFrameThickness = new Thickness(-1),
                    CornerRadius = new CornerRadius(0),
                    ResizeBorderThickness = window.ResizeMode == ResizeMode.NoResize
                        ? new Thickness(0)
                        : new Thickness(5),
                };
                WindowChrome.SetWindowChrome(window, chrome);
            }
            else
            {
                chrome.ResizeBorderThickness = window.ResizeMode == ResizeMode.NoResize
                    ? new Thickness(0)
                    : new Thickness(5);
            }

            MultiGpuRenderFix.EnsureApplied(window);

            if (window.ResizeMode != ResizeMode.NoResize)
            {
                BorderlessWindowFix.Apply(window);
            }

            RegisterCommandBindings(window);
        }

        private static readonly ConditionalWeakTable<Window, object> _bindings = new();

        private static void RegisterCommandBindings(Window window)
        {
            if (_bindings.TryGetValue(window, out _))
                return;
            _bindings.Add(window, new object());

            window.CommandBindings.Add(new CommandBinding(
                MinimizeWindowCommand,
                (_, _) => window.WindowState = WindowState.Minimized));
            window.CommandBindings.Add(new CommandBinding(
                MaximizeWindowCommand,
                (_, _) => window.WindowState = window.WindowState == WindowState.Maximized
                    ? WindowState.Normal
                    : WindowState.Maximized));
            window.CommandBindings.Add(new CommandBinding(
                CloseWindowCommand,
                (_, _) =>
                {
                    var closeCommand = GetCloseCommand(window);
                    if (closeCommand is not null)
                    {
                        if (closeCommand.CanExecute(null))
                            closeCommand.Execute(null);
                    }
                    else
                    {
                        window.Close();
                    }
                }));
        }
    }
}
