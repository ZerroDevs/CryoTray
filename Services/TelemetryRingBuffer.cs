using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using CryoTray.Models;

namespace CryoTray.Services
{
    public class TelemetryRingBuffer
    {
        private struct RingSlot
        {
            public long TimestampTicks;
            public DateTimeKind TimestampKind;
            public double CpuTemp;
            public double GpuTemp;
            public double GpuHotspotTemp;
            public double GpuVramTemp;
            public int GpuFanRpm;
            public double CpuGhz;
            public double CpuMeasuredGhz;
            public double CpuLoad;
            public int CpuPowerWatts;
            public double GpuLoad;
            public int GpuPowerWatts;
            public double RamUsedGb;
            public double RamUsagePercent;
            public double StressIterationsPerSecond;
            public ushort PrimaryGpuIdIndex;
            public ushort PowerProfileKeyIndex;
            public bool CoolingModeActive;
            public bool CpuBelowNominal;
        }

        private readonly RingSlot[] _slots;
        private readonly List<string> _stringTable = new() { "" };
        private readonly Dictionary<string, ushort> _stringLookup = new(StringComparer.Ordinal)
        {
            [""] = 0
        };
        private KeyValuePair<string, double>[]?[]? _driveTempsSlots;
        private KeyValuePair<string, double>[]?[]? _gpuTempsSlots;
        private KeyValuePair<string, double>[]?[]? _gpuLoadsSlots;
        private KeyValuePair<string, double>[]?[]? _gpuPowersSlots;
        private int _head = 0;
        private int _count = 0;
        private readonly object _lock = new();

        public int Capacity { get; }

        internal static bool RingSlotContainsManagedReferences =>
            RuntimeHelpers.IsReferenceOrContainsReferences<RingSlot>();

        public TelemetryRingBuffer(int capacity = 3600)
        {
            Capacity = capacity;
            _slots = new RingSlot[capacity];
        }

        public void AddSample(TelemetrySample sample)
        {
            if (sample == null)
            {
                return;
            }

            lock (_lock)
            {
                int slotIndex = _head;
                _slots[slotIndex] = new RingSlot
                {
                    TimestampTicks = sample.Timestamp.Ticks,
                    TimestampKind = sample.Timestamp.Kind,
                    CpuTemp = sample.CpuTemp,
                    GpuTemp = sample.GpuTemp,
                    GpuHotspotTemp = sample.GpuHotspotTemp ?? double.NaN,
                    GpuVramTemp = sample.GpuVramTemp ?? double.NaN,
                    GpuFanRpm = sample.GpuFanRpm ?? int.MinValue,
                    CpuGhz = sample.CpuGhz,
                    CpuMeasuredGhz = sample.CpuMeasuredGhz,
                    CpuLoad = sample.CpuLoad,
                    CpuPowerWatts = sample.CpuPowerWatts ?? int.MinValue,
                    GpuLoad = sample.GpuLoad,
                    GpuPowerWatts = sample.GpuPowerWatts ?? int.MinValue,
                    RamUsedGb = sample.RamUsedGb,
                    RamUsagePercent = sample.RamUsagePercent,
                    StressIterationsPerSecond = sample.StressIterationsPerSecond,
                    PrimaryGpuIdIndex = InternStringLocked(sample.PrimaryGpuIdentifier),
                    PowerProfileKeyIndex = InternStringLocked(sample.PowerProfileKey),
                    CoolingModeActive = sample.CoolingModeActive,
                    CpuBelowNominal = sample.CpuBelowNominal
                };

                StoreOptionalArray(ref _driveTempsSlots, slotIndex, sample.DriveTemps);
                StoreOptionalArray(ref _gpuTempsSlots, slotIndex, sample.GpuTemps);
                StoreOptionalArray(ref _gpuLoadsSlots, slotIndex, sample.GpuLoads);
                StoreOptionalArray(ref _gpuPowersSlots, slotIndex, sample.GpuPowers);

                AdvanceHeadLocked();
            }
        }

        /// <summary>Records a hardware snapshot directly into the zero-reference circular buffer without allocating a TelemetrySample instance.</summary>
        public void AddFromSnapshot(
            HardwareSnapshot snapshot,
            string? powerProfileKey = null,
            bool cpuBelowNominal = false)
        {
            if (snapshot == null)
            {
                return;
            }

            KeyValuePair<string, double>[]? driveTemps = null;
            if (snapshot.StorageDrives is { Count: > 0 } drives)
            {
                driveTemps = new KeyValuePair<string, double>[drives.Count];
                for (int i = 0; i < drives.Count; i++)
                {
                    var d = drives[i];
                    driveTemps[i] = new KeyValuePair<string, double>(
                        HardwareMonitorService.GetDriveExclusionKey(d),
                        d.Temperature);
                }
            }

            KeyValuePair<string, double>[]? gpuTemps = null;
            KeyValuePair<string, double>[]? gpuLoads = null;
            KeyValuePair<string, double>[]? gpuPowers = null;
            if (snapshot.Gpus is { Count: > 1 } gpus)
            {
                gpuTemps = new KeyValuePair<string, double>[gpus.Count];
                gpuLoads = new KeyValuePair<string, double>[gpus.Count];
                gpuPowers = new KeyValuePair<string, double>[gpus.Count];
                for (int i = 0; i < gpus.Count; i++)
                {
                    var g = gpus[i];
                    string gpuKey = !string.IsNullOrWhiteSpace(g.Identifier) ? g.Identifier : g.Name;
                    gpuTemps[i] = new KeyValuePair<string, double>(gpuKey, g.Temperature);
                    gpuLoads[i] = new KeyValuePair<string, double>(gpuKey, g.Load);
                    gpuPowers[i] = new KeyValuePair<string, double>(
                        gpuKey, g.PowerWatts.HasValue ? g.PowerWatts.Value : double.NaN);
                }
            }

            lock (_lock)
            {
                int slotIndex = _head;
                _slots[slotIndex] = new RingSlot
                {
                    TimestampTicks = snapshot.Timestamp.Ticks,
                    TimestampKind = snapshot.Timestamp.Kind,
                    CpuTemp = snapshot.CpuTemp,
                    GpuTemp = snapshot.GpuTemp,
                    GpuHotspotTemp = snapshot.GpuHotspotTemp ?? double.NaN,
                    GpuVramTemp = snapshot.GpuVramTemp ?? double.NaN,
                    GpuFanRpm = snapshot.GpuFanRpm ?? int.MinValue,
                    CpuGhz = snapshot.CpuGhz,
                    CpuMeasuredGhz = snapshot.CpuMeasuredGhz,
                    CpuLoad = snapshot.CpuLoad,
                    CpuPowerWatts = snapshot.CpuPackageWatts ?? int.MinValue,
                    GpuLoad = snapshot.GpuLoad,
                    GpuPowerWatts = snapshot.GpuPowerWatts ?? int.MinValue,
                    RamUsedGb = snapshot.RamUsedGb,
                    RamUsagePercent = snapshot.RamUsagePercent,
                    StressIterationsPerSecond = double.NaN,
                    PrimaryGpuIdIndex = InternStringLocked(snapshot.GpuIdentifier),
                    PowerProfileKeyIndex = InternStringLocked(powerProfileKey),
                    CoolingModeActive = snapshot.CoolingModeActive,
                    CpuBelowNominal = cpuBelowNominal
                };

                StoreOptionalArray(ref _driveTempsSlots, slotIndex, driveTemps);
                StoreOptionalArray(ref _gpuTempsSlots, slotIndex, gpuTemps);
                StoreOptionalArray(ref _gpuLoadsSlots, slotIndex, gpuLoads);
                StoreOptionalArray(ref _gpuPowersSlots, slotIndex, gpuPowers);

                AdvanceHeadLocked();
            }
        }

        public List<TelemetrySample> GetRecentSamples(int count)
        {
            lock (_lock)
            {
                int take = Math.Min(count, _count);
                var result = new List<TelemetrySample>(take);

                if (take == 0) return result;

                int start = (_head - take + Capacity) % Capacity;
                for (int i = 0; i < take; i++)
                {
                    int index = (start + i) % Capacity;
                    result.Add(HydrateLocked(index));
                }

                return result;
            }
        }

        public (double MinCpu, double AvgCpu, double MaxCpu) GetCpuStats(bool coolingOnly = false)
        {
            lock (_lock)
            {
                if (_count == 0) return (0, 0, 0);

                double min = double.MaxValue;
                double max = double.MinValue;
                double sum = 0;
                int matched = 0;

                for (int i = 0; i < _count; i++)
                {
                    ref readonly RingSlot slot = ref _slots[i];
                    if (coolingOnly && !slot.CoolingModeActive)
                    {
                        continue;
                    }

                    double t = slot.CpuTemp;
                    if (!double.IsFinite(t) || t <= 0)
                    {
                        continue;
                    }

                    if (t < min) min = t;
                    if (t > max) max = t;
                    sum += t;
                    matched++;
                }

                return matched == 0 ? (0, 0, 0) : (min, sum / matched, max);
            }
        }

        public (double MinGpu, double AvgGpu, double MaxGpu) GetGpuStats(
            bool coolingOnly = false,
            string? gpuIdentifier = null)
        {
            lock (_lock)
            {
                if (_count == 0) return (0, 0, 0);

                double min = double.MaxValue;
                double max = double.MinValue;
                double sum = 0;
                int matched = 0;

                for (int i = 0; i < _count; i++)
                {
                    ref readonly RingSlot slot = ref _slots[i];
                    if (coolingOnly && !slot.CoolingModeActive)
                    {
                        continue;
                    }

                    if (!TryGetSlotGpuTempLocked(i, in slot, gpuIdentifier, out double t))
                    {
                        continue;
                    }

                    if (t < min) min = t;
                    if (t > max) max = t;
                    sum += t;
                    matched++;
                }

                return matched == 0 ? (0, 0, 0) : (min, sum / matched, max);
            }
        }

        private void AdvanceHeadLocked()
        {
            _head = (_head + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }

        private ushort InternStringLocked(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return 0;
            }

            if (_stringLookup.TryGetValue(value, out ushort existing))
            {
                return existing;
            }

            if (_stringTable.Count >= ushort.MaxValue)
            {
                return 0;
            }

            ushort idx = (ushort)_stringTable.Count;
            _stringTable.Add(value);
            _stringLookup[value] = idx;
            return idx;
        }

        private void StoreOptionalArray(
            ref KeyValuePair<string, double>[]?[]? table,
            int index,
            KeyValuePair<string, double>[]? value)
        {
            if (value == null || value.Length == 0)
            {
                if (table != null)
                {
                    table[index] = null;
                }

                return;
            }

            table ??= new KeyValuePair<string, double>[]?[Capacity];
            table[index] = value;
        }

        private TelemetrySample HydrateLocked(int index)
        {
            ref readonly RingSlot slot = ref _slots[index];
            string primaryGpu = _stringTable[slot.PrimaryGpuIdIndex];
            string? profileKey = slot.PowerProfileKeyIndex == 0 ? null : _stringTable[slot.PowerProfileKeyIndex];

            return new TelemetrySample
            {
                Timestamp = new DateTime(slot.TimestampTicks, slot.TimestampKind),
                CpuTemp = slot.CpuTemp,
                GpuTemp = slot.GpuTemp,
                PrimaryGpuIdentifier = primaryGpu,
                GpuHotspotTemp = double.IsNaN(slot.GpuHotspotTemp) ? null : slot.GpuHotspotTemp,
                GpuVramTemp = double.IsNaN(slot.GpuVramTemp) ? null : slot.GpuVramTemp,
                GpuFanRpm = slot.GpuFanRpm == int.MinValue ? null : slot.GpuFanRpm,
                CpuGhz = slot.CpuGhz,
                CpuMeasuredGhz = slot.CpuMeasuredGhz,
                CpuBelowNominal = slot.CpuBelowNominal,
                CpuLoad = slot.CpuLoad,
                CpuPowerWatts = slot.CpuPowerWatts == int.MinValue ? null : slot.CpuPowerWatts,
                GpuLoad = slot.GpuLoad,
                GpuPowerWatts = slot.GpuPowerWatts == int.MinValue ? null : slot.GpuPowerWatts,
                RamUsedGb = slot.RamUsedGb,
                RamUsagePercent = slot.RamUsagePercent,
                CoolingModeActive = slot.CoolingModeActive,
                PowerProfileKey = profileKey,
                DriveTemps = _driveTempsSlots?[index],
                GpuTemps = _gpuTempsSlots?[index],
                GpuLoads = _gpuLoadsSlots?[index],
                GpuPowers = _gpuPowersSlots?[index],
                StressIterationsPerSecond = slot.StressIterationsPerSecond
            };
        }

        private bool TryGetSlotGpuTempLocked(
            int index,
            in RingSlot slot,
            string? gpuIdentifier,
            out double celsius)
        {
            if (!string.IsNullOrWhiteSpace(gpuIdentifier))
            {
                var multi = _gpuTempsSlots?[index];
                if (multi is { Length: > 0 })
                {
                    for (int i = 0; i < multi.Length; i++)
                    {
                        if (string.Equals(multi[i].Key, gpuIdentifier, StringComparison.OrdinalIgnoreCase))
                        {
                            if (double.IsFinite(multi[i].Value) && multi[i].Value > 0)
                            {
                                celsius = multi[i].Value;
                                return true;
                            }

                            celsius = double.NaN;
                            return false;
                        }
                    }

                    celsius = double.NaN;
                    return false;
                }

                string primary = _stringTable[slot.PrimaryGpuIdIndex];
                if (!string.IsNullOrWhiteSpace(primary) &&
                    !string.Equals(primary, gpuIdentifier, StringComparison.OrdinalIgnoreCase))
                {
                    celsius = double.NaN;
                    return false;
                }
            }

            if (double.IsFinite(slot.GpuTemp) && slot.GpuTemp > 0)
            {
                celsius = slot.GpuTemp;
                return true;
            }

            celsius = double.NaN;
            return false;
        }
    }
}
