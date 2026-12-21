using System;
using CryoTray.Models;

namespace CryoTray.Services
{
    public enum BottleneckKind
    {
        None,
        ThermalThrottle,
        RamPaging,
        VramFull,
        GpuBound,
        CpuBound
    }

    public readonly record struct BottleneckResult(BottleneckKind Kind, string LocalizationKey, bool IsWarning);

    /// <summary>
    /// Zero-overhead classifier deriving the active gaming bottleneck from the existing HardwareSnapshot.
    /// </summary>
    public static class BottleneckDetector
    {
        public static BottleneckResult Classify(HardwareSnapshot? snapshot)
        {
            if (snapshot == null)
            {
                return new BottleneckResult(BottleneckKind.None, "", false);
            }

            bool hasThermalReason = !string.IsNullOrWhiteSpace(snapshot.GpuThrottleReason) &&
                (snapshot.GpuThrottleReason.Contains("thermal", StringComparison.OrdinalIgnoreCase) ||
                 snapshot.GpuThrottleReason.Contains("temp", StringComparison.OrdinalIgnoreCase));
            bool cpuHot = double.IsFinite(snapshot.CpuTemp) && snapshot.CpuTemp >= 92.0;
            bool gpuHot = double.IsFinite(snapshot.GpuTemp) && snapshot.GpuTemp >= 86.0;
            if (hasThermalReason || cpuHot || gpuHot)
            {
                return new BottleneckResult(BottleneckKind.ThermalThrottle, "Bottleneck_Thermal", true);
            }

            if (snapshot.Memory != null && snapshot.Memory.IsMemoryThrashing)
            {
                return new BottleneckResult(BottleneckKind.RamPaging, "Bottleneck_RamPaging", true);
            }

            if (snapshot.GpuVramUsedMb.HasValue &&
                snapshot.GpuVramTotalMb.HasValue &&
                snapshot.GpuVramTotalMb.Value > 0 &&
                (snapshot.GpuVramUsedMb.Value / snapshot.GpuVramTotalMb.Value) >= 0.92)
            {
                return new BottleneckResult(BottleneckKind.VramFull, "Bottleneck_VramFull", true);
            }

            bool hasGpuLoad = double.IsFinite(snapshot.GpuLoad);
            bool hasCpuLoad = double.IsFinite(snapshot.CpuLoad);
            if (hasGpuLoad && snapshot.GpuLoad >= 92.0 && (!hasCpuLoad || snapshot.CpuLoad < 85.0))
            {
                return new BottleneckResult(BottleneckKind.GpuBound, "Bottleneck_GpuBound", false);
            }

            if (hasCpuLoad && snapshot.CpuLoad >= 90.0 && (!hasGpuLoad || snapshot.GpuLoad < 85.0))
            {
                return new BottleneckResult(BottleneckKind.CpuBound, "Bottleneck_CpuBound", false);
            }

            return new BottleneckResult(BottleneckKind.None, "", false);
        }
    }
}
