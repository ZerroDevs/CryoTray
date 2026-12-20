using System;

namespace CryoTray.Services
{
    public static class QuietHoursService
    {
        public static bool IsActive(DateTime localNow, int startMinutes, int endMinutes)
        {
            int start = ClampMinutes(startMinutes);
            int end = ClampMinutes(endMinutes);
            if (start == end)
            {
                return false;
            }

            int now = localNow.Hour * 60 + localNow.Minute;
            return start < end
                ? now >= start && now < end
                : now >= start || now < end;
        }

        public static int ParseTimeMinutes(string? value)
        {
            if (TimeSpan.TryParse(value, out TimeSpan parsed) &&
                parsed >= TimeSpan.Zero &&
                parsed < TimeSpan.FromDays(1))
            {
                return (int)parsed.TotalMinutes;
            }

            return -1;
        }

        public static string FormatTime(int minutes)
        {
            int clamped = ClampMinutes(minutes);
            return $"{clamped / 60:00}:{clamped % 60:00}";
        }

        private static int ClampMinutes(int minutes) =>
            Math.Clamp(minutes, 0, 24 * 60 - 1);
    }
}
