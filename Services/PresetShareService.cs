using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using CryoTray.Models;

namespace CryoTray.Services
{
    /// <summary>
    /// Portable, privacy-safe preset bundle containing only performance/cooling tuning values
    /// (zero personal paths, usernames, or machine identifiers).
    /// </summary>
    public sealed class ShareablePreset
    {
        public string SchemaVersion { get; set; } = "1";
        public string PresetName { get; set; } = "CryoTray Preset";
        public bool AutoBackgroundTrimDuringGamesEnabled { get; set; } = true;
        public bool AutoProtectGameLauncherAndVoice { get; set; }
        public bool AutoStandbyPurgeEnabled { get; set; }
        public bool AllowAutoPurgeDuringGames { get; set; }
        public int AutoPurgeFreeRamThresholdMb { get; set; } = 1024;
        public int AutoPurgeStandbyThresholdMb { get; set; } = 4096;
        public int AutoPurgeCooldownMinutes { get; set; } = 5;
        public bool AutoThermalShieldEnabled { get; set; }
        public int AutoThermalShieldCpuTempC { get; set; } = 88;
        public int AutoThermalShieldGpuTempC { get; set; } = 86;
        public int AutoThermalShieldSustainSeconds { get; set; } = 20;
        public List<string> BackgroundTrimExclusions { get; set; } = new();
    }

    public static class PresetShareService
    {
        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true
        };

        public static ShareablePreset CreateFromSettings(AppSettings s, string? name = null)
        {
            return new ShareablePreset
            {
                PresetName = string.IsNullOrWhiteSpace(name) ? "CryoTray Preset" : name.Trim(),
                AutoBackgroundTrimDuringGamesEnabled = s.AutoBackgroundTrimDuringGamesEnabled,
                AutoProtectGameLauncherAndVoice = s.AutoProtectGameLauncherAndVoice,
                AutoStandbyPurgeEnabled = s.AutoStandbyPurgeEnabled,
                AllowAutoPurgeDuringGames = s.AllowAutoPurgeDuringGames,
                AutoPurgeFreeRamThresholdMb = Math.Clamp(s.AutoPurgeFreeRamThresholdMb, 512, 8192),
                AutoPurgeStandbyThresholdMb = Math.Clamp(s.AutoPurgeStandbyThresholdMb, 1024, 32768),
                AutoPurgeCooldownMinutes = Math.Clamp(s.AutoPurgeCooldownMinutes, 1, 60),
                AutoThermalShieldEnabled = s.AutoThermalShieldEnabled,
                AutoThermalShieldCpuTempC = Math.Clamp(s.AutoThermalShieldCpuTempC, 70, 100),
                AutoThermalShieldGpuTempC = Math.Clamp(s.AutoThermalShieldGpuTempC, 65, 95),
                AutoThermalShieldSustainSeconds = Math.Clamp(s.AutoThermalShieldSustainSeconds, 5, 120),
                BackgroundTrimExclusions = new List<string>(s.BackgroundTrimExclusions ?? new List<string>())
            };
        }

        public static void ExportToFile(string path, AppSettings s, string? name = null)
        {
            var preset = CreateFromSettings(s, name);
            string json = JsonSerializer.Serialize(preset, JsonOptions);
            File.WriteAllText(path, json, Utf8NoBom);
        }

        public static ShareablePreset? ImportFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            string json = File.ReadAllText(path, Utf8NoBom);
            return JsonSerializer.Deserialize<ShareablePreset>(json, JsonOptions);
        }

        public static void ApplyToSettings(ShareablePreset preset, AppSettings target)
        {
            target.AutoBackgroundTrimDuringGamesEnabled = preset.AutoBackgroundTrimDuringGamesEnabled;
            target.AutoProtectGameLauncherAndVoice = preset.AutoProtectGameLauncherAndVoice;
            target.AutoStandbyPurgeEnabled = preset.AutoStandbyPurgeEnabled;
            target.AllowAutoPurgeDuringGames = preset.AllowAutoPurgeDuringGames;
            target.AutoPurgeFreeRamThresholdMb = Math.Clamp(preset.AutoPurgeFreeRamThresholdMb, 512, 8192);
            target.AutoPurgeStandbyThresholdMb = Math.Clamp(preset.AutoPurgeStandbyThresholdMb, 1024, 32768);
            target.AutoPurgeCooldownMinutes = Math.Clamp(preset.AutoPurgeCooldownMinutes, 1, 60);
            target.AutoThermalShieldEnabled = preset.AutoThermalShieldEnabled;
            target.AutoThermalShieldCpuTempC = Math.Clamp(preset.AutoThermalShieldCpuTempC, 70, 100);
            target.AutoThermalShieldGpuTempC = Math.Clamp(preset.AutoThermalShieldGpuTempC, 65, 95);
            target.AutoThermalShieldSustainSeconds = Math.Clamp(preset.AutoThermalShieldSustainSeconds, 5, 120);
            if (preset.BackgroundTrimExclusions != null)
            {
                target.BackgroundTrimExclusions = new List<string>(preset.BackgroundTrimExclusions);
            }
        }
    }
}
