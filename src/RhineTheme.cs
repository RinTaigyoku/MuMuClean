using System;
using Microsoft.Win32;

namespace MuMuClean
{
    enum ThemePreference { Auto, Light, Dark }

    static class RhineTheme
    {
        public static ThemePreference Preference { get; private set; }
        public static bool IsDark { get; private set; }
        public static event Action ThemeChanged;

        static RhineTheme()
        {
            Preference = LoadPreference();
            IsDark = ResolveDark(Preference);
        }

        public static bool SystemPrefersDark()
        {
            try
            {
                object val = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
                if (val != null) return Convert.ToInt32(val) == 0;
            }
            catch { }
            return false;
        }

        static ThemePreference LoadPreference()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\MuMuClean"))
                {
                    string v = k == null ? null : k.GetValue("ThemeMode") as string;
                    if (String.Equals(v, "light", StringComparison.OrdinalIgnoreCase)) return ThemePreference.Light;
                    if (String.Equals(v, "dark", StringComparison.OrdinalIgnoreCase)) return ThemePreference.Dark;
                }
            }
            catch { }
            return ThemePreference.Auto;
        }

        static void SavePreference(ThemePreference pref)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(@"Software\MuMuClean"))
                    k.SetValue("ThemeMode", pref.ToString().ToLowerInvariant());
            }
            catch { }
        }

        static bool ResolveDark(ThemePreference pref)
        {
            if (pref == ThemePreference.Light) return false;
            if (pref == ThemePreference.Dark) return true;
            return SystemPrefersDark();
        }

        public static void SetPreference(ThemePreference pref, bool persist = true)
        {
            Preference = pref;
            if (persist) SavePreference(pref);
            IsDark = ResolveDark(pref);
            var h = ThemeChanged;
            if (h != null) h();
        }

        public static void RefreshSystemTheme()
        {
            if (Preference != ThemePreference.Auto) return;
            bool next = ResolveDark(ThemePreference.Auto);
            if (next != IsDark)
            {
                IsDark = next;
                var h = ThemeChanged;
                if (h != null) h();
            }
        }
    }
}
