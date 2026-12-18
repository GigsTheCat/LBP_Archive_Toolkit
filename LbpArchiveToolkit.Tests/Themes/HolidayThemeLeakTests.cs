using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LbpArchiveToolkit.Themes;
using Xunit;

namespace LbpArchiveToolkit.Tests.Themes;

public class HolidayThemeLeakTests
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

    private static ResourceDictionary LoadThemeDictionary(string themeName)
    {
        string assemblyName = typeof(ThemeManager).Assembly.GetName().Name!;
        var uri = new Uri($"/{assemblyName};component/Themes/{themeName}.xaml", UriKind.Relative);
        return (ResourceDictionary)Application.LoadComponent(uri);
    }

    private static Window CreateHiddenWindow(object content)
    {
        var window = new Window
        {
            Content = content,
            Width = 200,
            Height = 200,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Opacity = 0,
            Left = -32000,
            Top = -32000
        };
        return window;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private static void ForceFullCollection()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            PumpDispatcher();
        }
    }

    [Fact]
    public void ThemeManager_RegistersHolidayTheme()
    {
        Assert.True(ThemeManager.AvailableThemes.ContainsKey("HolidayTheme"));
    }

    [Fact]
    public void HolidayTheme_ResourceDictionary_DefinesAllRequiredKeys()
    {
        RunOnStaThread(() =>
        {
            ResourceDictionary dict = LoadThemeDictionary("HolidayTheme");

            string[] requiredKeys =
            [
                "AnimatedBgTemplate", "BgPrimary", "BgCard", "BgCardDarker",
                "FgPrimary", "FgSecondary", "BorderSubtle",
                "LbpOrange", "LbpPink", "LbpCyan", "LbpEmerald",
                "PopitCard", "BubbleButton"
            ];

            foreach (string key in requiredKeys)
            {
                Assert.True(dict.Contains(key), $"Missing required theme key: {key}");
                Assert.NotNull(dict[key]);
            }

            Assert.IsType<ControlTemplate>(dict["AnimatedBgTemplate"]);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<HolidayBackground> CreateShowAndCloseHolidayWindow(ControlTemplate holidayTemplate)
    {
        var host = new ContentControl { Template = holidayTemplate };
        var window = CreateHiddenWindow(host);
        window.Show();
        PumpDispatcher();

        var bg = FindVisualChild<HolidayBackground>(host);
        Assert.NotNull(bg);
        Assert.True(bg!.IsAnimating);

        var weakBg = new WeakReference<HolidayBackground>(bg);

        window.Close();
        PumpDispatcher();

        Assert.False(bg.IsAnimating);
        return weakBg;
    }

    [Fact]
    public void HolidayBackground_WindowClosed_StopsAnimationsAndIsGarbageCollected()
    {
        RunOnStaThread(() =>
        {
            ResourceDictionary holidayDict = LoadThemeDictionary("HolidayTheme");
            var holidayTemplate = (ControlTemplate)holidayDict["AnimatedBgTemplate"];

            WeakReference<HolidayBackground> weakBg = CreateShowAndCloseHolidayWindow(holidayTemplate);
            ForceFullCollection();

            Assert.False(weakBg.TryGetTarget(out _));
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Window hostWindow, WeakReference<HolidayBackground> oldBg) CreateAndSwapHolidayTemplate(
        ControlTemplate holidayTemplate,
        ControlTemplate defaultTemplate)
    {
        var host = new ContentControl { Template = holidayTemplate };
        var window = CreateHiddenWindow(host);
        window.Show();
        PumpDispatcher();

        var bg = FindVisualChild<HolidayBackground>(host);
        Assert.NotNull(bg);
        Assert.True(bg!.IsAnimating);

        var weakBg = new WeakReference<HolidayBackground>(bg);

        // Simulate ThemeManager.ApplyTheme switching from HolidayTheme to DefaultTheme
        host.Template = defaultTemplate;
        PumpDispatcher();

        Assert.False(bg.IsAnimating);
        Assert.Null(FindVisualChild<HolidayBackground>(host));

        return (window, weakBg);
    }

    [Fact]
    public void HolidayBackground_TemplateSwapped_OldBackgroundStopsAndIsGarbageCollected()
    {
        RunOnStaThread(() =>
        {
            ResourceDictionary holidayDict = LoadThemeDictionary("HolidayTheme");
            ResourceDictionary defaultDict = LoadThemeDictionary("DefaultTheme");

            var holidayTemplate = (ControlTemplate)holidayDict["AnimatedBgTemplate"];
            var defaultTemplate = (ControlTemplate)defaultDict["AnimatedBgTemplate"];

            var (window, weakOldBg) = CreateAndSwapHolidayTemplate(holidayTemplate, defaultTemplate);
            try
            {
                ForceFullCollection();
                Assert.False(weakOldBg.TryGetTarget(out _));
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }

    [Fact]
    public void HolidayBackground_VisibilityToggle_PausesAndResumesWithoutStuckClocks()
    {
        RunOnStaThread(() =>
        {
            ResourceDictionary holidayDict = LoadThemeDictionary("HolidayTheme");
            var holidayTemplate = (ControlTemplate)holidayDict["AnimatedBgTemplate"];

            var host = new ContentControl { Template = holidayTemplate };
            var window = CreateHiddenWindow(host);
            try
            {
                window.Show();
                PumpDispatcher();

                var bg = FindVisualChild<HolidayBackground>(host);
                Assert.NotNull(bg);
                Assert.True(bg!.IsAnimating);

                host.Visibility = Visibility.Collapsed;
                PumpDispatcher();
                Assert.False(bg.IsAnimating);

                host.Visibility = Visibility.Visible;
                PumpDispatcher();
                Assert.True(bg.IsAnimating);
            }
            finally
            {
                window.Close();
                PumpDispatcher();
            }
        });
    }
}