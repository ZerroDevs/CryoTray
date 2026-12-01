using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using CryoTray.Models;

namespace CryoTray.Services
{
    public readonly record struct BatteryTelemetry(
        bool HasBattery,
        int Percent,
        bool IsCharging,
        bool IsOnAc);

    public readonly record struct BatteryLivePowerState(
        bool Available,
        bool BatteryPresent,
        bool IsCharging,
        bool IsDischarging,
        double? ChargeOrDischargeWatts,
        double MaxCapacityWh,
        double RemainingCapacityWh,
        TimeSpan? EstimatedRemaining);

    public readonly record struct BatteryStaticSpecs(
        bool Available,
        double DesignedCapacityWh,
        double FullChargedCapacityWh,
        int? WearPercent,
        int? CycleCount);

    public readonly record struct BatteryCoolingRuntimeGain(
        bool HasComparison,
        double CoolingOffAvgWatts,
        double CoolingOnAvgWatts,
        double PowerSavedWatts,
        TimeSpan ExtraRuntime);

    public static class BatteryTelemetryService
    {
        private const int SystemBatteryStateInfoLevel = 5;
        private static readonly object StaticSpecLock = new();
        private static BatteryStaticSpecs? _cachedStaticSpecs;
        public static BatteryTelemetry Read()
        {
            if (NativeMethods.GetSystemPowerStatus(out var rawStatus))
            {
                return ParsePowerStatus(
                    rawStatus.ACLineStatus,
                    rawStatus.BatteryFlag,
                    rawStatus.BatteryLifePercent);
            }

            return new BatteryTelemetry(false, 0, false, true);
        }

        internal static BatteryTelemetry ParsePowerStatus(
            byte acLineStatus,
            byte batteryFlag,
            byte batteryLifePercent)
        {
            bool unknownStatus = batteryFlag == 255 || batteryLifePercent > 100;
            bool noBattery = !unknownStatus && (batteryFlag & 128) != 0;
            bool hasBattery = !unknownStatus && !noBattery;
            int percent = hasBattery ? batteryLifePercent : 0;
            bool charging = hasBattery && (batteryFlag & 8) != 0;
            bool onAc = acLineStatus == 1;

            return new BatteryTelemetry(hasBattery, percent, charging, onAc);
        }

        public static string GetStateLabel(BatteryTelemetry battery)
        {
            if (!battery.HasBattery)
            {
                return "";
            }

            if (battery.IsCharging)
            {
                return LocalizationService.Get("Battery_Charging");
            }

            if (battery.IsOnAc && battery.Percent >= 99)
            {
                return LocalizationService.Get("Battery_Full");
            }

            return battery.IsOnAc
                ? LocalizationService.Get("Battery_PluggedIn")
                : LocalizationService.Get("Battery_OnBattery");
        }

        /// <summary>
        /// Reads instantaneous Win32 battery capacity and charge/discharge power rate on demand.
        /// </summary>
        public static BatteryLivePowerState ReadLivePowerState()
        {
            try
            {
                uint size = (uint)Marshal.SizeOf<NativeMethods.SYSTEM_BATTERY_STATE>();
                int status = NativeMethods.CallNtPowerInformation(
                    SystemBatteryStateInfoLevel,
                    IntPtr.Zero,
                    0,
                    out var raw,
                    size);
                if (status != 0)
                {
                    return default;
                }

                return ParseSystemBatteryState(
                    raw.BatteryPresent,
                    raw.Charging,
                    raw.Discharging,
                    raw.MaxCapacity,
                    raw.RemainingCapacity,
                    raw.Rate,
                    raw.EstimatedTime);
            }
            catch
            {
                return default;
            }
        }

        internal static BatteryLivePowerState ParseSystemBatteryState(
            bool batteryPresent,
            bool charging,
            bool discharging,
            uint maxCapacityMwh,
            uint remainingCapacityMwh,
            int rateMw,
            uint estimatedSeconds)
        {
            if (!batteryPresent)
            {
                return new BatteryLivePowerState(false, false, false, false, null, 0, 0, null);
            }

            double maxWh = maxCapacityMwh > 0 && maxCapacityMwh < uint.MaxValue
                ? maxCapacityMwh / 1000.0
                : 0;
            double remWh = remainingCapacityMwh > 0 && remainingCapacityMwh < uint.MaxValue
                ? remainingCapacityMwh / 1000.0
                : 0;

            double? watts = null;
            if (rateMw != 0 && rateMw != int.MinValue && Math.Abs(rateMw) <= 500_000)
            {
                // Normalize magnitude with explicit sign matching active charge/discharge state.
                double magnitudeW = Math.Abs(rateMw) / 1000.0;
                if (discharging && !charging)
                {
                    watts = -magnitudeW;
                }
                else if (charging && !discharging)
                {
                    watts = magnitudeW;
                }
                else
                {
                    watts = rateMw / 1000.0;
                }
            }

            TimeSpan? remaining = discharging &&
                estimatedSeconds > 0 &&
                estimatedSeconds < uint.MaxValue &&
                estimatedSeconds <= 3600u * 72u
                ? TimeSpan.FromSeconds(estimatedSeconds)
                : null;

            return new BatteryLivePowerState(
                Available: true,
                BatteryPresent: true,
                IsCharging: charging,
                IsDischarging: discharging,
                ChargeOrDischargeWatts: watts,
                MaxCapacityWh: maxWh,
                RemainingCapacityWh: remWh,
                EstimatedRemaining: remaining);
        }

        /// <summary>
        /// Reads designed/full-charge battery capacities and cycle count via WMI strictly on demand
        /// and caches static battery specs for the session so tray polling stays at zero overhead.
        /// </summary>
        public static BatteryStaticSpecs ReadStaticSpecs(bool forceRefresh = false)
        {
            lock (StaticSpecLock)
            {
                if (!forceRefresh && _cachedStaticSpecs.HasValue)
                {
                    return _cachedStaticSpecs.Value;
                }
            }

            BatteryStaticSpecs result = default;
            try
            {
                var summary = Read();
                if (!summary.HasBattery)
                {
                    lock (StaticSpecLock) { _cachedStaticSpecs = result; }
                    return result;
                }

                uint totalDesignedMwh = 0;
                uint totalFullMwh = 0;
                int totalCycles = 0;
                bool hasCycleCount = false;

                using (var staticSearcher = new ManagementObjectSearcher(@"root\WMI", "SELECT DesignedCapacity FROM BatteryStaticData"))
                using (var results = staticSearcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            totalDesignedMwh += Convert.ToUInt32(obj["DesignedCapacity"] ?? 0u);
                        }
                    }
                }

                using (var fullSearcher = new ManagementObjectSearcher(@"root\WMI", "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
                using (var results = fullSearcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            totalFullMwh += Convert.ToUInt32(obj["FullChargedCapacity"] ?? 0u);
                        }
                    }
                }

                using (var cycleSearcher = new ManagementObjectSearcher(@"root\WMI", "SELECT CycleCount FROM BatteryCycleCount"))
                using (var results = cycleSearcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            uint count = Convert.ToUInt32(obj["CycleCount"] ?? 0u);
                            if (count > 0)
                            {
                                totalCycles += (int)Math.Min(count, int.MaxValue);
                                hasCycleCount = true;
                            }
                        }
                    }
                }

                if (totalFullMwh == 0)
                {
                    var live = ReadLivePowerState();
                    if (live.MaxCapacityWh > 0)
                    {
                        totalFullMwh = (uint)Math.Round(live.MaxCapacityWh * 1000.0);
                    }
                }

                if (totalDesignedMwh > 0 && totalFullMwh > 0)
                {
                    result = new BatteryStaticSpecs(
                        Available: true,
                        DesignedCapacityWh: totalDesignedMwh / 1000.0,
                        FullChargedCapacityWh: totalFullMwh / 1000.0,
                        WearPercent: ComputeWearPercent(totalDesignedMwh, totalFullMwh),
                        CycleCount: hasCycleCount ? totalCycles : null);
                }
            }
            catch
            {
            }

            lock (StaticSpecLock)
            {
                _cachedStaticSpecs = result;
            }

            return result;
        }

        internal static int? ComputeWearPercent(uint designedCapacityMwh, uint fullChargedCapacityMwh)
        {
            if (designedCapacityMwh == 0 || fullChargedCapacityMwh == 0)
            {
                return null;
            }

            double wear = (1.0 - (fullChargedCapacityMwh / (double)designedCapacityMwh)) * 100.0;
            return (int)Math.Clamp(Math.Round(wear), 0, 100);
        }

        /// <summary>
        /// Estimates extra battery runtime gained with Cooling Mode ON from existing RingBuffer
        /// CPU + GPU package watt samples without spawning any additional hardware polls.
        /// </summary>
        internal static BatteryCoolingRuntimeGain ComputeCoolingRuntimeGain(
            IReadOnlyList<TelemetrySample> samples,
            double batteryBasisWh,
            double? liveDischargeWatts = null,
            bool? currentlyCooling = null)
        {
            if (samples == null || samples.Count < 10 || !double.IsFinite(batteryBasisWh) || batteryBasisWh <= 1.0)
            {
                return default;
            }

            double offSum = 0;
            int offCount = 0;
            double onSum = 0;
            int onCount = 0;

            for (int i = 0; i < samples.Count; i++)
            {
                var sample = samples[i];
                if (!sample.CpuPowerWatts.HasValue || sample.CpuPowerWatts.Value <= 0)
                {
                    continue;
                }

                double totalW = sample.CpuPowerWatts.Value;
                if (sample.GpuPowerWatts.HasValue && sample.GpuPowerWatts.Value > 0)
                {
                    totalW += sample.GpuPowerWatts.Value;
                }

                if (sample.CoolingModeActive)
                {
                    onSum += totalW;
                    onCount++;
                }
                else
                {
                    offSum += totalW;
                    offCount++;
                }
            }

            if (offCount < 5 || onCount < 5)
            {
                return default;
            }

            double avgOff = offSum / offCount;
            double avgOn = onSum / onCount;
            double savedW = avgOff - avgOn;
            if (savedW <= 0.5)
            {
                return default;
            }

            // Anchor baseline platform power against live battery draw when available, otherwise component draw + modest platform floor.
            double effectiveOnWatts;
            double effectiveOffWatts;
            if (liveDischargeWatts.HasValue && double.IsFinite(liveDischargeWatts.Value) && liveDischargeWatts.Value > 1.0)
            {
                if (currentlyCooling == false)
                {
                    effectiveOffWatts = Math.Max(4.0, liveDischargeWatts.Value);
                    effectiveOnWatts = Math.Max(2.0, effectiveOffWatts - savedW);
                }
                else
                {
                    effectiveOnWatts = Math.Max(3.0, liveDischargeWatts.Value);
                    effectiveOffWatts = effectiveOnWatts + savedW;
                }
            }
            else
            {
                effectiveOnWatts = Math.Max(6.0, avgOn + 5.0);
                effectiveOffWatts = effectiveOnWatts + savedW;
            }

            double gainHours = (batteryBasisWh / effectiveOnWatts) - (batteryBasisWh / effectiveOffWatts);
            if (!double.IsFinite(gainHours) || gainHours <= 0)
            {
                return default;
            }

            TimeSpan extra = TimeSpan.FromMinutes(Math.Min(Math.Round(gainHours * 60.0), 60.0 * 24.0));
            return extra.TotalMinutes >= 1.0
                ? new BatteryCoolingRuntimeGain(true, avgOff, avgOn, savedW, extra)
                : default;
        }
    }
}
