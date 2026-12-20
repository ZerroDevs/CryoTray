using System;
using System.Collections.Generic;

namespace CryoTray.Models
{
    public sealed class HistoryBucket
    {
        public DateTime BucketStartUtc { get; set; }
        public int SampleCount { get; set; }
        public int CpuTempSamples { get; set; }
        public double CpuTempSum { get; set; }
        public double CpuTempMax { get; set; }
        public int GpuTempSamples { get; set; }
        public double GpuTempSum { get; set; }
        public double GpuTempMax { get; set; }
        public int CpuLoadSamples { get; set; }
        public double CpuLoadSum { get; set; }
        public int GpuLoadSamples { get; set; }
        public double GpuLoadSum { get; set; }
        public int CoolingSeconds { get; set; }
        public double EnergyWh { get; set; }
        public int AlertCount { get; set; }
        public int ThrottleSeconds { get; set; }
        public int ThrottlePeriods { get; set; }
    }

    public sealed class HistorySummary
    {
        public int Days { get; init; }
        public DateTime StartUtc { get; init; }
        public DateTime EndUtc { get; init; }
        public int BucketCount { get; init; }
        public int SampleCount { get; init; }
        public double CpuAverage { get; init; }
        public double CpuPeak { get; init; }
        public double GpuAverage { get; init; }
        public double GpuPeak { get; init; }
        public TimeSpan CoolingTime { get; init; }
        public double EnergyWh { get; init; }
        public int AlertCount { get; init; }
        public TimeSpan ThrottleTime { get; init; }
        public int ThrottlePeriods { get; init; }
    }

    public sealed class HistoryDailySummary
    {
        public DateTime DateLocal { get; init; }
        public double CpuAverage { get; init; }
        public double CpuPeak { get; init; }
        public double GpuAverage { get; init; }
        public double GpuPeak { get; init; }
        public TimeSpan CoolingTime { get; init; }
        public double EnergyWh { get; init; }
        public int AlertCount { get; init; }
        public TimeSpan ThrottleTime { get; init; }
        public int ThrottlePeriods { get; init; }
    }

    public sealed class HistorySessionSummary
    {
        public DateTime StartLocal { get; init; }
        public DateTime EndLocal { get; init; }
        public TimeSpan Duration { get; init; }
        public double CpuAverage { get; init; }
        public double CpuPeak { get; init; }
        public double GpuAverage { get; init; }
        public double GpuPeak { get; init; }
        public TimeSpan CoolingTime { get; init; }
        public double EnergyWh { get; init; }
        public int AlertCount { get; init; }
        public TimeSpan ThrottleTime { get; init; }
        public int ThrottlePeriods { get; init; }
    }

    public sealed class HistoryReport
    {
        public HistorySummary Summary { get; init; } = new();
        public IReadOnlyList<HistoryDailySummary> Days { get; init; } =
            Array.Empty<HistoryDailySummary>();
    }
}
