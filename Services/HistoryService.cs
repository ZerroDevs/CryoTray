using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using CryoTray.Models;

namespace CryoTray.Services
{
    /// <summary>
    /// Compact local 1-minute history. Keeps 30 days of aggregates in memory and appends
    /// each completed minute to history.jsonl. Read-only with respect to hardware.
    /// </summary>
    public sealed class HistoryService
    {
        public const int MaxDays = 30;
        public const int MinutesPerDay = 24 * 60;
        public const int MaxBuckets = MaxDays * MinutesPerDay;
        private static readonly TimeSpan SessionGap = TimeSpan.FromMinutes(10);
        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = false
        };

        private static HistoryService? _instance;
        public static HistoryService Instance => _instance ??= new HistoryService();

        private readonly object _sync = new();
        private readonly string _folder;
        private readonly string _filePath;
        private readonly SortedDictionary<DateTime, HistoryBucket> _buckets = new();
        private readonly List<string> _pendingLines = new();
        private static readonly TimeSpan DiskFlushInterval = TimeSpan.FromMinutes(10);
        private DateTime _lastDiskFlushUtc = DateTime.UtcNow;
        private HistoryBucket? _openBucket;
        private DateTime _openBucketStart;
        private DateTime _lastObserveUtc;
        private bool _openDirty;
        private bool _throttling;

        public HistoryService()
            : this(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CryoTray"))
        {
        }

        internal HistoryService(string folder)
        {
            _folder = folder;
            _filePath = Path.Combine(_folder, "history.jsonl");
            Load();
        }

        public void Start()
        {
            lock (_sync)
            {
                PruneLocked(DateTime.UtcNow);
            }
        }

        public void Observe(HardwareSnapshot snapshot, AppSettings? settings = null)
        {
            ObserveAt(snapshot, DateTime.UtcNow, settings, double.NaN);
        }

        internal void ObserveAt(
            HardwareSnapshot snapshot,
            DateTime utcNow,
            AppSettings? settings,
            double secondsOverride = double.NaN)
        {
            if (snapshot == null)
            {
                return;
            }

            lock (_sync)
            {
                DateTime bucketStart = new(
                    utcNow.Year, utcNow.Month, utcNow.Day, utcNow.Hour, utcNow.Minute, 0,
                    DateTimeKind.Utc);

                if (_openBucket == null || _openBucketStart != bucketStart)
                {
                    bool longGap = _openBucketStart != default &&
                        bucketStart - _openBucketStart > TimeSpan.FromMinutes(2);
                    FlushOpenLocked();
                    if (!_buckets.TryGetValue(bucketStart, out HistoryBucket? bucket))
                    {
                        bucket = new HistoryBucket { BucketStartUtc = bucketStart };
                        _buckets[bucketStart] = bucket;
                    }

                    _openBucket = bucket;
                    _openBucketStart = bucketStart;
                    if (longGap)
                    {
                        _throttling = false;
                    }

                    PruneLocked(utcNow);
                }

                double seconds = secondsOverride;
                if (!double.IsFinite(seconds) || seconds <= 0)
                {
                    seconds = _lastObserveUtc != default
                        ? (utcNow - _lastObserveUtc).TotalSeconds
                        : 1.0;
                    if (!double.IsFinite(seconds) || seconds <= 0 || seconds > 15)
                    {
                        seconds = 1.0;
                    }
                }

                _lastObserveUtc = utcNow;
                HistoryBucket current = _openBucket!;
                current.SampleCount++;

                if (IsFinitePositive(snapshot.CpuTemp))
                {
                    current.CpuTempSamples++;
                    current.CpuTempSum += snapshot.CpuTemp;
                    if (snapshot.CpuTemp > current.CpuTempMax)
                    {
                        current.CpuTempMax = snapshot.CpuTemp;
                    }
                }

                if (IsFinitePositive(snapshot.GpuTemp))
                {
                    current.GpuTempSamples++;
                    current.GpuTempSum += snapshot.GpuTemp;
                    if (snapshot.GpuTemp > current.GpuTempMax)
                    {
                        current.GpuTempMax = snapshot.GpuTemp;
                    }
                }

                if (double.IsFinite(snapshot.CpuLoad) && snapshot.CpuLoad >= 0)
                {
                    current.CpuLoadSamples++;
                    current.CpuLoadSum += snapshot.CpuLoad;
                }

                if (double.IsFinite(snapshot.GpuLoad) && snapshot.GpuLoad >= 0)
                {
                    current.GpuLoadSamples++;
                    current.GpuLoadSum += snapshot.GpuLoad;
                }

                if (snapshot.CoolingModeActive)
                {
                    current.CoolingSeconds += (int)Math.Round(seconds);
                }

                double watts = 0;
                if (snapshot.CpuPackageWatts.HasValue && snapshot.CpuPackageWatts.Value > 0)
                {
                    watts += snapshot.CpuPackageWatts.Value;
                }

                if (snapshot.GpuPowerWatts.HasValue && snapshot.GpuPowerWatts.Value > 0)
                {
                    watts += snapshot.GpuPowerWatts.Value;
                }

                current.EnergyWh += watts * seconds / 3600.0;

                bool throttling = settings?.LimitWatchEnabled == true &&
                    LimitWatch.IsBelowNominal(snapshot);
                if (throttling)
                {
                    current.ThrottleSeconds += (int)Math.Round(seconds);
                    if (!_throttling)
                    {
                        current.ThrottlePeriods++;
                    }
                }

                _throttling = throttling;
                _openDirty = true;
            }
        }

        public void RecordAlert(DateTime? utcNow = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            lock (_sync)
            {
                DateTime bucketStart = new(
                    now.Year, now.Month, now.Day, now.Hour, now.Minute, 0,
                    DateTimeKind.Utc);
                if (_openBucket == null || _openBucketStart != bucketStart)
                {
                    FlushOpenLocked();
                    if (!_buckets.TryGetValue(bucketStart, out HistoryBucket? bucket))
                    {
                        bucket = new HistoryBucket { BucketStartUtc = bucketStart };
                        _buckets[bucketStart] = bucket;
                    }

                    _openBucket = bucket;
                    _openBucketStart = bucketStart;
                    _throttling = false;
                }

                _openBucket!.AlertCount++;
                _openDirty = true;
            }
        }

        public void Flush()
        {
            lock (_sync)
            {
                FlushOpenLocked(forceWrite: true);
            }
        }

        public HistoryReport BuildReport(int days, DateTime? utcNow = null)
        {
            int clampedDays = Math.Clamp(days, 1, MaxDays);
            DateTime now = utcNow ?? DateTime.UtcNow;
            DateTime cutoff = now.AddDays(-clampedDays);

            List<HistoryBucket> buckets;
            lock (_sync)
            {
                buckets = _buckets.Values
                    .Where(bucket => bucket.BucketStartUtc >= cutoff &&
                        bucket.BucketStartUtc <= now.AddMinutes(1))
                    .ToList();
            }

            var summary = Summarize(buckets, clampedDays, cutoff, now);
            var daysList = buckets
                .GroupBy(bucket => bucket.BucketStartUtc.ToLocalTime().Date)
                .OrderByDescending(group => group.Key)
                .Select(group =>
                {
                    HistorySummary day = Summarize(
                        group.ToList(),
                        1,
                        group.Min(bucket => bucket.BucketStartUtc),
                        group.Max(bucket => bucket.BucketStartUtc).AddMinutes(1));
                    return new HistoryDailySummary
                    {
                        DateLocal = group.Key,
                        CpuAverage = day.CpuAverage,
                        CpuPeak = day.CpuPeak,
                        GpuAverage = day.GpuAverage,
                        GpuPeak = day.GpuPeak,
                        CoolingTime = day.CoolingTime,
                        EnergyWh = day.EnergyWh,
                        AlertCount = day.AlertCount,
                        ThrottleTime = day.ThrottleTime,
                        ThrottlePeriods = day.ThrottlePeriods
                    };
                })
                .ToList();

            return new HistoryReport { Summary = summary, Days = daysList };
        }

        public IReadOnlyList<HistorySessionSummary> GetRecentSessions(int max = 8)
        {
            List<HistoryBucket> buckets;
            lock (_sync)
            {
                buckets = _buckets.Values.ToList();
            }

            var sessions = new List<HistorySessionSummary>();
            if (buckets.Count == 0)
            {
                return sessions;
            }

            var group = new List<HistoryBucket> { buckets[0] };
            for (int i = 1; i < buckets.Count; i++)
            {
                DateTime previous = buckets[i - 1].BucketStartUtc;
                DateTime current = buckets[i].BucketStartUtc;
                if (current - previous > SessionGap)
                {
                    sessions.Add(SummarizeSession(group));
                    group = new List<HistoryBucket>();
                }

                group.Add(buckets[i]);
            }

            sessions.Add(SummarizeSession(group));
            return sessions
                .OrderByDescending(item => item.StartLocal)
                .Take(Math.Clamp(max, 1, 50))
                .ToList();
        }

        public int ExportCsv(string filePath, int days = MaxDays, DateTime? utcNow = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("A CSV path is required.", nameof(filePath));
            }

            int clampedDays = Math.Clamp(days, 1, MaxDays);
            DateTime now = utcNow ?? DateTime.UtcNow;
            DateTime cutoff = now.AddDays(-clampedDays);
            List<HistoryBucket> buckets;
            lock (_sync)
            {
                buckets = _buckets.Values
                    .Where(bucket => bucket.BucketStartUtc >= cutoff)
                    .OrderBy(bucket => bucket.BucketStartUtc)
                    .ToList();
            }

            string? folder = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var builder = new StringBuilder();
            builder.AppendLine(
                "timestamp_utc,sample_count,cpu_avg_c,cpu_peak_c,gpu_avg_c,gpu_peak_c," +
                "cooling_seconds,energy_wh,alert_count,throttle_seconds,throttle_periods");
            foreach (HistoryBucket bucket in buckets)
            {
                double cpuAvg = bucket.CpuTempSamples > 0
                    ? bucket.CpuTempSum / bucket.CpuTempSamples
                    : double.NaN;
                double gpuAvg = bucket.GpuTempSamples > 0
                    ? bucket.GpuTempSum / bucket.GpuTempSamples
                    : double.NaN;
                builder.Append(bucket.BucketStartUtc.ToString("O", CultureInfo.InvariantCulture));
                builder.Append(',').Append(bucket.SampleCount);
                builder.Append(',').Append(FormatNumber(cpuAvg));
                builder.Append(',').Append(FormatNumber(bucket.CpuTempMax));
                builder.Append(',').Append(FormatNumber(gpuAvg));
                builder.Append(',').Append(FormatNumber(bucket.GpuTempMax));
                builder.Append(',').Append(bucket.CoolingSeconds);
                builder.Append(',').Append(bucket.EnergyWh.ToString("0.###", CultureInfo.InvariantCulture));
                builder.Append(',').Append(bucket.AlertCount);
                builder.Append(',').Append(bucket.ThrottleSeconds);
                builder.Append(',').Append(bucket.ThrottlePeriods);
                builder.AppendLine();
            }

            File.WriteAllText(filePath, builder.ToString(), Utf8NoBom);
            return buckets.Count;
        }

        internal int BucketCountForTest
        {
            get
            {
                lock (_sync)
                {
                    return _buckets.Count;
                }
            }
        }

        private static HistorySummary Summarize(
            IReadOnlyList<HistoryBucket> buckets,
            int days,
            DateTime startUtc,
            DateTime endUtc)
        {
            int cpuSamples = 0;
            int gpuSamples = 0;
            double cpuSum = 0;
            double gpuSum = 0;
            double cpuPeak = 0;
            double gpuPeak = 0;
            int coolingSeconds = 0;
            double energyWh = 0;
            int alertCount = 0;
            int throttleSeconds = 0;
            int throttlePeriods = 0;
            int sampleCount = 0;

            foreach (HistoryBucket bucket in buckets)
            {
                sampleCount += bucket.SampleCount;
                cpuSamples += bucket.CpuTempSamples;
                gpuSamples += bucket.GpuTempSamples;
                cpuSum += bucket.CpuTempSum;
                gpuSum += bucket.GpuTempSum;
                if (bucket.CpuTempMax > cpuPeak)
                {
                    cpuPeak = bucket.CpuTempMax;
                }

                if (bucket.GpuTempMax > gpuPeak)
                {
                    gpuPeak = bucket.GpuTempMax;
                }

                coolingSeconds += bucket.CoolingSeconds;
                energyWh += bucket.EnergyWh;
                alertCount += bucket.AlertCount;
                throttleSeconds += bucket.ThrottleSeconds;
                throttlePeriods += bucket.ThrottlePeriods;
            }

            return new HistorySummary
            {
                Days = days,
                StartUtc = startUtc,
                EndUtc = endUtc,
                BucketCount = buckets.Count,
                SampleCount = sampleCount,
                CpuAverage = cpuSamples > 0 ? cpuSum / cpuSamples : 0,
                CpuPeak = cpuPeak,
                GpuAverage = gpuSamples > 0 ? gpuSum / gpuSamples : 0,
                GpuPeak = gpuPeak,
                CoolingTime = TimeSpan.FromSeconds(coolingSeconds),
                EnergyWh = energyWh,
                AlertCount = alertCount,
                ThrottleTime = TimeSpan.FromSeconds(throttleSeconds),
                ThrottlePeriods = throttlePeriods
            };
        }

        private static HistorySessionSummary SummarizeSession(IReadOnlyList<HistoryBucket> buckets)
        {
            DateTime startLocal = buckets[0].BucketStartUtc.ToLocalTime();
            DateTime endLocal = buckets[^1].BucketStartUtc.ToLocalTime().AddMinutes(1);
            HistorySummary summary = Summarize(
                buckets,
                1,
                buckets[0].BucketStartUtc,
                buckets[^1].BucketStartUtc.AddMinutes(1));
            return new HistorySessionSummary
            {
                StartLocal = startLocal,
                EndLocal = endLocal,
                Duration = endLocal > startLocal ? endLocal - startLocal : TimeSpan.Zero,
                CpuAverage = summary.CpuAverage,
                CpuPeak = summary.CpuPeak,
                GpuAverage = summary.GpuAverage,
                GpuPeak = summary.GpuPeak,
                CoolingTime = summary.CoolingTime,
                EnergyWh = summary.EnergyWh,
                AlertCount = summary.AlertCount,
                ThrottleTime = summary.ThrottleTime,
                ThrottlePeriods = summary.ThrottlePeriods
            };
        }

        private void FlushOpenLocked(bool forceWrite = false)
        {
            if (_openBucket != null && _openDirty)
            {
                _pendingLines.Add(JsonSerializer.Serialize(_openBucket, JsonOptions));
                _openDirty = false;
            }

            if (_pendingLines.Count == 0)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (!forceWrite && now - _lastDiskFlushUtc < DiskFlushInterval)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(_folder);
                File.AppendAllText(_filePath, string.Join(Environment.NewLine, _pendingLines) + Environment.NewLine, Utf8NoBom);
                _pendingLines.Clear();
                _lastDiskFlushUtc = now;
            }
            catch
            {
            }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return;
                }

                bool hasDuplicates = false;
                int lineCount = 0;
                foreach (string line in File.ReadLines(_filePath))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    lineCount++;
                    try
                    {
                        HistoryBucket? bucket = JsonSerializer.Deserialize<HistoryBucket>(line);
                        if (bucket == null || bucket.BucketStartUtc == default)
                        {
                            continue;
                        }

                        if (_buckets.ContainsKey(bucket.BucketStartUtc))
                        {
                            hasDuplicates = true;
                        }

                        _buckets[bucket.BucketStartUtc] = bucket;
                    }
                    catch
                    {
                    }
                }

                DateTime cutoff = DateTime.UtcNow.AddDays(-MaxDays);
                int before = _buckets.Count;
                PruneLocked(cutoff);
                if (hasDuplicates || before != _buckets.Count || lineCount > _buckets.Count)
                {
                    RewriteLocked();
                }
            }
            catch
            {
            }
        }

        private void PruneLocked(DateTime utcNow)
        {
            DateTime cutoff = utcNow.AddDays(-MaxDays);
            var expired = _buckets.Keys
                .Where(key => key < cutoff)
                .ToList();
            foreach (DateTime key in expired)
            {
                _buckets.Remove(key);
            }

            while (_buckets.Count > MaxBuckets)
            {
                _buckets.Remove(_buckets.Keys.First());
            }
        }

        private void RewriteLocked()
        {
            try
            {
                Directory.CreateDirectory(_folder);
                var builder = new StringBuilder();
                foreach (HistoryBucket bucket in _buckets.Values)
                {
                    builder.AppendLine(JsonSerializer.Serialize(bucket, JsonOptions));
                }

                File.WriteAllText(_filePath, builder.ToString(), Utf8NoBom);
            }
            catch
            {
            }
        }

        private static bool IsFinitePositive(double value) =>
            double.IsFinite(value) && value > 0;

        private static string FormatNumber(double value) =>
            double.IsFinite(value)
                ? value.ToString("0.##", CultureInfo.InvariantCulture)
                : "";
    }
}
