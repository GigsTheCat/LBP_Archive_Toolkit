using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LbpArchiveToolkit.Themes;
using Xunit;

namespace LbpArchiveToolkit.Tests.Themes;

// Exercises ThemeManager.ApplyTheme through a real Application, because pack
// URIs and StaticResource resolution for merged dictionaries only work when
// Application.Current exists. The Application is created and shut down on a
// dedicated STA thread running a Dispatcher, and every assertion runs on that
// thread via Dispatcher.Invoke. WPF never resets the process-wide
// Application.Current to null once created, so this test leaves exactly one
// Application instance for the lifetime of the test host; no other test in
// the suite constructs an Application, and the full suite is verified to
// pass alongside it. (A bare `new Application()` on a short-lived STA thread
// would additionally leave Application.Current bound to a dead Dispatcher.)
public class SharedStylesTests
{
    private static void RunWithApplication(Action<Application> action)
    {
        Application? app = null;
        Exception? captured = null;
        var ready = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            try
            {
                app = new Application();
                ready.Set();
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                // Unblock the waiting thread even if `new Application()` (or
                // Dispatcher.Run()) throws before the call above.
                ready.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();

        if (captured != null)
        {
            thread.Join(TimeSpan.FromSeconds(10));
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        try
        {
            Assert.NotNull(app);
            app!.Dispatcher.Invoke(() => action(app));
        }
        finally
        {
            try { app?.Dispatcher.InvokeShutdown(); }
            catch (InvalidOperationException) { }
            thread.Join(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public void ApplyTheme_LoadsSharedStylesAfterThemeAndRebindsDerivedStyles()
    {
        RunWithApplication(app =>
        {
            ThemeManager.ApplyTheme("HolidayTheme");

            Assert.Equal(2, app.Resources.MergedDictionaries.Count);
            Assert.Contains("HolidayTheme.xaml", app.Resources.MergedDictionaries[0].Source?.OriginalString ?? "");
            Assert.Contains("SharedStyles.xaml", app.Resources.MergedDictionaries[1].Source?.OriginalString ?? "");

            var holidayBubble = app.Resources["BubbleButton"] as Style;
            Assert.NotNull(holidayBubble);
            var btnPink = app.Resources["BtnPink"] as Style;
            Assert.NotNull(btnPink);
            Assert.Same(holidayBubble, btnPink!.BasedOn);
            Assert.Equal(typeof(Button), btnPink.TargetType);

            // Switching themes re-parses SharedStyles against the new BubbleButton.
            ThemeManager.ApplyTheme("DefaultTheme");
            var defaultBubble = app.Resources["BubbleButton"] as Style;
            Assert.NotNull(defaultBubble);
            Assert.NotSame(holidayBubble, defaultBubble);
            Assert.Same(defaultBubble, ((Style)app.Resources["BtnPink"]!).BasedOn);
        });
    }
}
