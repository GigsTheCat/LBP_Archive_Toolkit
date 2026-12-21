using System.Windows;

namespace LbpArchiveToolkit.Themes
{
    public static class ThemeManager
    {
        // Expose safelisted themes and their display names so the UI can build its lists dynamically
        public static readonly IReadOnlyDictionary<string, string> AvailableThemes = new Dictionary<string, string>
        {
            { "DefaultTheme", "Default Theme" },
            { "CraftTheme", "Craft Theme" },
            { "SapphireTheme", "Sapphire Sparkles" },
            { "AuroraTheme", "Aurora Theme" },
            { "HolidayTheme", "Holiday Snowfall" },
            { "OfficeTheme", "Modern Office" }
        };

        public static void ApplyTheme(string themeName)
        {
            // Security: Prevent XAML injection by explicitly checking against our allowed themes
            if (string.IsNullOrEmpty(themeName) || !AvailableThemes.ContainsKey(themeName))
            {
                themeName = "DefaultTheme";
            }

            var app = Application.Current;
            if (app == null) return;

            // Assembly-qualified URIs so loading does not depend on the base
            // URI of whatever type happens to be setting the dictionary source.
            string assemblyName = typeof(ThemeManager).Assembly.GetName().Name!;
            var themeDict = new ResourceDictionary
            {
                Source = new Uri($"/{assemblyName};component/Themes/{themeName}.xaml", UriKind.Relative)
            };

            app.Resources.MergedDictionaries.Clear();
            app.Resources.MergedDictionaries.Add(themeDict);

            // Load SharedStyles AFTER themeDict is in MergedDictionaries so
            // BasedOn="{StaticResource BubbleButton}" resolves against the new theme.
            var sharedDict = new ResourceDictionary
            {
                Source = new Uri($"/{assemblyName};component/Themes/SharedStyles.xaml", UriKind.Relative)
            };
            app.Resources.MergedDictionaries.Add(sharedDict);
        }
    }
}
