using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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

        // Track derived style keys so we can refresh them on theme switch.
        // These are styles in window XAML files that inherit from BubbleButton.
        private static readonly string[] DerivedButtonStyleKeys = new[]
        {
            "BtnSecondary", "BtnNav", "BtnSearch", "BtnActionBlue", "BtnExtract",
            "BtnPrimary", "BtnDelete", "BtnRemove", "BtnCancel", "BtnErase",
            "DialogButtonBase"
        };

        public static void ApplyTheme(string themeName)
        {
            // Security: Prevent XAML injection by explicitly checking against our allowed themes
            if (string.IsNullOrEmpty(themeName) || !AvailableThemes.ContainsKey(themeName))
            {
                themeName = "DefaultTheme";
            }

            var app = Application.Current;
            var dict = new ResourceDictionary
            {
                Source = new Uri($"Themes/{themeName}.xaml", UriKind.Relative)
            };
            app.Resources.MergedDictionaries.Clear();
            app.Resources.MergedDictionaries.Add(dict);

            // Refresh derived styles in all open windows so they pick up the new BubbleButton base
            RefreshDerivedStylesInOpenWindows();
        }

        /// <summary>
        /// Re-applies the BubbleButton-derived styles in all open windows by re-parsing their XAML resources.
        /// This ensures theme changes take effect immediately without requiring a restart.
        /// </summary>
        private static void RefreshDerivedStylesInOpenWindows()
        {
            var app = Application.Current;
            if (app == null) return;

            // Get the new BubbleButton style from the freshly loaded theme
            var newBubbleButton = app.Resources["BubbleButton"] as Style;
            if (newBubbleButton == null) return;

            foreach (Window window in app.Windows)
            {
                var windowResources = window.Resources;
                if (windowResources == null) continue;

                foreach (var key in DerivedButtonStyleKeys)
                {
                    // Check if this window has this derived style
                    if (windowResources.ContainsResourceKey(key))
                    {
                        var existingStyle = windowResources[key] as Style;
                        if (existingStyle != null)
                        {
                            // Rebuild the style with the new base
                            var refreshedStyle = RebuildStyleWithNewBase(existingStyle, newBubbleButton);
                            if (refreshedStyle != null)
                            {
                                windowResources[key] = refreshedStyle;
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Creates a new Style that copies all setters and triggers from the existing style
        /// but uses the new base style instead of the old one.
        /// </summary>
        private static Style? RebuildStyleWithNewBase(Style existingStyle, Style newBase)
        {
            try
            {
                var newStyle = new Style
                {
                    TargetType = existingStyle.TargetType,
                    BasedOn = newBase
                };

                // Copy all setters
                foreach (Setter setter in existingStyle.Setters)
                {
                    newStyle.Setters.Add(setter);
                }

                // Copy all triggers
                foreach (TriggerBase trigger in existingStyle.Triggers)
                {
                    newStyle.Triggers.Add(trigger);
                }

                return newStyle;
            }
            catch
            {
                // If rebuilding fails, return null and keep the old style
                return null;
            }
        }
    }

    /// <summary>
    /// Extension method to check if a ResourceDictionary contains a key.
    /// </summary>
    internal static class ResourceDictionaryExtensions
    {
        public static bool ContainsResourceKey(this ResourceDictionary dict, string key)
        {
            return dict.Contains(key);
        }
    }
}