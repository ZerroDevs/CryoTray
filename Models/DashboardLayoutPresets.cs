namespace CryoTray.Models
{
    public sealed record DashboardLayoutSnapshot(
        bool ShowCpuPower,
        bool ShowCpuClock,
        bool ShowCpuBaseSpeed,
        bool ShowCpuLoad,
        bool ShowCpuGraph,
        bool CpuGraphSmall,
        bool ShowRamRow,
        bool ShowOverlayRow,
        bool ShowAutopilotRow,
        bool ShowGpuPower,
        bool ShowGpuLoad,
        bool ShowGpuTemp,
        bool ShowGpuName,
        bool ShowGpuHotspot,
        bool ShowGpuVram,
        bool ShowGpuFan,
        bool ShowGpuDetails,
        bool ShowDiskTemp,
        bool ShowFanSpeeds,
        bool ShowHeroCard,
        bool ShowCoolingModeRow,
        bool ShowQuickActionsRow,
        bool ShowGpuRow,
        bool ShowActiveUtilityBar,
        string DashboardLayoutPreset);

    public static class DashboardLayoutPresets
    {
        public static DashboardLayoutSnapshot Capture(AppSettings settings) => new(
            settings.ShowCpuPower,
            settings.ShowCpuClock,
            settings.ShowCpuBaseSpeed,
            settings.ShowCpuLoad,
            settings.ShowCpuGraph,
            settings.CpuGraphSmall,
            settings.ShowRamRow,
            settings.ShowOverlayRow,
            settings.ShowAutopilotRow,
            settings.ShowGpuPower,
            settings.ShowGpuLoad,
            settings.ShowGpuTemp,
            settings.ShowGpuName,
            settings.ShowGpuHotspot,
            settings.ShowGpuVram,
            settings.ShowGpuFan,
            settings.ShowGpuDetails,
            settings.ShowDiskTemp,
            settings.ShowFanSpeeds,
            settings.ShowHeroCard,
            settings.ShowCoolingModeRow,
            settings.ShowQuickActionsRow,
            settings.ShowGpuRow,
            settings.ShowActiveUtilityBar,
            settings.DashboardLayoutPreset);

        public static void Restore(AppSettings settings, DashboardLayoutSnapshot snapshot)
        {
            settings.ShowCpuPower = snapshot.ShowCpuPower;
            settings.ShowCpuClock = snapshot.ShowCpuClock;
            settings.ShowCpuBaseSpeed = snapshot.ShowCpuBaseSpeed;
            settings.ShowCpuLoad = snapshot.ShowCpuLoad;
            settings.ShowCpuGraph = snapshot.ShowCpuGraph;
            settings.CpuGraphSmall = snapshot.CpuGraphSmall;
            settings.ShowRamRow = snapshot.ShowRamRow;
            settings.ShowOverlayRow = snapshot.ShowOverlayRow;
            settings.ShowAutopilotRow = snapshot.ShowAutopilotRow;
            settings.ShowGpuPower = snapshot.ShowGpuPower;
            settings.ShowGpuLoad = snapshot.ShowGpuLoad;
            settings.ShowGpuTemp = snapshot.ShowGpuTemp;
            settings.ShowGpuName = snapshot.ShowGpuName;
            settings.ShowGpuHotspot = snapshot.ShowGpuHotspot;
            settings.ShowGpuVram = snapshot.ShowGpuVram;
            settings.ShowGpuFan = snapshot.ShowGpuFan;
            settings.ShowGpuDetails = snapshot.ShowGpuDetails;
            settings.ShowDiskTemp = snapshot.ShowDiskTemp;
            settings.ShowFanSpeeds = snapshot.ShowFanSpeeds;
            settings.ShowHeroCard = snapshot.ShowHeroCard;
            settings.ShowCoolingModeRow = snapshot.ShowCoolingModeRow;
            settings.ShowQuickActionsRow = snapshot.ShowQuickActionsRow;
            settings.ShowGpuRow = snapshot.ShowGpuRow;
            settings.ShowActiveUtilityBar = snapshot.ShowActiveUtilityBar;
            settings.DashboardLayoutPreset = snapshot.DashboardLayoutPreset;
        }

        public const string Custom = "Custom";
        public const string Minimal = "Minimal";
        public const string Gaming = "Gaming";
        public const string Diagnostics = "Diagnostics";

        public static string Normalize(string? preset)
        {
            if (string.Equals(preset, Minimal, System.StringComparison.OrdinalIgnoreCase))
            {
                return Minimal;
            }

            if (string.Equals(preset, Gaming, System.StringComparison.OrdinalIgnoreCase))
            {
                return Gaming;
            }

            if (string.Equals(preset, Diagnostics, System.StringComparison.OrdinalIgnoreCase))
            {
                return Diagnostics;
            }

            return Custom;
        }

        public static void Apply(AppSettings settings, string? preset)
        {
            switch (Normalize(preset))
            {
                case Minimal:
                    settings.ShowCpuPower = false;
                    settings.ShowCpuClock = false;
                    settings.ShowCpuBaseSpeed = false;
                    settings.ShowCpuLoad = false;
                    settings.ShowCpuGraph = false;
                    settings.CpuGraphSmall = false;
                    settings.ShowRamRow = false;
                    settings.ShowOverlayRow = false;
                    settings.ShowAutopilotRow = false;
                    settings.ShowGpuPower = false;
                    settings.ShowGpuLoad = false;
                    settings.ShowGpuTemp = true;
                    settings.ShowGpuName = false;
                    settings.ShowGpuHotspot = false;
                    settings.ShowGpuVram = false;
                    settings.ShowGpuFan = false;
                    settings.ShowGpuDetails = false;
                    settings.ShowDiskTemp = false;
                    settings.ShowFanSpeeds = false;
                    settings.ShowHeroCard = true;
                    settings.ShowCoolingModeRow = true;
                    settings.ShowQuickActionsRow = true;
                    settings.ShowGpuRow = true;
                    settings.ShowActiveUtilityBar = true;
                    settings.DashboardLayoutPreset = Minimal;
                    break;

                case Gaming:
                    settings.ShowCpuPower = true;
                    settings.ShowCpuClock = true;
                    settings.ShowCpuBaseSpeed = false;
                    settings.ShowCpuLoad = true;
                    settings.ShowCpuGraph = true;
                    settings.CpuGraphSmall = false;
                    settings.ShowRamRow = true;
                    settings.ShowOverlayRow = true;
                    settings.ShowAutopilotRow = true;
                    settings.ShowGpuPower = true;
                    settings.ShowGpuLoad = true;
                    settings.ShowGpuTemp = true;
                    settings.ShowGpuName = false;
                    settings.ShowGpuHotspot = true;
                    settings.ShowGpuVram = true;
                    settings.ShowGpuFan = true;
                    settings.ShowGpuDetails = false;
                    settings.ShowDiskTemp = false;
                    settings.ShowFanSpeeds = false;
                    settings.ShowHeroCard = true;
                    settings.ShowCoolingModeRow = true;
                    settings.ShowQuickActionsRow = true;
                    settings.ShowGpuRow = true;
                    settings.ShowActiveUtilityBar = true;
                    settings.DashboardLayoutPreset = Gaming;
                    break;

                case Diagnostics:
                    settings.ShowCpuPower = true;
                    settings.ShowCpuClock = true;
                    settings.ShowCpuBaseSpeed = true;
                    settings.ShowCpuLoad = true;
                    settings.ShowCpuGraph = true;
                    settings.CpuGraphSmall = false;
                    settings.ShowRamRow = true;
                    settings.ShowOverlayRow = true;
                    settings.ShowAutopilotRow = true;
                    settings.ShowGpuPower = true;
                    settings.ShowGpuLoad = true;
                    settings.ShowGpuTemp = true;
                    settings.ShowGpuName = true;
                    settings.ShowGpuHotspot = true;
                    settings.ShowGpuVram = true;
                    settings.ShowGpuFan = true;
                    settings.ShowGpuDetails = true;
                    settings.ShowDiskTemp = true;
                    settings.ShowFanSpeeds = true;
                    settings.ShowHeroCard = true;
                    settings.ShowCoolingModeRow = true;
                    settings.ShowQuickActionsRow = true;
                    settings.ShowGpuRow = true;
                    settings.ShowActiveUtilityBar = true;
                    settings.DashboardLayoutPreset = Diagnostics;
                    break;
            }
        }

        public static string Detect(AppSettings settings)
        {
            if (Matches(settings, Minimal))
            {
                return Minimal;
            }

            if (Matches(settings, Gaming))
            {
                return Gaming;
            }

            if (Matches(settings, Diagnostics))
            {
                return Diagnostics;
            }

            return Custom;
        }

        private static bool Matches(AppSettings settings, string preset)
        {
            var copy = new AppSettings();
            Apply(copy, preset);
            return settings.ShowCpuPower == copy.ShowCpuPower &&
                settings.ShowCpuClock == copy.ShowCpuClock &&
                settings.ShowCpuBaseSpeed == copy.ShowCpuBaseSpeed &&
                settings.ShowCpuLoad == copy.ShowCpuLoad &&
                settings.ShowCpuGraph == copy.ShowCpuGraph &&
                settings.CpuGraphSmall == copy.CpuGraphSmall &&
                settings.ShowRamRow == copy.ShowRamRow &&
                settings.ShowOverlayRow == copy.ShowOverlayRow &&
                settings.ShowAutopilotRow == copy.ShowAutopilotRow &&
                settings.ShowGpuPower == copy.ShowGpuPower &&
                settings.ShowGpuLoad == copy.ShowGpuLoad &&
                settings.ShowGpuTemp == copy.ShowGpuTemp &&
                settings.ShowGpuName == copy.ShowGpuName &&
                settings.ShowGpuHotspot == copy.ShowGpuHotspot &&
                settings.ShowGpuVram == copy.ShowGpuVram &&
                settings.ShowGpuFan == copy.ShowGpuFan &&
                settings.ShowGpuDetails == copy.ShowGpuDetails &&
                settings.ShowDiskTemp == copy.ShowDiskTemp &&
                settings.ShowFanSpeeds == copy.ShowFanSpeeds &&
                settings.ShowHeroCard == copy.ShowHeroCard &&
                settings.ShowCoolingModeRow == copy.ShowCoolingModeRow &&
                settings.ShowQuickActionsRow == copy.ShowQuickActionsRow &&
                settings.ShowGpuRow == copy.ShowGpuRow &&
                settings.ShowActiveUtilityBar == copy.ShowActiveUtilityBar;
        }
    }
}
