using System;
using System.Collections.Generic;

namespace CryoTray.Models
{
    public sealed class ExternalPowerProfileSetting
    {
        public string Guid { get; set; } = "";
        public string Name { get; set; } = "";
        public string AccentColor { get; set; } = "#6E859E";
        public bool IsCooling { get; set; } = false;
    }

    public sealed class AutopilotAppActionSetting
    {
        public string GpuPowerPreset { get; set; } = "";
        public string OverlayMode { get; set; } = "";
        public string TimerResolutionMode { get; set; } = "";
        public string KeepAwakeMode { get; set; } = "";
        public bool MuteNotifications { get; set; } = false;

        public bool HasAny =>
            !string.IsNullOrWhiteSpace(GpuPowerPreset) ||
            !string.IsNullOrWhiteSpace(OverlayMode) ||
            !string.IsNullOrWhiteSpace(TimerResolutionMode) ||
            !string.IsNullOrWhiteSpace(KeepAwakeMode) ||
            MuteNotifications;

        public string Signature =>
            $"{GpuPowerPreset.Trim().ToLowerInvariant()}|{OverlayMode.Trim().ToLowerInvariant()}|" +
            $"{TimerResolutionMode.Trim().ToLowerInvariant()}|{KeepAwakeMode.Trim().ToLowerInvariant()}|" +
            (MuteNotifications ? "1" : "0");
    }

    public sealed class GameMemoryProfile
    {
        public bool? BgTrimEnabled { get; set; }
        public bool? AutoPurgeEnabled { get; set; }
        public List<string> ExtraExclusions { get; set; } = new();
    }

    public sealed class AutoGameSuiteSnapshot
    {
        public bool AutopilotEnabled { get; set; }
        public bool AutopilotPauseOnFullscreen { get; set; }
        public bool AutoStandbyPurgeEnabled { get; set; }
        public bool AllowAutoPurgeDuringGames { get; set; }
        public bool AutoBackgroundTrimDuringGamesEnabled { get; set; }
    }

    public class AppSettings
    {
        public const string DefaultRamTrayBadgeColor = "#62B0E8";

        public string Language { get; set; } = "English"; // "English" or "العربية"
        public string Theme { get; set; } = "Dark"; // "Dark", "Light", or "System"
        public string SeasonalThemeMode { get; set; } = "Auto"; // "Auto", "Off", "Christmas", "NewYear", "Halloween"
        public string TemperatureUnit { get; set; } = "Celsius"; // "Celsius" or "Fahrenheit"
        public bool ShowComputerName { get; set; } = true;
        public bool LaunchOnStartup { get; set; } = false;
        public bool LaunchInBackground { get; set; } = false;
        public bool HasCompletedFirstRunHealthCheck { get; set; } = false;
        public bool EnableCoolingOnLaunch { get; set; } = false;
        public bool EnableCoolingOnBattery { get; set; } = false;
        public bool DisableCoolingModeOnExit { get; set; } = true;
        public bool PinToTaskbar { get; set; } = true;
        public bool AlwaysOnTop { get; set; } = false;
        public bool HideOnFocusLoss { get; set; } = true;
        public bool EnableLiveTelemetryStream { get; set; } = false;
        public string LiveTelemetryStreamMode { get; set; } = "SharedMemory"; // "SharedMemory" or "JsonFile"
        public int MaxSavedGameSessions { get; set; } = 10; // 5..200
        public bool UseHotkey { get; set; } = false;
        public string HotkeyModifiers { get; set; } = "Ctrl+Shift";
        public string HotkeyKey { get; set; } = "C";

        // Memory Optimization
        public bool RamFreeWorkingSets { get; set; } = true;
        public bool RamClearStandby { get; set; } = true;
        public bool RamClearClipboard { get; set; } = false;
        public bool RamShowNotification { get; set; } = true;
        public bool AutoRamOptimizeEnabled { get; set; } = false;
        public int AutoRamThresholdPercent { get; set; } = 25;
        public bool AutoRamCpuIdleOnly { get; set; } = true;
        public int AutoRamIntervalHours { get; set; } = 0; // 0 = Disabled, 1, 2, 4, 6
        public bool UseRamHotkey { get; set; } = false;
        public string RamHotkeyModifiers { get; set; } = "Ctrl+Alt";
        public string RamHotkeyKey { get; set; } = "M";

        // Storage & Cache Cleanup
        public bool CleanTemp { get; set; } = true;
        public bool CleanTempSkipRecent24h { get; set; } = true;
        public bool CleanBrowserCache { get; set; } = false;
        public bool CleanGpuShaderCache { get; set; } = false;
        public bool CleanCrashDumps { get; set; } = false;
        public bool CleanPrefetch { get; set; } = false;

        // View
        public bool ShowGpuBadge { get; set; } = true;
        public bool ShowCpuBadge { get; set; } = true;
        public bool ShowRamBadge { get; set; } = false;
        public bool CpuTrayWhiteDigits { get; set; } = false;
        public bool SyncCpuTrayBadgeColor { get; set; } = false;
        public bool GpuTrayWhiteDigits { get; set; } = false;
        public bool RamTrayWhiteDigits { get; set; } = false;
        public string RamTrayBadgeColor { get; set; } = DefaultRamTrayBadgeColor;
        public string CpuTrayBadgeMetric { get; set; } = "Temperature";
        public string GpuTrayBadgeMetric { get; set; } = "Temperature";
        public string CoolingOnFrameColor { get; set; } = "#2B88D8";
        public string CoolingOffFrameColor { get; set; } = "#C26A47";
        public bool AnchorToTray { get; set; } = true;
        public string DashboardLayoutPreset { get; set; } = "Custom"; // Custom, Minimal, Gaming, Diagnostics
        public bool ShowHeroCard { get; set; } = true;
        public bool ShowCoolingModeRow { get; set; } = true;
        public bool ShowQuickActionsRow { get; set; } = true;
        public bool ShowQuickGameReady { get; set; } = true;
        public bool ShowQuickAutoBoost { get; set; } = true;
        public bool ShowQuickKeepAwake { get; set; } = true;
        public bool ShowGpuRow { get; set; } = true;
        public bool ShowActiveUtilityBar { get; set; } = true;
        public bool ShowOverlayRow { get; set; } = false;
        public bool ShowAutopilotRow { get; set; } = false;
        public bool MergeTrayIcons { get; set; } = false;

        // Dashboard readouts
        public bool ShowCpuClock { get; set; } = true;
        public bool ShowCpuBaseSpeed { get; set; } = true;
        public bool ShowCpuGraph { get; set; } = true;
        public bool CpuGraphSmall { get; set; } = false;
        public int CpuGraphTimeframeMinutes { get; set; } = 1;
        public bool ShowDiskTemp { get; set; } = true;
        public List<string> DiskGraphDrives { get; set; } = new();
        public Dictionary<string, int> DiskGraphTimeframes { get; set; } = new();
        public bool ShowCpuPower { get; set; } = true;
        public bool ShowCpuLoad { get; set; } = true;
        public bool ShowRamRow { get; set; } = true;
        public bool ShowGpuPower { get; set; } = true;
        public bool ShowGpuLoad { get; set; } = true;
        public bool ShowGpuTemp { get; set; } = true;
        public bool ShowGpuName { get; set; } = false;
        public bool ShowGpuHotspot { get; set; } = true;
        public bool ShowGpuVram { get; set; } = true;
        public bool ShowGpuFan { get; set; } = true;
        public bool ShowGpuDetails { get; set; } = false;
        public string GpuGraphMetric { get; set; } = "Temperature";
        public bool ShowFanSpeeds { get; set; } = true;
        public string PreferredGpuIdentifier { get; set; } = "";

        public double? WindowLeft { get; set; }
        public double? WindowTop { get; set; }

        // CPU & Power Plan
        public string CoolingPowerPlanGuid { get; set; } = "";
        public string NormalPowerPlanGuid { get; set; } = "381b4222-f694-41f0-9685-ff5bb260df2e"; // Balanced
        public string PreferredCoolingProfile { get; set; } = "Cooling";
        public string PreferredGamingProfile { get; set; } = PowerProfiles.BalancedKey;
        public List<string> HiddenPowerProfiles { get; set; } = new();
        public List<ExternalPowerProfileSetting> ExternalPowerProfiles { get; set; } = new();
        public string OriginalActivePowerPlanGuid { get; set; } = "";
        public string CachedBoostPeakCpuName { get; set; } = "";
        public double CachedBoostPeakGhz { get; set; } = 0;
        public int MaxCpuThrottlePercent { get; set; } = 99; // Default 99%
        public int PerfBoostMode { get; set; } = 0; // 0 = Disabled (Default), 1 = Enabled
        public int CoolingDisplayOffAcMinutes { get; set; } = -1; // -1 = Follow Windows, 0 = Never, >0 = Minutes
        public int CoolingDisplayOffDcMinutes { get; set; } = -1;
        public int CoolingSleepAfterAcMinutes { get; set; } = -1;
        public int CoolingSleepAfterDcMinutes { get; set; } = -1;
        public int OffDisplayOffAcMinutes { get; set; } = -1;
        public int OffDisplayOffDcMinutes { get; set; } = -1;
        public int OffSleepAfterAcMinutes { get; set; } = -1;
        public int OffSleepAfterDcMinutes { get; set; } = -1;

        // Stress Test
        public int StressFpsReference { get; set; } = 100; // 60, 100, 120, 144, 165, or 240
        public bool ShowAppBorder { get; set; } = true;

        // Autopilot
        public bool AutopilotEnabled { get; set; } = false;
        public bool AutopilotPauseOnFullscreen { get; set; } = false;
        public bool AutopilotForegroundOnly { get; set; } = false;
        public List<string> AutopilotWhitelist { get; set; } = new();
        public Dictionary<string, string> AutopilotAppProfiles { get; set; } = new();
        public Dictionary<string, AutopilotAppActionSetting> AutopilotAppActions { get; set; } = new();

        // Opt-in Windows timer resolution management (off for fresh installs and upgrades)
        public string TimerResolutionMode { get; set; } = "Off"; // Off, AutopilotOnly, AlwaysOn
        public int TimerResolutionHundredNs { get; set; } = 10000; // 5000 = 0.5 ms, 10000 = 1.0 ms
        public bool TimerResolutionPauseOnBattery { get; set; } = true;

        // Opt-in automatic standby-list cleanup (off for fresh installs and upgrades)
        public bool AutoStandbyPurgeEnabled { get; set; } = false;
        public bool AutoEcoOnIdleEnabled { get; set; } = false;
        public int AutoEcoOnIdleMinutes { get; set; } = 15;
        public bool AllowAutoPurgeDuringGames { get; set; } = false;
        public int AutoPurgeFreeRamThresholdMb { get; set; } = 1024;
        public int AutoPurgeStandbyThresholdMb { get; set; } = 4096;
        public int AutoPurgeCooldownMinutes { get; set; } = 5;

        // Background app working-set trim during active games (excludes game, Game Mode / Autopilot apps, and critical OS/audio/display processes)
        public bool AutoBackgroundTrimDuringGamesEnabled { get; set; } = true;
        public bool AutoPauseBgTrimInGameReady { get; set; } = false;
        public bool AutoGameSuiteActive { get; set; } = false;
        public AutoGameSuiteSnapshot? AutoGameSuiteBackup { get; set; }
        public bool AutoProtectGameLauncherAndVoice { get; set; } = false;
        public List<string> BackgroundTrimExclusions { get; set; } = new();
        public Dictionary<string, GameMemoryProfile> GameMemoryProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // Opt-in Auto-Thermal Shield (disabled by default)
        public bool AutoThermalShieldEnabled { get; set; } = false;
        public int AutoThermalShieldCpuTempC { get; set; } = 88;
        public int AutoThermalShieldGpuTempC { get; set; } = 86;
        public int AutoThermalShieldSustainSeconds { get; set; } = 20;

        // Keep Awake is runtime-only; only the harmless display preference persists.
        public bool KeepAwakeAllowDisplayOff { get; set; } = true;
        public bool CompactDockMode { get; set; } = false;
        public bool TopRamProcessesExpanded { get; set; } = true;
        public string LastSeenWhatsNewVersion { get; set; } = "";

        // Overlay
        public bool OverlayEnabled { get; set; } = false;
        public bool OverlayClickThrough { get; set; } = true;
        public bool OverlayShowCpuTemp { get; set; } = true;
        public bool OverlayShowCpuLoad { get; set; } = true;
        public bool OverlayShowCpuPower { get; set; } = true;
        public bool OverlayShowCpuClock { get; set; } = true;
        public bool OverlayShowGpuTemp { get; set; } = true;
        public bool OverlayShowGpuLoad { get; set; } = true;
        public bool OverlayShowGpuPower { get; set; } = true;
        public bool OverlayShowRam { get; set; } = false;
        public bool OverlayShowBottleneckAlert { get; set; } = true;
        public bool OverlayShowBorder { get; set; } = true;
        public string OverlayStyle { get; set; } = "Detailed"; // "Compact", "Detailed"
        public string OverlayPosition { get; set; } = "TopRight"; // "TopRight", "TopLeft", "TopCenter", "BottomRight", "BottomLeft", "BottomCenter", "Custom"
        public bool OverlayShowVram { get; set; } = true;
        public bool OverlayShowPagefile { get; set; } = true;
        public bool OverlayShowNet { get; set; } = true;
        public bool OverlayShowSsd { get; set; } = true;
        public bool OverlayShowCores { get; set; } = true;
        public bool OverlayShowFreed { get; set; } = true;
        public bool UseOverlayHotkey { get; set; } = false;
        public string OverlayHotkeyModifiers { get; set; } = "Ctrl+Shift";
        public string OverlayHotkeyKey { get; set; } = "O";
        public bool ShowBatteryStatus { get; set; } = true;
        public int OverlayOpacityPercent { get; set; } = 90;
        public double? OverlayLeft { get; set; }
        public double? OverlayTop { get; set; }

        // Thresholds and alerts
        public int HighTempThresholdCpu { get; set; } = 85;
        public int HighTempThresholdGpu { get; set; } = 80;
        public int HighTempThresholdDisk { get; set; } = 60;
        public bool DisableAllNotifications { get; set; } = false;
        public bool MuteTemperatureAlerts { get; set; } = false;
        public bool AutoMuteAlertsInFullscreen { get; set; } = false;
        public bool GpuDeltaAlertsEnabled { get; set; } = true;
        public int GpuHotspotDeltaThresholdCelsius { get; set; } = 25;
        public bool FanHealthAlertsEnabled { get; set; } = true;
        public Dictionary<string, string> FanAliases { get; set; } = new();
        public bool StorageHealthAlertsEnabled { get; set; } = true;

        // Proactive health watch (read-only)
        public bool LowDiskSpaceAlertEnabled { get; set; } = true;
        public bool MemoryPressureAlertEnabled { get; set; } = true;
        public bool BatteryWearAlertEnabled { get; set; } = true;
        public int BatteryWearAlertThresholdPercent { get; set; } = 20;

        // Quiet hours, toggled by the /schedule CLI command
        public bool QuietHoursEnabled { get; set; } = false;
        public int QuietHoursStartMinutes { get; set; } = 22 * 60;
        public int QuietHoursEndMinutes { get; set; } = 7 * 60;

        public bool SensorDropoutLogEnabled { get; set; } = true;
        public bool PowerPlanDriftNoticeEnabled { get; set; } = true;

        // Opt-in GPU power limit control (off for fresh installs and upgrades)
        public bool GpuPowerControlEnabled { get; set; } = false;
        public double GpuLastPowerLimitPercent { get; set; } = 100;
        public bool GpuReapplyPowerLimitOnStartup { get; set; } = false;

        // Opt-in CPU clock watch (records only; off for fresh installs and upgrades)
        public bool LimitWatchEnabled { get; set; } = false;

        // Opt-in download-completion power timer (disarmed for fresh installs and upgrades)
        public bool DownloadTimerEnabled { get; set; } = false;
        public string DownloadTimerAction { get; set; } = "Sleep";
        public int DownloadTimerThresholdKbps { get; set; } = 200;
        public int DownloadTimerQuietMinutes { get; set; } = 5;
        public bool DownloadTimerDiskGuard { get; set; } = true;
        public bool DownloadTimerWaitForStart { get; set; } = true;

        // CryoBoot startup & boot delay manager (zero-overhead until Delayed entries exist)
        public int CryoBootDefaultDelaySeconds { get; set; } = 45;
        public bool CryoBootWaitForSystemIdle { get; set; } = true;
        public int CryoBootMaxIdleWaitSeconds { get; set; } = 60;
        public List<StartupDelaySetting> CryoBootEntries { get; set; } = new();

        // Updates
        public bool AutomaticUpdateChecks { get; set; } = true;
        public bool AutoInstallUpdates { get; set; } = false;
        public bool SaveRollbackOnUpdate { get; set; } = true;
        public string UpdateChannel { get; set; } = "Stable";
        public DateTime? LastUpdateCheckUtc { get; set; }
        public string LastUpdateOutcome { get; set; } = "";
        public string LastUpdateVersion { get; set; } = "";
        public string LastUpdateDetail { get; set; } = "";
        public string LastNotifiedUpdateVersion { get; set; } = "";
        public string DismissedUpdateVersion { get; set; } = "";
        public string UpdateSnoozedVersion { get; set; } = "";
        public DateTime? UpdateSnoozedUntilUtc { get; set; }

        public List<string> ExcludedDrives { get; set; } = new();
    }
}
