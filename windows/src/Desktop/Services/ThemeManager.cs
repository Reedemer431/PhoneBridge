using System;
using System.Windows;
using System.Windows.Media;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// Runtime Daylight / Night theme switcher using WPF DynamicResource dictionaries.
    /// Provides the shared palettes for the main window and independently styled cards.
    /// </summary>
    public static class ThemeManager
    {
        private const string LightThemeComponentUri = "/PhoneBridge.Desktop;component/Themes/LightTheme.xaml";
        private const string DarkThemeComponentUri = "/PhoneBridge.Desktop;component/Themes/DarkTheme.xaml";
        private const string SharedStylesComponentUri = "/PhoneBridge.Desktop;component/Themes/SharedStyles.xaml";

        private const string LightThemeRelativeUri = "Themes/LightTheme.xaml";
        private const string DarkThemeRelativeUri = "Themes/DarkTheme.xaml";
        private const string SharedStylesRelativeUri = "Themes/SharedStyles.xaml";

        private static bool _isDarkTheme;
        private static ResourceDictionary _activeThemeDictionary;
        private static ResourceDictionary _sharedStylesDictionary;

        public static event EventHandler ThemeChanged;

        public static bool IsDarkTheme
        {
            get { return _isDarkTheme; }
        }

        public static void EnsureInitialized()
        {
            if (_activeThemeDictionary != null && _sharedStylesDictionary != null)
            {
                return;
            }
            ApplyTheme(_isDarkTheme);
        }

        public static void ApplyTheme(bool isDark)
        {
            _isDarkTheme = isDark;

            Application app = Application.Current;
            if (app == null || app.Resources == null)
            {
                RaiseThemeChanged();
                return;
            }

            try
            {
                ResourceDictionary nextTheme = LoadPalette(isDark);

                if (nextTheme != null)
                {
                    if (_activeThemeDictionary != null)
                    {
                        app.Resources.MergedDictionaries.Remove(_activeThemeDictionary);
                    }
                    app.Resources.MergedDictionaries.Insert(0, nextTheme);
                    _activeThemeDictionary = nextTheme;
                }

                if (_sharedStylesDictionary == null)
                {
                    ResourceDictionary shared = LoadDictionary(SharedStylesComponentUri, SharedStylesRelativeUri);
                    if (shared != null)
                    {
                        app.Resources.MergedDictionaries.Add(shared);
                        _sharedStylesDictionary = shared;
                    }
                }
            }
            catch
            {
                // Headless or test host without pack URI context
            }

            RaiseThemeChanged();
        }

        public static void ToggleTheme()
        {
            ApplyTheme(!_isDarkTheme);
        }

        public static Color GetColor(string key, Color fallback)
        {
            Application app = Application.Current;
            if (app != null)
            {
                object resource = app.TryFindResource(key);
                if (resource is Color)
                {
                    return (Color)resource;
                }
            }
            if (_activeThemeDictionary != null && _activeThemeDictionary.Contains(key))
            {
                object val = _activeThemeDictionary[key];
                if (val is Color)
                {
                    return (Color)val;
                }
            }
            return fallback;
        }

        public static Brush GetBrush(string key, Brush fallback)
        {
            Application app = Application.Current;
            if (app != null)
            {
                object resource = app.TryFindResource(key);
                Brush b = resource as Brush;
                if (b != null)
                {
                    return b;
                }
            }
            if (_activeThemeDictionary != null && _activeThemeDictionary.Contains(key))
            {
                Brush b = _activeThemeDictionary[key] as Brush;
                if (b != null)
                {
                    return b;
                }
            }
            return fallback;
        }

        internal static ResourceDictionary LoadPalette(bool dark)
        {
            return LoadDictionary(dark ? DarkThemeComponentUri : LightThemeComponentUri,
                dark ? DarkThemeRelativeUri : LightThemeRelativeUri);
        }

        private static ResourceDictionary LoadDictionary(string componentUri, string relativeUri)
        {
            try
            {
                return new ResourceDictionary
                {
                    Source = new Uri(componentUri, UriKind.Relative)
                };
            }
            catch
            {
                return new ResourceDictionary
                {
                    Source = new Uri(relativeUri, UriKind.Relative)
                };
            }
        }

        private static void RaiseThemeChanged()
        {
            EventHandler handler = ThemeChanged;
            if (handler != null)
            {
                handler(null, EventArgs.Empty);
            }
        }
    }
}
