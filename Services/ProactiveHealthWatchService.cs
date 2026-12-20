using System;
using System.Collections.Generic;
using System.IO;
using CryoTray.Models;

namespace CryoTray.Services
{
    public enum HealthAlertKind
    {
        LowDiskSpace,
        MemoryPressure,
        BatteryWear
    }

    public sealed record HealthAlert(
        HealthAlertKind Kind,
        string Target,
        double Value,
        double SecondaryValue,
        double Threshold,
        DateTime TimestampUtc);

    /// <summary>
    /// Read-only proactive health checks with sustained-state timers and hysteresis.
    /// Reuses the telemetry stream and battery WMI cache; it never changes system state.
    /// </summary>
    public sealed class ProactiveHealthWatchService
    {
        public const int LowDiskPercentThreshold = 10;
        public const int LowDiskGbThreshold = 15;
        public const int LowDiskClearPercentMargin = 2;
        public const int LowDiskClearGbMargin = 3;
        public static readonly TimeSpan LowDiskSustain = TimeSpan.FromMinutes(10);
        public static readonly TimeSpan LowDiskCooldown = TimeSpan.FromHours(24);

        public const double MemoryPressureThresholdMb = 1024;
        public const double MemoryPressureClearMarginMb = 128;
        public static readonly TimeSpan MemoryPressureSustain = TimeSpan.FromMinutes(5);

        private readonly object _sync = new();
        private DateTime? _lowDiskSinceUtc;
        private bool _lowDiskLatched;
        private DateTime _lowDiskLastAlertUtc = DateTime.MinValue;
        public const int BatteryWearClearMarginPercent = 2;

        private DateTime? _memoryPressureSinceUtc;
        private bool _memoryPressureAlertedThisSession;
        private bool _batteryWearLatched;

        public event Action<HealthAlert>? AlertRaised;

        public void Reset()
        {
            lock (_sync)
            {
                _lowDiskSinceUtc = null;
                _lowDiskLatched = false;
                _lowDiskLastAlertUtc = DateTime.MinValue;
                _memoryPressureSinceUtc = null;
                _memoryPressureAlertedThisSession = false;
                _batteryWearLatched = false;
            }
        }

        public void Observe(HardwareSnapshot snapshot, DateTime utcNow)
        {
            Evaluate(snapshot, utcNow, SettingsService.Instance.Current, IsGameContextActive());
        }

        internal void ObserveForTest(
            HardwareSnapshot snapshot,
            DateTime utcNow,
            AppSettings settings,
            bool isGameContext,
            int? batteryWearPercent = null,
            bool hasBattery = false)
        {
            Evaluate(snapshot, utcNow, settings, isGameContext, batteryWearPercent, hasBattery, true);
        }

        private void Evaluate(
            HardwareSnapshot snapshot,
            DateTime utcNow,
            AppSettings settings,
            bool isGameContext,
            int? batteryWearOverride = null,
            bool hasBatteryOverride = false,
            bool useOverrides = false)
        {
            HealthAlert? alert = null;

            if (settings.LowDiskSpaceAlertEnabled)
            {
                alert = EvaluateLowDisk(snapshot, utcNow, settings);
            }
            else
            {
                lock (_sync)
                {
                    _lowDiskSinceUtc = null;
                    _lowDiskLatched = false;
                }
            }

            if (alert != null)
            {
                AlertRaised?.Invoke(alert);
                alert = null;
            }

            if (settings.MemoryPressureAlertEnabled)
            {
                alert = EvaluateMemoryPressure(snapshot, utcNow, isGameContext);
            }
            else
            {
                lock (_sync)
                {
                    _memoryPressureSinceUtc = null;
                }
            }

            if (alert != null)
            {
                AlertRaised?.Invoke(alert);
                alert = null;
            }

            if (settings.BatteryWearAlertEnabled)
            {
                alert = EvaluateBatteryWear(
                    utcNow,
                    settings,
                    batteryWearOverride,
                    hasBatteryOverride,
                    useOverrides);
            }

            if (alert != null)
            {
                AlertRaised?.Invoke(alert);
            }
        }

        private HealthAlert? EvaluateLowDisk(
            HardwareSnapshot snapshot,
            DateTime utcNow,
            AppSettings settings)
        {
            if (!TryReadSystemDrive(snapshot, out string driveLabel, out double freeGb, out double totalGb) ||
                totalGb <= 0)
            {
                return null;
            }

            double freePercent = freeGb / totalGb * 100.0;
            bool lowNow = freePercent < LowDiskPercentThreshold || freeGb < LowDiskGbThreshold;
            bool cleared = freePercent >= LowDiskPercentThreshold + LowDiskClearPercentMargin &&
                freeGb >= LowDiskGbThreshold + LowDiskClearGbMargin;

            lock (_sync)
            {
                if (!lowNow && !_lowDiskLatched)
                {
                    _lowDiskSinceUtc = null;
                    return null;
                }

                if (_lowDiskLatched && cleared)
                {
                    _lowDiskLatched = false;
                    _lowDiskSinceUtc = null;
                    return null;
                }

                _lowDiskSinceUtc ??= utcNow;
                if (utcNow - _lowDiskSinceUtc.Value < LowDiskSustain)
                {
                    return null;
                }

                if (_lowDiskLastAlertUtc != DateTime.MinValue &&
                    utcNow - _lowDiskLastAlertUtc < LowDiskCooldown)
                {
                    return null;
                }

                _lowDiskLastAlertUtc = utcNow;
                _lowDiskLatched = true;
                return new HealthAlert(
                    HealthAlertKind.LowDiskSpace,
                    driveLabel,
                    freeGb,
                    freePercent,
                    LowDiskGbThreshold,
                    utcNow);
            }
        }

        private HealthAlert? EvaluateMemoryPressure(
            HardwareSnapshot snapshot,
            DateTime utcNow,
            bool isGameContext)
        {
            double availableMb = ReadAvailableMemoryMb(snapshot);
            if (!isGameContext || !double.IsFinite(availableMb) || availableMb <= 0)
            {
                lock (_sync)
                {
                    _memoryPressureSinceUtc = null;
                }

                return null;
            }

            lock (_sync)
            {
                if (_memoryPressureAlertedThisSession)
                {
                    _memoryPressureSinceUtc = null;
                    return null;
                }

                if (availableMb >= MemoryPressureThresholdMb + MemoryPressureClearMarginMb)
                {
                    _memoryPressureSinceUtc = null;
                    return null;
                }

                if (availableMb >= MemoryPressureThresholdMb)
                {
                    return null;
                }

                _memoryPressureSinceUtc ??= utcNow;
                if (utcNow - _memoryPressureSinceUtc.Value < MemoryPressureSustain)
                {
                    return null;
                }

                _memoryPressureAlertedThisSession = true;
                _memoryPressureSinceUtc = null;
                return new HealthAlert(
                    HealthAlertKind.MemoryPressure,
                    "",
                    availableMb,
                    0,
                    MemoryPressureThresholdMb,
                    utcNow);
            }
        }

        private HealthAlert? EvaluateBatteryWear(
            DateTime utcNow,
            AppSettings settings,
            int? batteryWearOverride,
            bool hasBatteryOverride,
            bool useOverrides)
        {
            int threshold = Math.Clamp(settings.BatteryWearAlertThresholdPercent, 1, 100);
            int? wearPercent = batteryWearOverride;
            if (!useOverrides)
            {
                BatteryTelemetry battery = BatteryTelemetryService.Read();
                if (!battery.HasBattery)
                {
                    return null;
                }

                BatteryStaticSpecs specs = BatteryTelemetryService.ReadStaticSpecs();
                wearPercent = specs.WearPercent;
            }
            else if (!hasBatteryOverride)
            {
                return null;
            }

            if (!wearPercent.HasValue)
            {
                return null;
            }

            lock (_sync)
            {
                if (_batteryWearLatched)
                {
                    if (wearPercent.Value <= threshold - BatteryWearClearMarginPercent)
                    {
                        _batteryWearLatched = false;
                    }

                    return null;
                }

                if (wearPercent.Value < threshold)
                {
                    return null;
                }

                _batteryWearLatched = true;
                return new HealthAlert(
                    HealthAlertKind.BatteryWear,
                    "",
                    wearPercent.Value,
                    threshold,
                    threshold,
                    utcNow);
            }
        }

        private static bool IsGameContextActive() =>
            AutopilotService.Instance.CurrentState.IsActive || GameReadyService.Instance.IsActive;

        private static double ReadAvailableMemoryMb(HardwareSnapshot snapshot)
        {
            if (snapshot.Memory != null && snapshot.Memory.AvailableBytes > 0)
            {
                return snapshot.Memory.AvailableBytes / 1024.0 / 1024.0;
            }

            if (double.IsFinite(snapshot.RamTotalGb) &&
                double.IsFinite(snapshot.RamUsedGb) &&
                snapshot.RamTotalGb > 0)
            {
                double availableGb = snapshot.RamTotalGb - snapshot.RamUsedGb;
                if (availableGb >= 0)
                {
                    return availableGb * 1024.0;
                }
            }

            return double.NaN;
        }

        private static bool TryReadSystemDrive(
            HardwareSnapshot snapshot,
            out string driveLabel,
            out double freeGb,
            out double totalGb)
        {
            driveLabel = "";
            freeGb = double.NaN;
            totalGb = double.NaN;
            string root = Path.GetPathRoot(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\";
            string letter = root.TrimEnd('\\', '/');
            if (letter.Length == 0)
            {
                letter = "C:";
            }

            char rootLetter = letter[0];
            foreach (DriveTelemetry drive in snapshot.StorageDrives)
            {
                if (string.IsNullOrWhiteSpace(drive.DriveLetters) ||
                    drive.DriveLetters.IndexOf(rootLetter) < 0)
                {
                    continue;
                }

                double total = drive.MountedTotalSpaceGb > 0
                    ? drive.MountedTotalSpaceGb
                    : drive.CapacityGb;
                if (!double.IsFinite(drive.FreeSpaceGb) || drive.FreeSpaceGb <= 0 ||
                    !double.IsFinite(total) || total <= 0)
                {
                    return false;
                }

                driveLabel = letter;
                freeGb = drive.FreeSpaceGb;
                totalGb = total;
                return true;
            }

            return false;
        }
    }
}
