using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;
using LbpArchiveToolkit.Utils;
using Xunit;

namespace LbpArchiveToolkit.Tests.Utils;

public class ChromeWindowAndBorderlessFixTests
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

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static Window CreateHiddenWindow(ResizeMode resizeMode)
    {
        return new Window
        {
            Width = 800,
            Height = 600,
            MinWidth = 300,
            MinHeight = 200,
            ResizeMode = resizeMode,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            Opacity = 0,
            Left = -32000,
            Top = -32000
        };
    }

    private struct Point
    {
        public int X;
        public int Y;
    }

    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WM_GETMINMAXINFO = 0x0024;

    private static void AssertGetMinMaxInfoHookHandlesMessage(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        Assert.NotEqual(IntPtr.Zero, handle);

        var lParam = Marshal.AllocHGlobal(Marshal.SizeOf<MinMaxInfo>());
        try
        {
            Marshal.WriteInt64(lParam, 0, 0); // zeroed buffer
            var initial = new MinMaxInfo
            {
                Reserved = new Point { X = 0, Y = 0 },
                MaxSize = new Point { X = 999_999, Y = 999_999 },
                MaxPosition = new Point { X = 0, Y = 0 },
                MinTrackSize = new Point { X = 0, Y = 0 },
                MaxTrackSize = new Point { X = 0, Y = 0 }
            };
            Marshal.StructureToPtr(initial, lParam, false);

            SendMessage(handle, WM_GETMINMAXINFO, IntPtr.Zero, lParam);

            var result = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            Assert.True(result.MaxSize.X > 0 && result.MaxSize.X < 999_999,
                $"Expected WM_GETMINMAXINFO hook to clamp MaxSize.X, got {result.MaxSize.X}");
            Assert.True(result.MaxSize.Y > 0 && result.MaxSize.Y < 999_999,
                $"Expected WM_GETMINMAXINFO hook to clamp MaxSize.Y, got {result.MaxSize.Y}");
            Assert.True(result.MinTrackSize.X > 0 && result.MinTrackSize.Y > 0,
                $"Expected WM_GETMINMAXINFO hook to set MinTrackSize from MinWidth/MinHeight, got {result.MinTrackSize.X}x{result.MinTrackSize.Y}");
        }
        finally
        {
            Marshal.FreeHGlobal(lParam);
        }
    }

    private static int BindingCount(Window window, ICommand command) =>
        window.CommandBindings.OfType<CommandBinding>().Count(b => b.Command == command);

    [Fact]
    public void ChromeWindow_ResizableWindow_AttachesGetMinMaxInfoHookAndAppliesBothFixes()
    {
        RunOnStaThread(() =>
        {
            var window = CreateHiddenWindow(ResizeMode.CanResize);
            try
            {
                ChromeWindow.SetIsEnabled(window, true);
                window.Show();
                PumpDispatcher();

                Assert.True(BorderlessWindowFix.IsApplied(window));
                Assert.True(MultiGpuRenderFix.IsApplied(window));
                Assert.NotNull(WindowChrome.GetWindowChrome(window));
                Assert.Equal(new Thickness(5), WindowChrome.GetWindowChrome(window)!.ResizeBorderThickness);

                AssertGetMinMaxInfoHookHandlesMessage(window);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public void BorderlessWindowFix_ApplyInsideSourceInitialized_AttachesHook()
    {
        RunOnStaThread(() =>
        {
            var window = CreateHiddenWindow(ResizeMode.CanResize);
            try
            {
                // Regression: subscribing to SourceInitialized inside the
                // SourceInitialized handler itself previously missed the
                // in-progress invocation and the hook was never attached.
                window.SourceInitialized += (_, _) => BorderlessWindowFix.Apply(window);
                window.Show();
                PumpDispatcher();

                Assert.True(BorderlessWindowFix.IsApplied(window));
                Assert.True(MultiGpuRenderFix.IsApplied(window));

                // Re-applying (e.g. after Show, when an HWND already exists)
                // must be a safe no-op, not a duplicate hook.
                BorderlessWindowFix.Apply(window);
                BorderlessWindowFix.Apply(window);

                AssertGetMinMaxInfoHookHandlesMessage(window);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public void BorderlessWindowFix_ApplyAfterShow_AttachesHook()
    {
        RunOnStaThread(() =>
        {
            var window = CreateHiddenWindow(ResizeMode.CanResize);
            try
            {
                window.Show();
                PumpDispatcher();

                BorderlessWindowFix.Apply(window);
                PumpDispatcher();

                Assert.True(BorderlessWindowFix.IsApplied(window));
                AssertGetMinMaxInfoHookHandlesMessage(window);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public void ChromeWindow_NoResizeWindow_AppliesMultiGpuOnly()
    {
        RunOnStaThread(() =>
        {
            var window = CreateHiddenWindow(ResizeMode.NoResize);
            try
            {
                ChromeWindow.SetIsEnabled(window, true);
                window.Show();
                PumpDispatcher();

                Assert.True(MultiGpuRenderFix.IsApplied(window));
                Assert.False(BorderlessWindowFix.IsApplied(window));
                Assert.NotNull(WindowChrome.GetWindowChrome(window));
                Assert.Equal(new Thickness(0), WindowChrome.GetWindowChrome(window)!.ResizeBorderThickness);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public void ChromeWindow_RegistersOneCommandBindingPerCommand()
    {
        RunOnStaThread(() =>
        {
            var window = CreateHiddenWindow(ResizeMode.CanResize);
            try
            {
                ChromeWindow.SetIsEnabled(window, true);
                window.Show();
                PumpDispatcher();

                Assert.Equal(1, BindingCount(window, ChromeWindow.MinimizeWindowCommand));
                Assert.Equal(1, BindingCount(window, ChromeWindow.MaximizeWindowCommand));
                Assert.Equal(1, BindingCount(window, ChromeWindow.CloseWindowCommand));

                // The single maximize binding toggles state both ways.
                ChromeWindow.MaximizeWindowCommand.Execute(null, window);
                Assert.Equal(WindowState.Maximized, window.WindowState);
                ChromeWindow.MaximizeWindowCommand.Execute(null, window);
                Assert.Equal(WindowState.Normal, window.WindowState);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }
}
