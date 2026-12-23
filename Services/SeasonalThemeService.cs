using System;

namespace CryoTray.Services
{
    public enum SeasonalThemeKind
    {
        None,
        Christmas,
        NewYear,
        Halloween
    }

    public static class SeasonalThemeService
    {
        public const string ModeAuto = "Auto";
        public const string ModeOff = "Off";
        public const string ModeChristmas = "Christmas";
        public const string ModeNewYear = "NewYear";
        public const string ModeHalloween = "Halloween";

        public static string NormalizeMode(string? mode)
        {
            if (string.Equals(mode, ModeOff, StringComparison.OrdinalIgnoreCase)) return ModeOff;
            if (string.Equals(mode, ModeChristmas, StringComparison.OrdinalIgnoreCase)) return ModeChristmas;
            if (string.Equals(mode, ModeNewYear, StringComparison.OrdinalIgnoreCase)) return ModeNewYear;
            if (string.Equals(mode, ModeHalloween, StringComparison.OrdinalIgnoreCase)) return ModeHalloween;
            return ModeAuto;
        }

        public static SeasonalThemeKind Resolve(string? mode, DateTime? now = null)
        {
            string normalized = NormalizeMode(mode);
            switch (normalized)
            {
                case ModeOff:
                    return SeasonalThemeKind.None;
                case ModeChristmas:
                    return SeasonalThemeKind.Christmas;
                case ModeNewYear:
                    return SeasonalThemeKind.NewYear;
                case ModeHalloween:
                    return SeasonalThemeKind.Halloween;
                default:
                    return ResolveForDate((now ?? DateTime.Now).Date);
            }
        }

        public static SeasonalThemeKind ResolveForDate(DateTime date)
        {
            int m = date.Month;
            int d = date.Day;

            // Halloween: Oct 20 - Nov 2
            if ((m == 10 && d >= 20) || (m == 11 && d <= 2))
                return SeasonalThemeKind.Halloween;

            // Christmas: Dec 15 - Dec 30
            if (m == 12 && d >= 15 && d <= 30)
                return SeasonalThemeKind.Christmas;

            // Winter / New Year: Dec 31 - Jan 10
            if ((m == 12 && d == 31) || (m == 1 && d <= 10))
                return SeasonalThemeKind.NewYear;

            return SeasonalThemeKind.None;
        }
    }
}
